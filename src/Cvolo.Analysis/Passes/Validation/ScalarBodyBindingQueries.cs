using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Binds the closed subset with primitive locals, lexical blocks and canonical
/// builtin binary operations. The query proves exact-type compatibility
/// and lexical name availability. Any other case uses ordinary validation,
/// including every diagnostic and conversion outside this subset.
/// </summary>
internal static class ScalarBodyBindingQueries
{
	private static readonly QueryDefinition<SourceBodyIdentity, BindingPlan?> Bind =
		new("body.bind.scalar", Evaluate, revisionIndependent: true);

	private static QueryInput<BodyInput?> Input(SourceBodyIdentity identity)
	{
		return new QueryInput<BodyInput?>("body.bind.scalar-inputs", identity);
	}

	internal static bool TryBind(BindingContext context, FunctionDeclarationSyntax function, SymbolTable scope)
	{
		var identity = SourceBodyIdentity.TryGet(context, function);
		if (identity is null)
			return false;

		var binaries = new List<BinaryExpressionSyntax>();
		var declarations = new List<VariableDeclarationSyntax>();
		var calls = new CallCapture(scope);
		var input = Capture(context, function, scope, binaries, declarations, calls);
		context.SemanticQueries.SetBindingInput(Input(identity), input);
		if (input is null)
			return false;

		var result = context.SemanticQueries.Get(Bind, identity);
		if (result is null)
			return false;

		// Capture uses the exact statement order. Only after the complete
		// query succeeds do we attach fresh symbols to the current syntax.
		foreach (var local in result.Locals.Items)
		{
			var declaration = declarations[local.Index];
			StatementValidator.PublishLocal(context, declaration, TypeSymbol.FromName(local.Type)!);
		}

		foreach (var operation in result.Binaries.Items)
		{
			var syntax = binaries[operation.Index];
			var operand = TypeSymbol.FromName(operation.OperandType)!;
			var conversion = new BinaryOperandConversion(operand, operand, operand, false, BinaryNumericConversionKind.None);
			context.ResolvedBinaryExpressions[syntax] = new ResolvedBinaryExpression(syntax, BinaryBindingState.Success,
				operand, operand, conversion, conversion, TypeSymbol.FromName(operation.OperationType),
				TypeSymbol.FromName(operation.ResultType), operation.Kind);
		}

		foreach (var operation in result.Calls.Items)
		{
			var (syntax, target) = calls.Targets[operation.Index];
			syntax.AppendDefaultArguments(operation.Defaults.Items.Select(argument => argument.CreateExpression(syntax.ArgumentListSpan)));
			context.ResolvedCalls[syntax] = target;
		}

		return true;
	}

	/// <summary>
	/// Captures only the source shapes and current lookup facts needed by the
	/// subset. No statement validation or symbol publication takes place here;
	/// temporary type probes only supply argument types to overload selection.
	/// </summary>
	private static BodyInput? Capture(BindingContext context, FunctionDeclarationSyntax function, SymbolTable scope, List<BinaryExpressionSyntax> binaries, List<VariableDeclarationSyntax> declarations, CallCapture calls)
	{
		if (function.Attributes.Count != 0 || function.Modifier is not null || function.CallingConvention is not null)
			return null;

		var returnType = ResolveScalar(context, function.ReturnType);
		if (returnType is null)
			return null;

		var parameters = new List<ParameterFact>();
		foreach (var parameter in function.Parameters)
		{
			if (scope.Lookup(parameter.Name) is not VariableSymbol symbol || !IsScalar(symbol.Type))
				return null;

			parameters.Add(new ParameterFact(parameter.Name, symbol.Type.Name));
			calls.Names.TryAdd(parameter.Name, symbol.Type.Name);
		}

		var body = CaptureBlock(context, function.Body, scope, binaries, declarations, calls);
		return body is null ? null : new BodyInput(returnType, new Sequence<ParameterFact>(parameters), body, new Sequence<CallFact>(calls.Facts));
	}

