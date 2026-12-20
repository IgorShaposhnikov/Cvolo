using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Complete definite assignment for closed bodies with finite captured types. The immutable plan
/// captures exact source locations, binding facts and control-flow syntax.
/// Other bodies continue through the existing revision-local solver.
/// </summary>
internal static class ClosedBodyFlowQueries
{
	// The plan input carries exact immutable origins, so diagnostic-bearing results
	// may only be reused when that plan is still identical and every cached diagnostic
	// origin maps inside the current plan for the current body identity.
	private static readonly QueryReuseContract Contract = new(RemapDiagnostic: RemapDiagnostic);
	private static readonly QueryDefinition<SourceBodyIdentity, bool> Analysis =
		new("body.flow.complete", Evaluate, revisionIndependent: true, diagnosticsRevisionIndependent: true, reuseContract: Contract);

	private static QueryInput<BodyPlan?> PlanInput(SourceBodyIdentity identity)
	{
		return new QueryInput<BodyPlan?>("body.flow.inputs", identity);
	}

	/// <summary>
	/// Verifies that a cached definite-assignment or inactive-variant diagnostic still
	/// belongs to the current immutable body plan, then reattaches its current file origin.
	/// </summary>
	private static QueryDiagnostic? RemapDiagnostic(QuerySnapshot snapshot, QueryRequest request, QueryDiagnostic diagnostic)
	{
		if (request.Key is not SourceBodyIdentity identity)
			return null;

		if (!snapshot.Inputs.TryRead(PlanInput(identity), out var entry) || entry.Value is not BodyPlan plan)
			return null;

		if (!string.Equals(diagnostic.FilePath, identity.FilePath, StringComparison.Ordinal))
			return null;

		if (diagnostic.Severity != DiagnosticSeverity.Error)
			return null;

		if (diagnostic.Id != DiagnosticIds.InactiveUnionVariantRead && diagnostic.Id != DiagnosticIds.UseOfPossiblyUninitializedVariable)
			return null;

		var root = plan.Body.Span;
		if (diagnostic.Span.Start < root.Start || diagnostic.Span.End > root.End)
			return null;

		return diagnostic with { FilePath = identity.FilePath };
	}

	/// <summary>
	/// Identifies the typed input in a consumer's dependency ledger without
	/// exposing the private immutable plan representation.
	/// </summary>
	internal static bool IsPlanInput(object key)
	{
		return key is QueryInput<BodyPlan?> { Name: "body.flow.inputs" };
	}

	/// <summary>
	/// Only the explicitly supported syntax and finite type shapes can enter this
	/// query. Capture both lexical and resolved global lookups for every name
	/// the solver may consult, including missing and shadowed names.
	/// </summary>
	internal static bool TryAnalyze(BindingContext context, FunctionDeclarationSyntax function, out QueryResult<bool> result)
	{
		result = null!;
		var identity = SourceBodyIdentity.TryGet(context, function);
		if (identity is null)
			return false;

		var plan = CapturePlan(context, function);
		context.SemanticQueries.SetBindingInput(PlanInput(identity), plan);
		if (plan is null)
		{
			context.SemanticQueries.ObserveBindingInput(PlanInput(identity), plan);
			return false;
		}

		result = context.SemanticQueries.GetResult(Analysis, identity);
		return true;
	}

