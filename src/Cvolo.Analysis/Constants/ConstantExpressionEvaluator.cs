using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using System.Numerics;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Static consumer policies preserve the previously admitted default and
/// conversion subsets while allowing runtime edge proofs over bound operations.
/// </summary>
internal enum IntegerConstantPolicy
{
	DefaultArgument,
	NumericProbe,
	EdgeOperand
}

/// <summary>
/// One canonical evaluator for restricted compile-time integer expressions, used by static array
/// extents (and available to any other compile-time integer context). It walks the ordinary
/// <see cref="ExpressionSyntax"/> tree the parser built, so operator precedence, associativity and
/// parentheses come from the ordinary expression grammar rather than a text splitter.
///
/// Supported: integer literals; unary <c>-</c>/<c>+</c>/<c>~</c>; the integer operators
/// <c>+ - * / %</c>; the layout operators <c>sizeof</c>/<c>alignof</c>/<c>offsetof</c>; and the enum
/// metadata members <c>Enum.Min</c>, <c>Enum.Max</c>, <c>Enum.Count</c>. Unsupported or invalid
/// forms (non-constant references, division/remainder by zero, invalid layout operands) return
/// false so the caller can produce a deterministic diagnostic instead of an unrelated
/// "unknown type".
/// </summary>
internal static class ConstantExpressionEvaluator
{
	public static bool TryEvaluateInteger(ExpressionSyntax expression, BindingContext context, out long value)
	{
		switch (expression)
		{
			case IntegerLiteralExpressionSyntax literal:
				value = unchecked((long)literal.Value);
				return true;

			case UnaryExpressionSyntax { Operator: "-" } negate:
				if (TryEvaluateInteger(negate.Operand, context, out var negated))
				{
					value = unchecked(-negated);
					return true;
				}

				break;

			case UnaryExpressionSyntax { Operator: "+" } positive:
				return TryEvaluateInteger(positive.Operand, context, out value);

			case UnaryExpressionSyntax { Operator: "~" } complement:
				if (TryEvaluateInteger(complement.Operand, context, out var bits))
				{
					value = ~bits;
					return true;
				}

				break;

			case SizeofExpressionSyntax:
			case AlignofExpressionSyntax:
			case OffsetofExpressionSyntax:
				return TryEvaluateLayout(expression, context, out value);

			case BinaryExpressionSyntax binary:
				if (TryEvaluateBinary(binary, context, out value))
					return true;
				break;

			case MemberAccessExpressionSyntax memberAccess:
				if (TryEvaluateEnumMetadata(memberAccess, context, out value))
					return true;
				break;
		}

		value = 0;
		return false;
	}


