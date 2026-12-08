using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Complete definite assignment for closed scalar bodies. The immutable plan
/// captures exact source locations, binding facts and control-flow syntax.
/// Other bodies continue through the existing revision-local solver.
/// </summary>
internal static class ClosedBodyFlowQueries
{
	private static readonly QueryDefinition<BodyPlan, bool> Analysis =
		new("body.flow.complete", Evaluate, revisionIndependent: true);

	/// <summary>
	/// Only the explicitly supported syntax and primitive types can enter this
	/// query. Check global absence for every referenced or declared name before
	/// running without a binder; a changed environment must use current evidence.
	/// </summary>
	internal static bool TryAnalyze(BindingContext context, FunctionDeclarationSyntax function, out QueryResult<bool> result)
	{
		result = null!;
		if (function.GenericParameters.Count != 0 || context.CurrentUnit is not { } unit)
			return false;

		var names = new HashSet<string>(StringComparer.Ordinal);
		var body = Capture(context, function.Body, names);
		if (body is null)
			return false;

		foreach (var parameter in function.Parameters)
		{
			if (TypeSymbol.FromName(parameter.Type) is null)
				return false;

			names.Add(parameter.Name);
		}

		foreach (var name in names.OrderBy(name => name, StringComparer.Ordinal))
		{
			if (context.Globals.Lookup(name) is not null || context.ResolveGlobalReference(name, out var ambiguous) is not null || ambiguous is not null)
				return false;
		}

		var parameters = new List<VariableFact>();
		foreach (var parameter in function.Parameters)
		{
			var type = context.ResolveType(parameter.Type);
			if (!IsScalar(type))
				return false;

			parameters.Add(new VariableFact(parameter.Name, type!.Name, false, true, OriginKind.Parameter));
		}

		var key = new BodyPlan(context.FileContexts[unit].FilePath, body, new Sequence<VariableFact>(parameters));
		result = context.SemanticQueries.GetResult(Analysis, key);
		return true;
	}

	private static bool IsScalar(TypeSymbol? type)
	{
		return type is not null && type.Identity.Primitive != PrimitiveKind.None
			&& ReferenceEquals(TypeSymbol.FromName(type.Name), type);
	}

	/// <summary>
	/// Capture is an exhaustive whitelist, not a general syntax fingerprint.
	/// Every field that the solver can inspect is carried by a typed plan node.
	/// </summary>
	private static PlanNode? Capture(BindingContext context, SyntaxNode node, HashSet<string> names)
	{
		switch (node)
		{
			case BlockStatementSyntax block:
			{
				var statements = new List<PlanNode>();
				foreach (var statement in block.Statements)
				{
					var child = Capture(context, statement, names);
					if (child is null)
						return null;

					statements.Add(child);
				}

				return new BlockPlan(block.Span, new Sequence<PlanNode>(statements));
			}

			case VariableDeclarationSyntax variable:
			{
				if (!context.VariableSymbols.TryGetValue(variable, out var symbol) || !IsScalar(symbol.Type))
					return null;

				if (variable.Type is "ref" or "refvar" || variable.Type?.StartsWith("ref ", StringComparison.Ordinal) == true
					|| variable.Type?.StartsWith("refvar ", StringComparison.Ordinal) == true)
					return null;

				var initializer = variable.Initializer is null ? null : Capture(context, variable.Initializer, names);
				if (variable.Initializer is not null && initializer is null)
					return null;

				names.Add(variable.Name);
				names.Add(symbol.Name);
				var fact = new VariableFact(symbol.Name, symbol.Type.Name, symbol.IsMutable, symbol.IsInitialized, symbol.Origin);
				return new DeclarationPlan(variable.Span, variable.Name, variable.Type, variable.IsMutable, variable.IsExplicitVal, fact, initializer);
			}

			case ReturnStatementSyntax statement:
			{
				var expression = statement.Expression is null ? null : Capture(context, statement.Expression, names);
				return statement.Expression is not null && expression is null ? null : new ReturnPlan(statement.Span, expression);
			}

			case ExpressionStatementSyntax statement:
			{
				var expression = Capture(context, statement.Expression, names);
				return expression is null ? null : new ExpressionPlan(statement.Span, expression);
			}

			case IfStatementSyntax statement:
			{
				var condition = Capture(context, statement.Condition, names);
				var then = Capture(context, statement.ThenStatement, names);
				var otherwise = statement.ElseClause is null ? null : Capture(context, statement.ElseClause.Body, names) as BlockPlan;
				if (condition is null || then is null || (statement.ElseClause is not null && otherwise is null))
					return null;

				return new IfPlan(statement.Span, condition, then, otherwise, statement.ElseClause?.Span);
			}

			case IdentifierExpressionSyntax identifier:
				names.Add(identifier.Name);
				return new IdentifierPlan(identifier.Span, identifier.Name);

			case IntegerLiteralExpressionSyntax integer:
				return new IntegerPlan(integer.Span, integer.Value, integer.LiteralType);

			case BooleanLiteralExpressionSyntax boolean:
				return new BooleanPlan(boolean.Span, boolean.Value);

			case BinaryExpressionSyntax binary when binary.Operator != "=" || binary.Left is IdentifierExpressionSyntax:
			{
				var left = Capture(context, binary.Left, names);
				var right = Capture(context, binary.Right, names);
				return left is null || right is null ? null : new BinaryPlan(binary.Span, left, binary.Operator, right);
			}

			default:
				return null;
		}
	}

