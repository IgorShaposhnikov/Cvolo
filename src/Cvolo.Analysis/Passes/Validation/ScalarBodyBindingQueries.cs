using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Binds the closed, straight-line subset with primitive locals and canonical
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
		var input = Capture(context, function, scope, binaries);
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
			var declaration = (VariableDeclarationSyntax)function.Body.Statements[local.Index];
			StatementValidator.PublishLocal(context, scope, declaration, TypeSymbol.FromName(local.Type)!);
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

		return true;
	}

	/// <summary>
	/// Captures only the source shapes and current lookup facts needed by the
	/// subset. No statement validation, symbol publication or type inference
	/// takes place here.
	/// </summary>
	private static BodyInput? Capture(BindingContext context, FunctionDeclarationSyntax function, SymbolTable scope, List<BinaryExpressionSyntax> binaries)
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
		}

		var statements = new List<StatementFact>();
		foreach (var statement in function.Body.Statements)
		{
			switch (statement)
			{
				case VariableDeclarationSyntax declaration:
				{
					var declared = declaration.Type is null ? null : ResolveScalar(context, declaration.Type);
					if (declaration.Type is not null && declared is null)
						return null;

					var value = CaptureValue(context, declaration.Initializer, binaries);
					if (declaration.Initializer is not null && value is null)
						return null;

					// The ordinary binder checks the whole parent scope for
					// collisions, not merely the locals declared in this block.
					statements.Add(new LocalFact(declaration.Name, declared, value, scope.Lookup(declaration.Name) is not null, declaration.IsMutable));
					break;
				}

				case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax identifier } assignment }:
				{
					if (identifier.Name == "_")
						return null;

					var right = CaptureValue(context, assignment.Right, binaries);
					if (right is null)
						return null;

					var index = binaries.Count;
					binaries.Add(assignment);
					statements.Add(new AssignmentFact(identifier.Name, right, index));
					break;
				}

				case ReturnStatementSyntax statementReturn:
				{
					var value = CaptureValue(context, statementReturn.Expression, binaries);
					if (statementReturn.Expression is not null && value is null)
						return null;

					statements.Add(new ReturnFact(value));
					break;
				}

				default:
					return null;
			}
		}

		return new BodyInput(returnType, new Sequence<ParameterFact>(parameters), new Sequence<StatementFact>(statements));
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

	private static ValueFact? CaptureValue(BindingContext context, ExpressionSyntax? expression, List<BinaryExpressionSyntax> binaries)
	{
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

			var left = CaptureValue(context, binary.Left, binaries);
			var right = CaptureValue(context, binary.Right, binaries);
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
		for (var index = 0; index < input.Statements.Items.Count; index++)
		{
			query.CheckCancellation();
			switch (input.Statements.Items[index])
			{
				case LocalFact local:
				{
					if (local.Occupied || names.ContainsKey(local.Name))
						return null;

					var actual = ValueType(query, local.Value, names, binaries);
					if (local.Value is not null && actual is null)
						return null;

					var type = local.DeclaredType ?? actual;
					if (type is null || (actual is not null && type != actual))
						return null;

					names.Add(local.Name, type);
					if (local.Mutable)
						mutable.Add(local.Name);

					locals.Add(new LocalBinding(index, type));
					break;
				}

				case AssignmentFact assignment:
				{
					if (!mutable.Contains(assignment.Name) || !names.TryGetValue(assignment.Name, out var type))
						return null;

					if (ValueType(query, assignment.Value, names, binaries) != type
						|| BindOperation(assignment.Index, "=", type, binaries) is null)
						return null;

					break;
				}

				case ReturnFact statement:
					if (ValueType(query, statement.Value, names, binaries) != input.ReturnType)
						return null;
					break;
			}
		}

		return new BindingPlan(new Sequence<LocalBinding>(locals), new Sequence<BinaryBinding>(binaries));
	}

	/// <summary>
	/// Uses the canonical literal typing rule. Identifiers must refer to
	/// already captured parameters or locals; global lookup and all recovery
	/// remain the responsibility of the ordinary binder.
	/// </summary>
	private static string? ValueType(QueryContext query, ValueFact? value, Dictionary<string, string> names, List<BinaryBinding> binaries)
	{
		query.CheckCancellation();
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

	private sealed record BodyInput(string ReturnType, Sequence<ParameterFact> Parameters, Sequence<StatementFact> Statements);
	private sealed record ParameterFact(string Name, string Type);
	private abstract record StatementFact;
	private sealed record LocalFact(string Name, string? DeclaredType, ValueFact? Value, bool Occupied, bool Mutable) : StatementFact;
	private sealed record AssignmentFact(string Name, ValueFact Value, int Index) : StatementFact;
	private sealed record ReturnFact(ValueFact? Value) : StatementFact;
	private abstract record ValueFact;
	private sealed record IntegerFact(ulong Value, string? LiteralType) : ValueFact;
	private sealed record BooleanFact(bool Value) : ValueFact;
	private sealed record IdentifierFact(string Name) : ValueFact;
	private sealed record BinaryFact(int Index, string Operator, ValueFact Left, ValueFact Right) : ValueFact;
	private sealed record BindingPlan(Sequence<LocalBinding> Locals, Sequence<BinaryBinding> Binaries);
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