	/// <summary>
	/// Captures current evidence before demand. Unsupported bodies explicitly
	/// replace the previous plan with absence, rather than leaving a stale input.
	/// </summary>
	private static BodyPlan? CapturePlan(BindingContext context, FunctionDeclarationSyntax function)
	{
		var names = new HashSet<string>(StringComparer.Ordinal);
		var calls = new List<BodyFlowQueries.CallKey>();
		var resolvedTypes = new Dictionary<string, TypeFact>(StringComparer.Ordinal);
		var body = Capture(context, function.Body, names, calls, resolvedTypes);
		if (body is null)
			return null;

		foreach (var parameter in function.Parameters)
		{
			names.Add(parameter.Name);
		}

		var globals = new List<GlobalFact>();
		foreach (var name in names.OrderBy(name => name, StringComparer.Ordinal))
		{
			var lexical = context.Globals.Lookup(name) as VariableSymbol;
			var selected = context.ResolveGlobalReference(name, out _);
			var lexicalFact = CaptureVariable(lexical);
			var selectedFact = CaptureVariable(selected);
			if ((lexical is not null && lexicalFact is null) || (selected is not null && selectedFact is null))
				return null;

			globals.Add(new GlobalFact(name, lexicalFact, selectedFact, selected?.QualifiedGlobalName));
		}

		var parameters = new List<VariableFact>();
		foreach (var parameter in function.Parameters)
		{
			var type = context.ResolveType(parameter.Type);
			var fact = type is null ? null : CaptureType(type, new List<TypeFrame>());
			if (fact is null)
				return null;

			parameters.Add(new VariableFact(parameter.Name, fact, false, true, OriginKind.Parameter));
		}

		return new BodyPlan(body, new Sequence<VariableFact>(parameters), new BodyFlowQueries.BodyKey(calls),
			new Sequence<NamedTypeFact>(resolvedTypes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new NamedTypeFact(pair.Key, pair.Value))),
			new Sequence<GlobalFact>(globals));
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
	private static PlanNode? Capture(BindingContext context, SyntaxNode node, HashSet<string> names, List<BodyFlowQueries.CallKey> calls, Dictionary<string, TypeFact> resolvedTypes)
	{
		switch (node)
		{
			case BlockStatementSyntax block:
				{
					var statements = new List<PlanNode>();
					foreach (var statement in block.Statements)
					{
						var child = Capture(context, statement, names, calls, resolvedTypes);
						if (child is null)
							return null;

						statements.Add(child);
					}

					return new BlockPlan(block.Span, new Sequence<PlanNode>(statements));
				}

			case VariableDeclarationSyntax variable:
				{
					if (!context.VariableSymbols.TryGetValue(variable, out var symbol))
						return null;

					var type = CaptureType(symbol.Type, new List<TypeFrame>());
					if (type is null)
						return null;

					var initializer = variable.Initializer is null ? null : Capture(context, variable.Initializer, names, calls, resolvedTypes);
					if (variable.Initializer is not null && initializer is null)
						return null;

					names.Add(variable.Name);
					names.Add(symbol.Name);
					var fact = new VariableFact(symbol.Name, type, symbol.IsMutable, symbol.IsInitialized, symbol.Origin);
					return new DeclarationPlan(variable.Span, variable.Name, variable.Type, variable.IsMutable, variable.IsExplicitVal, fact, initializer);
				}

			case ReturnStatementSyntax statement:
				{
					var expression = statement.Expression is null ? null : Capture(context, statement.Expression, names, calls, resolvedTypes);
					return statement.Expression is not null && expression is null ? null : new ReturnPlan(statement.Span, expression);
				}

			case ExpressionStatementSyntax statement:
				{
					var expression = Capture(context, statement.Expression, names, calls, resolvedTypes);
					return expression is null ? null : new ExpressionPlan(statement.Span, expression);
				}

			case IfStatementSyntax statement:
				{
					var condition = Capture(context, statement.Condition, names, calls, resolvedTypes);
					var then = Capture(context, statement.ThenStatement, names, calls, resolvedTypes);
					var otherwise = statement.ElseClause is null ? null : Capture(context, statement.ElseClause.Body, names, calls, resolvedTypes) as BlockPlan;
					if (condition is null || then is null || (statement.ElseClause is not null && otherwise is null))
						return null;

					return new IfPlan(statement.Span, condition, then, otherwise, statement.ElseClause?.Span);
				}

			case SwitchStatementSyntax statement:
				{
					var expression = Capture(context, statement.Expression, names, calls, resolvedTypes);
					if (expression is null)
						return null;

					var cases = new List<SwitchCasePlan>();
					foreach (var item in statement.Cases)
					{
						if (item.VariableName is { } name)
							names.Add(name);

						var body = Capture(context, new BlockStatementSyntax(item.Span, item.Body), names, calls, resolvedTypes) as BlockPlan;
						if (body is null)
							return null;

						cases.Add(new SwitchCasePlan(item.Span, item.VariantName, item.VariableName, item.IsDefault, body));
					}

					return new SwitchPlan(statement.Span, expression, new Sequence<SwitchCasePlan>(cases));
				}

			case IsPatternExpressionSyntax pattern:
				{
					if (pattern.BoundName is { } name)
						names.Add(name);

					var operand = Capture(context, pattern.Operand, names, calls, resolvedTypes);
					return operand is null ? null : new PatternPlan(pattern.Span, operand, pattern.VariantName, pattern.BoundName);
				}

			case LambdaExpressionSyntax lambda:
				{
					var delegateType = context.ResolvedLambdas.TryGetValue(lambda, out var binding) ? binding.Delegate : null;
					var parameters = new List<LambdaParameterPlan>();
					for (var index = 0; index < lambda.Parameters.Count; index++)
					{
						var parameter = lambda.Parameters[index];
						var type = delegateType is not null && index < delegateType.Parameters.Count
							? delegateType.Parameters[index].Type
							: parameter.ExplicitType is not null ? context.ResolveType(parameter.ExplicitType) : null;
						var fact = type is null ? null : CaptureType(type, new List<TypeFrame>());
						if (fact is null)
							return null;

						names.Add(parameter.Name);
						parameters.Add(new LambdaParameterPlan(parameter.Span, parameter.Name, parameter.ExplicitType, fact));
					}

					var expression = lambda.ExpressionBody is null ? null : Capture(context, lambda.ExpressionBody, names, calls, resolvedTypes);
					var block = lambda.BlockBody is null ? null : Capture(context, lambda.BlockBody, names, calls, resolvedTypes) as BlockPlan;
					if ((lambda.ExpressionBody is not null && expression is null) || (lambda.BlockBody is not null && block is null))
						return null;

					return new LambdaPlan(lambda.Span, lambda.CaptureMode, lambda.BodyKind,
						new Sequence<LambdaParameterPlan>(parameters), expression, block);
				}

			case ForEachStatementSyntax loop:
				{
					var typeName = loop.ItemBindingTypeName ?? loop.ItemTypeName;
					if (typeName is null || !CaptureNamedType(context, typeName, resolvedTypes))
						return null;

					names.Add(loop.ItemName);
					var collection = Capture(context, loop.Collection, names, calls, resolvedTypes);
					var body = Capture(context, loop.Body, names, calls, resolvedTypes) as BlockPlan;
					if (collection is null || body is null)
						return null;

					return new ForEachPlan(loop.Span, loop.BindingKind, loop.ExplicitItemType, loop.ItemName,
						collection, body, loop.Label, loop.ItemTypeName, loop.ItemBindingTypeName);
				}

			case UnsafeBlockStatementSyntax block:
				{
					var body = Capture(context, block.Body, names, calls, resolvedTypes) as BlockPlan;
					return body is null ? null : new UnsafePlan(block.Span, body);
				}

			case LabeledBlockStatementSyntax block:
				{
					var body = Capture(context, block.Body, names, calls, resolvedTypes) as BlockPlan;
					return body is null ? null : new LabeledPlan(block.Span, block.Label, body);
				}

			case WhileStatementSyntax loop:
				{
					var condition = Capture(context, loop.Condition, names, calls, resolvedTypes);
					var body = Capture(context, loop.Body, names, calls, resolvedTypes);
					return condition is null || body is null ? null : new WhilePlan(loop.Span, condition, body, loop.Label);
				}

			case ForStatementSyntax loop:
				{
					var initializer = Capture(context, loop.Initializer, names, calls, resolvedTypes) as DeclarationPlan;
					var condition = Capture(context, loop.Condition, names, calls, resolvedTypes);
					var increment = Capture(context, loop.Increment, names, calls, resolvedTypes);
					var body = Capture(context, loop.Body, names, calls, resolvedTypes);
					if (initializer is null || condition is null || increment is null || body is null)
						return null;

					return new ForPlan(loop.Span, initializer, condition, increment, body, loop.Label);
				}

			case BreakStatementSyntax statement:
				return new BreakPlan(statement.Span, statement.TargetLabel);

			case ContinueStatementSyntax statement:
				return new ContinuePlan(statement.Span, statement.Label);

			case CallExpressionSyntax call:
				{
					if (!context.ResolvedCalls.ContainsKey(call))
						return null;

					var effects = BodyFlowQueries.Capture(context, call);
					calls.Add(effects);
					var arguments = new List<PlanNode>();
					foreach (var argument in context.GetEffectiveCallArguments(call))
					{
						var child = Capture(context, argument, names, calls, resolvedTypes);
						if (child is null)
							return null;

						arguments.Add(child);
					}

					return new CallPlan(call.Span, call.FunctionName, new Sequence<string>(call.TypeArguments),
						new Sequence<PlanNode>(arguments), call.ArgumentListSpan, call.WrittenArgumentCount, effects);
				}

			case BorrowExpressionSyntax borrow:
				{
					var operand = Capture(context, borrow.Expression, names, calls, resolvedTypes);
					return operand is null ? null : new BorrowPlan(borrow.Span, operand, borrow.IsMutable);
				}

			case UnaryExpressionSyntax unary when unary.Operator is "-" or "+" or "!" or "~" or "&" or "*" or "++_prefix" or "--_prefix" or "++_postfix" or "--_postfix":
				{
					var operand = Capture(context, unary.Operand, names, calls, resolvedTypes);
					return operand is null ? null : new UnaryPlan(unary.Span, unary.Operator, operand);
				}

			case IdentifierExpressionSyntax identifier:
				names.Add(identifier.Name);
				return new IdentifierPlan(identifier.Span, identifier.Name);

			case IntegerLiteralExpressionSyntax integer:
				return new IntegerPlan(integer.Span, integer.Value, integer.LiteralType);

			case BooleanLiteralExpressionSyntax boolean:
				return new BooleanPlan(boolean.Span, boolean.Value);

			case TernaryExpressionSyntax ternary:
				{
					var condition = Capture(context, ternary.Condition, names, calls, resolvedTypes);
					var then = Capture(context, ternary.ThenExpression, names, calls, resolvedTypes);
					var otherwise = Capture(context, ternary.ElseExpression, names, calls, resolvedTypes);
					return condition is null || then is null || otherwise is null ? null : new TernaryPlan(ternary.Span, condition, then, otherwise);
				}

			case CoalesceExpressionSyntax coalesce:
				{
					var left = Capture(context, coalesce.Left, names, calls, resolvedTypes);
					var right = Capture(context, coalesce.Right, names, calls, resolvedTypes);
					return left is null || right is null ? null : new CoalescePlan(coalesce.Span, left, right);
				}

			case OptionalChainExpressionSyntax optional:
				{
					var receiver = Capture(context, optional.Receiver, names, calls, resolvedTypes);
					if (receiver is null)
						return null;

					var arguments = new List<PlanNode>();
					if (optional.Arguments is not null)
					{
						foreach (var argument in optional.Arguments)
						{
							var child = Capture(context, argument, names, calls, resolvedTypes);
							if (child is null)
								return null;

							arguments.Add(child);
						}
					}

					return new OptionalPlan(optional.Span, receiver, optional.MemberName,
						optional.IsInvocation ? new Sequence<PlanNode>(arguments) : null);
				}

			case ArrayReplicationExpressionSyntax replication:
				{
					var value = Capture(context, replication.Value, names, calls, resolvedTypes);
					var count = Capture(context, replication.Count, names, calls, resolvedTypes);
					return value is null || count is null ? null : new ReplicationPlan(replication.Span, value, count);
				}

			case HeapAllocationExpressionSyntax allocation:
				{
					var value = Capture(context, allocation.Expression, names, calls, resolvedTypes);
					return value is null ? null : new HeapPlan(allocation.Span, value);
				}

			case HeapArrayAllocationExpressionSyntax allocation:
				{
					var count = Capture(context, allocation.CountExpression, names, calls, resolvedTypes);
					return count is null ? null : new HeapArrayPlan(allocation.Span, allocation.ElementTypeName, count);
				}

			case CatchExpressionSyntax exception when exception.Lambda is null:
				{
					var operand = Capture(context, exception.Operand, names, calls, resolvedTypes);
					var fallback = exception.Fallback is null ? null : Capture(context, exception.Fallback, names, calls, resolvedTypes);
					return operand is null || (exception.Fallback is not null && fallback is null)
						? null : new CatchPlan(exception.Span, operand, fallback);
				}

			case InterpolatedStringExpressionSyntax interpolation:
				{
					var segments = new List<InterpolationSegmentPlan>();
					foreach (var segment in interpolation.Segments)
					{
						var value = segment.Expression is null ? null : Capture(context, segment.Expression, names, calls, resolvedTypes);
						if (segment.Expression is not null && value is null)
							return null;

						segments.Add(new InterpolationSegmentPlan(segment.Text, segment.IsExpression, value));
					}

					return new InterpolationPlan(interpolation.Span, interpolation.RawText, new Sequence<InterpolationSegmentPlan>(segments));
				}

			case CharacterLiteralExpressionSyntax character:
				return new CharacterPlan(character.Span, character.Value);

			case DoubleLiteralExpressionSyntax floating:
				return new FloatingPlan(floating.Span, BitConverter.DoubleToInt64Bits(floating.Value), floating.IsFloat);

			case StringLiteralExpressionSyntax literal:
				return new StringPlan(literal.Span, literal.Value);

			case DefaultExpressionSyntax literal:
				return new DefaultPlan(literal.Span, literal.TypeName);

			case MemberAccessExpressionSyntax member:
				{
					var receiver = Capture(context, member.Expression, names, calls, resolvedTypes);
					return receiver is null ? null : new MemberPlan(member.Span, receiver, member.MemberName, member.Operator);
				}

			case IndexExpressionSyntax index:
				{
					var receiver = Capture(context, index.Left, names, calls, resolvedTypes);
					var subscript = Capture(context, index.Index, names, calls, resolvedTypes);
					return receiver is null || subscript is null ? null : new IndexPlan(index.Span, receiver, subscript);
				}

			case StructInitializationExpressionSyntax initializer:
				return CaptureInitializer(context, initializer.Span, initializer.StructTypeName, initializer.Initializers,
					false, names, calls, resolvedTypes);

			case ParenthesizedStructInitializerExpressionSyntax initializer:
				return CaptureInitializer(context, initializer.Span, initializer.ResolvedStructTypeName, initializer.Initializers,
					true, names, calls, resolvedTypes);

			case ArrayInitializationExpressionSyntax array:
				{
					var elements = new List<PlanNode>();
					foreach (var element in array.Elements)
					{
						var child = Capture(context, element, names, calls, resolvedTypes);
						if (child is null)
							return null;

						elements.Add(child);
					}

					return new ArrayPlan(array.Span, new Sequence<PlanNode>(elements));
				}

			case BinaryExpressionSyntax binary when binary.Operator != "=" || binary.Left is IdentifierExpressionSyntax or MemberAccessExpressionSyntax or IndexExpressionSyntax or UnaryExpressionSyntax { Operator: "*" }:
				{
					var left = Capture(context, binary.Left, names, calls, resolvedTypes);
					var right = Capture(context, binary.Right, names, calls, resolvedTypes);
					return left is null || right is null ? null : new BinaryPlan(binary.Span, left, binary.Operator, right);
				}

			default:
				return null;
		}
	}

