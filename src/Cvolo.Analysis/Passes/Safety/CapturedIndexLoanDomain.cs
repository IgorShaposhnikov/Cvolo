using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Establishes the first closed captured-index domain: direct declaration
/// loans of one local fixed array in one lexical block. Immutable readonly
/// copies retain the selected loan; escaping references, rebinds, hidden
/// receiver access and unmodelled control effects remain excluded.
/// It only gates newly admitted combinations; it does not weaken the
/// ordinary safety or ownership checks.
/// </summary>
internal static class CapturedIndexLoanDomain
{
	/// <summary>
	/// Declares the finite captured-index loan domain.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"captured-index-loans",
		"Finite active captured-index loan predicates",
		"May-conflict set with must-proven disjointness",
		"No captured loans",
		"Unknown captured backing or index",
		"Union of possible conflicting loans at joins",
		"Closure capture and index selection transfer",
		"Invalidate loans on escape, rebind or hidden receiver access",
		"BorrowTracker conflict checks",
		"captured-index-loans.v1");

	/// <summary>
	/// Finds the single indexed backing beneath an ordinary field path.
	/// </summary>
	internal static IndexExpressionSyntax? GetIndex(ExpressionSyntax expression)
	{
		while (expression is MemberAccessExpressionSyntax { Operator: "." } member)
		{
			expression = member.Expression;
		}

		return expression as IndexExpressionSyntax;
	}

	/// <summary>
	/// Admits finite scalar-field Copy aggregates without reference,
	/// destructor or overlapping variant state.
	/// </summary>
	internal static bool IsScalarAggregate(TypeSymbol type, BindingContext context)
	{
		var active = new HashSet<TypeIdentity>();
		return Visit(type);

		bool Visit(TypeSymbol candidate)
		{
			if (ScalarPrimitiveFacts.IsScalar(candidate.Identity))
				return true;

			if (candidate is not StructTypeSymbol { IsLayoutComplete: true, HasDestructor: false } structure
				|| candidate.Identity.IsDependent || structure.EmbeddedType is not null || structure.IsCanonicalFormatter
				|| structure.ProjectOpenFields is not null || structure.RequiresProducerLayout
				|| context.HasInvalidAggregateMembers(structure.Name, isUnion: false)
				|| OwnershipTypeFacts.HasUserDestructor(structure, context) || !active.Add(candidate.Identity))
				return false;

			var supported = structure.Fields.All(field => !field.IsCycleCut && Visit(field.Type));
			active.Remove(candidate.Identity);
			return supported;
		}
	}

	/// <summary>
	/// Recovers the selected logical field ordinals. A projected loan
	/// is restricted to a non-owning scalar aggregate.
	/// </summary>
	internal static bool TryGetProjection(BindingContext context, ExpressionSyntax expression, TypeSymbol element,
		out ImmutableArray<int> fields, out TypeSymbol target)
	{
		fields = [];
		target = element;
		if (expression is IndexExpressionSyntax)
			return true;

		if (!IsScalarAggregate(element, context))
			return false;

		var members = new Stack<MemberAccessExpressionSyntax>();
		while (expression is MemberAccessExpressionSyntax { Operator: "." } member)
		{
			members.Push(member);
			expression = member.Expression;
		}

		if (expression is not IndexExpressionSyntax)
			return false;

		var selected = ImmutableArray.CreateBuilder<int>();
		foreach (var member in members)
		{
			if (!TrySelectField(context, member, target, out var ordinal, out var type))
				return false;

			selected.Add(ordinal);
			target = type;
		}

		fields = selected.ToImmutable();
		return true;
	}

	/// <summary>
	/// Validates the selected member identity against its concrete owner.
	/// </summary>
	private static bool TrySelectField(BindingContext context, MemberAccessExpressionSyntax member, TypeSymbol owner,
		out int ordinal, out TypeSymbol type)
	{
		ordinal = -1;
		type = owner;
		if (owner is not StructTypeSymbol structure
			|| !context.ResolvedFieldPlaces.TryGetValue(member, out var selected)
			|| !selected.Owner.Equals(owner.Identity) || selected.Ordinal < 0 || selected.Ordinal >= structure.Fields.Count)
			return false;

		var field = structure.Fields[selected.Ordinal];
		if (field.IsCycleCut || !field.Type.Identity.Equals(selected.Type))
			return false;

		ordinal = selected.Ordinal;
		type = field.Type;
		return true;
	}

	/// <summary>
	/// A readonly descriptor copy preserves the exact existing referent.
	/// Neither a writable descriptor slot nor a capability conversion
	/// participates in this bounded retention rule.
	/// </summary>
	internal static bool IsReadOnlyCopy(BindingContext context, VariableDeclarationSyntax declaration, PointerTypeSymbol source)
	{
		return !source.IsMutable && declaration.Initializer is IdentifierExpressionSyntax
			&& context.VariableSymbols.TryGetValue(declaration, out var symbol)
			&& !symbol.IsMutable && symbol.Type is PointerTypeSymbol { IsMutable: false } target
			&& target.Identity.Equals(source.Identity) && !context.ResolvedValueConversions.ContainsKey(declaration);
	}

	internal static bool IsClosed(BindingContext context, FunctionDeclarationSyntax function, BlockStatementSyntax block, VariableSymbol root,
		Func<HirCallSelection, bool> provesNonRetainingCall)
	{
		if (root.Type is not ArrayTypeSymbol array
			|| !(ScalarPrimitiveFacts.IsScalar(array.ElementType.Identity) || array.ElementType is StructTypeSymbol))
			return false;

		var declarations = block.Statements.OfType<VariableDeclarationSyntax>()
			.Where(declaration => declaration.Initializer is BorrowExpressionSyntax borrow
				&& GetIndex(borrow.Expression) is { Left: IdentifierExpressionSyntax id } && id.Name == root.Name).ToArray();
		if (declarations.Length < 2)
			return false;

		var borrowers = declarations.Select(declaration => declaration.Name).ToHashSet(StringComparer.Ordinal);
		if (borrowers.Count != declarations.Length || borrowers.Contains(root.Name)
			|| function.Parameters.Any(parameter => parameter.Name == root.Name || borrowers.Contains(parameter.Name)))
			return false;

		var indices = new HashSet<IndexExpressionSyntax>(ReferenceEqualityComparer.Instance);
		var references = new Dictionary<string, PointerTypeSymbol>(StringComparer.Ordinal);
		foreach (var declaration in declarations)
		{
			var borrow = (BorrowExpressionSyntax)declaration.Initializer!;
			if (!TryGetProjection(context, borrow.Expression, array.ElementType, out _, out var target)
				|| !context.VariableSymbols.TryGetValue(declaration, out var symbol)
				|| symbol.Type is not PointerTypeSymbol reference || !reference.ReferencedType.Equals(target)
				|| reference.IsMutable != borrow.IsMutable)
				return false;

			indices.Add(GetIndex(borrow.Expression)!);
			references.Add(declaration.Name, reference);
		}
		// Discover immutable copies in declaration order. A copy can
		// depend on a direct loan or an earlier copy, never on a later
		// binding or a name in a different lexical region.
		var retained = new Dictionary<string, VariableDeclarationSyntax>(StringComparer.Ordinal);
		foreach (var declaration in block.Statements.OfType<VariableDeclarationSyntax>())
		{
			if (declarations.Contains(declaration))
			{
				retained.Add(declaration.Name, declaration);
				continue;
			}

			if (declaration.Initializer is not IdentifierExpressionSyntax source
				|| !retained.ContainsKey(source.Name) || !IsReadOnlyCopy(context, declaration, references[source.Name]))
				continue;

			if (!borrowers.Add(declaration.Name) || declaration.Name == root.Name
				|| function.Parameters.Any(parameter => parameter.Name == declaration.Name))
				return false;

			retained.Add(declaration.Name, declaration);
			references.Add(declaration.Name, references[source.Name]);
		}

		var firstBorrow = declarations.Min(declaration => declaration.Span.Start);
		var ancestors = new List<SyntaxNode>();
		var rootDeclarations = 0;
		var seenLoans = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
		return Visit(context.GetExecutableBody(function.Body)) && rootDeclarations == 1 && seenLoans.Count == retained.Count;

		bool Visit(SyntaxNode node)
		{
			if (node.Kind is SyntaxKind.LambdaExpression or SyntaxKind.CatchLambdaExpression or SyntaxKind.DeferStatement
				or SyntaxKind.TryStatement or SyntaxKind.CatchExpression or SyntaxKind.UnsafeBlockStatement or SyntaxKind.AsmExpression
				or SyntaxKind.SwitchStatement or SyntaxKind.ForEachStatement)
				return false;

			if (node is VariableDeclarationSyntax declaration)
			{
				if (declaration.Name == root.Name)
				{
					if (!context.VariableSymbols.TryGetValue(declaration, out var symbol) || !ReferenceEquals(symbol, root))
						return false;

					rootDeclarations++;
				}
				else if (borrowers.Contains(declaration.Name))
				{
					if (!retained.TryGetValue(declaration.Name, out var selected) || !ReferenceEquals(selected, declaration) || !seenLoans.Add(declaration))
						return false;
				}
			}

			if (node is IdentifierExpressionSyntax id)
			{
				var parent = ancestors.LastOrDefault();
				if (id.Name == root.Name)
				{
					if (parent is not IndexExpressionSyntax index || !ReferenceEquals(index.Left, id))
						return false;

					if (!indices.Contains(index) && !IsEarlierDirectInitialization(index))
						return false;
				}
				else if (borrowers.Contains(id.Name))
				{
					var reference = references[id.Name];
					if (parent is VariableDeclarationSyntax copy
						&& retained.TryGetValue(copy.Name, out var selected) && ReferenceEquals(copy, selected)
						&& ReferenceEquals(copy.Initializer, id) && IsReadOnlyCopy(context, copy, reference))
						return true;

					if (IsVerifiedReborrowCall(id, reference))
						return true;

					var referent = reference.ReferencedType;
					if (referent is StructTypeSymbol)
					{
						if (!IsScalarMemberUse(id, referent))
							return false;
					}
					else if (!IsDirectScalarRead(id))
					{
						return false;
					}
				}
			}

			if (node is CallExpressionSyntax call)
			{
				var dot = call.FunctionName.IndexOf('.');
				var receiver = dot < 0 ? call.FunctionName : call.FunctionName[..dot];
				if (borrowers.Contains(receiver) || receiver == root.Name && !context.ResolvedIsLiveQueries.ContainsKey(call))
					return false;
			}

			ancestors.Add(node);
			foreach (var child in node.GetChildren())
			{
				if (!Visit(child))
					return false;
			}

			ancestors.RemoveAt(ancestors.Count - 1);
			return true;
		}

		bool IsEarlierDirectInitialization(IndexExpressionSyntax index)
		{
			if (index.Span.Start >= firstBorrow)
				return false;

			return ancestors.Count >= 3 && ancestors[^2] is BinaryExpressionSyntax { Operator: "=" } assignment
				&& ReferenceEquals(assignment.Left, index) && ancestors[^3] is ExpressionStatementSyntax
				&& ancestors.All(node => node is not BorrowExpressionSyntax);
		}

		// A single explicit reborrow used by a standalone call cannot
		// create a second retained handle. The actual callee must prove
		// this property; signature spelling and void alone are not proof.
		bool IsVerifiedReborrowCall(IdentifierExpressionSyntax identifier, PointerTypeSymbol reference)
		{
			if (ancestors.Count < 3 || ancestors[^1] is not BorrowExpressionSyntax borrow
				|| !ReferenceEquals(borrow.Expression, identifier) || borrow.IsMutable != reference.IsMutable
				|| ancestors[^2] is not CallExpressionSyntax call
				|| ancestors[^3] is not ExpressionStatementSyntax statement || !ReferenceEquals(statement.Expression, call)
				|| context.GetEffectiveCallArguments(call) is not { Count: 1 } arguments
				|| !ReferenceEquals(arguments[0], borrow)
				|| context.GetCallSelection(call) is not { Kind: CallableKind.Free, ReceiverParameterCount: 0 } selection
				|| selection.Arguments.Length != 1
				|| selection.Arguments[0].Conversion is not { Kind: CallArgumentConversionKind.Dereference, Source: { } source, Target: { } target }
				|| !target.Equals(reference.Identity) || !source.MatchesReference(target, borrow.IsMutable))
				return false;

			return provesNonRetainingCall(selection);
		}

		// Follow the selected field chain until a scalar value is reached.
		bool IsScalarMemberUse(IdentifierExpressionSyntax identifier, TypeSymbol referent)
		{
			ExpressionSyntax operand = identifier;
			var type = referent;
			var index = ancestors.Count - 1;
			while (index >= 0 && ancestors[index] is MemberAccessExpressionSyntax { Operator: "." } member
				&& ReferenceEquals(member.Expression, operand))
			{
				if (!TrySelectField(context, member, type, out _, out var fieldType))
					return false;

				type = fieldType;
				operand = member;
				index--;
			}

			if (IsCopyStore(operand, type, index))
				return true;

			return !ReferenceEquals(operand, identifier) && ScalarPrimitiveFacts.IsScalar(type.Identity)
				&& IsScalarUse(operand, index);
		}

		// A fresh Copy aggregate may be written through its mutable loan
		// without rebinding the handle or retaining a dependency. In
		// particular a zero-sized referent has no scalar field to read.
		bool IsCopyStore(ExpressionSyntax operand, TypeSymbol type, int index)
		{
			if (type is not StructTypeSymbol || !IsScalarAggregate(type, context)
				|| index < 1 || ancestors[index - 1] is not ExpressionStatementSyntax statement
				|| ancestors[index] is not BinaryExpressionSyntax { Operator: "=", Right: StructInitializationExpressionSyntax } assignment
				|| !ReferenceEquals(statement.Expression, assignment) || !ReferenceEquals(assignment.Left, operand)
				|| context.ResolvedReferenceRebinds.Contains(assignment)
				|| !context.ResolvedBinaryExpressions.TryGetValue(assignment, out var selected)
				|| !selected.IsSuccess || selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
				|| selected.LeftConversion is not { IsIdentity: true } || selected.RightConversion is not { IsIdentity: true }
				|| selected.RightType?.Equals(type) != true)
				return false;

			return operand is IdentifierExpressionSyntax
				? selected.LeftType is PointerTypeSymbol { IsMutable: true } reference && reference.ReferencedType.Equals(type)
				: selected.LeftType?.Equals(type) == true;
		}

		// Direct scalar references may be read as values, not retained
		// in another reference slot or passed to an opaque operation.
		bool IsDirectScalarRead(IdentifierExpressionSyntax identifier)
		{
			var parent = ancestors.LastOrDefault();
			if (parent is BinaryExpressionSyntax binary)
			{
				if (!context.ResolvedBinaryExpressions.TryGetValue(binary, out var binding)
					|| !binding.IsSuccess || binding.IsUserDefined || binary.Operator == "="
					|| binding.ResultType is not { } result || !ScalarPrimitiveFacts.IsScalar(result.Identity))
					return false;

				var conversion = ReferenceEquals(binary.Left, identifier) ? binding.LeftConversion : binding.RightConversion;
				if (conversion is not { Dereference: true } || !ScalarPrimitiveFacts.IsScalar(conversion.ValueType.Identity))
					return false;
			}
			else if (parent is not (VariableDeclarationSyntax or ReturnStatementSyntax))
			{
				return false;
			}

			return IsScalarUse(identifier, ancestors.Count - 1)
				&& ancestors.All(node => node is not (StructInitializationExpressionSyntax or ArrayInitializationExpressionSyntax
					or TernaryExpressionSyntax or BinaryExpressionSyntax { Operator: "=" }));
		}

		bool IsScalarUse(ExpressionSyntax operand, int start)
		{
			// Only value reads and ordinary scalar stores are admitted. Passing
			// a reference or converting a scalar field to a retained alias is not.
			for (var index = start; index >= 0; index--)
			{
				var node = ancestors[index];
				if (node is BorrowExpressionSyntax || node is UnaryExpressionSyntax { Operator: "&" or "*" })
					return false;

				if (node is CallExpressionSyntax call)
				{
					var argument = index + 1 < ancestors.Count ? ancestors[index + 1] : operand;
					var ordinal = call.Arguments.ToList().IndexOf(argument as ExpressionSyntax);
					var parameters = context.GetSelectedCallParameterTypes(call);
					if (ordinal < 0 || parameters is null || ordinal >= parameters.Count
						|| !ScalarPrimitiveFacts.IsScalar(parameters[ordinal].Identity) && !parameters[ordinal].Equals(TypeSymbol.String))
						return false;
				}

				if (node is VariableDeclarationSyntax declaration
					&& (!context.VariableSymbols.TryGetValue(declaration, out var symbol) || !ScalarPrimitiveFacts.IsScalar(symbol.Type.Identity)))
					return false;

				if (node is ReturnStatementSyntax && context.ResolveType(function.ReturnType) is not { } returnType)
					return false;
				if (node is ReturnStatementSyntax && !ScalarPrimitiveFacts.IsScalar(context.ResolveType(function.ReturnType)!.Identity))
					return false;
			}

			return true;
		}
	}
}