	/// <summary>
	/// Reconstructs only computation-local syntax and symbols. The actual solver
	/// is shared with ordinary binding and diagnostics use the captured origins.
	/// No alternate definite assignment implementation is introduced.
	/// </summary>
	private static bool Evaluate(QueryContext query, BodyPlan plan)
	{
		var scope = new SymbolTable();
		foreach (var parameter in plan.Parameters.Items)
		{
			query.CheckCancellation();
			scope.Declare(parameter.Create());
		}

		var variables = new Dictionary<VariableDeclarationSyntax, VariableSymbol>();
		var body = (BlockStatementSyntax)Restore(query, plan.Body, variables);
		DefiniteAssignmentAnalyzer.AnalyzeClosed(query, body, scope, variables, plan.FilePath);
		return true;
	}

	private static SyntaxNode Restore(QueryContext query, PlanNode node, Dictionary<VariableDeclarationSyntax, VariableSymbol> variables)
	{
		query.CheckCancellation();
		ExpressionSyntax Expression(PlanNode child)
		{
			return (ExpressionSyntax)Restore(query, child, variables);
		}

		switch (node)
		{
			case BlockPlan block:
				return new BlockStatementSyntax(block.Span, block.Statements.Items.Select(child => Restore(query, child, variables)).ToArray());

			case DeclarationPlan declaration:
			{
				var syntax = new VariableDeclarationSyntax(declaration.Span, declaration.Mutable, declaration.WrittenType, declaration.Name,
					declaration.Initializer is null ? null : Expression(declaration.Initializer), declaration.ExplicitVal);
				variables.Add(syntax, declaration.Fact.Create());
				return syntax;
			}

			case ReturnPlan statement:
				return new ReturnStatementSyntax(statement.Span, statement.Expression is null ? null : Expression(statement.Expression));

			case ExpressionPlan statement:
				return new ExpressionStatementSyntax(statement.Span, Expression(statement.Expression));

			case IfPlan statement:
				return new IfStatementSyntax(statement.Span, Expression(statement.Condition), Restore(query, statement.Then, variables),
					statement.Else is null ? null : new ElseClauseSyntax(statement.ElseSpan!.Value, (BlockStatementSyntax)Restore(query, statement.Else, variables)));

			case IdentifierPlan identifier:
				return new IdentifierExpressionSyntax(identifier.Span, identifier.Name);

			case IntegerPlan integer:
				return new IntegerLiteralExpressionSyntax(integer.Span, integer.Value, integer.LiteralType);

			case BooleanPlan boolean:
				return new BooleanLiteralExpressionSyntax(boolean.Span, boolean.Value);

			case BinaryPlan binary:
				return new BinaryExpressionSyntax(binary.Span, Expression(binary.Left), binary.Operator, Expression(binary.Right));

			default:
				throw new InvalidOperationException("Unsupported closed body plan.");
		}
	}

	private sealed record BodyPlan(string FilePath, PlanNode Body, Sequence<VariableFact> Parameters);

	private sealed record VariableFact(string Name, string TypeName, bool Mutable, bool Initialized, OriginKind Origin)
	{
		public VariableSymbol Create()
		{
			return new VariableSymbol(Name, TypeSymbol.FromName(TypeName)!, Mutable) { IsInitialized = Initialized, Origin = Origin };
		}
	}

	private abstract record PlanNode(TextSpan Span);
	private sealed record BlockPlan(TextSpan Span, Sequence<PlanNode> Statements) : PlanNode(Span);
	private sealed record DeclarationPlan(TextSpan Span, string Name, string? WrittenType, bool Mutable, bool ExplicitVal, VariableFact Fact, PlanNode? Initializer) : PlanNode(Span);
	private sealed record ReturnPlan(TextSpan Span, PlanNode? Expression) : PlanNode(Span);
	private sealed record ExpressionPlan(TextSpan Span, PlanNode Expression) : PlanNode(Span);
	private sealed record IfPlan(TextSpan Span, PlanNode Condition, PlanNode Then, BlockPlan? Else, TextSpan? ElseSpan) : PlanNode(Span);
	private sealed record IdentifierPlan(TextSpan Span, string Name) : PlanNode(Span);
	private sealed record IntegerPlan(TextSpan Span, ulong Value, string? LiteralType) : PlanNode(Span);
	private sealed record BooleanPlan(TextSpan Span, bool Value) : PlanNode(Span);
	private sealed record BinaryPlan(TextSpan Span, PlanNode Left, string Operator, PlanNode Right) : PlanNode(Span);

	/// <summary>
	/// Immutable ordered sequence with value equality, including every element.
	/// </summary>
	private sealed class Sequence<T>(IEnumerable<T> items) : IEquatable<Sequence<T>>
	{
		public IReadOnlyList<T> Items { get; } = Array.AsReadOnly(items.ToArray());

		public bool Equals(Sequence<T>? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		public override bool Equals(object? obj)
		{
			return Equals(obj as Sequence<T>);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var item in Items)
			{
				hash.Add(item);
			}

			return hash.ToHashCode();
		}
	}
}