	/// <summary>
	/// Records the same type-name resolution used by the active-variant solver.
	/// The complete finite shape is part of the body plan, not a retained symbol.
	/// </summary>
	private static PlanNode? CaptureInitializer(BindingContext context, TextSpan span, string? typeName,
		IReadOnlyList<MemberInitializerSyntax> initializers, bool parenthesized, HashSet<string> names,
		List<BodyFlowQueries.CallKey> calls, Dictionary<string, TypeFact> resolvedTypes)
	{
		if (typeName is null)
			return null;

		if (initializers.Count == 1 && !CaptureNamedType(context, typeName, resolvedTypes))
			return null;

		var members = new List<InitializerMemberPlan>();
		foreach (var initializer in initializers)
		{
			var value = Capture(context, initializer.Expression, names, calls, resolvedTypes);
			if (value is null)
				return null;

			members.Add(new InitializerMemberPlan(initializer.Span, initializer.MemberName, value));
		}

		return new InitializerPlan(span, typeName, parenthesized, new Sequence<InitializerMemberPlan>(members));
	}

	/// <summary>
	/// Captures a resolved type spelling used directly by the solver.
	/// A missing or unsupported type does not authorize closed execution.
	/// </summary>
	private static bool CaptureNamedType(BindingContext context, string name, Dictionary<string, TypeFact> types)
	{
		if (types.ContainsKey(name))
			return true;

		var type = context.ResolveType(name);
		var fact = type is null ? null : CaptureType(type, new List<TypeFrame>());
		if (fact is null)
			return false;

		types.Add(name, fact);
		return true;
	}