	/// <summary>
	/// Captures block structure separately from lexical evaluation. The declaration
	/// ordinal addresses only the current traversal's syntax table.
	/// </summary>
	private static BlockFact? CaptureBlock(BindingContext context, BlockStatementSyntax block, SymbolTable scope,
		List<BinaryExpressionSyntax> binaries, List<VariableDeclarationSyntax> declarations, CallCapture calls)
	{
		var parentNames = calls.Names;
		calls.Names = new Dictionary<string, string>(parentNames, StringComparer.Ordinal);
		try
		{
			var statements = new List<StatementFact>();
			foreach (var statement in block.Statements)
			{
				var fact = CaptureStatement(context, statement, scope, binaries, declarations, calls);
				if (fact is null)
					return null;

				statements.Add(fact);
			}

			return new BlockFact(new Sequence<StatementFact>(statements));
		}
		finally
		{
			calls.Names = parentNames;
		}
	}

	private static StatementFact? CaptureStatement(BindingContext context, SyntaxNode statement, SymbolTable scope,
		List<BinaryExpressionSyntax> binaries, List<VariableDeclarationSyntax> declarations, CallCapture calls)
	{
		switch (statement)
		{
			case VariableDeclarationSyntax declaration:
				return CaptureLocal(context, declaration, scope, binaries, declarations, calls);

			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax assignment }:
				return CaptureAssignment(context, assignment, binaries, calls);

			case ReturnStatementSyntax statementReturn:
			{
				var value = CaptureValue(context, statementReturn.Expression, binaries, calls);
				return value is null ? null : new ReturnFact(value);
			}

			case BlockStatementSyntax block:
				return CaptureBlock(context, block, scope, binaries, declarations, calls);

			case IfStatementSyntax { ThenStatement: BlockStatementSyntax thenBlock } conditional:
			{
				var condition = CaptureValue(context, conditional.Condition, binaries, calls);
				var then = CaptureBlock(context, thenBlock, scope, binaries, declarations, calls);
				var otherwise = conditional.ElseClause is null ? null : CaptureBlock(context, conditional.ElseClause.Body, scope, binaries, declarations, calls);
				if (condition is null || then is null || (conditional.ElseClause is not null && otherwise is null))
					return null;

				return new IfFact(condition, then, otherwise);
			}

			case WhileStatementSyntax { Label: null, Body: BlockStatementSyntax body } loop:
			{
				var condition = CaptureValue(context, loop.Condition, binaries, calls);
				var block = CaptureBlock(context, body, scope, binaries, declarations, calls);
				return condition is null || block is null ? null : new WhileFact(condition, block);
			}

			case ForStatementSyntax { Label: null, Body: BlockStatementSyntax body, Increment: BinaryExpressionSyntax increment } loop:
			{
				var parentNames = calls.Names;
				calls.Names = new Dictionary<string, string>(parentNames, StringComparer.Ordinal);
				try
				{
					var initializer = CaptureLocal(context, loop.Initializer, scope, binaries, declarations, calls);
					var condition = CaptureValue(context, loop.Condition, binaries, calls);
					var step = CaptureAssignment(context, increment, binaries, calls);
					var block = CaptureBlock(context, body, scope, binaries, declarations, calls);
					return initializer is null || condition is null || step is null || block is null
						? null : new ForFact(initializer, condition, step, block);
				}
				finally
				{
					calls.Names = parentNames;
				}
			}

			case BreakStatementSyntax { TargetLabel: null }:
			case ContinueStatementSyntax { Label: null }:
				return new LoopExitFact();

			default:
				return null;
		}
	}

	private static LocalFact? CaptureLocal(BindingContext context, VariableDeclarationSyntax declaration, SymbolTable scope,
		List<BinaryExpressionSyntax> binaries, List<VariableDeclarationSyntax> declarations, CallCapture calls)
	{
		var declared = declaration.Type is null ? null : ResolveScalar(context, declaration.Type);
		if (declaration.Type is not null && declared is null)
			return null;

		var value = CaptureValue(context, declaration.Initializer, binaries, calls);
		if (declaration.Initializer is not null && value is null)
			return null;

		// The overload adapter needs the types of earlier locals. This is
		// only a probe; the query verifies every declaration independently
		// before any semantic table is published.
		var actual = ValueType(null, value, calls.Names, []);
		var localType = declared ?? actual;
		if (localType is not null)
			calls.Names.TryAdd(declaration.Name, localType);

		var index = declarations.Count;
		declarations.Add(declaration);
		return new LocalFact(index, declaration.Name, declared, value, scope.Lookup(declaration.Name) is not null, declaration.IsMutable);
	}

	private static AssignmentFact? CaptureAssignment(BindingContext context, BinaryExpressionSyntax assignment, List<BinaryExpressionSyntax> binaries, CallCapture calls)
	{
		if (assignment.Operator != "=" || assignment.Left is not IdentifierExpressionSyntax { Name: not "_" } identifier)
			return null;

		var right = CaptureValue(context, assignment.Right, binaries, calls);
		if (right is null)
			return null;

		var index = binaries.Count;
		binaries.Add(assignment);
		return new AssignmentFact(identifier.Name, right, index);
	}

	private static string? ResolveScalar(BindingContext context, string name)
	{
		var type = TypeSymbol.FromName(name);
		if (!IsScalar(type) || !ReferenceEquals(context.ResolveType(name), type))
			return null;

		return type!.Name;
	}

	/// <summary>
	/// These types have target-independent exact assignment rules. Other
	/// primitive types and implicit conversions remain with the full binder.
	/// </summary>
	private static bool IsScalar(TypeSymbol? type)
	{
		return ReferenceEquals(type, TypeSymbol.Int) || ReferenceEquals(type, TypeSymbol.Bool);
	}

	private static ValueFact? CaptureValue(BindingContext context, ExpressionSyntax? expression, List<BinaryExpressionSyntax> binaries, CallCapture calls)
	{
		if (expression is CallExpressionSyntax call)
			return CaptureCall(context, call, binaries, calls);

		if (expression is BinaryExpressionSyntax binary)
		{
			// Operations with separate constant-edge diagnostics remain on
			// the ordinary path until those diagnostics can be replayed too.
			if (binary.Operator is not ("+" or "-" or "*" or "==" or "!=" or "<" or "<=" or ">" or ">=" or "&&" or "||" or "&" or "|" or "^"))
				return null;

			// Only equal primitive operand types are admitted below. Check
			// both possible overload slots against the current environment.
			if (context.FindOperatorOverload(binary.Operator, TypeSymbol.Int, TypeSymbol.Int) is not null
				|| context.FindOperatorOverload(binary.Operator, TypeSymbol.Bool, TypeSymbol.Bool) is not null)
				return null;

			var left = CaptureValue(context, binary.Left, binaries, calls);
			var right = CaptureValue(context, binary.Right, binaries, calls);
			if (left is null || right is null)
				return null;

			var index = binaries.Count;
			binaries.Add(binary);
			return new BinaryFact(index, binary.Operator, left, right);
		}

		return expression switch
		{
			IntegerLiteralExpressionSyntax literal => new IntegerFact(literal.Value, literal.LiteralType),
			BooleanLiteralExpressionSyntax literal => new BooleanFact(literal.Value),
			IdentifierExpressionSyntax identifier => new IdentifierFact(identifier.Name),
			_ => null
		};
	}

	/// <summary>
	/// Resolves only direct, ordinary scalar calls with types derived from
	/// captured literals, lexical names and admitted operations. The existing overload and default queries own selection.
	/// All receiver, conversion, safety and recovery cases remain with the binder.
	/// </summary>
	private static CallFact? CaptureCall(BindingContext context, CallExpressionSyntax call, List<BinaryExpressionSyntax> binaries, CallCapture calls)
	{
		if (call.FunctionName.Contains('.') || call.TypeArguments.Count != 0
			|| call.Arguments.Count != call.WrittenArgumentCount
			|| calls.Scope.Lookup("this") is VariableSymbol || calls.Names.ContainsKey("this")
			|| calls.Names.ContainsKey(call.FunctionName)
			|| context.Constructors.ContainsKey(call.FunctionName)
			|| context.ResolveGlobalReference(call.FunctionName, calls.Scope, out var ambiguousGlobals) is not null
			|| ambiguousGlobals is not null)
			return null;

		var argumentTypes = new List<TypeSymbol>();
		var arguments = new List<ValueFact>();
		foreach (var argument in call.Arguments)
		{
			var fact = CaptureValue(context, argument, binaries, calls);
			if (fact is null)
				return null;

			var typeName = ValueType(null, fact, calls.Names, []);
			if (typeName is null)
				return null;

			argumentTypes.Add(TypeSymbol.FromName(typeName)!);
			arguments.Add(fact);
		}

		var resolver = new CallResolver(context, new OverloadResolver(context));
		var target = resolver.ResolveOrdinaryCall(call, argumentTypes, calls.Scope, out _, out _, out var ambiguous);
		if (ambiguous || target is null || target.DeclaringUnit is null
			|| target.CallableKind != CallableKind.Free || target.DeclaredParameterStart != 0
			|| target.IsExtern || target.IsVariadic || target.IsNativeAbi || target.IsUnsafeBody
			|| target.IntrinsicName is not null || target.RequiresNoAliasPrecondition || target.SafetyTier != SafetyTier.Safe
			|| !ReferenceEquals(context.Globals.Lookup(target.Name), target) || !IsScalar(target.ReturnType)
			|| !target.IsApplicableWithDeclaredArgumentCount(argumentTypes.Count))
			return null;

		for (var index = 0; index < argumentTypes.Count; index++)
		{
			if (!ReferenceEquals(target.Parameters[index].Type, argumentTypes[index]))
				return null;
		}

		var defaults = CallDefaultQueries.Get(context.SemanticQueries, target, argumentTypes.Count);
		if (argumentTypes.Count + defaults.Count != target.Parameters.Count)
			return null;

		for (var index = 0; index < defaults.Count; index++)
		{
			var parameter = target.Parameters[argumentTypes.Count + index];
			var value = defaults[index].CreateExpression(call.ArgumentListSpan);
			var type = value switch
			{
				IntegerLiteralExpressionSyntax integer when integer.Value <= int.MaxValue =>
					TypeSymbol.IntegerLiteralType(integer.Value, integer.LiteralType),
				BooleanLiteralExpressionSyntax => TypeSymbol.Bool,
				_ => null
			};

			if (!IsScalar(type) || !ReferenceEquals(type, parameter.Type))
				return null;
		}

		var callFact = new CallFact(calls.Targets.Count, target.Name, target.DeclaringUnit.Context.FilePath, target.ReturnType.Name,
			new Sequence<ValueFact>(arguments), new Sequence<string>(argumentTypes.Select(type => type.Name)),
			new Sequence<BoundDefaultArgument>(defaults));
		calls.Targets.Add((call, target));
		calls.Facts.Add(callFact);
		return callFact;
	}

	private static BindingPlan? Evaluate(QueryContext query, SourceBodyIdentity identity)
	{
		var input = query.Read(Input(identity));
		if (input is null)
			return null;

		var names = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var parameter in input.Parameters.Items)
		{
			query.CheckCancellation();
			if (!names.TryAdd(parameter.Name, parameter.Type))
				return null;
		}

		var locals = new List<LocalBinding>();
		var mutable = new HashSet<string>(StringComparer.Ordinal);
		var binaries = new List<BinaryBinding>();
		if (!BindBlock(query, input.Body, input.ReturnType, names, mutable, locals, binaries, 0))
			return null;

		return new BindingPlan(new Sequence<LocalBinding>(locals), new Sequence<BinaryBinding>(binaries), input.Calls);
	}

	/// <summary>
	/// Each lexical block inherits visible names but cannot publish them into
	/// its parent. Binding visits all branches, regardless of runtime reachability.
	/// </summary>
	private static bool BindBlock(QueryContext query, BlockFact block, string returnType,
		Dictionary<string, string> parentNames, HashSet<string> parentMutable,
		List<LocalBinding> locals, List<BinaryBinding> binaries, int loopDepth)
	{
		var names = new Dictionary<string, string>(parentNames, StringComparer.Ordinal);
		var mutable = new HashSet<string>(parentMutable, StringComparer.Ordinal);
		foreach (var statement in block.Statements.Items)
		{
			query.CheckCancellation();
			switch (statement)
			{
				case LocalFact local:
					if (!BindLocal(query, local, names, mutable, locals, binaries))
						return false;

					break;

				case AssignmentFact assignment:
					if (!BindAssignment(query, assignment, names, mutable, binaries))
						return false;

					break;

				case ReturnFact result:
					if (ValueType(query, result.Value, names, binaries) != returnType)
						return false;

					break;

				case BlockFact nested:
					if (!BindBlock(query, nested, returnType, names, mutable, locals, binaries, loopDepth))
						return false;

					break;

				case IfFact conditional:
					if (ValueType(query, conditional.Condition, names, binaries) != "bool"
						|| !BindBlock(query, conditional.Then, returnType, names, mutable, locals, binaries, loopDepth)
						|| (conditional.Else is not null && !BindBlock(query, conditional.Else, returnType, names, mutable, locals, binaries, loopDepth)))
						return false;

					break;

				case WhileFact loop:
					if (ValueType(query, loop.Condition, names, binaries) != "bool"
						|| !BindBlock(query, loop.Body, returnType, names, mutable, locals, binaries, loopDepth + 1))
						return false;

					break;

				case ForFact loop:
				{
					var loopNames = new Dictionary<string, string>(names, StringComparer.Ordinal);
					var loopMutable = new HashSet<string>(mutable, StringComparer.Ordinal);
					if (!BindLocal(query, loop.Initializer, loopNames, loopMutable, locals, binaries)
						|| ValueType(query, loop.Condition, loopNames, binaries) != "bool"
						|| !BindAssignment(query, loop.Increment, loopNames, loopMutable, binaries)
						|| !BindBlock(query, loop.Body, returnType, loopNames, loopMutable, locals, binaries, loopDepth + 1))
						return false;

					break;
				}

				case LoopExitFact:
					if (loopDepth == 0)
						return false;

					break;

				default:
					return false;
			}
		}

		return true;
	}

	private static bool BindLocal(QueryContext query, LocalFact local, Dictionary<string, string> names,
		HashSet<string> mutable, List<LocalBinding> locals, List<BinaryBinding> binaries)
	{
		if (local.Occupied || names.ContainsKey(local.Name))
			return false;

		var actual = ValueType(query, local.Value, names, binaries);
		if (local.Value is not null && actual is null)
			return false;

		var type = local.DeclaredType ?? actual;
		if (type is null || (actual is not null && type != actual))
			return false;

		names.Add(local.Name, type);
		if (local.Mutable)
			mutable.Add(local.Name);

		locals.Add(new LocalBinding(local.Index, type));
		return true;
	}

	private static bool BindAssignment(QueryContext query, AssignmentFact assignment, Dictionary<string, string> names,
		HashSet<string> mutable, List<BinaryBinding> binaries)
	{
		if (!mutable.Contains(assignment.Name) || !names.TryGetValue(assignment.Name, out var type))
			return false;

		return ValueType(query, assignment.Value, names, binaries) == type
			&& BindOperation(assignment.Index, "=", type, binaries) is not null;
	}

	/// <summary>
	/// Uses the canonical literal typing rule. Identifiers must refer to
	/// already captured parameters or locals; global lookup and all recovery
	/// remain the responsibility of the ordinary binder.
	/// </summary>
	private static string? ValueType(QueryContext? query, ValueFact? value, Dictionary<string, string> names, List<BinaryBinding> binaries)
	{
		query?.CheckCancellation();
		if (value is CallFact call)
		{
			for (var index = 0; index < call.Arguments.Items.Count; index++)
			{
				var actual = ValueType(query, call.Arguments.Items[index], names, binaries);
				if (actual != call.ArgumentTypes.Items[index])
					return null;
			}

			return call.ReturnType;
		}

		if (value is BinaryFact binary)
		{
			var left = ValueType(query, binary.Left, names, binaries);
			var right = ValueType(query, binary.Right, names, binaries);
			return left is not null && left == right ? BindOperation(binary.Index, binary.Operator, left, binaries) : null;
		}

		return value switch
		{
			IntegerFact integer when integer.Value <= int.MaxValue
				&& ReferenceEquals(TypeSymbol.IntegerLiteralType(integer.Value, integer.LiteralType), TypeSymbol.Int) => "int",
			BooleanFact => "bool",
			IdentifierFact identifier => names.GetValueOrDefault(identifier.Name),
			_ => null
		};
	}

	/// <summary>
	/// Computes the canonical operation on temporary syntax and retains only
	/// its immutable primitive facts. No syntax or mutable symbol is cached.
	/// </summary>
	private static string? BindOperation(int index, string spelling, string typeName, List<BinaryBinding> binaries)
	{
		var type = TypeSymbol.FromName(typeName)!;
		var operand = new IdentifierExpressionSyntax(default, "operand");
		var syntax = new BinaryExpressionSyntax(default, operand, spelling, operand);
		var bound = BinaryExpressionBinder.BindScalarBuiltin(syntax, type);
		if (bound is not { IsSuccess: true, IsUserDefined: false, UseUnsignedIntegerSemantics: false,
			HasIntegerEdgeGuards: false, LeftConversion.IsIdentity: true, RightConversion.IsIdentity: true,
			OperationType: { } operation, ResultType: { } result } || !IsScalar(operation) || !IsScalar(result))
			return null;

		binaries.Add(new BinaryBinding(index, typeName, operation.Name, result.Name, bound.BuiltinOperatorKind));
		return result.Name;
	}

	private sealed record BodyInput(string ReturnType, Sequence<ParameterFact> Parameters, BlockFact Body, Sequence<CallFact> Calls);
	private sealed record ParameterFact(string Name, string Type);
	private abstract record StatementFact;
	private sealed record LocalFact(int Index, string Name, string? DeclaredType, ValueFact? Value, bool Occupied, bool Mutable) : StatementFact;
	private sealed record BlockFact(Sequence<StatementFact> Statements) : StatementFact;
	private sealed record IfFact(ValueFact Condition, BlockFact Then, BlockFact? Else) : StatementFact;
	private sealed record WhileFact(ValueFact Condition, BlockFact Body) : StatementFact;
	private sealed record ForFact(LocalFact Initializer, ValueFact Condition, AssignmentFact Increment, BlockFact Body) : StatementFact;
	private sealed record LoopExitFact : StatementFact;
	private sealed record AssignmentFact(string Name, ValueFact Value, int Index) : StatementFact;
	private sealed record ReturnFact(ValueFact? Value) : StatementFact;
	private abstract record ValueFact;
	private sealed record IntegerFact(ulong Value, string? LiteralType) : ValueFact;
	private sealed record BooleanFact(bool Value) : ValueFact;
	private sealed record IdentifierFact(string Name) : ValueFact;
	private sealed record BinaryFact(int Index, string Operator, ValueFact Left, ValueFact Right) : ValueFact;
	private sealed record CallFact(int Index, string Target, string FilePath, string ReturnType, Sequence<ValueFact> Arguments,
		Sequence<string> ArgumentTypes, Sequence<BoundDefaultArgument> Defaults) : ValueFact;
	private sealed record BindingPlan(Sequence<LocalBinding> Locals, Sequence<BinaryBinding> Binaries, Sequence<CallFact> Calls);

	/// <summary>
	/// Current-revision remapping data, never included in a query key or result.
	/// </summary>
	private sealed class CallCapture(SymbolTable scope)
	{
		public SymbolTable Scope { get; } = scope;
		public Dictionary<string, string> Names { get; set; } = new(StringComparer.Ordinal);
		public List<(CallExpressionSyntax Syntax, FunctionSymbol Target)> Targets { get; } = [];
		public List<CallFact> Facts { get; } = [];
	}
	private sealed record BinaryBinding(int Index, string OperandType, string OperationType, string ResultType, BuiltinBinaryOperatorKind Kind);
	private sealed record LocalBinding(int Index, string Type);

	/// <summary>
	/// Ordered immutable input and result sequences compare by complete value.
	/// </summary>
	private sealed class Sequence<T>(IEnumerable<T> items) : IEquatable<Sequence<T>>
	{
		internal IReadOnlyList<T> Items { get; } = Array.AsReadOnly(items.ToArray());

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
