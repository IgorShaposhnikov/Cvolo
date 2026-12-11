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
/// loans of one local fixed array, in one lexical block, with no retained
/// reference, rebind, hidden receiver access or unmodelled control effect.
/// It only gates newly admitted combinations; it does not weaken the
/// ordinary safety or ownership checks.
/// </summary>
internal static class CapturedIndexLoanDomain
{
	internal static bool IsClosed(BindingContext context, FunctionDeclarationSyntax function, BlockStatementSyntax block, VariableSymbol root)
	{
		if (root.Type is not ArrayTypeSymbol array
			|| !(ScalarPrimitiveFacts.IsScalar(array.ElementType.Identity) || array.ElementType is StructTypeSymbol))
			return false;

		var declarations = block.Statements.OfType<VariableDeclarationSyntax>()
			.Where(declaration => declaration.Initializer is BorrowExpressionSyntax
			{
				Expression: IndexExpressionSyntax { Left: IdentifierExpressionSyntax id }
			} && id.Name == root.Name).ToArray();
		if (declarations.Length < 2)
			return false;

		var borrowers = declarations.Select(declaration => declaration.Name).ToHashSet(StringComparer.Ordinal);
		if (borrowers.Count != declarations.Length || borrowers.Contains(root.Name)
			|| function.Parameters.Any(parameter => parameter.Name == root.Name || borrowers.Contains(parameter.Name)))
			return false;

		var indices = declarations.Select(declaration => (IndexExpressionSyntax)((BorrowExpressionSyntax)declaration.Initializer!).Expression)
			.ToHashSet(ReferenceEqualityComparer.Instance);
		var firstBorrow = declarations.Min(declaration => declaration.Span.Start);
		var ancestors = new List<SyntaxNode>();
		var rootDeclarations = 0;
		var seenLoans = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
		return Visit(context.GetExecutableBody(function.Body)) && rootDeclarations == 1 && seenLoans.Count == declarations.Length;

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
					if (!declarations.Contains(declaration) || !seenLoans.Add(declaration))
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
					if (array.ElementType is StructTypeSymbol element)
					{
						if (parent is not MemberAccessExpressionSyntax member || !ReferenceEquals(member.Expression, id)
							|| element.FindField(member.MemberName) is not { } field || !ScalarPrimitiveFacts.IsScalar(field.Type.Identity)
							|| !IsScalarUse(member, ancestors.Count - 2))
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