	/// <summary>
	/// Reconstructs only computation-local syntax and symbols. The actual solver
	/// is shared with ordinary binding and diagnostics use the captured origins.
	/// No alternate definite assignment implementation is introduced.
	/// </summary>
	private static bool Evaluate(QueryContext query, SourceBodyIdentity identity)
	{
		BodyEnvironmentInputs.Require(query);
		var plan = query.Read(PlanInput(identity));
		if (plan is null)
		{
			query.SetStatus(QueryResultStatus.Unsupported);
			return false;
		}

		var globalScope = new SymbolTable();
		var resolvedGlobals = new Dictionary<string, VariableSymbol?>(StringComparer.Ordinal);
		foreach (var global in plan.Globals.Items)
		{
			query.CheckCancellation();
			if (global.Lexical is { } lexical)
				globalScope.Declare(lexical.Create());

			resolvedGlobals.Add(global.Name, global.Selected?.Create());
		}

		var scope = new SymbolTable(globalScope);
		foreach (var parameter in plan.Parameters.Items)
		{
			query.CheckCancellation();
			scope.Declare(parameter.Create());
		}

		var effects = BodyFlowQueries.RequirePlans(query, plan.Calls);
		var plans = new Dictionary<BodyFlowQueries.CallKey, CallFlowPlan>();
		for (var index = 0; index < plan.Calls.Calls.Count; index++)
		{
			plans[plan.Calls.Calls[index]] = effects[index];
		}

		var variables = new Dictionary<VariableDeclarationSyntax, VariableSymbol>();
		var calls = new Dictionary<CallExpressionSyntax, CallFlowPlan>();
		var lambdas = new Dictionary<LambdaExpressionSyntax, IReadOnlyList<TypeSymbol>>();
		var body = (BlockStatementSyntax)Restore(query, plan.Body, variables, calls, plans, lambdas);
		var resolvedTypes = plan.ResolvedTypes.Items.ToDictionary(item => item.Name, item => RestoreType(item.Type), StringComparer.Ordinal);
		DefiniteAssignmentAnalyzer.AnalyzeClosed(query, body, scope, variables, calls, resolvedTypes, resolvedGlobals, lambdas, identity.FilePath);
		return true;
	}

