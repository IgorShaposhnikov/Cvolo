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
	private static readonly QueryDefinition<BodyPlan, bool> Analysis =
		new("body.flow.complete", Evaluate, revisionIndependent: true);

	/// <summary>
	/// Only the explicitly supported syntax and finite type shapes can enter this
	/// query. Capture both lexical and resolved global lookups for every name
	/// the solver may consult, including missing and shadowed names.
	/// </summary>
	internal static bool TryAnalyze(BindingContext context, FunctionDeclarationSyntax function, out QueryResult<bool> result)
	{
		result = null!;
		if (function.GenericParameters.Count != 0 || context.CurrentUnit is not { } unit)
			return false;

		var names = new HashSet<string>(StringComparer.Ordinal);
		var calls = new List<BodyFlowQueries.CallKey>();
		var initializerTypes = new Dictionary<string, TypeFact>(StringComparer.Ordinal);
		var body = Capture(context, function.Body, names, calls, initializerTypes);
		if (body is null)
			return false;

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
				return false;

			globals.Add(new GlobalFact(name, lexicalFact, selectedFact, selected?.QualifiedGlobalName));
		}

		var parameters = new List<VariableFact>();
		foreach (var parameter in function.Parameters)
		{
			var type = context.ResolveType(parameter.Type);
			var fact = type is null ? null : CaptureType(type, new List<TypeFrame>());
			if (fact is null)
				return false;

			parameters.Add(new VariableFact(parameter.Name, fact, false, true, OriginKind.Parameter));
		}

		var key = new BodyPlan(context.FileContexts[unit].FilePath, body, new Sequence<VariableFact>(parameters), new BodyFlowQueries.BodyKey(calls),
			new Sequence<NamedTypeFact>(initializerTypes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new NamedTypeFact(pair.Key, pair.Value))),
			new Sequence<GlobalFact>(globals));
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
	private static PlanNode? Capture(BindingContext context, SyntaxNode node, HashSet<string> names, List<BodyFlowQueries.CallKey> calls, Dictionary<string, TypeFact> initializerTypes)
	{
		switch (node)
		{
			case BlockStatementSyntax block:
			{
				var statements = new List<PlanNode>();
				foreach (var statement in block.Statements)
				{
					var child = Capture(context, statement, names, calls, initializerTypes);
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

				var initializer = variable.Initializer is null ? null : Capture(context, variable.Initializer, names, calls, initializerTypes);
				if (variable.Initializer is not null && initializer is null)
					return null;

				names.Add(variable.Name);
				names.Add(symbol.Name);
				var fact = new VariableFact(symbol.Name, type, symbol.IsMutable, symbol.IsInitialized, symbol.Origin);
				return new DeclarationPlan(variable.Span, variable.Name, variable.Type, variable.IsMutable, variable.IsExplicitVal, fact, initializer);
			}

			case ReturnStatementSyntax statement:
			{
				var expression = statement.Expression is null ? null : Capture(context, statement.Expression, names, calls, initializerTypes);
				return statement.Expression is not null && expression is null ? null : new ReturnPlan(statement.Span, expression);
			}

			case ExpressionStatementSyntax statement:
			{
				var expression = Capture(context, statement.Expression, names, calls, initializerTypes);
				return expression is null ? null : new ExpressionPlan(statement.Span, expression);
			}

			case IfStatementSyntax statement:
			{
				var condition = Capture(context, statement.Condition, names, calls, initializerTypes);
				var then = Capture(context, statement.ThenStatement, names, calls, initializerTypes);
				var otherwise = statement.ElseClause is null ? null : Capture(context, statement.ElseClause.Body, names, calls, initializerTypes) as BlockPlan;
				if (condition is null || then is null || (statement.ElseClause is not null && otherwise is null))
					return null;

				return new IfPlan(statement.Span, condition, then, otherwise, statement.ElseClause?.Span);
			}

			case SwitchStatementSyntax statement:
			{
				var expression = Capture(context, statement.Expression, names, calls, initializerTypes);
				if (expression is null)
					return null;

				var cases = new List<SwitchCasePlan>();
				foreach (var item in statement.Cases)
				{
					if (item.VariableName is { } name)
						names.Add(name);

					var body = Capture(context, new BlockStatementSyntax(item.Span, item.Body), names, calls, initializerTypes) as BlockPlan;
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

				var operand = Capture(context, pattern.Operand, names, calls, initializerTypes);
				return operand is null ? null : new PatternPlan(pattern.Span, operand, pattern.VariantName, pattern.BoundName);
			}

			case WhileStatementSyntax loop:
			{
				var condition = Capture(context, loop.Condition, names, calls, initializerTypes);
				var body = Capture(context, loop.Body, names, calls, initializerTypes);
				return condition is null || body is null ? null : new WhilePlan(loop.Span, condition, body, loop.Label);
			}

			case ForStatementSyntax loop:
			{
				var initializer = Capture(context, loop.Initializer, names, calls, initializerTypes) as DeclarationPlan;
				var condition = Capture(context, loop.Condition, names, calls, initializerTypes);
				var increment = Capture(context, loop.Increment, names, calls, initializerTypes);
				var body = Capture(context, loop.Body, names, calls, initializerTypes);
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
				foreach (var argument in call.Arguments)
				{
					var child = Capture(context, argument, names, calls, initializerTypes);
					if (child is null)
						return null;

					arguments.Add(child);
				}

				return new CallPlan(call.Span, call.FunctionName, new Sequence<string>(call.TypeArguments),
					new Sequence<PlanNode>(arguments), call.ArgumentListSpan, call.WrittenArgumentCount, effects);
			}

			case BorrowExpressionSyntax borrow:
			{
				var operand = Capture(context, borrow.Expression, names, calls, initializerTypes);
				return operand is null ? null : new BorrowPlan(borrow.Span, operand, borrow.IsMutable);
			}

			case UnaryExpressionSyntax unary when unary.Operator is "-" or "+" or "!" or "~" or "&" or "*" or "++_prefix" or "--_prefix" or "++_postfix" or "--_postfix":
			{
				var operand = Capture(context, unary.Operand, names, calls, initializerTypes);
				return operand is null ? null : new UnaryPlan(unary.Span, unary.Operator, operand);
			}

			case IdentifierExpressionSyntax identifier:
				names.Add(identifier.Name);
				return new IdentifierPlan(identifier.Span, identifier.Name);

			case IntegerLiteralExpressionSyntax integer:
				return new IntegerPlan(integer.Span, integer.Value, integer.LiteralType);

			case BooleanLiteralExpressionSyntax boolean:
				return new BooleanPlan(boolean.Span, boolean.Value);

			case MemberAccessExpressionSyntax member:
			{
				var receiver = Capture(context, member.Expression, names, calls, initializerTypes);
				return receiver is null ? null : new MemberPlan(member.Span, receiver, member.MemberName, member.Operator);
			}

			case IndexExpressionSyntax index:
			{
				var receiver = Capture(context, index.Left, names, calls, initializerTypes);
				var subscript = Capture(context, index.Index, names, calls, initializerTypes);
				return receiver is null || subscript is null ? null : new IndexPlan(index.Span, receiver, subscript);
			}

			case StructInitializationExpressionSyntax initializer:
				return CaptureInitializer(context, initializer.Span, initializer.StructTypeName, initializer.Initializers,
					false, names, calls, initializerTypes);

			case ParenthesizedStructInitializerExpressionSyntax initializer:
				return CaptureInitializer(context, initializer.Span, initializer.ResolvedStructTypeName, initializer.Initializers,
					true, names, calls, initializerTypes);

			case ArrayInitializationExpressionSyntax array:
			{
				var elements = new List<PlanNode>();
				foreach (var element in array.Elements)
				{
					var child = Capture(context, element, names, calls, initializerTypes);
					if (child is null)
						return null;

					elements.Add(child);
				}

				return new ArrayPlan(array.Span, new Sequence<PlanNode>(elements));
			}

			case BinaryExpressionSyntax binary when binary.Operator != "=" || binary.Left is IdentifierExpressionSyntax or MemberAccessExpressionSyntax or IndexExpressionSyntax or UnaryExpressionSyntax { Operator: "*" }:
			{
				var left = Capture(context, binary.Left, names, calls, initializerTypes);
				var right = Capture(context, binary.Right, names, calls, initializerTypes);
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
		List<BodyFlowQueries.CallKey> calls, Dictionary<string, TypeFact> initializerTypes)
	{
		if (typeName is null)
			return null;

		if (initializers.Count == 1 && !initializerTypes.ContainsKey(typeName))
		{
			var type = context.ResolveType(typeName);
			var fact = type is null ? null : CaptureType(type, new List<TypeFrame>());
			if (fact is null)
				return null;

			initializerTypes.Add(typeName, fact);
		}

		var members = new List<InitializerMemberPlan>();
		foreach (var initializer in initializers)
		{
			var value = Capture(context, initializer.Expression, names, calls, initializerTypes);
			if (value is null)
				return null;

			members.Add(new InitializerMemberPlan(initializer.Span, initializer.MemberName, value));
		}

		return new InitializerPlan(span, typeName, parenthesized, new Sequence<InitializerMemberPlan>(members));
	}

	/// <summary>
	/// Reconstructs only computation-local syntax and symbols. The actual solver
	/// is shared with ordinary binding and diagnostics use the captured origins.
	/// No alternate definite assignment implementation is introduced.
	/// </summary>
	private static bool Evaluate(QueryContext query, BodyPlan plan)
	{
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
		var body = (BlockStatementSyntax)Restore(query, plan.Body, variables, calls, plans);
		var initializerTypes = plan.InitializerTypes.Items.ToDictionary(item => item.Name, item => RestoreType(item.Type), StringComparer.Ordinal);
		DefiniteAssignmentAnalyzer.AnalyzeClosed(query, body, scope, variables, calls, initializerTypes, resolvedGlobals, plan.FilePath);
		return true;
	}

	private static SyntaxNode Restore(QueryContext query, PlanNode node, Dictionary<VariableDeclarationSyntax, VariableSymbol> variables,
		Dictionary<CallExpressionSyntax, CallFlowPlan> calls, IReadOnlyDictionary<BodyFlowQueries.CallKey, CallFlowPlan> plans)
	{
		query.CheckCancellation();
		ExpressionSyntax Expression(PlanNode child)
		{
			return (ExpressionSyntax)Restore(query, child, variables, calls, plans);
		}

		switch (node)
		{
			case BlockPlan block:
				return new BlockStatementSyntax(block.Span, block.Statements.Items.Select(child => Restore(query, child, variables, calls, plans)).ToArray());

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
				return new IfStatementSyntax(statement.Span, Expression(statement.Condition), Restore(query, statement.Then, variables, calls, plans),
					statement.Else is null ? null : new ElseClauseSyntax(statement.ElseSpan!.Value, (BlockStatementSyntax)Restore(query, statement.Else, variables, calls, plans)));

			case SwitchPlan statement:
				return new SwitchStatementSyntax(statement.Span, Expression(statement.Expression),
					statement.Cases.Items.Select(item => new SwitchCaseSyntax(item.Span, item.Variant, item.Variable,
						item.IsDefault, ((BlockStatementSyntax)Restore(query, item.Body, variables, calls, plans)).Statements)).ToArray());

			case PatternPlan pattern:
				return new IsPatternExpressionSyntax(pattern.Span, Expression(pattern.Operand), pattern.Variant, pattern.BoundName);

			case WhilePlan loop:
				return new WhileStatementSyntax(loop.Span, Expression(loop.Condition), Restore(query, loop.Body, variables, calls, plans), loop.Label);

			case ForPlan loop:
				return new ForStatementSyntax(loop.Span, (VariableDeclarationSyntax)Restore(query, loop.Initializer, variables, calls, plans),
					Expression(loop.Condition), Expression(loop.Increment), Restore(query, loop.Body, variables, calls, plans), loop.Label);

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

	private sealed record BodyPlan(string FilePath, PlanNode Body, Sequence<VariableFact> Parameters, BodyFlowQueries.BodyKey Calls, Sequence<NamedTypeFact> InitializerTypes, Sequence<GlobalFact> Globals);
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

		if (type is not (StructTypeSymbol { IsLayoutComplete: true } or UnionTypeSymbol { IsLayoutComplete: true }))
			return null;

		var index = active.FindIndex(frame => ReferenceEquals(frame.Symbol, type));
		if (index >= 0)
			return indirections > active[index].Indirections ? new RecursiveType(index) : null;

		active.Add(new TypeFrame(type, indirections));
		try
		{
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