	/// <summary>
	/// Evaluates the restricted constant subset with ordinary integer expression semantics.
	/// Unlike array extent evaluation, this preserves the source value's width and signedness.
	/// </summary>
	public static bool TryEvaluateTypedInteger(ExpressionSyntax expression, BindingContext? context, out BigInteger value, out TypeSymbol type, IntegerConstantPolicy policy = IntegerConstantPolicy.DefaultArgument)
	{
		value = BigInteger.Zero;
		type = TypeSymbol.Int;

		switch (expression)
		{
			case IntegerLiteralExpressionSyntax literal:
				type = literal.LiteralType switch
				{
					"nint" => TypeSymbol.NInt,
					"nuint" => TypeSymbol.NUInt,
					_ => TypeSymbol.IntegerLiteralType(literal.Value, literal.LiteralType)
				};
				return TryNormalize(literal.Value, type, context, out value);

			case SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax:
				if (context is not null && TryEvaluateLayout(expression, context, out var layoutValue))
				{
					type = TypeSymbol.NUInt;
					value = Normalize(layoutValue, type, context);
					return true;
				}

				break;

			case MemberAccessExpressionSyntax member:
				if (policy != IntegerConstantPolicy.NumericProbe && context is not null && TryEvaluateEnumMetadata(member, context, out var metadataValue))
				{
					value = Normalize(metadataValue, type, context);
					return true;
				}

				break;

			case UnaryExpressionSyntax unary:
				if (!TryEvaluateTypedInteger(unary.Operand, context, out var operand, out var operandType, policy)
					|| context?.FindOperatorOverload(unary.Operator, operandType) is not null)
				{
					break;
				}

				if (NumericConversionSemantics.TryParseCastOperator(unary.Operator, out var castName))
				{
					if (context?.ResolveType(castName) is { } castType && TypeSymbol.IsNumericIntegerType(castType))
					{
						type = castType;
						return TryNormalize(operand, type, context, out value);
					}

					break;
				}

				if ((unary.Operator is "+" or "-") || (unary.Operator == "~" && policy != IntegerConstantPolicy.NumericProbe))
				{
					type = operandType;
					return TryNormalize(unary.Operator switch
					{
						"-" => -operand,
						"~" => ~operand,
						_ => operand
					}, type, context, out value);
				}

				break;

			case BinaryExpressionSyntax binary when (binary.Operator is "+" or "-" or "*" or "/" or "%")
				|| (policy == IntegerConstantPolicy.EdgeOperand && (binary.Operator is "&" or "|" or "^" or "<<" or ">>" or ">>>")):
				if (!TryEvaluateTypedInteger(binary.Left, context, out var left, out var leftType, policy)
					|| !TryEvaluateTypedInteger(binary.Right, context, out var right, out var rightType, policy))
				{
					break;
				}

				var binding = BindNumericOperation(binary, context, leftType, rightType);
				if (binding is null || !binding.IsSuccess || binding.OperationType is not { } operationType)
				{
					break;
				}

				var result = IntegerConstantOperations.EvaluateArithmetic(binding, left, right, context?.Target);
				if (result.Value is not { } integer)
					break;

				type = operationType;
				value = integer;
				return true;
		}

		return false;
	}

	/// <summary>
	/// Evaluates admitted floating literals, numeric casts and selected arithmetic
	/// at their source operation precision, independently of the destination.
	/// </summary>
	internal static bool TryEvaluateFloating(ExpressionSyntax expression, BindingContext? context, out FloatingConstant value)
	{
		switch (expression)
		{
			case DoubleLiteralExpressionSyntax literal:
				value = FloatingConstant.FromDouble(literal.Value, literal.IsFloat ? TypeSymbol.Float : TypeSymbol.Double);
				return true;

			case UnaryExpressionSyntax unary when unary.Operator is "+" or "-":
				if (TryEvaluateFloating(unary.Operand, context, out var operand)
					&& context?.FindOperatorOverload(unary.Operator, operand.Type) is null)
				{
					value = unary.Operator == "-" ? FloatingConstant.FromDouble(-operand.Value, operand.Type) : operand;
					return true;
				}

				break;

			case UnaryExpressionSyntax cast when NumericConversionSemantics.TryParseCastOperator(cast.Operator, out var castName):
				if (context?.ResolveType(castName) is not { } castType || !TypeSymbol.IsFloatingPointType(castType))
					break;

				if (TryEvaluateTypedInteger(cast.Operand, context, out var integer, out _, IntegerConstantPolicy.NumericProbe))
				{
					value = FloatingConstant.FromInteger(integer, castType);
					return true;
				}

				if (TryEvaluateFloating(cast.Operand, context, out var floating))
				{
					value = FloatingConstant.FromDouble(floating.Value, castType);
					return true;
				}

				break;

			case BinaryExpressionSyntax binary when binary.Operator is "+" or "-" or "*" or "/" or "%":
				if (!TryGetFloatingOperand(binary.Left, context, out var left, out var leftInteger, out var leftType)
					|| !TryGetFloatingOperand(binary.Right, context, out var right, out var rightInteger, out var rightType))
				{
					break;
				}

				var binding = BindNumericOperation(binary, context, leftType, rightType);
				if (binding is not { IsSuccess: true, IsUserDefined: false, BuiltinOperatorKind: BuiltinBinaryOperatorKind.FloatingArithmetic, OperationType: { } operationType })
					break;

				var convertedLeft = left is { } leftFloat
					? FloatingConstant.FromDouble(leftFloat.Value, operationType)
					: FloatingConstant.FromInteger(leftInteger, operationType);
				var convertedRight = right is { } rightFloat
					? FloatingConstant.FromDouble(rightFloat.Value, operationType)
					: FloatingConstant.FromInteger(rightInteger, operationType);
				value = FloatingConstant.EvaluateArithmetic(binding, convertedLeft, convertedRight);
				return true;
		}

		value = default;
		return false;
	}