	private static SyntaxNode Restore(QueryContext query, PlanNode node, Dictionary<VariableDeclarationSyntax, VariableSymbol> variables,
		Dictionary<CallExpressionSyntax, CallFlowPlan> calls, IReadOnlyDictionary<BodyFlowQueries.CallKey, CallFlowPlan> plans,
		Dictionary<LambdaExpressionSyntax, IReadOnlyList<TypeSymbol>> lambdas)
	{
		query.CheckCancellation();
		ExpressionSyntax Expression(PlanNode child)
		{
			return (ExpressionSyntax)Restore(query, child, variables, calls, plans, lambdas);
		}

		switch (node)
		{
			case BlockPlan block:
				return new BlockStatementSyntax(block.Span, block.Statements.Items.Select(child => Restore(query, child, variables, calls, plans, lambdas)).ToArray());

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
				return new IfStatementSyntax(statement.Span, Expression(statement.Condition), Restore(query, statement.Then, variables, calls, plans, lambdas),
					statement.Else is null ? null : new ElseClauseSyntax(statement.ElseSpan!.Value, (BlockStatementSyntax)Restore(query, statement.Else, variables, calls, plans, lambdas)));

			case SwitchPlan statement:
				return new SwitchStatementSyntax(statement.Span, Expression(statement.Expression),
					statement.Cases.Items.Select(item => new SwitchCaseSyntax(item.Span, item.Variant, item.Variable,
						item.IsDefault, ((BlockStatementSyntax)Restore(query, item.Body, variables, calls, plans, lambdas)).Statements)).ToArray());

			case PatternPlan pattern:
				return new IsPatternExpressionSyntax(pattern.Span, Expression(pattern.Operand), pattern.Variant, pattern.BoundName);

			case LambdaPlan lambda:
				{
					var parameters = lambda.Parameters.Items.Select(parameter =>
						new LambdaParameterSyntax(parameter.Span, parameter.Name, parameter.ExplicitType)).ToArray();
					var syntax = new LambdaExpressionSyntax(lambda.Span, lambda.CaptureMode, parameters, lambda.BodyKind,
						lambda.Expression is null ? null : Expression(lambda.Expression),
						lambda.Block is null ? null : (BlockStatementSyntax)Restore(query, lambda.Block, variables, calls, plans, lambdas));
					lambdas.Add(syntax, Array.AsReadOnly(lambda.Parameters.Items.Select(parameter => RestoreType(parameter.Type)).ToArray()));
					return syntax;
				}

			case ForEachPlan loop:
				return new ForEachStatementSyntax(loop.Span, loop.Kind, loop.ExplicitType, loop.Name,
					Expression(loop.Collection), (BlockStatementSyntax)Restore(query, loop.Body, variables, calls, plans, lambdas), loop.Label)
				{
					ItemTypeName = loop.ItemType,
					ItemBindingTypeName = loop.BindingType
				};

			case UnsafePlan block:
				return new UnsafeBlockStatementSyntax(block.Span, (BlockStatementSyntax)Restore(query, block.Body, variables, calls, plans, lambdas));

			case LabeledPlan block:
				return new LabeledBlockStatementSyntax(block.Span, block.Label, (BlockStatementSyntax)Restore(query, block.Body, variables, calls, plans, lambdas));

			case WhilePlan loop:
				return new WhileStatementSyntax(loop.Span, Expression(loop.Condition), Restore(query, loop.Body, variables, calls, plans, lambdas), loop.Label);

			case ForPlan loop:
				return new ForStatementSyntax(loop.Span, (VariableDeclarationSyntax)Restore(query, loop.Initializer, variables, calls, plans, lambdas),
					Expression(loop.Condition), Expression(loop.Increment), Restore(query, loop.Body, variables, calls, plans, lambdas), loop.Label);

			case BreakPlan statement:
				return new BreakStatementSyntax(statement.Span, statement.Label);

			case ContinuePlan statement:
				return new ContinueStatementSyntax(statement.Span, statement.Label);

			case CallPlan call:
				{
					var syntax = new CallExpressionSyntax(call.Span, call.Name, call.TypeArguments.Items,
						call.Arguments.Items.Select(Expression).ToArray(), call.ArgumentListSpan, call.WrittenArgumentCount);
					calls.Add(syntax, plans[call.Effects]);
					return syntax;
				}

			case BorrowPlan borrow:
				return new BorrowExpressionSyntax(borrow.Span, Expression(borrow.Operand), borrow.Mutable);

			case UnaryPlan unary:
				return new UnaryExpressionSyntax(unary.Span, unary.Operator, Expression(unary.Operand));

			case IdentifierPlan identifier:
				return new IdentifierExpressionSyntax(identifier.Span, identifier.Name);

			case IntegerPlan integer:
				return new IntegerLiteralExpressionSyntax(integer.Span, integer.Value, integer.LiteralType);

			case BooleanPlan boolean:
				return new BooleanLiteralExpressionSyntax(boolean.Span, boolean.Value);

			case TernaryPlan ternary:
				return new TernaryExpressionSyntax(ternary.Span, Expression(ternary.Condition), Expression(ternary.Then), Expression(ternary.Else));

			case CoalescePlan coalesce:
				return new CoalesceExpressionSyntax(coalesce.Span, Expression(coalesce.Left), Expression(coalesce.Right));

			case OptionalPlan optional:
				return new OptionalChainExpressionSyntax(optional.Span, Expression(optional.Receiver), optional.Name,
					optional.Arguments?.Items.Select(Expression).ToArray());

			case ReplicationPlan replication:
				return new ArrayReplicationExpressionSyntax(replication.Span, Expression(replication.Value), Expression(replication.Count));

			case HeapPlan allocation:
				return new HeapAllocationExpressionSyntax(allocation.Span, Expression(allocation.Value));

			case HeapArrayPlan allocation:
				return new HeapArrayAllocationExpressionSyntax(allocation.Span, allocation.ElementType, Expression(allocation.Count));

			case CatchPlan exception:
				return new CatchExpressionSyntax(exception.Span, Expression(exception.Operand), exception.Fallback is null ? null : Expression(exception.Fallback));

			case InterpolationPlan interpolation:
				{
					var syntax = new InterpolatedStringExpressionSyntax(interpolation.Span, interpolation.RawText);
					foreach (var segment in interpolation.Segments.Items)
					{
						syntax.Segments.Add(new InterpolatedStringSegment(segment.Text, segment.IsExpression,
							segment.Value is null ? null : Expression(segment.Value)));
					}

					return syntax;
				}

			case CharacterPlan character:
				return new CharacterLiteralExpressionSyntax(character.Span, character.Value);

			case FloatingPlan floating:
				return new DoubleLiteralExpressionSyntax(floating.Span, BitConverter.Int64BitsToDouble(floating.Bits), floating.IsFloat);

			case StringPlan literal:
				return new StringLiteralExpressionSyntax(literal.Span, literal.Value);

			case DefaultPlan literal:
				return new DefaultExpressionSyntax(literal.Span, literal.TypeName);

			case MemberPlan member:
				return new MemberAccessExpressionSyntax(member.Span, Expression(member.Receiver), member.Name, member.Operator);

			case IndexPlan index:
				return new IndexExpressionSyntax(index.Span, Expression(index.Receiver), Expression(index.Subscript));

			case InitializerPlan initializer:
				{
					var members = initializer.Members.Items.Select(member => new MemberInitializerSyntax(member.Span, member.Name,
						Expression(member.Value))).ToArray();
					if (initializer.Parenthesized)
						return new ParenthesizedStructInitializerExpressionSyntax(initializer.Span, members) { ResolvedStructTypeName = initializer.TypeName };

					return new StructInitializationExpressionSyntax(initializer.Span, initializer.TypeName, members);
				}

			case ArrayPlan array:
				return new ArrayInitializationExpressionSyntax(array.Span, array.Elements.Items.Select(Expression).ToArray());

			case BinaryPlan binary:
				return new BinaryExpressionSyntax(binary.Span, Expression(binary.Left), binary.Operator, Expression(binary.Right));

			default:
				throw new InvalidOperationException("Unsupported closed body plan.");
		}
	}

