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

		// <summary>
		// Recursively checks that a candidate type is a finite scalar aggregate without
		// reference state, destructors, or unsupported layout features.
		// </summary>
		bool Visit(TypeSymbol candidate)
		{
			if (ScalarPrimitiveFacts.IsScalar(candidate.Identity))
				return true;

			if (candidate is not StructTypeSymbol { IsLayoutComplete: true, HasDestructor: false } structure)
				return false;

			if (candidate.Identity.IsDependent)
				return false;

			if (structure.EmbeddedType is not null)
				return false;

			if (structure.IsCanonicalFormatter)
				return false;

			if (structure.ProjectOpenFields is not null)
				return false;

			if (structure.RequiresProducerLayout)
				return false;

			if (context.HasInvalidAggregateMembers(structure.Name, isUnion: false))
				return false;

			if (OwnershipTypeFacts.HasUserDestructor(structure, context))
				return false;

			if (!active.Add(candidate.Identity))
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
		if (owner is not StructTypeSymbol structure)
			return false;

		if (!context.Facts.FieldPlaces.TryGetValue(member, out var selected))
			return false;

		if (!selected.Owner.Equals(owner.Identity))
			return false;

		if (selected.Ordinal < 0 || selected.Ordinal >= structure.Fields.Count)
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
		if (source.IsMutable)
			return false;

		if (declaration.Initializer is not IdentifierExpressionSyntax)
			return false;

		if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
			return false;

		if (symbol.IsMutable)
			return false;

		if (symbol.Type is not PointerTypeSymbol { IsMutable: false } target)
			return false;

		if (!target.Identity.Equals(source.Identity))
			return false;

		return !context.Facts.ValueConversions.ContainsKey(declaration);
	}

	/// <summary>
	/// Checks whether the restricted captured-index loan domain is closed for the
	/// function body: every root access is an admitted index read or store, and
	/// every loan reference is used only in admitted scalar or readonly-copy forms.
	/// </summary>
	internal static bool IsClosed(
		BindingContext context,
		FunctionDeclarationSyntax function,
		BlockStatementSyntax block,
		VariableSymbol root,
		Func<HirCallSelection, bool> provesNonRetainingCall)
	{
		if (root.Type is not ArrayTypeSymbol array)
			return false;

		if (!IsSupportedLoanElementType(array.ElementType))
			return false;

		var declarations = block.Statements
			.OfType<VariableDeclarationSyntax>()
			.Where(IsRootBorrowDeclaration)
			.ToArray();
		if (declarations.Length < 2)
			return false;

		var borrowers = declarations
			.Select(declaration => declaration.Name)
			.ToHashSet(StringComparer.Ordinal);
		if (borrowers.Count != declarations.Length)
			return false;

		if (borrowers.Contains(root.Name))
			return false;

		if (function.Parameters.Any(parameter => parameter.Name == root.Name || borrowers.Contains(parameter.Name)))
			return false;

		var indices = new HashSet<IndexExpressionSyntax>(ReferenceEqualityComparer.Instance);
		var references = new Dictionary<string, PointerTypeSymbol>(StringComparer.Ordinal);

		foreach (var declaration in declarations)
		{
			var borrow = (BorrowExpressionSyntax)declaration.Initializer!;
			if (!TryGetProjection(context, borrow.Expression, array.ElementType, out _, out var target))
				return false;

			if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
				return false;

			if (symbol.Type is not PointerTypeSymbol reference)
				return false;

			if (!reference.ReferencedType.Equals(target))
				return false;

			if (reference.IsMutable != borrow.IsMutable)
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

			if (declaration.Initializer is not IdentifierExpressionSyntax source)
				continue;

			if (!retained.ContainsKey(source.Name))
				continue;

			if (!IsReadOnlyCopy(context, declaration, references[source.Name]))
				continue;

			if (!borrowers.Add(declaration.Name))
				return false;

			if (declaration.Name == root.Name)
				return false;

			if (function.Parameters.Any(parameter => parameter.Name == declaration.Name))
				return false;

			retained.Add(declaration.Name, declaration);
			references.Add(declaration.Name, references[source.Name]);
		}

		var firstBorrow = declarations.Min(declaration => declaration.Span.Start);
		var ancestors = new List<SyntaxNode>();
		var rootDeclarations = 0;
		var seenLoans = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);

		if (function.Body is not { } body || !Visit(body))
			return false;

		if (rootDeclarations != 1)
			return false;

		return seenLoans.Count == retained.Count;

		// <summary>
		// Checks whether a block declaration is a direct borrow of an indexed
		// expression whose root identifier matches the captured array.
		// </summary>
		bool IsRootBorrowDeclaration(VariableDeclarationSyntax declaration)
		{
			if (declaration.Initializer is not BorrowExpressionSyntax borrow)
				return false;

			if (GetIndex(borrow.Expression) is not { Left: IdentifierExpressionSyntax identifier })
				return false;

			return identifier.Name == root.Name;
		}

		// <summary>
		// Returns whether an array element type is admitted as a scalar primitive or struct
		// element for the closed captured-index loan domain.
		// </summary>
		bool IsSupportedLoanElementType(TypeSymbol elementType)
		{
			if (ScalarPrimitiveFacts.IsScalar(elementType.Identity))
				return true;

			return elementType is StructTypeSymbol;
		}

		// <summary>
		// Visits every syntax node in the function body while maintaining the ancestor path.
		// </summary>
		bool Visit(SyntaxNode node)
		{
			if (node.Kind is SyntaxKind.LambdaExpression
				or SyntaxKind.CatchLambdaExpression
				or SyntaxKind.DeferStatement
				or SyntaxKind.TryStatement
				or SyntaxKind.CatchExpression
				or SyntaxKind.UnsafeBlockStatement
				or SyntaxKind.AsmExpression
				or SyntaxKind.SwitchStatement
				or SyntaxKind.ForEachStatement)
			{
				return false;
			}

			if (node is VariableDeclarationSyntax declaration)
			{
				if (declaration.Name == root.Name)
				{
					if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
						return false;

					if (!ReferenceEquals(symbol, root))
						return false;

					rootDeclarations++;
				}
				else if (borrowers.Contains(declaration.Name))
				{
					if (!retained.TryGetValue(declaration.Name, out var selected))
						return false;

					if (!ReferenceEquals(selected, declaration))
						return false;

					if (!seenLoans.Add(declaration))
						return false;
				}
			}

			if (node is IdentifierExpressionSyntax identifier)
			{
				var parent = ancestors.LastOrDefault();

				if (identifier.Name == root.Name)
				{
					if (parent is not IndexExpressionSyntax index)
						return false;

					if (!ReferenceEquals(index.Left, identifier))
						return false;

					if (!indices.Contains(index) && !IsEarlierDirectInitialization(index))
						return false;
				}
				else if (borrowers.Contains(identifier.Name))
				{
					var reference = references[identifier.Name];
					if (IsReadOnlyCopyUse(identifier, parent, reference))
						return true;

					if (IsVerifiedReborrowCall(identifier, reference))
						return true;

					var referent = reference.ReferencedType;
					if (referent is StructTypeSymbol)
					{
						if (!IsScalarMemberUse(identifier, referent))
							return false;
					}
					else if (!IsDirectScalarRead(identifier))
					{
						return false;
					}
				}
			}

			if (node is CallExpressionSyntax call)
			{
				var dot = call.FunctionName.IndexOf('.');
				var receiver = dot < 0 ? call.FunctionName : call.FunctionName[..dot];
				if (borrowers.Contains(receiver))
					return false;

				if (receiver == root.Name && !context.Facts.IsLiveQueries.ContainsKey(call))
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

		// <summary>
		// Checks whether an identifier use is the permitted initializer of a retained
		// readonly descriptor copy that preserves the original loan reference.
		// </summary>
		bool IsReadOnlyCopyUse(IdentifierExpressionSyntax identifier, SyntaxNode? parent, PointerTypeSymbol reference)
		{
			if (parent is not VariableDeclarationSyntax copy)
				return false;

			if (!retained.TryGetValue(copy.Name, out var selected))
				return false;

			if (!ReferenceEquals(copy, selected))
				return false;

			if (!ReferenceEquals(copy.Initializer, identifier))
				return false;

			return IsReadOnlyCopy(context, copy, reference);
		}

		// <summary>
		// Checks whether an index was directly initialized before any loan was created,
		// as a standalone assignment statement without an enclosing borrow expression.
		// </summary>
		bool IsEarlierDirectInitialization(IndexExpressionSyntax index)
		{
			if (index.Span.Start >= firstBorrow)
				return false;

			if (ancestors.Count < 3)
				return false;

			if (ancestors[^2] is not BinaryExpressionSyntax { Operator: "=" } assignment)
				return false;

			if (!ReferenceEquals(assignment.Left, index))
				return false;

			if (ancestors[^3] is not ExpressionStatementSyntax)
				return false;

			return ancestors.All(node => node is not BorrowExpressionSyntax);
		}

		// <summary>
		// Verifies that an identifier use is a single explicit reborrow passed to a
		// standalone free call whose selected signature proves the callee does not retain it.
		// </summary>
		bool IsVerifiedReborrowCall(IdentifierExpressionSyntax identifier, PointerTypeSymbol reference)
		{
			if (ancestors.Count < 3)
				return false;

			if (ancestors[^1] is not BorrowExpressionSyntax borrow)
				return false;

			if (!ReferenceEquals(borrow.Expression, identifier))
				return false;

			if (borrow.IsMutable != reference.IsMutable)
				return false;

			if (ancestors[^2] is not CallExpressionSyntax call)
				return false;

			if (ancestors[^3] is not ExpressionStatementSyntax statement)
				return false;

			if (!ReferenceEquals(statement.Expression, call))
				return false;

			if (context.GetEffectiveCallArguments(call) is not { Count: 1 } arguments)
				return false;

			if (!ReferenceEquals(arguments[0], borrow))
				return false;

			if (context.GetCallSelection(call) is not { Kind: CallableKind.Free, ReceiverParameterCount: 0 } selection)
				return false;

			if (selection.Arguments.Length != 1)
				return false;

			if (selection.Arguments[0].Conversion is not
				{
					Kind: CallArgumentConversionKind.Dereference,
					Source: { } source,
					Target: { } target
				})
			{
				return false;
			}

			if (!target.Equals(reference.Identity))
				return false;

			if (!source.MatchesReference(target, borrow.IsMutable))
				return false;

			return provesNonRetainingCall(selection);
		}

		// <summary>
		// Follows a selected member-access chain from a reference binding to a scalar
		// value or copy-store form, rejecting any other retained or opaque use.
		// </summary>
		bool IsScalarMemberUse(IdentifierExpressionSyntax identifier, TypeSymbol referent)
		{
			ExpressionSyntax operand = identifier;
			var type = referent;
			var index = ancestors.Count - 1;

			while (index >= 0)
			{
				if (ancestors[index] is not MemberAccessExpressionSyntax { Operator: "." } member)
					break;

				if (!ReferenceEquals(member.Expression, operand))
					break;

				if (!TrySelectField(context, member, type, out _, out var fieldType))
					return false;

				type = fieldType;
				operand = member;
				index--;
			}

			if (IsCopyStore(operand, type, index))
				return true;

			if (ReferenceEquals(operand, identifier))
				return false;

			if (!ScalarPrimitiveFacts.IsScalar(type.Identity))
				return false;

			return IsScalarUse(operand, index);
		}

		// <summary>
		// Checks whether a reference chain use is a fresh scalar aggregate copy-store
		// through a mutable loan or direct aggregate place without retaining its handle.
		// </summary>
		bool IsCopyStore(ExpressionSyntax operand, TypeSymbol type, int index)
		{
			if (type is not StructTypeSymbol)
				return false;

			if (!IsScalarAggregate(type, context))
				return false;

			if (index < 1)
				return false;

			if (ancestors[index - 1] is not ExpressionStatementSyntax statement)
				return false;

			if (ancestors[index] is not BinaryExpressionSyntax assignment)
				return false;

			if (assignment.Operator != "=")
				return false;

			if (assignment.Right is not StructInitializationExpressionSyntax)
				return false;

			if (!ReferenceEquals(statement.Expression, assignment))
				return false;

			if (!ReferenceEquals(assignment.Left, operand))
				return false;

			if (context.Facts.ReferenceRebinds.Contains(assignment))
				return false;

			if (!context.Facts.BinaryExpressions.TryGetValue(assignment, out var selected))
				return false;

			if (!selected.IsSuccess)
				return false;

			if (selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment)
				return false;

			if (selected.LeftConversion is not { IsIdentity: true })
				return false;

			if (selected.RightConversion is not { IsIdentity: true })
				return false;

			if (selected.RightType?.Equals(type) != true)
				return false;

			if (operand is IdentifierExpressionSyntax)
			{
				if (selected.LeftType is not PointerTypeSymbol { IsMutable: true } reference)
					return false;

				return reference.ReferencedType.Equals(type);
			}

			return selected.LeftType?.Equals(type) == true;
		}

		// <summary>
		// Checks whether a direct scalar reference is read as a value without being
		// retained in another reference slot or passed to an opaque operation.
		// </summary>
		bool IsDirectScalarRead(IdentifierExpressionSyntax identifier)
		{
			var parent = ancestors.LastOrDefault();
			if (parent is BinaryExpressionSyntax binary)
			{
				if (!context.Facts.BinaryExpressions.TryGetValue(binary, out var binding))
					return false;

				if (!binding.IsSuccess)
					return false;

				if (binding.IsUserDefined)
					return false;

				if (binary.Operator == "=")
					return false;

				if (binding.ResultType is not { } resultType)
					return false;

				if (!ScalarPrimitiveFacts.IsScalar(resultType.Identity))
					return false;

				var conversion = ReferenceEquals(binary.Left, identifier)
					? binding.LeftConversion
					: binding.RightConversion;
				if (conversion is not { Dereference: true })
					return false;

				if (!ScalarPrimitiveFacts.IsScalar(conversion.ValueType.Identity))
					return false;
			}
			else if (parent is not (VariableDeclarationSyntax or ReturnStatementSyntax))
			{
				return false;
			}

			if (!IsScalarUse(identifier, ancestors.Count - 1))
				return false;

			return ancestors.All(IsPathNode);
		}

		// <summary>
		// Returns whether an ancestor node on a direct scalar read path is a permitted
		// non-retaining use rather than an initializer, conditional, or assignment.
		// </summary>
		bool IsPathNode(SyntaxNode node)
		{
			return node is not (
				StructInitializationExpressionSyntax
				or ArrayInitializationExpressionSyntax
				or TernaryExpressionSyntax
				or BinaryExpressionSyntax { Operator: "=" });
		}

		// <summary>
		// Checks that every ancestor between a scalar operand and the expression root
		// only performs value reads or scalar parameter stores without retaining aliases.
		// </summary>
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
					if (argument is not ExpressionSyntax argumentExpression)
						return false;

					var ordinal = call.Arguments
						.ToList()
						.IndexOf(argumentExpression);
					var parameters = context.GetSelectedCallParameterTypes(call);

					if (ordinal < 0)
						return false;

					if (parameters is null)
						return false;

					if (ordinal >= parameters.Count)
						return false;

					if (!ScalarPrimitiveFacts.IsScalar(parameters[ordinal].Identity))
					{
						if (!parameters[ordinal].Equals(TypeSymbol.String))
							return false;
					}
				}

				if (node is VariableDeclarationSyntax declaration)
				{
					if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
						return false;

					if (!ScalarPrimitiveFacts.IsScalar(symbol.Type.Identity))
						return false;
				}

				if (node is ReturnStatementSyntax)
				{
					if (context.ResolveType(function.ReturnType) is not { } returnType)
						return false;

					if (!ScalarPrimitiveFacts.IsScalar(returnType.Identity))
						return false;
				}
			}

			return true;
		}
	}
}
