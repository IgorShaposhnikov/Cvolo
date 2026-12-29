using System.Collections.Immutable;
using System.Globalization;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Builds canonical <see cref="MovePath"/> identities from l-value expressions. Only
/// statically stable roots, field projections, and constant fixed-index projections produce a
/// path; dynamic indices, raw-pointer dereferences, and call results have no stable identity and
/// yield <c>null</c> (they are handled through candidate regions or the raw-pointer boundary).
/// </summary>
public static class MovePathBuilder
{
	/// <summary>
	/// Attempts to build the statically stable move path designated by an expression, or
	/// <c>null</c> when the expression has no tracked ownership identity.
	/// </summary>
	public static MovePath? TryBuild(ExpressionSyntax expression)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				return new MovePath(identifier.Name);

			case BorrowExpressionSyntax borrow:
				return TryBuild(borrow.Expression);

			case MemberAccessExpressionSyntax member:
				return TryBuild(member.Expression)?.Append(ProjectionStep.Field(member.MemberName));

			case IndexExpressionSyntax index:
				var basePath = TryBuild(index.Left);
				if (basePath is null)
					return null;

				return TryGetConstantIndex(index.Index, out var constantIndex)
					? basePath.Append(ProjectionStep.FixedIndex(constantIndex))
					: null;

			default:
				return null;
		}
	}

	/// <summary>
	/// Builds a canonical place recipe from bound syntax when the local root
	/// identity and frozen storage shapes are available. Field projections use
	/// the declaration ordinal from the frozen shape, not member spelling or a
	/// physical offset; a dynamic index has no pre-MIR evaluated value and is
	/// therefore not invented here.
	/// </summary>
	internal static PlaceKey? TryBuildPlace(
		ExpressionSyntax expression,
		Func<IdentifierExpressionSyntax, (HirLocalId Id, TypeIdentity Type)?> resolveRoot,
		IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return Build(expression, resolveRoot, shapes);

		// <summary>
		// Builds the canonical place recipe for one expression form using the supplied root resolver and frozen shapes.
		// </summary>
		static PlaceKey? Build(
			ExpressionSyntax expression,
			Func<IdentifierExpressionSyntax, (HirLocalId Id, TypeIdentity Type)?> resolveRoot,
			IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
		{
			switch (expression)
			{
				case IdentifierExpressionSyntax identifier:
					return resolveRoot(identifier) is { } root
						? PlaceKey.Local(root.Id, root.Type)
						: null;

				case BorrowExpressionSyntax borrow:
					return Build(borrow.Expression, resolveRoot, shapes);

				case MemberAccessExpressionSyntax member:
					if (Build(member.Expression, resolveRoot, shapes) is not { } receiver)
					{
						return null;
					}

					var ownerType = receiver.ResultType;
					var fieldOrdinal = FieldOrdinal(ownerType, member.MemberName, shapes);
					if (fieldOrdinal is not { } ordinal)
					{
						return null;
					}

					var fieldType = FieldType(ownerType, ordinal, shapes);

					return receiver.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, ordinal), fieldType));

				case IndexExpressionSyntax index:
					if (Build(index.Left, resolveRoot, shapes) is not { } array)
					{
						return null;
					}

					if (!TryGetConstantIndex(index.Index, out var constantIndex))
					{
						return null;
					}

					var elementType = shapes.GetValueOrDefault(array.ResultType) switch
					{
						HirArrayShape arrayShape => arrayShape.Element,
						_ => array.ResultType
					};

					return array.Append(PlaceProjection.FixedIndex(constantIndex, elementType));

				default:
					return null;
			}
		}

		// <summary>
		// Resolves the declaration ordinal of a named field or union variant from the frozen storage shape.
		// </summary>
		static int? FieldOrdinal(TypeIdentity ownerType, string name, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
		{
			return shapes.GetValueOrDefault(ownerType) switch
			{
				HirStructShape structure => Find(structure.Fields, name),
				HirUnionShape union => Find(union.Variants, name),
				_ => null
			};

			// <summary>
			// Finds the ordinal of a named storage field, returning null for a default or unmatched list.
			// </summary>
			static int? Find(ImmutableArray<HirStorageField> fields, string name)
			{
				if (fields.IsDefault)
				{
					return null;
				}

				for (var index = 0; index < fields.Length; index++)
				{
					if (string.Equals(fields[index].Name, name, StringComparison.Ordinal))
					{
						return index;
					}
				}

				return null;
			}
		}

		// <summary>
		// Resolves the declared field or variant type at an ordinal, falling back to the owner type when the shape cannot supply one.
		// </summary>
		static TypeIdentity FieldType(TypeIdentity ownerType, int ordinal, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
		{
			return shapes.GetValueOrDefault(ownerType) switch
			{
				HirStructShape structure when ordinal >= 0 && ordinal < structure.Fields.Length
					=> structure.Fields[ordinal].Type,
				HirUnionShape union when ordinal >= 0 && ordinal < union.Variants.Length
					=> union.Variants[ordinal].Type,
				_ => ownerType
			};
		}
	}

	/// <summary>
	/// Identifies stable index values without narrowing literals to the fixed-slot domain.
	/// Unknown expressions cannot supply reusable liveness evidence.
	/// </summary>
	internal static string? GetStableIndexKey(ExpressionSyntax expression)
	{
		if (TryBuild(expression) is { } path)
			return path.ToString();

		if (TryGetConstantIndex(expression, out var index))
			return index.ToString(CultureInfo.InvariantCulture);

		return expression switch
		{
			IntegerLiteralExpressionSyntax literal => literal.Value.ToString(CultureInfo.InvariantCulture),
			UnaryExpressionSyntax { Operator: "-", Operand: IntegerLiteralExpressionSyntax operand } => "-" + operand.Value.ToString(CultureInfo.InvariantCulture),
			_ => null
		};
	}

	/// <summary>
	/// Extracts a compile-time constant fixed index from an integer literal or a negated integer
	/// literal. Other expression forms are considered non-constant (dynamic).
	/// </summary>
	public static bool TryGetConstantIndex(ExpressionSyntax expression, out int value)
	{
		if (expression is IntegerLiteralExpressionSyntax literal)
		{
			if (literal.Value <= int.MaxValue)
			{
				value = (int)literal.Value;

				return true;
			}
		}

		if (expression is UnaryExpressionSyntax { Operator: "-", Operand: IntegerLiteralExpressionSyntax operand })
		{
			if (operand.Value <= (ulong)int.MaxValue + 1)
			{
				value = unchecked(-(int)operand.Value);

				return true;
			}
		}

		value = 0;

		return false;
	}
}