	private sealed record BodyPlan(PlanNode Body, Sequence<VariableFact> Parameters, BodyFlowQueries.BodyKey Calls, Sequence<NamedTypeFact> ResolvedTypes, Sequence<GlobalFact> Globals);
	private sealed record NamedTypeFact(string Name, TypeFact Type);

	/// <summary>
	/// Lexical lookup and namespace-aware lookup are distinct in the current
	/// solver. Keep both facts even when a local shadows the global.
	/// </summary>
	private sealed record GlobalFact(string Name, VariableFact? Lexical, VariableFact? Selected, string? QualifiedName);

	private static VariableFact? CaptureVariable(VariableSymbol? symbol)
	{
		if (symbol is null)
			return null;

		var type = CaptureType(symbol.Type, new List<TypeFrame>());
		return type is null ? null : new VariableFact(symbol.Name, type, symbol.IsMutable, symbol.IsInitialized, symbol.Origin);
	}

	private sealed record VariableFact(string Name, TypeFact Type, bool Mutable, bool Initialized, OriginKind Origin)
	{
		public VariableSymbol Create()
		{
			return new VariableSymbol(Name, RestoreType(Type), Mutable) { IsInitialized = Initialized, Origin = Origin };
		}
	}

	/// <summary>
	/// Captures the source type graph used by flow. A back edge is admitted only
	/// when it returns to an active aggregate through indirect storage. By-value
	/// cycles, unresolved declarations and dependent shapes stay revision-local.
	/// </summary>
	private static TypeFact? CaptureType(TypeSymbol type, List<TypeFrame> active, int indirections = 0)
	{
		if (IsScalar(type))
			return new ScalarType(type.Name);

		if (type.OpenApplication is not null || type.Identity.IsDependent)
			return null;

		switch (type)
		{
			case PointerTypeSymbol reference:
				{
					var target = CaptureType(reference.ReferencedType, active, indirections + 1);
					return target is null ? null : new ReferenceType(target, reference.IsMutable);
				}

			case RawPointerTypeSymbol pointer:
				{
					var target = CaptureType(pointer.ElementType, active, indirections + 1);
					return target is null ? null : new RawPointerType(target);
				}

			case SliceTypeSymbol slice:
				{
					var element = CaptureType(slice.ElementType, active, indirections + 1);
					return element is null ? null : new SliceType(element);
				}

			case ArrayTypeSymbol array when array.Size >= 0:
				{
					var element = CaptureType(array.ElementType, active, indirections);
					return element is null ? null : new ArrayType(element, array.Size);
				}

			case EnumTypeSymbol enumeration:
				{
					if (!IsScalar(enumeration.StorageType))
						return null;

					var storage = new ScalarType(enumeration.StorageType.Name);
					return new EnumerationType(enumeration.Name, storage,
						new Sequence<EnumVariantSymbol>(enumeration.Variants), enumeration.IsFlags, enumeration.IsNonExhaustive);
				}
		}

		if (type is not (StructTypeSymbol { IsLayoutComplete: true } or UnionTypeSymbol { IsLayoutComplete: true } or DelegateTypeSymbol { IsTemplate: false }))
			return null;

		var index = active.FindIndex(frame => ReferenceEquals(frame.Symbol, type));
		if (index >= 0)
			return indirections > active[index].Indirections ? new RecursiveType(index) : null;

		active.Add(new TypeFrame(type, indirections));
		try
		{
			if (type is DelegateTypeSymbol callable)
			{
				var result = CaptureType(callable.ReturnType, active, indirections + 1);
				if (result is null)
					return null;

				var parameters = new List<DelegateParameterFact>();
				foreach (var parameter in callable.Parameters)
				{
					var child = CaptureType(parameter.Type, active, indirections + 1);
					if (child is null)
						return null;

					parameters.Add(new DelegateParameterFact(parameter.Name, child));
				}

				return new DelegateType(callable.Name, result, new Sequence<DelegateParameterFact>(parameters),
					callable.IsNative, callable.CallingConvention);
			}

			if (type is UnionTypeSymbol union)
			{
				var variants = new List<UnionFieldFact>();
				foreach (var field in union.Fields)
				{
					var child = CaptureType(field.Type, active, indirections);
					if (child is null)
						return null;

					variants.Add(new UnionFieldFact(field.Name, child, field.IsVoidVariant));
				}

				return new UnionType(union.Name, new Sequence<UnionFieldFact>(variants), union.IsUnsafe);
			}

			var structure = (StructTypeSymbol)type;
			var fields = new List<FieldFact>();
			foreach (var field in structure.Fields)
			{
				var child = CaptureType(field.Type, active, indirections);
				if (child is null)
					return null;

				fields.Add(new FieldFact(field.Name, child));
			}

			return new StructureType(structure.Name, new Sequence<FieldFact>(fields));
		}
		finally
		{
			active.RemoveAt(active.Count - 1);
		}
	}