	/// <summary>
	/// Obtain the operand's actual source type and value before a floating
	/// operation is selected. No destination-driven promotion of its subtree.
	/// </summary>
	private static bool TryGetFloatingOperand(ExpressionSyntax expression, BindingContext? context, out FloatingConstant? floating, out BigInteger integer, out TypeSymbol type)
	{
		if (TryEvaluateFloating(expression, context, out var value))
		{
			floating = value;
			integer = BigInteger.Zero;
			type = value.Type;
			return true;
		}

		floating = null;
		return TryEvaluateTypedInteger(expression, context, out integer, out type, IntegerConstantPolicy.NumericProbe);
	}

	/// <summary>
	/// Use published bindings when available. Declaration-side binding consumes
	/// already typed operands and does not publish a speculative binding.
	/// </summary>
	private static ResolvedBinaryExpression? BindNumericOperation(BinaryExpressionSyntax binary, BindingContext? context, TypeSymbol left, TypeSymbol right)
	{
		if (context is null)
			return BinaryExpressionBinder.BindNumericBuiltin(binary, left, right);

		if (context.ResolvedBinaryExpressions.TryGetValue(binary, out var binding))
			return binding;

		return BinaryExpressionBinder.Bind(context, binary, left, right);
	}

	/// <summary>
	/// A native integer without a target is not a concrete constant.
	/// </summary>
	private static bool TryNormalize(BigInteger value, TypeSymbol type, BindingContext? context, out BigInteger normalized)
	{
		var width = IntegerConstantOperations.GetWidth(type, context?.Target);
		if (width == 0)
		{
			normalized = BigInteger.Zero;
			return false;
		}

		normalized = IntegerConstantOperations.Normalize(value, width, TypeSymbol.IsSignedIntegerType(type));
		return true;
	}

	/// <summary>
	/// Canonical signed or unsigned value after the existing wrapping conversion.
	/// </summary>
	public static BigInteger Normalize(BigInteger value, TypeSymbol type, BindingContext context)
	{
		return IntegerConstantOperations.Normalize(value, context.Target.GetIntegerBitWidth(type), TypeSymbol.IsSignedIntegerType(type));
	}

	internal static bool TryEvaluateLayout(ExpressionSyntax expression, BindingContext context, out long value)
	{
		value = 0;

		switch (expression)
		{
			case SizeofExpressionSyntax sizeofExpression:
				return TryEvaluateStorageConstant(sizeofExpression.TypeName, context, alignment: false, out value);

			case AlignofExpressionSyntax alignofExpression:
				return TryEvaluateStorageConstant(alignofExpression.TypeName, context, alignment: true, out value);

			case OffsetofExpressionSyntax offsetofExpression:
				if (!TryResolveLayoutType(offsetofExpression.TypeName, context, out var offsetType))
					return false;

				var path = new List<string>(offsetofExpression.Members.Count);
				foreach (var member in offsetofExpression.Members)
					path.Add(member.Name);

				var offset = context.LayoutService.TryGetFieldOffset(offsetType, path);
				if (offset is null)
					return false;

				value = offset.Value;
				return true;

			default:
				return false;
		}
	}

	/// <summary>
	/// Resolves the operand in the current lexical environment and demands the
	/// authoritative concrete storage query. The result is a value-only constant.
	/// </summary>
	private static bool TryEvaluateStorageConstant(string typeName, BindingContext context, bool alignment, out long value)
	{
		value = 0;
		if (!TryResolveLayoutType(typeName, context, out var type))
			return false;

		var key = new StorageConstantKey(context.LayoutService.CaptureStorageQuery(type), alignment);
		var result = context.SemanticQueries.Get(StorageConstant, key);
		if (result is not { } constant)
			return false;

		value = constant;
		return true;
	}

	private sealed record StorageConstantKey(TypeLayoutService.StorageQueryKey Storage, bool Alignment);

