using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.VisibilityChecks;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Binds the closed subset with primitive, fixed-array and simple structure locals, lexical blocks and canonical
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

	/// <summary>
	/// Recognizes the actual versioned input in a binding consumer's ledger,
	/// including absence when the current body is not admitted.
	/// </summary>
	internal static bool IsPlanInput(object key)
	{
		return key is QueryInput<BodyInput?> { Name: "body.bind.scalar-inputs" };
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
		{
			// Falling back is an actual read of the unavailable plan, not
			// a successful body computation. Preserve that negative dependency.
			context.SemanticQueries.ObserveBindingInput(Input(identity), input);
			return false;
		}

		var outcome = context.SemanticQueries.GetResult(Bind, identity);
		if (outcome.Status != QueryResultStatus.Success || outcome.Value is not { } result)
			return false;

		// Capture uses the exact statement order. Only after the complete
		// query succeeds do we attach fresh symbols to the current syntax.
		foreach (var local in result.Locals.Items)
		{
			var declaration = declarations[local.Index];
			var type = calls.Restore(local.Type);
			StatementValidator.PublishLocal(context, declaration, type);
		}

		foreach (var operation in result.Binaries.Items)
		{
			var syntax = binaries[operation.Index];
			var operand = TypeSymbol.FromName(operation.OperandType)!;
			if (operation.ReferenceTarget is { } reference)
			{
				context.ResolvedBinaryExpressions[syntax] = BinaryExpressionBinder.Bind(context, syntax, calls.Restore(reference), operand);
				continue;
			}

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
			if (scope.Lookup(parameter.Name) is not VariableSymbol { Origin: OriginKind.Parameter } symbol
				|| !IsScalar(symbol.Type) || !ReferenceEquals(context.ResolveType(parameter.Type), symbol.Type))
				return null;

			var type = new StorageType(symbol.Type.Name);
			parameters.Add(new ParameterFact(parameter.Name, type));
			calls.Names.TryAdd(parameter.Name, type);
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
		calls.Names = new Dictionary<string, StorageType>(parentNames, StringComparer.Ordinal);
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

			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call }:
			{
				var fact = CaptureCall(context, call, binaries, calls, statement: true);
				return fact is null ? null : new CallStatementFact(fact);
			}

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
				calls.Names = new Dictionary<string, StorageType>(parentNames, StringComparer.Ordinal);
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
		bool? referenceInference = declaration.Type switch
		{
			"ref" => false,
			"refvar" => true,
			_ => null
		};

		var declared = declaration.Type is null || referenceInference is not null
			? null : ResolveStorage(context, declaration.Type, calls);
		if (declaration.Type is not null && referenceInference is null && declared is null)
			return null;

		ValueFact? value;
		if (declaration.Initializer is BorrowExpressionSyntax borrow)
		{
			var source = CaptureValue(context, borrow.Expression, binaries, calls);
			if (source is not (IdentifierFact or MemberFact or IndexFact))
				return null;

			value = new BorrowFact(source, borrow.IsMutable);
		}
		else
		{
			value = CaptureValue(context, declaration.Initializer, binaries, calls);
		}

		if (referenceInference is not null && value is not BorrowFact)
			return null;
		if (declaration.Initializer is not null && value is null)
			return null;

		// The overload adapter needs the types of earlier locals. This is
		// only a probe; the query verifies every declaration independently
		// before any semantic table is published.
		var actual = ValueType(null, value, calls.Names, []);
		var localType = ResolveLocalType(declared, referenceInference, value, actual);
		if (localType is not null)
			calls.Names.TryAdd(declaration.Name, localType);

		var index = declarations.Count;
		declarations.Add(declaration);
		return new LocalFact(index, declaration.Name, declared, value, scope.Lookup(declaration.Name) is not null, declaration.IsMutable, declaration.IsExplicitVal, referenceInference);
	}

	private static AssignmentFact? CaptureAssignment(BindingContext context, BinaryExpressionSyntax assignment, List<BinaryExpressionSyntax> binaries, CallCapture calls)
	{
		if (assignment.Operator != "=" || assignment.Left is IdentifierExpressionSyntax { Name: "_" })
			return null;

		var right = CaptureValue(context, assignment.Right, binaries, calls);
		var target = CaptureValue(context, assignment.Left, binaries, calls);
		if (right is null || target is not (IdentifierFact or MemberFact or IndexFact))
			return null;

		var index = binaries.Count;
		binaries.Add(assignment);
		return new AssignmentFact(target, right, index);
	}

	private static StorageType? ResolveScalar(BindingContext context, string name)
	{
		var type = TypeSymbol.FromName(name);
		if (!IsScalar(type) || !ReferenceEquals(context.ResolveType(name), type))
			return null;

		return new StorageType(type!.Name);
	}

	/// <summary>
	/// Resolves a source spelling and captures its complete finite storage
	/// shape. Recursive, incomplete and special storage remain unsupported.
	/// </summary>
	private static StorageType? ResolveStorage(BindingContext context, string name, CallCapture calls)
	{
		var scalar = ResolveScalar(context, name);
		if (scalar is not null)
			return scalar;

		if (name.Contains('<') || name.Contains('*'))
			return null;

		var type = context.ResolveType(name);
		if (type is PointerTypeSymbol reference)
		{
			var referent = CaptureStorage(context, reference.ReferencedType, calls, []);
			return referent is null ? null : new StorageType(referent.Element, Item: referent, ReferenceMutable: reference.IsMutable);
		}

		return type is null ? null : CaptureStorage(context, type, calls, []);
	}

	private static StorageType? CaptureStorage(BindingContext context, TypeSymbol type, CallCapture calls, HashSet<TypeIdentity> active)
	{
		if (IsScalar(type))
			return new StorageType(type.Name);

		if (!active.Add(type.Identity))
			return null;

		try
		{
			if (type is ArrayTypeSymbol array)
			{
				var item = CaptureStorage(context, array.ElementType, calls, active);
				return item is null ? null : CreateArrayType(item, array.Size);
			}

			if (type is not StructTypeSymbol { IsLayoutComplete: true } structure
				|| structure.IsCanonicalFormatter || structure.RequiresProducerLayout || structure.ProjectOpenFields is not null
				|| structure.EmbeddedType is not null || structure.HasDestructor || OwnershipTypeFacts.NeedsDestruction(structure, context)
				|| structure.Name.Contains('<') || context.GenericStructTemplates.ContainsKey(structure.Name)
				|| context.HasInvalidAggregateMembers(structure.Name, isUnion: false)
				|| !context.SymbolUnits.TryGetValue(structure.Name, out var unit)
				|| !context.StructTypes.TryGetValue(structure.Name, out var registered) || !ReferenceEquals(registered, structure))
				return null;

			var fields = new List<FieldFact>();
			var names = new HashSet<string>(StringComparer.Ordinal);
			foreach (var field in structure.Fields)
			{
				if (field.IsCycleCut || !names.Add(field.Name)
					|| !VisibilityChecker.IsAccessible(field.Visibility, context.CurrentUnit, unit, context.LegacyVisibility))
					return null;

				var child = CaptureStorage(context, field.Type, calls, active);
				if (child is null)
					return null;

				fields.Add(new FieldFact(field.Name, child, field.Visibility));
			}

			var fact = new StructureFact(structure.Name, unit.Context.FilePath, structure.IsSequentialLayout, new Sequence<FieldFact>(fields));
			if (calls.Structures.TryGetValue(fact, out var existing) && !ReferenceEquals(existing, structure))
				return null;

			calls.Structures[fact] = structure;
			return new StorageType(structure.Name, Structure: fact);
		}
		finally
		{
			active.Remove(type.Identity);
		}
	}

	/// <summary>
	/// Bounds the same recursive storage estimate used by ordinary local
	/// validation. Saturation avoids overflow before checking array extent.
	/// </summary>
	private static long StorageBytes(StorageType type)
	{
		const long limit = 1_048_577;
		if (type.Length is { } length)
			return Math.Min(limit, StorageBytes(type.Item!) * length);

		if (type.Structure is not { } structure)
			return TypeSymbol.PrimitiveByteSize(TypeSymbol.FromName(type.Element)!);

		long size = 0;
		foreach (var field in structure.Fields.Items)
		{
			size += StorageBytes(field.Type);
			if (size >= limit)
				return limit;
		}

		return size;
	}

	private static StorageType? CreateArrayType(StorageType item, int length)
	{
		if (item.ReferenceMutable is not null || length <= 0 || StorageBytes(item) * length > 1_048_576)
			return null;

		return new StorageType(item.Element, length, Item: item);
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
		if (expression is StructInitializationExpressionSyntax initializer)
		{
			var storage = ResolveStorage(context, initializer.StructTypeName, calls);
			if (storage?.Structure is null)
				return null;

			var members = new List<InitializerFact>();
			foreach (var member in initializer.Initializers)
			{
				var value = CaptureValue(context, member.Expression, binaries, calls);
				if (value is null)
					return null;

				members.Add(new InitializerFact(member.MemberName, value));
			}

			return new StructureValueFact(storage, new Sequence<InitializerFact>(members));
		}

		if (expression is MemberAccessExpressionSyntax memberAccess)
		{
			var receiver = CaptureValue(context, memberAccess.Expression, binaries, calls);
			if (receiver is not (IdentifierFact or MemberFact or IndexFact)
				|| MemberOwner(ValueType(null, receiver, calls.Names, []))?.Structure is null)
				return null;

			// A dotted type or qualified global wins before ordinary member
			// lookup. Probe every prefix, including nested member receivers.
			var dotted = DottedName(memberAccess.Expression);
			if (dotted is not null && (context.ResolveType(dotted) is not null
				|| context.ExpandNamespaceAlias(context.CurrentUnit, dotted) != dotted
				|| context.ResolveQualifiedGlobal(dotted, memberAccess.MemberName, calls.Scope) is not null))
				return null;

			return new MemberFact(receiver, memberAccess.MemberName);
		}

		if (expression is ArrayInitializationExpressionSyntax array)
		{
			var elements = new List<ValueFact>();
			foreach (var element in array.Elements)
			{
				var fact = CaptureValue(context, element, binaries, calls);
				if (fact is null)
					return null;

				elements.Add(fact);
			}

			return elements.Count == 0 ? null : new ArrayFact(new Sequence<ValueFact>(elements));
		}

		if (expression is ArrayReplicationExpressionSyntax replication)
		{
			if (replication.Count is not IntegerLiteralExpressionSyntax { Value: > 0 and <= int.MaxValue } count
				|| !ReferenceEquals(TypeSymbol.IntegerLiteralType(count.Value, count.LiteralType), TypeSymbol.Int))
				return null;

			var value = CaptureValue(context, replication.Value, binaries, calls);
			return value is null ? null : new ReplicationFact(value, (int)count.Value);
		}

		if (expression is IndexExpressionSyntax indexExpression)
		{
			var receiver = CaptureValue(context, indexExpression.Left, binaries, calls);
			var index = CaptureValue(context, indexExpression.Index, binaries, calls);
			return index is null || receiver is not (IdentifierFact or MemberFact or IndexFact) ? null : new IndexFact(receiver, index);
		}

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
	/// Reconstructs a pure dotted spelling for the same precedence checks
	/// performed by the ordinary member validator. Index paths have no such
	/// namespace or type-name interpretation.
	/// </summary>
	private static string? DottedName(ExpressionSyntax expression)
	{
		if (expression is IdentifierExpressionSyntax identifier)
			return identifier.Name;

		if (expression is MemberAccessExpressionSyntax member && DottedName(member.Expression) is { } prefix)
			return prefix + "." + member.MemberName;

		return null;
	}

	/// <summary>
	/// Resolves direct, ordinary calls with exact scalar or reference arguments derived from
	/// captured literals, lexical names and admitted operations. The existing overload and default queries own selection.
	/// All receiver, conversion, safety and recovery cases remain with the binder.
	/// </summary>
	private static CallFact? CaptureCall(BindingContext context, CallExpressionSyntax call, List<BinaryExpressionSyntax> binaries, CallCapture calls, bool statement = false)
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
		var argumentFacts = new List<StorageType>();
		var arguments = new List<ValueFact>();
		foreach (var argument in call.Arguments)
		{
			ValueFact? fact;
			if (argument is BorrowExpressionSyntax borrow)
			{
				var source = CaptureValue(context, borrow.Expression, binaries, calls);
				if (source is not (IdentifierFact or MemberFact or IndexFact))
					return null;

				fact = new BorrowFact(source, borrow.IsMutable);
			}
			else
			{
				fact = CaptureValue(context, argument, binaries, calls);
			}

			if (fact is null)
				return null;

			var type = ValueType(null, fact, calls.Names, []);
			if (type is null || (!type.IsPrimitive && type.ReferenceMutable is null))
				return null;

			argumentTypes.Add(calls.Restore(type));
			argumentFacts.Add(type);
			arguments.Add(fact);
		}

		var resolver = new CallResolver(context, new OverloadResolver(context));
		var target = resolver.ResolveOrdinaryCall(call, argumentTypes, calls.Scope, out _, out _, out var ambiguous);
		if (ambiguous || target is null || target.DeclaringUnit is null
			|| target.CallableKind != CallableKind.Free || target.DeclaredParameterStart != 0
			|| target.IsExtern || target.IsVariadic || target.IsNativeAbi || target.IsUnsafeBody
			|| target.IntrinsicName is not null || target.RequiresNoAliasPrecondition || target.SafetyTier != SafetyTier.Safe
			|| !ReferenceEquals(context.Globals.Lookup(target.Name), target)
			|| (statement ? !ReferenceEquals(target.ReturnType, TypeSymbol.Void) : !IsScalar(target.ReturnType))
			|| !target.IsApplicableWithDeclaredArgumentCount(argumentTypes.Count))
			return null;

		for (var index = 0; index < argumentTypes.Count; index++)
		{
			if (!target.Parameters[index].Type.Equals(argumentTypes[index]))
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

		var callFact = new CallFact(calls.Targets.Count, target.Name, target.DeclaringUnit.Context.FilePath, new StorageType(target.ReturnType.Name),
			new Sequence<ValueFact>(arguments), new Sequence<StorageType>(argumentFacts),
			new Sequence<BoundDefaultArgument>(defaults));
		calls.Targets.Add((call, target));
		calls.Facts.Add(callFact);
		return callFact;
	}

	private static BindingPlan? Evaluate(QueryContext query, SourceBodyIdentity identity)
	{
		var input = query.Read(Input(identity));
		if (input is null)
			return Reject(query);

		var names = new Dictionary<string, StorageType>(StringComparer.Ordinal);
		foreach (var parameter in input.Parameters.Items)
		{
			query.CheckCancellation();
			if (!names.TryAdd(parameter.Name, parameter.Type))
				return Reject(query);
		}

		var locals = new List<LocalBinding>();
		var access = new Dictionary<string, LocalAccess>(StringComparer.Ordinal);
		var binaries = new List<BinaryBinding>();
		if (!BindBlock(query, input.Body, input.ReturnType, names, access, locals, binaries, 0))
			return Reject(query);

		return new BindingPlan(new Sequence<LocalBinding>(locals), new Sequence<BinaryBinding>(binaries), input.Calls);
	}

	/// <summary>
	/// Rejection of this restricted evaluator is not a successful bound body
	/// or a source diagnostic. Ordinary validation still owns the verdict.
	/// </summary>
	private static BindingPlan? Reject(QueryContext query)
	{
		query.SetStatus(QueryResultStatus.Unsupported);
		return null;
	}

	/// <summary>
	/// Each lexical block inherits visible names but cannot publish them into
	/// its parent. Binding visits all branches, regardless of runtime reachability.
	/// </summary>
	private static bool BindBlock(QueryContext query, BlockFact block, StorageType returnType,
		Dictionary<string, StorageType> parentNames, Dictionary<string, LocalAccess> parentAccess,
		List<LocalBinding> locals, List<BinaryBinding> binaries, int loopDepth)
	{
		var names = new Dictionary<string, StorageType>(parentNames, StringComparer.Ordinal);
		var access = new Dictionary<string, LocalAccess>(parentAccess, StringComparer.Ordinal);
		foreach (var statement in block.Statements.Items)
		{
			query.CheckCancellation();
			switch (statement)
			{
				case LocalFact local:
					if (!BindLocal(query, local, names, access, locals, binaries))
						return false;

					break;

				case AssignmentFact assignment:
					if (!BindAssignment(query, assignment, names, access, binaries))
						return false;

					break;

				case CallStatementFact invocation:
					if (ValueType(query, invocation.Call, names, binaries, access) != new StorageType("void"))
						return false;

					break;

				case ReturnFact result:
				{
					var actual = ValueType(query, result.Value, names, binaries, access);
					if (actual?.ReferenceMutable is not null)
						actual = actual.Item;

					if (actual != returnType)
						return false;

					break;
				}

				case BlockFact nested:
					if (!BindBlock(query, nested, returnType, names, access, locals, binaries, loopDepth))
						return false;

					break;

				case IfFact conditional:
					if (ValueType(query, conditional.Condition, names, binaries, access) != new StorageType("bool")
						|| !BindBlock(query, conditional.Then, returnType, names, access, locals, binaries, loopDepth)
						|| (conditional.Else is not null && !BindBlock(query, conditional.Else, returnType, names, access, locals, binaries, loopDepth)))
						return false;

					break;

				case WhileFact loop:
					if (ValueType(query, loop.Condition, names, binaries, access) != new StorageType("bool")
						|| !BindBlock(query, loop.Body, returnType, names, access, locals, binaries, loopDepth + 1))
						return false;

					break;

				case ForFact loop:
				{
					var loopNames = new Dictionary<string, StorageType>(names, StringComparer.Ordinal);
					var loopAccess = new Dictionary<string, LocalAccess>(access, StringComparer.Ordinal);
					if (!BindLocal(query, loop.Initializer, loopNames, loopAccess, locals, binaries)
						|| ValueType(query, loop.Condition, loopNames, binaries, loopAccess) != new StorageType("bool")
						|| !BindAssignment(query, loop.Increment, loopNames, loopAccess, binaries)
						|| !BindBlock(query, loop.Body, returnType, loopNames, loopAccess, locals, binaries, loopDepth + 1))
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

	private static bool BindLocal(QueryContext query, LocalFact local, Dictionary<string, StorageType> names,
		Dictionary<string, LocalAccess> access, List<LocalBinding> locals, List<BinaryBinding> binaries)
	{
		if (local.Occupied || names.ContainsKey(local.Name))
			return false;

		var actual = ValueType(query, local.Value, names, binaries, access);
		if (local.Value is not null && actual is null)
			return false;

		var type = ResolveLocalType(local.DeclaredType, local.ReferenceInference, local.Value, actual);
		if (type is null)
			return false;

		names.Add(local.Name, type);
		access.Add(local.Name, new LocalAccess(local.Mutable, !local.ExplicitVal));

		locals.Add(new LocalBinding(local.Index, type));
		return true;
	}

	/// <summary>
	/// Admits exact explicit borrows of finite local storage. Reference
	/// conversions, implicit borrow formation and copied reference bindings
	/// still require the ordinary validator.
	/// </summary>
	private static StorageType? ResolveLocalType(StorageType? declared, bool? referenceInference, ValueFact? value, StorageType? actual)
	{
		if (actual?.ReferenceMutable is not null)
		{
			if (value is not BorrowFact || (declared is not null && declared != actual)
				|| (referenceInference is { } requested && requested != actual.ReferenceMutable))
				return null;

			return actual;
		}

		if (referenceInference is not null || value is BorrowFact || declared?.ReferenceMutable is not null)
			return null;

		var type = declared ?? actual;
		return type is not null && (actual is null || type == actual) ? type : null;
	}

	/// <summary>
	/// Mutable borrowing follows the ordinary IsExpressionMutable rule,
	/// not the more permissive rule for writes into bare typed aggregates.
	/// Borrowing through an existing reference remains outside this subset.
	/// </summary>
	private static bool CanBorrow(BorrowFact borrow, Dictionary<string, StorageType> names, Dictionary<string, LocalAccess> access)
	{
		var root = RootName(borrow.Source);
		if (root is null || !names.TryGetValue(root, out var storage) || storage.ReferenceMutable is not null)
			return false;

		return !borrow.Mutable || (access.TryGetValue(root, out var capability) && capability.Slot);
	}

	private static bool BindAssignment(QueryContext query, AssignmentFact assignment, Dictionary<string, StorageType> names,
		Dictionary<string, LocalAccess> access, List<BinaryBinding> binaries)
	{
		// A bare typed local is not an explicit val. Its aggregate storage can
		// be written through a projection even when the slot cannot be replaced.
		var root = RootName(assignment.Target);

		if (root is null || !access.TryGetValue(root, out var capability))
			return false;

		var actual = ValueType(query, assignment.Value, names, binaries, access);
		var target = ValueType(query, assignment.Target, names, binaries, access);
		if (target?.ReferenceMutable is not null)
		{
			// Ordinary assignment retains the source reference type as its
			// left operand and result. Rebinding and conversions are excluded.
			if (assignment.Target is not IdentifierFact || target.ReferenceMutable != true
				|| actual is not { IsPrimitive: true } || actual != target.Item)
				return false;

			binaries.Add(new BinaryBinding(assignment.Index, actual.Element, actual.Element, actual.Element,
				BuiltinBinaryOperatorKind.Assignment, target));
			return true;
		}

		var writable = assignment.Target is IdentifierFact ? capability.Slot : capability.Projection;
		if (names[root].ReferenceMutable is { } referenceMutable)
			writable = referenceMutable;
		if (!writable)
			return false;

		return target is { IsPrimitive: true } && actual == target
			&& BindOperation(assignment.Index, "=", target, binaries) is not null;
	}

	/// <summary>
	/// Finds the root local for finite by-value paths and member paths
	/// through a direct local reference.
	/// </summary>
	private static string? RootName(ValueFact value)
	{
		return value switch
		{
			IdentifierFact identifier => identifier.Name,
			MemberFact member => RootName(member.Receiver),
			IndexFact index => RootName(index.Receiver),
			_ => null
		};
	}

	/// <summary>
	/// Uses the canonical literal typing rule. Identifiers must refer to
	/// already captured parameters or locals; global lookup and all recovery
	/// remain the responsibility of the ordinary binder.
	/// </summary>
	private static StorageType? ValueType(QueryContext? query, ValueFact? value, Dictionary<string, StorageType> names,
		List<BinaryBinding> binaries, Dictionary<string, LocalAccess>? access = null)
	{
		query?.CheckCancellation();
		if (value is BorrowFact borrow)
		{
			if (query is not null && (access is null || !CanBorrow(borrow, names, access)))
				return null;

			var referent = ValueType(query, borrow.Source, names, binaries, access);
			if (referent is null || referent.ReferenceMutable is not null)
				return null;

			return new StorageType(referent.Element, Item: referent, ReferenceMutable: borrow.Mutable);
		}

		if (value is StructureValueFact initializer)
		{
			var structure = initializer.Type.Structure!;
			var initialized = new HashSet<string>(StringComparer.Ordinal);
			foreach (var member in initializer.Members.Items)
			{
				var field = structure.Fields.Items.FirstOrDefault(candidate => candidate.Name == member.Name);
				if (field is null || !initialized.Add(member.Name)
					|| ValueType(query, member.Value, names, binaries, access) != field.Type)
					return null;
			}

			return initialized.Count == structure.Fields.Items.Count ? initializer.Type : null;
		}

		if (value is MemberFact memberRead)
		{
			if (MemberOwner(ValueType(query, memberRead.Receiver, names, binaries, access))?.Structure is not { } owner)
				return null;

			var field = owner.Fields.Items.FirstOrDefault(candidate => candidate.Name == memberRead.Name);
			return field?.Type;
		}

		if (value is ArrayFact array)
		{
			StorageType? elementType = null;
			foreach (var element in array.Elements.Items)
			{
				var actual = ValueType(query, element, names, binaries, access);
				if (actual is null || (elementType is not null && actual != elementType))
					return null;

				elementType = actual;
			}

			return elementType is null ? null : CreateArrayType(elementType, array.Elements.Items.Count);
		}

		if (value is ReplicationFact replication)
		{
			var element = ValueType(query, replication.Value, names, binaries, access);
			return element is null ? null : CreateArrayType(element, replication.Count);
		}

		if (value is IndexFact projection)
		{
			if (ValueType(query, projection.Receiver, names, binaries, access) is not { Length: not null, Item: { } item }
				|| ValueType(query, projection.Index, names, binaries, access) != new StorageType("int"))
				return null;

			return item;
		}

		if (value is CallFact call)
		{
			for (var index = 0; index < call.Arguments.Items.Count; index++)
			{
				var actual = ValueType(query, call.Arguments.Items[index], names, binaries, access);
				if (actual != call.ArgumentTypes.Items[index])
					return null;
			}

			return call.ReturnType;
		}

		if (value is BinaryFact binary)
		{
			var left = ValueType(query, binary.Left, names, binaries, access);
			var right = ValueType(query, binary.Right, names, binaries, access);
			return left is not null && left == right ? BindOperation(binary.Index, binary.Operator, left, binaries) : null;
		}

		return value switch
		{
			IntegerFact integer when integer.Value <= int.MaxValue
				&& ReferenceEquals(TypeSymbol.IntegerLiteralType(integer.Value, integer.LiteralType), TypeSymbol.Int) => new StorageType("int"),
			BooleanFact => new StorageType("bool"),
			IdentifierFact identifier => names.GetValueOrDefault(identifier.Name),
			_ => null
		};
	}

	/// <summary>
	/// Ordinary member lookup unwraps exactly one safe reference. Indexing
	/// does not use this rule and continues to require an array receiver.
	/// </summary>
	private static StorageType? MemberOwner(StorageType? receiver)
	{
		return receiver?.ReferenceMutable is not null ? receiver.Item : receiver;
	}

	/// <summary>
	/// Computes the canonical operation on temporary syntax and retains only
	/// its immutable primitive facts. No syntax or mutable symbol is cached.
	/// </summary>
	private static StorageType? BindOperation(int index, string spelling, StorageType storage, List<BinaryBinding> binaries)
	{
		if (!storage.IsPrimitive)
			return null;

		var type = TypeSymbol.FromName(storage.Element)!;
		var operand = new IdentifierExpressionSyntax(default, "operand");
		var syntax = new BinaryExpressionSyntax(default, operand, spelling, operand);
		var bound = BinaryExpressionBinder.BindScalarBuiltin(syntax, type);
		if (bound is not { IsSuccess: true, IsUserDefined: false, UseUnsignedIntegerSemantics: false,
			HasIntegerEdgeGuards: false, LeftConversion.IsIdentity: true, RightConversion.IsIdentity: true,
			OperationType: { } operation, ResultType: { } result } || !IsScalar(operation) || !IsScalar(result))
			return null;

		binaries.Add(new BinaryBinding(index, storage.Element, operation.Name, result.Name, bound.BuiltinOperatorKind));
		return new StorageType(result.Name);
	}

	private sealed record BodyInput(StorageType ReturnType, Sequence<ParameterFact> Parameters, BlockFact Body, Sequence<CallFact> Calls);
	private sealed record ParameterFact(string Name, StorageType Type);
	private abstract record StatementFact;
	private sealed record LocalFact(int Index, string Name, StorageType? DeclaredType, ValueFact? Value, bool Occupied, bool Mutable, bool ExplicitVal, bool? ReferenceInference) : StatementFact;
	private sealed record BlockFact(Sequence<StatementFact> Statements) : StatementFact;
	private sealed record IfFact(ValueFact Condition, BlockFact Then, BlockFact? Else) : StatementFact;
	private sealed record WhileFact(ValueFact Condition, BlockFact Body) : StatementFact;
	private sealed record ForFact(LocalFact Initializer, ValueFact Condition, AssignmentFact Increment, BlockFact Body) : StatementFact;
	private sealed record LoopExitFact : StatementFact;
	private sealed record AssignmentFact(ValueFact Target, ValueFact Value, int Index) : StatementFact;
	private readonly record struct LocalAccess(bool Slot, bool Projection);
	private sealed record ReturnFact(ValueFact? Value) : StatementFact;
	private sealed record CallStatementFact(CallFact Call) : StatementFact;
	private abstract record ValueFact;
	private sealed record IntegerFact(ulong Value, string? LiteralType) : ValueFact;
	private sealed record BooleanFact(bool Value) : ValueFact;
	private sealed record IdentifierFact(string Name) : ValueFact;
	private sealed record BorrowFact(ValueFact Source, bool Mutable) : ValueFact;
	private sealed record BinaryFact(int Index, string Operator, ValueFact Left, ValueFact Right) : ValueFact;
	private sealed record StructureValueFact(StorageType Type, Sequence<InitializerFact> Members) : ValueFact;
	private sealed record InitializerFact(string Name, ValueFact Value);
	private sealed record MemberFact(ValueFact Receiver, string Name) : ValueFact;
	private sealed record ArrayFact(Sequence<ValueFact> Elements) : ValueFact;
	private sealed record ReplicationFact(ValueFact Value, int Count) : ValueFact;
	private sealed record IndexFact(ValueFact Receiver, ValueFact Index) : ValueFact;
	private sealed record CallFact(int Index, string Target, string FilePath, StorageType ReturnType, Sequence<ValueFact> Arguments,
		Sequence<StorageType> ArgumentTypes, Sequence<BoundDefaultArgument> Defaults) : ValueFact;
	private sealed record BindingPlan(Sequence<LocalBinding> Locals, Sequence<BinaryBinding> Binaries, Sequence<CallFact> Calls);

	/// <summary>
	/// Current-revision remapping data, never included in a query key or result.
	/// </summary>
	private sealed class CallCapture(SymbolTable scope)
	{
		public SymbolTable Scope { get; } = scope;
		public Dictionary<string, StorageType> Names { get; set; } = new(StringComparer.Ordinal);
		public List<(CallExpressionSyntax Syntax, FunctionSymbol Target)> Targets { get; } = [];
		public List<CallFact> Facts { get; } = [];
		public Dictionary<StructureFact, StructTypeSymbol> Structures { get; } = [];

		internal TypeSymbol Restore(StorageType storage)
		{
			if (storage.ReferenceMutable is { } mutable)
				return new PointerTypeSymbol(Restore(storage.Item!), mutable);

			if (storage.Length is { } size)
				return new ArrayTypeSymbol(Restore(storage.Item!), size);

			return storage.Structure is { } structure ? Structures[structure] : TypeSymbol.FromName(storage.Element)!;
		}
	}
	private sealed record BinaryBinding(int Index, string OperandType, string OperationType, string ResultType, BuiltinBinaryOperatorKind Kind, StorageType? ReferenceTarget = null);
	private sealed record LocalBinding(int Index, StorageType Type);

	/// <summary>
	/// Immutable storage identity for the admitted primitive and fixed-array
	/// domain. Compound symbols are recreated for the current revision.
	/// </summary>
	private sealed record StructureFact(string Name, string FilePath, bool Sequential, Sequence<FieldFact> Fields);
	private sealed record FieldFact(string Name, StorageType Type, Visibility Visibility);

	/// <summary>
	/// Immutable, recursively finite storage description. Array items and
	/// nominal fields preserve their own identities through every projection.
	/// </summary>
	private sealed record StorageType(string Element, int? Length = null, StructureFact? Structure = null, StorageType? Item = null, bool? ReferenceMutable = null)
	{
		internal bool IsPrimitive => Length is null && Structure is null && ReferenceMutable is null;
	}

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