	/// <summary>
	/// Recreates a query-local type graph. Aggregate shells are registered
	/// before restoring children so indirect recursive edges refer to the same
	/// local symbol. No mutable symbol is stored in the reusable plan.
	/// </summary>
	private static TypeSymbol RestoreType(TypeFact type)
	{
		return RestoreType(type, []);
	}

	private static TypeSymbol RestoreType(TypeFact type, List<TypeSymbol> active)
	{
		switch (type)
		{
			case ScalarType scalar:
				return TypeSymbol.FromName(scalar.Name)!;

			case ArrayType array:
				return new ArrayTypeSymbol(RestoreType(array.Element, active), array.Size);

			case ReferenceType reference:
				return new PointerTypeSymbol(RestoreType(reference.Target, active), reference.Mutable);

			case RawPointerType pointer:
				return new RawPointerTypeSymbol(RestoreType(pointer.Target, active));

			case SliceType slice:
				return new SliceTypeSymbol(RestoreType(slice.Element, active));

			case RecursiveType recursive:
				return active[recursive.Index];

			case EnumerationType enumeration:
				return new EnumTypeSymbol(enumeration.Name, enumeration.Variants.Items, RestoreType(enumeration.Storage, active))
				{
					IsFlags = enumeration.IsFlags,
					IsNonExhaustive = enumeration.IsNonExhaustive
				};

			case DelegateType callable:
				{
					var symbol = new DelegateTypeSymbol(callable.Name, TypeSymbol.Void, [], [], [], callable.Native, callable.CallingConvention);
					active.Add(symbol);
					try
					{
						var result = RestoreType(callable.ReturnType, active);
						var parameters = callable.Parameters.Items.Select(parameter =>
							new ParameterSymbol(parameter.Name, RestoreType(parameter.Type, active))).ToArray();
						symbol.CompleteSignature(result, parameters);
						return symbol;
					}
					finally
					{
						active.RemoveAt(active.Count - 1);
					}
				}

			case StructureType structure:
				{
					var symbol = new StructTypeSymbol(structure.Name, []);
					symbol.MarkLayoutIncomplete();
					active.Add(symbol);
					try
					{
						symbol.PopulateFields(structure.Fields.Items.Select(field => new StructFieldSymbol(field.Name, RestoreType(field.Type, active))));
						return symbol;
					}
					finally
					{
						active.RemoveAt(active.Count - 1);
					}
				}

			case UnionType union:
				{
					var symbol = new UnionTypeSymbol(union.Name, []) { IsUnsafe = union.IsUnsafe };
					symbol.MarkLayoutIncomplete();
					active.Add(symbol);
					try
					{
						symbol.PopulateFields(union.Fields.Items.Select(field => new UnionFieldSymbol(field.Name, RestoreType(field.Type, active), field.IsVoid)));
						return symbol;
					}
					finally
					{
						active.RemoveAt(active.Count - 1);
					}
				}

			default:
				throw new InvalidOperationException("Unsupported closed type fact.");
		}
	}

	private sealed record TypeFrame(TypeSymbol Symbol, int Indirections);

	private abstract record TypeFact;
	private sealed record ScalarType(string Name) : TypeFact;
	private sealed record ArrayType(TypeFact Element, int Size) : TypeFact;
	private sealed record ReferenceType(TypeFact Target, bool Mutable) : TypeFact;
	private sealed record RawPointerType(TypeFact Target) : TypeFact;
	private sealed record SliceType(TypeFact Element) : TypeFact;
	private sealed record DelegateType(string Name, TypeFact ReturnType, Sequence<DelegateParameterFact> Parameters, bool Native, string? CallingConvention) : TypeFact;
	private sealed record DelegateParameterFact(string Name, TypeFact Type);
	private sealed record RecursiveType(int Index) : TypeFact;
	private sealed record StructureType(string Name, Sequence<FieldFact> Fields) : TypeFact;
	private sealed record FieldFact(string Name, TypeFact Type);
	private sealed record EnumerationType(string Name, TypeFact Storage, Sequence<EnumVariantSymbol> Variants, bool IsFlags, bool IsNonExhaustive) : TypeFact;
	private sealed record UnionType(string Name, Sequence<UnionFieldFact> Fields, bool IsUnsafe) : TypeFact;
	private sealed record UnionFieldFact(string Name, TypeFact Type, bool IsVoid);