	private static readonly QueryDefinition<StorageConstantKey, long?> StorageConstant = new("constant.storage", (query, key) =>
	{
		var storage = query.Require(TypeLayoutService.ConcreteStorage, key.Storage);
		return storage is { } value ? key.Alignment ? value.Alignment : value.Size : null;
	}, revisionIndependent: true);

	private static bool TryResolveLayoutType(string typeName, BindingContext context, out TypeSymbol type)
	{
		type = TypeSymbol.Void;
		var resolved = context.ResolveType(typeName);
		if (resolved is null
			|| resolved == TypeSymbol.Void
			|| Passes.Validation.ExpressionValidator.ContainsTypeParameter(resolved))
		{
			return false;
		}

		type = resolved;
		return true;
	}

	private static bool TryEvaluateBinary(BinaryExpressionSyntax binary, BindingContext context, out long value)
	{
		value = 0;
		if (binary.Operator is not ("+" or "-" or "*" or "/" or "%"))
			return false;

		if (!TryEvaluateInteger(binary.Left, context, out var left)
			|| !TryEvaluateInteger(binary.Right, context, out var right))
		{
			return false;
		}

		switch (binary.Operator)
		{
			case "+":
				value = unchecked(left + right);
				return true;
			case "-":
				value = unchecked(left - right);
				return true;
			case "*":
				value = unchecked(left * right);
				return true;
			case "/":
				if (right == 0 || (left == long.MinValue && right == -1))
					return false;
				value = left / right;
				return true;
			case "%":
				if (right == 0 || (left == long.MinValue && right == -1))
					return false;
				value = left % right;
				return true;
			default:
				return false;
		}
	}

	private static bool TryEvaluateEnumMetadata(MemberAccessExpressionSyntax memberAccess, BindingContext context, out long value)
	{
		value = 0;
		if (!TryGetDottedName(memberAccess, out var dottedName))
			return false;

		var dot = dottedName.LastIndexOf('.');
		if (dot <= 0 || dot == dottedName.Length - 1)
			return false;

		var enumName = dottedName[..dot];
		var memberName = dottedName[(dot + 1)..];
		if (context.ResolveType(enumName) is not EnumTypeSymbol enumType || enumType.Variants.Count == 0)
			return false;

		var key = new EnumMetadataKey(memberName, enumType.IsFlags, new EnumValues(enumType.Variants.Select(variant => variant.Value)));
		var result = context.SemanticQueries.Get(EnumMetadata, key);
		if (result is not { } constant)
			return false;

		value = constant;
		return true;
	}

	/// <summary>
	/// Enum metadata depends on the exact numeric variants and flags policy,
	/// not the spelling or the mutable enum symbol.
	/// </summary>
	private static readonly QueryDefinition<EnumMetadataKey, long?> EnumMetadata = new("constant.enum.metadata", (query, key) =>
	{
		var values = key.Values.Items;
		if (values.Count == 0)
			return null;

		return key.Member switch
		{
			"Min" when values.All(value => value >= 0) => values.Min(),
			"Max" when values.All(value => value >= 0) => values.Max(),
			"Count" when key.IsFlags => values.Count(value => value > 0 && (value & (value - 1)) == 0),
			"Count" => values.Count,
			_ => null
		};
	}, revisionIndependent: true);

	private sealed record EnumMetadataKey(string Member, bool IsFlags, EnumValues Values);

	private sealed class EnumValues(IEnumerable<long> values) : IEquatable<EnumValues>
	{
		public IReadOnlyList<long> Items { get; } = Array.AsReadOnly(values.ToArray());

		public bool Equals(EnumValues? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		public override bool Equals(object? obj)
		{
			return obj is EnumValues other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var value in Items)
				hash.Add(value);

			return hash.ToHashCode();
		}
	}

	private static bool TryGetDottedName(ExpressionSyntax expression, out string name)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				name = identifier.Name;
				return true;
			case MemberAccessExpressionSyntax memberAccess when TryGetDottedName(memberAccess.Expression, out var inner):
				name = $"{inner}.{memberAccess.MemberName}";
				return true;
			default:
				name = string.Empty;
				return false;
		}
	}
}