	private abstract record PlanNode(TextSpan Span);
	private sealed record BlockPlan(TextSpan Span, Sequence<PlanNode> Statements) : PlanNode(Span);
	private sealed record DeclarationPlan(TextSpan Span, string Name, string? WrittenType, bool Mutable, bool ExplicitVal, VariableFact Fact, PlanNode? Initializer) : PlanNode(Span);
	private sealed record ReturnPlan(TextSpan Span, PlanNode? Expression) : PlanNode(Span);
	private sealed record ExpressionPlan(TextSpan Span, PlanNode Expression) : PlanNode(Span);
	private sealed record IfPlan(TextSpan Span, PlanNode Condition, PlanNode Then, BlockPlan? Else, TextSpan? ElseSpan) : PlanNode(Span);
	private sealed record SwitchPlan(TextSpan Span, PlanNode Expression, Sequence<SwitchCasePlan> Cases) : PlanNode(Span);
	private sealed record SwitchCasePlan(TextSpan Span, string Variant, string? Variable, bool IsDefault, BlockPlan Body);
	private sealed record PatternPlan(TextSpan Span, PlanNode Operand, string Variant, string? BoundName) : PlanNode(Span);
	private sealed record LambdaPlan(TextSpan Span, LambdaCaptureMode CaptureMode, LambdaBodyKind BodyKind, Sequence<LambdaParameterPlan> Parameters, PlanNode? Expression, BlockPlan? Block) : PlanNode(Span);
	private sealed record LambdaParameterPlan(TextSpan Span, string Name, string? ExplicitType, TypeFact Type);
	private sealed record ForEachPlan(TextSpan Span, ForEachVariableKind Kind, string? ExplicitType, string Name, PlanNode Collection, BlockPlan Body, string? Label, string? ItemType, string? BindingType) : PlanNode(Span);
	private sealed record UnsafePlan(TextSpan Span, BlockPlan Body) : PlanNode(Span);
	private sealed record LabeledPlan(TextSpan Span, string Label, BlockPlan Body) : PlanNode(Span);
	private sealed record WhilePlan(TextSpan Span, PlanNode Condition, PlanNode Body, string? Label) : PlanNode(Span);
	private sealed record ForPlan(TextSpan Span, DeclarationPlan Initializer, PlanNode Condition, PlanNode Increment, PlanNode Body, string? Label) : PlanNode(Span);
	private sealed record BreakPlan(TextSpan Span, string? Label) : PlanNode(Span);
	private sealed record ContinuePlan(TextSpan Span, string? Label) : PlanNode(Span);
	private sealed record CallPlan(TextSpan Span, string Name, Sequence<string> TypeArguments, Sequence<PlanNode> Arguments, TextSpan ArgumentListSpan, int WrittenArgumentCount, BodyFlowQueries.CallKey Effects) : PlanNode(Span);
	private sealed record BorrowPlan(TextSpan Span, PlanNode Operand, bool Mutable) : PlanNode(Span);
	private sealed record UnaryPlan(TextSpan Span, string Operator, PlanNode Operand) : PlanNode(Span);
	private sealed record IdentifierPlan(TextSpan Span, string Name) : PlanNode(Span);
	private sealed record IntegerPlan(TextSpan Span, ulong Value, string? LiteralType) : PlanNode(Span);
	private sealed record BooleanPlan(TextSpan Span, bool Value) : PlanNode(Span);
	private sealed record TernaryPlan(TextSpan Span, PlanNode Condition, PlanNode Then, PlanNode Else) : PlanNode(Span);
	private sealed record CoalescePlan(TextSpan Span, PlanNode Left, PlanNode Right) : PlanNode(Span);
	private sealed record OptionalPlan(TextSpan Span, PlanNode Receiver, string Name, Sequence<PlanNode>? Arguments) : PlanNode(Span);
	private sealed record ReplicationPlan(TextSpan Span, PlanNode Value, PlanNode Count) : PlanNode(Span);
	private sealed record HeapPlan(TextSpan Span, PlanNode Value) : PlanNode(Span);
	private sealed record HeapArrayPlan(TextSpan Span, string ElementType, PlanNode Count) : PlanNode(Span);
	private sealed record CatchPlan(TextSpan Span, PlanNode Operand, PlanNode? Fallback) : PlanNode(Span);
	private sealed record InterpolationPlan(TextSpan Span, string RawText, Sequence<InterpolationSegmentPlan> Segments) : PlanNode(Span);
	private sealed record InterpolationSegmentPlan(string Text, bool IsExpression, PlanNode? Value);
	private sealed record CharacterPlan(TextSpan Span, char Value) : PlanNode(Span);
	private sealed record FloatingPlan(TextSpan Span, long Bits, bool IsFloat) : PlanNode(Span);
	private sealed record StringPlan(TextSpan Span, string Value) : PlanNode(Span);
	private sealed record DefaultPlan(TextSpan Span, string? TypeName) : PlanNode(Span);
	private sealed record MemberPlan(TextSpan Span, PlanNode Receiver, string Name, string Operator) : PlanNode(Span);
	private sealed record IndexPlan(TextSpan Span, PlanNode Receiver, PlanNode Subscript) : PlanNode(Span);
	private sealed record InitializerPlan(TextSpan Span, string TypeName, bool Parenthesized, Sequence<InitializerMemberPlan> Members) : PlanNode(Span);
	private sealed record InitializerMemberPlan(TextSpan Span, string Name, PlanNode Value);
	private sealed record ArrayPlan(TextSpan Span, Sequence<PlanNode> Elements) : PlanNode(Span);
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
