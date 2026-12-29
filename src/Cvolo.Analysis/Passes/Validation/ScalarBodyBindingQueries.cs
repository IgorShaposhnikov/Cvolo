using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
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
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Captures the finite body domain whose ordinary Binder outputs can be
/// completely remapped. On misses the ordinary validator alone determines
/// semantics; on hits the immutable local, binary and call facts are replayed.
/// Published plans contain only declaration-bound value facts and relative warning offsets;
/// current symbols, types, defaults and absolute source spans are restored or remapped by
/// <see cref="TryReplay"/> before publication. Unsupported bodies and unrepresentable
/// diagnostics stay with ordinary validation.
/// </summary>
internal static class ScalarBodyBindingQueries
{
	private const long StorageSaturationBytes = 1_048_577;
	private const int MaxAdmittedArrayBytes = 1_048_576;

	private static readonly QueryDefinition<SourceBodyIdentity, BindingPlan?> Bind =
		new("body.bind.scalar", Evaluate, revisionIndependent: true);

	/// <summary>
	/// Creates the query input key holding the captured body inputs for one source body.
	/// </summary>
	private static QueryInput<BodyInput?> Input(SourceBodyIdentity identity)
	{
		return new QueryInput<BodyInput?>("body.bind.scalar-inputs", identity);
	}

	/// <summary>
	/// Exact source is required only by results that contain source-relative diagnostics.
	/// A warning-free plan does not depend on trivia or absolute source offsets.
	/// </summary>
	private static QueryInput<string?> DiagnosticSource(SourceBodyIdentity identity)
	{
		return new QueryInput<string?>("body.bind.diagnostic-source", identity);
	}

	/// <summary>
	/// Recognizes the actual versioned input in a binding consumer's ledger,
	/// including absence when the current body is not admitted.
	/// </summary>
	internal static bool IsPlanInput(object key)
	{
		return key is QueryInput<BodyInput?> { Name: "body.bind.scalar-inputs" };
	}

	/// <summary>
	/// Captures, replays, or publishes a scalar body binding plan while falling back to the ordinary validator.
	/// </summary>
	/// <param name="context">
	/// The active binding context whose semantic outputs are read and published.
	/// </param>
	/// <param name="function">
	/// The function declaration whose body is being bound.
	/// </param>
	/// <param name="scope">
	/// The function-local symbol scope used to capture names.
	/// </param>
	/// <param name="bindOrdinary">
	/// Runs the ordinary statement validator when no reusable plan is available.
	/// </param>
	/// <param name="mode">
	/// On return, identifies whether ordinary binding, replay, or publication produced the body facts.
	/// </param>
	internal static bool TryBind(
		BindingContext context,
		FunctionDeclarationSyntax function,
		SymbolTable scope,
		Action bindOrdinary,
		out BodyBindingMode mode)
	{
		mode = BodyBindingMode.Ordinary;
		context.HirAggregateInputs.Remove(function);
		var identity = SourceBodyIdentity.TryGet(context, function);
		if (identity is null)
			return false;

		if (function.Body is not { } body)
			return false;

		var binaries = new List<BinaryExpressionSyntax>();
		var declarations = new List<VariableDeclarationSyntax>();
		var calls = new CallCapture(scope);
		var input = Capture(context, function, scope, binaries, declarations, calls);

		// A body may share a syntax node with a previous binding operation.
		// Never overwrite an existing output or append defaults a second time.
		var slots = input is null ? null : BodyOutputSlots.TryCapture(context, body, declarations, binaries, calls);
		if (slots is null)
		{
			input = null;
		}

		context.SemanticQueries.SetBindingInput(Input(identity), input);

		if (input is null)
		{
			// Falling back is an actual read of the unavailable plan, not
			// a successful body computation. Preserve that negative dependency.
			context.SemanticQueries.ObserveBindingInput(Input(identity), input);

			return false;
		}

		var file = context.FileContexts[context.CurrentUnit!];
		var span = body.Span;
		string? source = null;

		if (span.Start >= 0 && span.Length >= 0 && span.End <= file.Source.Length)
		{
			source = file.Source.Substring(span.Start, span.Length);
		}

		context.SemanticQueries.SetBindingInput(DiagnosticSource(identity), source);

		if (context.SemanticQueries.TryGetPreparedResult(Bind, identity, out var outcome))
		{
			if (outcome.Status != QueryResultStatus.Success || outcome.Value is not { } reused)
				return false;

			if (!TryReplay(context, reused, declarations, binaries, calls, file, span.Start))
			{
				// A validated query still requires a complete mapping into the
				// current Binder. Reject the plan without mutating its output
				// slots, then let ordinary validation own the body.
				context.SemanticQueries.SetBindingInput(Input(identity), (BodyInput?)null);
				context.SemanticQueries.ObserveBindingInput(Input(identity), (BodyInput?)null);

				return false;
			}

			mode = BodyBindingMode.ReplayedPlan;
			PublishAggregateInputs(context, function, input, reused, calls);

			return true;
		}

		// Run the existing validator, outside the query evaluation gate. Capture
		// its actual reads and only transfer a fully representable result.
		var before = OutputInventory.Capture(context);
		var diagnosticCount = context.Diagnostics.Diagnostics.Count;
		using var reads = context.SemanticQueries.BeginReadCapture();
		bindOrdinary();
		var warnings = CaptureWarnings(context, file, span, source, diagnosticCount);
		var knownStructures = calls.Structures.Count;
		BindingPlan? result = null;

		if (warnings is not null && before.Matches(context, declarations.Count, binaries.Count, calls.Targets.Count))
		{
			if (slots!.Matches(context))
			{
				result = CaptureResult(context, declarations, binaries, calls, warnings);
			}
		}

		// Output-only nominal types cannot be restored from the input capture
		// on a hit. Require every referenced nominal identity to be mapped
		// before ordinary binding, rather than assuming the old map survives.
		if (result is not null)
		{
			if (calls.Structures.Count != knownStructures)
			{
				result = null;
			}
			else if (context.Diagnostics.Diagnostics.Count != diagnosticCount + warnings!.Items.Count)
			{
				result = null;
			}
		}

		if (result is not null && result.Warnings.Items.Count > 0)
		{
			context.SemanticQueries.ObserveBindingInput(DiagnosticSource(identity), source);
		}

		var dependencies = reads.Complete();
		var status = result is null ? QueryResultStatus.Unsupported : QueryResultStatus.Success;
		var published = context.SemanticQueries.GetPreparedResult(Bind, identity, result, status, dependencies);
		if (published.Status == QueryResultStatus.Success && published.Value is { } completed)
		{
			mode = BodyBindingMode.PublishedPlan;
			PublishAggregateInputs(context, function, input, completed, calls);
		}

		return true;
	}

	/// <summary>
	/// Reattaches only the exact completed facts produced by ordinary binding.
	/// Resolve all current types, descriptors and defaults before publication.
	/// </summary>
	private static bool TryReplay(BindingContext context, BindingPlan result, List<VariableDeclarationSyntax> declarations,
		List<BinaryExpressionSyntax> binaries, CallCapture calls, CompilationContext file, int bodyStart)
	{
		var localIndexesMatch = result.Locals.Items
			.Select(local => local.Index)
			.SequenceEqual(Enumerable.Range(0, declarations.Count));
		if (!localIndexesMatch)
			return false;

		var binaryIndexesMatch = result.Binaries.Items
			.Select(operation => operation.Index)
			.SequenceEqual(Enumerable.Range(0, binaries.Count));
		if (!binaryIndexesMatch)
			return false;

		if (!result.Calls.Items.SequenceEqual(calls.Facts) || calls.Targets.Count != calls.Facts.Count)
			return false;

		if (result.Locals.Items.Any(local => !calls.CanRestore(local.Type)))
			return false;

		foreach (var operation in result.Binaries.Items)
		{
			if (!calls.CanRestore(operation.Left) || !calls.CanRestore(operation.Right))
				return false;

			if (!calls.CanRestore(operation.Operation) || !calls.CanRestore(operation.Result))
				return false;

			if (!CanRestoreConversion(calls, operation.LeftConversion) || !CanRestoreConversion(calls, operation.RightConversion))
				return false;
		}

		var locals = result.Locals.Items
			.Select(local => (Syntax: declarations[local.Index], Type: calls.Restore(local.Type)))
			.ToArray();
		var operations = result.Binaries.Items
			.Select(operation => RestoreBinaryBinding(operation, binaries, calls))
			.ToArray();
		var invocations = result.Calls.Items
			.Select(operation => RestoreInvocation(operation, calls))
			.ToArray();

		foreach (var local in locals)
		{
			StatementValidator.PublishLocal(context, local.Syntax, local.Type);
		}

		foreach (var operation in operations)
		{
			context.FactsWriter.BinaryExpressions[operation.Syntax] = operation;
		}

		foreach (var invocation in invocations)
		{
			context.PublishSelectedCall(
				invocation.Syntax,
				invocation.Target,
				invocation.Defaults,
				invocation.Expressions,
				invocation.ArgumentTypes);
		}

		foreach (var warning in result.Warnings.Items)
		{
			context.Diagnostics.ReportWarning(
				file,
				new TextSpan(bodyStart + warning.Offset, warning.Length),
				warning.Message,
				warning.Id);
		}

		return true;
	}

	/// <summary>
	/// Restores one completed binary binding into current revision syntax and type identities.
	/// </summary>
	private static ResolvedBinaryExpression RestoreBinaryBinding(
		BinaryBinding operation,
		List<BinaryExpressionSyntax> binaries,
		CallCapture calls)
	{
		var syntax = binaries[operation.Index];

		return new ResolvedBinaryExpression(
			syntax,
			BinaryBindingState.Success,
			calls.Restore(operation.Left),
			calls.Restore(operation.Right),
			RestoreConversion(calls, operation.LeftConversion),
			RestoreConversion(calls, operation.RightConversion),
			calls.Restore(operation.Operation),
			calls.Restore(operation.Result),
			operation.Kind);
	}

	/// <summary>
	/// Restores one completed call invocation into current revision syntax, defaults, and types.
	/// </summary>
	private static RestoredInvocation RestoreInvocation(CallFact operation, CallCapture calls)
	{
		var (syntax, target) = calls.Targets[operation.Index];
		var defaults = operation.Defaults.Items
			.Select(argument => argument.CreateExpression(syntax.ArgumentListSpan))
			.ToArray();
		var argumentTypes = operation.ArgumentTypes.Items
			.Select(calls.Restore)
			.ToArray();

		return new RestoredInvocation(
			syntax,
			target,
			operation.Defaults.Items,
			defaults,
			argumentTypes);
	}

	/// <summary>
	/// Returns whether every type referenced by a conversion fact can be restored in this revision.
	/// </summary>
	private static bool CanRestoreConversion(CallCapture calls, ConversionFact conversion)
	{
		if (!calls.CanRestore(conversion.Source))
			return false;

		if (!calls.CanRestore(conversion.Value))
			return false;

		return calls.CanRestore(conversion.Target);
	}

	/// <summary>
	/// Retains only completed warnings owned by this exact source body. Errors,
	/// cross-file diagnostics and spans outside the body require ordinary binding.
	/// </summary>
	private static Sequence<WarningFact>? CaptureWarnings(BindingContext context, CompilationContext file, TextSpan bodySpan, string? source, int first)
	{
		var diagnostics = context.Diagnostics.Diagnostics;
		if (diagnostics.Count < first)
			return null;

		var warnings = new List<WarningFact>();

		for (var index = first; index < diagnostics.Count; index++)
		{
			var diagnostic = diagnostics[index];

			if (source is null)
				return null;

			if (diagnostic.Severity != DiagnosticSeverity.Warning)
				return null;

			if (!ReferenceEquals(diagnostic.Context, file))
				return null;

			if (diagnostic.Span.Start < bodySpan.Start || diagnostic.Span.Length < 0)
				return null;

			if (diagnostic.Span.End > bodySpan.End)
				return null;

			warnings.Add(new WarningFact(
				diagnostic.Span.Start - bodySpan.Start,
				diagnostic.Span.Length,
				diagnostic.Message,
				diagnostic.Id));
		}

		return new Sequence<WarningFact>(warnings);
	}

	/// <summary>
	/// Restores one completed numeric or reference conversion into current revision types.
	/// </summary>
	private static BinaryOperandConversion RestoreConversion(CallCapture calls, ConversionFact conversion)
	{
		return new BinaryOperandConversion(
			calls.Restore(conversion.Source),
			calls.Restore(conversion.Value),
			calls.Restore(conversion.Target),
			conversion.Dereference,
			conversion.NumericKind);
	}

	/// <summary>
	/// Serializes the actual current-revision Binder outputs, not a prediction
	/// of what the validator would have produced. Reject unrepresented facts.
	/// </summary>
	private static BindingPlan? CaptureResult(BindingContext context, List<VariableDeclarationSyntax> declarations,
		List<BinaryExpressionSyntax> binaries, CallCapture calls, Sequence<WarningFact> warnings)
	{
		var locals = new List<LocalBinding>();

		for (var index = 0; index < declarations.Count; index++)
		{
			var declaration = declarations[index];
			if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
				return null;

			if (symbol.Name != declaration.Name || symbol.IsMutable != declaration.IsMutable)
				return null;

			if (symbol.IsExplicitVal != declaration.IsExplicitVal || symbol.IsInitialized != (declaration.Initializer is not null))
				return null;

			if (symbol.Origin != OriginKind.Local || symbol.IsMoved || symbol.IsGlobal || symbol.IsHeapAllocated || symbol.IsRawPointer)
				return null;

			if (symbol.ProtocolProofs.Count != 0 || symbol.ProtocolWitnesses.Count != 0)
				return null;

			var type = CaptureBoundType(context, symbol.Type, calls);
			if (type is null)
				return null;

			locals.Add(new LocalBinding(index, type));
		}

		var operations = new List<BinaryBinding>();

		for (var index = 0; index < binaries.Count; index++)
		{
			if (!context.Facts.BinaryExpressions.TryGetValue(binaries[index], out var operation))
				return null;

			if (!operation.IsSuccess || operation.IsUserDefined || operation.UseUnsignedIntegerSemantics)
				return null;

			if (operation.HasIntegerEdgeGuards || operation.ErrorKind != BinaryBindingErrorKind.None)
				return null;

			var left = CaptureBoundType(context, operation.LeftType, calls);
			var right = CaptureBoundType(context, operation.RightType, calls);
			var operationType = CaptureBoundType(context, operation.OperationType, calls);
			var resultType = CaptureBoundType(context, operation.ResultType, calls);
			var leftConversion = CaptureConversion(context, operation.LeftConversion, calls);
			var rightConversion = CaptureConversion(context, operation.RightConversion, calls);

			if (left is null || right is null)
				return null;

			if (operationType is null || resultType is null)
				return null;

			if (leftConversion is null || rightConversion is null)
				return null;

			operations.Add(new BinaryBinding(
				index,
				left,
				right,
				operationType,
				resultType,
				leftConversion,
				rightConversion,
				operation.BuiltinOperatorKind));
		}

		foreach (var fact in calls.Facts)
		{
			var (syntax, target) = calls.Targets[fact.Index];
			var effectiveArguments = context.GetEffectiveCallArguments(syntax);

			if (!context.Facts.Calls.TryGetValue(syntax, out var bound))
				return null;

			if (!ReferenceEquals(bound, target))
				return null;

			if (syntax.Arguments.Count != syntax.WrittenArgumentCount)
				return null;

			if (effectiveArguments.Count != syntax.WrittenArgumentCount + fact.Defaults.Items.Count)
				return null;

			if (!context.GetSelectedCallDefaults(syntax).SequenceEqual(fact.Defaults.Items))
				return null;

			for (var index = 0; index < fact.Defaults.Items.Count; index++)
			{
				var expected = fact.Defaults.Items[index].CreateExpression(syntax.ArgumentListSpan);
				var actual = effectiveArguments[syntax.WrittenArgumentCount + index];
				if (!SameDefault(expected, actual))
					return null;
			}
		}

		return new BindingPlan(
			new Sequence<LocalBinding>(locals),
			new Sequence<BinaryBinding>(operations),
			new Sequence<CallFact>(calls.Facts),
			warnings);
	}

	/// <summary>
	/// Remaps the checked finite plan's aggregate input slots to the current
	/// universe only after ordinary publication or successful replay. The
	/// reusable query itself never contains syntax or current type identities.
	/// </summary>
	private static void PublishAggregateInputs(BindingContext context, FunctionDeclarationSyntax function, BodyInput input, BindingPlan plan, CallCapture calls)
	{
		if (!calls.AggregatesComplete)
			return;

		var shapes = ImmutableDictionary.CreateBuilder<TypeIdentity, HirStorageShape>();
		var expressions = ImmutableDictionary.CreateBuilder<ExpressionSyntax, HirAggregateFact>(ReferenceEqualityComparer.Instance);

		foreach (var parameter in input.Parameters.Items)
		{
			if (!CaptureShape(parameter.Type))
				return;
		}

		foreach (var local in plan.Locals.Items)
		{
			if (!CaptureShape(local.Type))
				return;
		}

		foreach (var call in plan.Calls.Items)
		{
			foreach (var argument in call.ArgumentTypes.Items)
			{
				if (!CaptureShape(argument))
					return;
			}
		}

		foreach (var (syntax, fact) in calls.Aggregates)
		{
			if (!CaptureShape(fact.Type))
				return;

			expressions.Add(
				syntax,
				new HirAggregateFact(calls.Restore(fact.Type).Identity, fact.FieldOrdinals));
		}

		if (shapes.Count != 0 || expressions.Count != 0)
		{
			context.HirAggregateInputs[function] = new HirAggregateBindings(shapes.ToImmutable(), expressions.ToImmutable());
		}

		// <summary>
		// Captures one storage shape into the aggregate tables and rejects unsupported recursion.
		// </summary>
		bool CaptureShape(StorageType storage)
		{
			if (!calls.CanRestore(storage))
				return false;

			var restored = calls.Restore(storage);
			var type = restored.Identity;
			if (shapes.ContainsKey(type) || storage.IsPrimitive)
				return true;

			if (storage.ReferenceMutable is { } mutable && storage.Item is { } referent)
			{
				if (!CaptureShape(referent))
					return false;

				shapes.Add(type, new HirReferenceShape(type, calls.Restore(referent).Identity, mutable));

				return true;
			}

			if (storage.Length is { } extent && storage.Item is { } item)
			{
				if (!CaptureShape(item))
					return false;

				shapes.Add(type, new HirArrayShape(type, calls.Restore(item).Identity, extent));

				return true;
			}

			if (storage.Structure is not { } structure)
				return false;

			var fields = ImmutableArray.CreateBuilder<HirStorageField>();

			foreach (var field in structure.Fields.Items)
			{
				if (!CaptureShape(field.Type))
					return false;

				fields.Add(new HirStorageField(field.Name, calls.Restore(field.Type).Identity));
			}

			shapes.Add(type, new HirStructShape(type, fields.ToImmutable())
			{
				IsSequentialLayout = restored is StructTypeSymbol { IsSequentialLayout: true }
			});

			return true;
		}
	}

	/// <summary>
	/// Returns whether two default expressions represent the same literal value and literal type.
	/// </summary>
	private static bool SameDefault(ExpressionSyntax expected, ExpressionSyntax actual)
	{
		return (expected, actual) switch
		{
			(IntegerLiteralExpressionSyntax left, IntegerLiteralExpressionSyntax right) =>
				left.Value == right.Value && left.LiteralType == right.LiteralType,
			(BooleanLiteralExpressionSyntax left, BooleanLiteralExpressionSyntax right) => left.Value == right.Value,
			_ => false
		};
	}

	/// <summary>
	/// Captures a semantic type as finite storage, wrapping pointer referents as reference storage.
	/// </summary>
	private static StorageType? CaptureBoundType(BindingContext context, TypeSymbol? type, CallCapture calls)
	{
		if (type is PointerTypeSymbol reference)
		{
			var referent = CaptureStorage(context, reference.ReferencedType, calls, []);

			return referent is null
				? null
				: new StorageType(referent.Element, Item: referent, ReferenceMutable: reference.IsMutable);
		}

		return type is null ? null : CaptureStorage(context, type, calls, []);
	}

	/// <summary>
	/// Captures one operand conversion fact into finite storage types for the current revision.
	/// </summary>
	private static ConversionFact? CaptureConversion(BindingContext context, BinaryOperandConversion? conversion, CallCapture calls)
	{
		if (conversion is null)
			return null;

		var source = CaptureBoundType(context, conversion.SourceType, calls);
		var value = CaptureBoundType(context, conversion.ValueType, calls);
		var target = CaptureBoundType(context, conversion.TargetType, calls);

		if (source is null || value is null)
			return null;

		if (target is null)
			return null;

		return new ConversionFact(
			source,
			value,
			target,
			conversion.Dereference,
			conversion.NumericKind);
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

		var resolvedReturn = context.ResolveType(function.ReturnType);
		var returnType = ReferenceEquals(resolvedReturn, TypeSymbol.Void)
			? new StorageType(TypeSymbol.Void.Name)
			: CaptureBoundType(context, resolvedReturn, calls);
		if (returnType is null)
			return null;

		var parameters = new List<ParameterFact>();

		foreach (var parameter in function.Parameters)
		{
			if (scope.Lookup(parameter.Name) is not VariableSymbol { Origin: OriginKind.Parameter } symbol)
				return null;

			if (!symbol.Type.Equals(context.ResolveType(parameter.Type)))
				return null;

			if (symbol.ProtocolProofs.Count != 0 || symbol.ProtocolWitnesses.Count != 0)
				return null;

			var type = CaptureBoundType(context, symbol.Type, calls);
			if (type is null || !calls.Names.TryAdd(parameter.Name, type))
				return null;

			parameters.Add(new ParameterFact(parameter.Name, type));
		}

		if (function.Body is not { } functionBody)
			return null;

		var body = CaptureBlock(context, functionBody, scope, binaries, declarations, calls);

		return body is null
			? null
			: new BodyInput(
				returnType,
				new Sequence<ParameterFact>(parameters),
				body,
				new Sequence<CallFact>(calls.Facts),
				context.LegacyVisibility);
	}

	/// <summary>
	/// Captures block structure separately from lexical evaluation. The declaration
	/// ordinal addresses only the current traversal's syntax table.
	/// </summary>
	private static BlockFact? CaptureBlock(BindingContext context, BlockStatementSyntax block, SymbolTable scope,
		List<BinaryExpressionSyntax> binaries, List<VariableDeclarationSyntax> declarations, CallCapture calls)
	{
		// Invocation slots have selected types supplied by the registration,
		// not ordinary declaration initializers. The full binder owns them.
		if (block.DeferredAction is { Stack: not null, Captures.Count: > 0 })
			return null;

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

	/// <summary>
	/// Captures one finite statement shape, rejecting statements outside the admitted scalar subset.
	/// </summary>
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
					if (statementReturn.Expression is null)
						return new ReturnFact(null);

					var value = CaptureValue(context, statementReturn.Expression, binaries, calls);

					return value is null ? null : new ReturnFact(value);
				}

			case BlockStatementSyntax block:
				return CaptureBlock(context, block, scope, binaries, declarations, calls);

			case IfStatementSyntax { ThenStatement: BlockStatementSyntax thenBlock } conditional:
				{
					var condition = CaptureValue(context, conditional.Condition, binaries, calls);
					var then = CaptureBlock(context, thenBlock, scope, binaries, declarations, calls);
					var otherwise = conditional.ElseClause is null
						? null
						: CaptureBlock(context, conditional.ElseClause.Body, scope, binaries, declarations, calls);

					if (condition is null || then is null)
						return null;

					if (conditional.ElseClause is not null && otherwise is null)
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

						if (initializer is null || condition is null)
							return null;

						if (step is null || block is null)
							return null;

						return new ForFact(initializer, condition, step, block);
					}
					finally
					{
						calls.Names = parentNames;
					}
				}

			case BreakStatementSyntax { TargetLabel: null }:
				return new LoopExitFact(SyntaxKind.BreakStatement);

			case ContinueStatementSyntax { Label: null }:
				return new LoopExitFact(SyntaxKind.ContinueStatement);

			default:
				return null;
		}
	}

	/// <summary>
	/// Captures one local declaration and its finite initializer value for replay.
	/// </summary>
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
			? null
			: ResolveStorage(context, declaration.Type, calls);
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
		var actual = ProbeType(value, calls.Names);
		var localType = ResolveLocalType(declared, referenceInference, value, actual);
		if (localType is not null)
		{
			calls.Names.TryAdd(declaration.Name, localType);
		}

		var index = declarations.Count;
		declarations.Add(declaration);

		return new LocalFact(
			index,
			declaration.Name,
			declared,
			value,
			scope.Lookup(declaration.Name) is not null,
			declaration.IsMutable,
			declaration.IsExplicitVal,
			referenceInference);
	}

	/// <summary>
	/// Captures one simple assignment with a finite value and identifier or member target.
	/// </summary>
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

	/// <summary>
	/// Resolves a primitive type spelling when the current compilation binds it to the canonical type.
	/// </summary>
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

			return referent is null
				? null
				: new StorageType(referent.Element, Item: referent, ReferenceMutable: reference.IsMutable);
		}

		return type is null ? null : CaptureStorage(context, type, calls, []);
	}

	/// <summary>
	/// Captures a semantic type as finite storage, rejecting recursive or unsupported structures.
	/// </summary>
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

			if (type is not StructTypeSymbol { IsLayoutComplete: true } structure)
				return null;

			if (structure.IsCanonicalFormatter || structure.RequiresProducerLayout || structure.ProjectOpenFields is not null)
				return null;

			if (structure.EmbeddedType is not null || structure.HasDestructor || OwnershipTypeFacts.NeedsDestruction(structure, context))
				return null;

			if (structure.Name.Contains('<') || context.GenericStructTemplates.ContainsKey(structure.Name))
				return null;

			if (context.HasInvalidAggregateMembers(structure.Name, isUnion: false))
				return null;

			if (!context.SymbolUnits.TryGetValue(structure.Name, out var unit))
				return null;

			if (!context.StructTypes.TryGetValue(structure.Name, out var registered) || !ReferenceEquals(registered, structure))
				return null;

			var fields = new List<FieldFact>();
			var names = new HashSet<string>(StringComparer.Ordinal);

			foreach (var field in structure.Fields)
			{
				if (field.IsCycleCut || !names.Add(field.Name))
					return null;

				if (!VisibilityChecker.IsAccessible(field.Visibility, context.CurrentUnit, unit, context.LegacyVisibility))
					return null;

				var child = CaptureStorage(context, field.Type, calls, active);
				if (child is null)
					return null;

				fields.Add(new FieldFact(field.Name, child, field.Visibility));
			}

			var fact = new StructureFact(
				structure.Name,
				unit.Context.FilePath,
				structure.IsSequentialLayout,
				new Sequence<FieldFact>(fields));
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
		if (type.Length is { } length)
			return Math.Min(StorageSaturationBytes, StorageBytes(type.Item!) * length);

		if (type.Structure is not { } structure)
		{
			if (string.Equals(type.Element, TypeSymbol.Bool.Name, StringComparison.Ordinal))
				return 1;

			if (string.Equals(type.Element, TypeSymbol.Int.Name, StringComparison.Ordinal))
				return 4;

			return StorageSaturationBytes;
		}

		long size = 0;

		foreach (var field in structure.Fields.Items)
		{
			size += StorageBytes(field.Type);

			if (size >= StorageSaturationBytes)
				return StorageSaturationBytes;
		}

		return size;
	}

	/// <summary>
	/// Creates a fixed array storage type when its item and size stay within the admitted limits.
	/// </summary>
	private static StorageType? CreateArrayType(StorageType item, int length)
	{
		if (item.ReferenceMutable is not null || length <= 0 || StorageBytes(item) * length > MaxAdmittedArrayBytes)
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

	/// <summary>
	/// Retains current syntax slots for aggregate facts already captured by
	/// the finite plan. They are not published on an unsupported or failed plan.
	/// </summary>
	private static ValueFact? CaptureValue(BindingContext context, ExpressionSyntax? expression, List<BinaryExpressionSyntax> binaries, CallCapture calls)
	{
		var fact = CaptureValueCore(context, expression, binaries, calls);

		if (expression is null)
			return fact;

		if (fact is not (StructureValueFact or MemberFact or ArrayFact or ReplicationFact or IndexFact))
			return fact;

		var type = ProbeType(fact, calls.Names);
		if (type is null || type.ReferenceMutable is not null)
		{
			calls.AggregatesComplete = false;

			return fact;
		}

		ImmutableArray<int> fields = [];

		if (fact is StructureValueFact initializer)
		{
			var names = initializer.Type.Structure!.Fields.Items
				.Select(field => field.Name)
				.ToList();
			fields = [.. initializer.Members.Items
				.Select(member => names.IndexOf(member.Name))];
		}
		else if (fact is MemberFact member)
		{
			var owner = MemberOwner(ProbeType(member.Receiver, calls.Names));
			if (owner?.Structure is not { } structure)
			{
				calls.AggregatesComplete = false;

				return fact;
			}

			var fieldNames = structure.Fields.Items
				.Select(field => field.Name)
				.ToList();
			fields = [fieldNames.IndexOf(member.Name)];
		}

		if (fields.Any(ordinal => ordinal < 0))
		{
			calls.AggregatesComplete = false;

			return fact;
		}

		if (!calls.Aggregates.TryAdd(expression, (type, fields)))
		{
			calls.AggregatesComplete = false;
		}

		return fact;
	}

	/// <summary>
	/// Captures one expression as a finite value fact, accepting only literals, names, and admitted operations.
	/// </summary>
	private static ValueFact? CaptureValueCore(BindingContext context, ExpressionSyntax? expression, List<BinaryExpressionSyntax> binaries, CallCapture calls)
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
			if (receiver is not (IdentifierFact or MemberFact or IndexFact))
				return null;

			if (MemberOwner(ProbeType(receiver, calls.Names))?.Structure is null)
				return null;

			// A dotted type or qualified global wins before ordinary member
			// lookup. Probe every prefix, including nested member receivers.
			var dotted = DottedName(memberAccess.Expression);
			if (dotted is not null)
			{
				if (context.ResolveType(dotted) is not null)
					return null;

				if (context.ExpandNamespaceAlias(context.CurrentUnit, dotted) != dotted)
					return null;

				if (context.ResolveQualifiedGlobal(dotted, memberAccess.MemberName, calls.Scope) is not null)
					return null;
			}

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
			if (replication.Count is not IntegerLiteralExpressionSyntax { Value: > 0 and <= int.MaxValue } count)
				return null;

			if (!ReferenceEquals(TypeSymbol.IntegerLiteralType(count.Value, count.LiteralType), TypeSymbol.Int))
				return null;

			var value = CaptureValue(context, replication.Value, binaries, calls);

			return value is null ? null : new ReplicationFact(value, (int)count.Value);
		}

		if (expression is IndexExpressionSyntax indexExpression)
		{
			var receiver = CaptureValue(context, indexExpression.Left, binaries, calls);
			var index = CaptureValue(context, indexExpression.Index, binaries, calls);
			if (index is null)
				return null;

			if (receiver is not (IdentifierFact or MemberFact or IndexFact))
				return null;

			return new IndexFact(receiver, index);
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
			if (context.FindOperatorOverload(binary.Operator, TypeSymbol.Int, TypeSymbol.Int) is not null)
				return null;

			if (context.FindOperatorOverload(binary.Operator, TypeSymbol.Bool, TypeSymbol.Bool) is not null)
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
			IdentifierExpressionSyntax identifier when calls.Names.ContainsKey(identifier.Name) => new IdentifierFact(identifier.Name),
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
		if (call.FunctionName.Contains('.'))
			return null;

		if (call.TypeArguments.Count != 0)
			return null;

		if (call.Arguments.Count != call.WrittenArgumentCount)
			return null;

		if (calls.Scope.Lookup("this") is VariableSymbol)
			return null;

		if (calls.Names.ContainsKey("this"))
			return null;

		if (calls.Names.ContainsKey(call.FunctionName))
			return null;

		if (context.Constructors.ContainsKey(call.FunctionName))
			return null;

		var resolvedGlobal = context.ResolveGlobalReference(call.FunctionName, calls.Scope, out var ambiguousGlobals);
		if (resolvedGlobal is not null)
			return null;

		if (ambiguousGlobals is not null)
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

			var type = ProbeType(fact, calls.Names);
			if (type is null)
				return null;

			if (!type.IsPrimitive && type.ReferenceMutable is null)
				return null;

			argumentTypes.Add(calls.Restore(type));
			argumentFacts.Add(type);
			arguments.Add(fact);
		}

		var resolver = new CallResolver(context, new OverloadResolver(context));
		var target = resolver.ResolveOrdinaryCall(call, argumentTypes, calls.Scope, out _, out _, out var ambiguous);
		if (ambiguous)
			return null;

		if (target is null || !IsSupportedCallTarget(context, target, argumentTypes.Count, statement))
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

		var callFact = new CallFact(
			calls.Targets.Count,
			target.Name,
			target.DeclaringUnit?.Context.FilePath ?? string.Empty,
			new StorageType(target.ReturnType.Name),
			new Sequence<ValueFact>(arguments),
			new Sequence<StorageType>(argumentFacts),
			new Sequence<BoundDefaultArgument>(defaults));
		calls.Targets.Add((call, target));
		calls.Facts.Add(callFact);

		return callFact;
	}

	/// <summary>
	/// Returns whether a resolved call target belongs to the supported safe free-function subset.
	/// </summary>
	private static bool IsSupportedCallTarget(
		BindingContext context,
		FunctionSymbol? target,
		int argumentCount,
		bool statement)
	{
		if (target is null)
			return false;

		if (target.DeclaringUnit is null)
			return false;

		if (target.CallableKind != CallableKind.Free)
			return false;

		if (target.DeclaredParameterStart != 0)
			return false;

		if (target.IsExtern || target.IsVariadic)
			return false;

		if (target.IsNativeAbi || target.IsUnsafeBody)
			return false;

		if (target.IntrinsicName is not null)
			return false;

		if (target.RequiresNoAliasPrecondition)
			return false;

		if (target.SafetyTier != SafetyTier.Safe)
			return false;

		if (!ReferenceEquals(context.Globals.Lookup(target.Name), target))
			return false;

		if (statement ? !ReferenceEquals(target.ReturnType, TypeSymbol.Void) : !IsScalar(target.ReturnType))
			return false;

		return target.IsApplicableWithDeclaredArgumentCount(argumentCount);
	}

	/// <summary>
	/// Evaluates the scalar body binding query from its captured input and prepared result.
	/// </summary>
	private static BindingPlan? Evaluate(QueryContext query, SourceBodyIdentity identity)
	{
		BodyEnvironmentInputs.Require(query);

		if (query.Read(Input(identity)) is null)
		{
			query.SetStatus(QueryResultStatus.Unsupported);

			return null;
		}

		return query.ReadPrepared<BindingPlan?>();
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
			if (value is not BorrowFact)
				return null;

			if (declared is not null && declared != actual)
				return null;

			if (referenceInference is { } requested && requested != actual.ReferenceMutable)
				return null;

			return actual;
		}

		if (referenceInference is not null)
			return null;

		if (value is BorrowFact)
			return null;

		if (declared?.ReferenceMutable is not null)
			return null;

		var type = declared ?? actual;
		if (type is null)
			return null;

		if (actual is not null && !(type == actual))
			return null;

		return type;
	}

	/// <summary>
	/// Uses the canonical literal typing rule. Identifiers must refer to
	/// already captured parameters or locals; global lookup and all recovery
	/// remain the responsibility of the ordinary binder.
	/// </summary>
	private static StorageType? ProbeType(ValueFact? value, Dictionary<string, StorageType> names)
	{
		if (value is BorrowFact borrow)
		{
			var referent = ProbeType(borrow.Source, names);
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
				if (field is null)
					return null;

				if (!initialized.Add(member.Name))
					return null;

				if (ProbeType(member.Value, names) != field.Type)
					return null;
			}

			return initialized.Count == structure.Fields.Items.Count ? initializer.Type : null;
		}

		if (value is MemberFact memberRead)
		{
			if (MemberOwner(ProbeType(memberRead.Receiver, names))?.Structure is not { } owner)
				return null;

			var field = owner.Fields.Items.FirstOrDefault(candidate => candidate.Name == memberRead.Name);

			return field?.Type;
		}

		if (value is ArrayFact array)
		{
			StorageType? elementType = null;

			foreach (var element in array.Elements.Items)
			{
				var actual = ProbeType(element, names);
				if (actual is null)
					return null;

				if (elementType is not null && actual != elementType)
					return null;

				elementType = actual;
			}

			return elementType is null ? null : CreateArrayType(elementType, array.Elements.Items.Count);
		}

		if (value is ReplicationFact replication)
		{
			var element = ProbeType(replication.Value, names);

			return element is null ? null : CreateArrayType(element, replication.Count);
		}

		if (value is IndexFact projection)
		{
			if (ProbeType(projection.Receiver, names) is not { Length: not null, Item: { } item })
				return null;

			if (ProbeType(projection.Index, names) != new StorageType("int"))
				return null;

			return item;
		}

		if (value is CallFact call)
		{
			for (var index = 0; index < call.Arguments.Items.Count; index++)
			{
				var actual = ProbeType(call.Arguments.Items[index], names);
				if (actual != call.ArgumentTypes.Items[index])
					return null;
			}

			return call.ReturnType;
		}

		if (value is BinaryFact binary)
		{
			var left = ProbeType(binary.Left, names);
			var right = ProbeType(binary.Right, names);

			return left is not null && left == right ? ProbeOperation(binary.Operator, left) : null;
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
	private static StorageType? ProbeOperation(string spelling, StorageType storage)
	{
		if (!storage.IsPrimitive)
			return null;

		var type = TypeSymbol.FromName(storage.Element)!;
		var operand = new IdentifierExpressionSyntax(default, "operand");
		var syntax = new BinaryExpressionSyntax(default, operand, spelling, operand);
		var bound = BinaryExpressionBinder.BindScalarBuiltin(syntax, type);
		if (bound is not
			{
				IsSuccess: true,
				IsUserDefined: false,
				UseUnsignedIntegerSemantics: false,
				HasIntegerEdgeGuards: false,
				LeftConversion.IsIdentity: true,
				RightConversion.IsIdentity: true,
				OperationType: { } operation,
				ResultType: { } result
			})
		{
			return null;
		}

		if (!IsScalar(operation) || !IsScalar(result))
			return null;

		return new StorageType(result.Name);
	}

	/// <summary>
	/// Tracks exact output slots owned by the current body, not just global
	/// registry counts. The capture is revision-local and linear in body size.
	/// A shared source node is acceptable only when it has one output slot.
	/// </summary>
	private sealed class BodyOutputSlots
	{
		private readonly HashSet<SyntaxNode> _nodes = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<VariableDeclarationSyntax> _locals = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<BinaryExpressionSyntax> _binaries = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<CallExpressionSyntax> _calls = new(ReferenceEqualityComparer.Instance);

		/// <summary>
		/// Captures and validates the exact output slots owned by one body.
		/// </summary>
		internal static BodyOutputSlots? TryCapture(BindingContext context, SyntaxNode body, List<VariableDeclarationSyntax> declarations,
			List<BinaryExpressionSyntax> binaries, CallCapture calls)
		{
			var slots = new BodyOutputSlots();
			slots._locals.UnionWith(declarations);
			slots._binaries.UnionWith(binaries);
			slots._calls.UnionWith(calls.Targets.Select(target => target.Syntax));

			if (slots._locals.Count != declarations.Count || slots._binaries.Count != binaries.Count)
				return null;

			if (slots._calls.Count != calls.Targets.Count)
				return null;

			var pending = new Stack<SyntaxNode>();
			pending.Push(body);

			while (pending.TryPop(out var node))
			{
				if (!slots._nodes.Add(node))
					continue;

				if (HasOtherOutput(context, node))
					return null;

				if (node is VariableDeclarationSyntax local && context.VariableSymbols.ContainsKey(local))
					return null;

				if (node is BinaryExpressionSyntax binary && context.Facts.BinaryExpressions.ContainsKey(binary))
					return null;

				if (node is CallExpressionSyntax call)
				{
					if (context.Facts.Calls.ContainsKey(call))
						return null;

					if (call.Arguments.Count != call.WrittenArgumentCount)
						return null;
				}

				foreach (var child in node.GetChildren())
				{
					pending.Push(child);
				}
			}

			if (!slots._locals.All(slots._nodes.Contains))
				return null;

			if (!slots._binaries.All(slots._nodes.Contains))
				return null;

			if (!slots._calls.All(slots._nodes.Contains))
				return null;

			return slots;
		}

		/// <summary>
		/// Checks the exact current-body key set. Existing entries were ruled
		/// out before demand; no unrelated body needs to be copied or scanned.
		/// Global count checks remain a separate conservative safeguard.
		/// </summary>
		internal bool Matches(BindingContext context)
		{
			foreach (var node in _nodes)
			{
				if (HasOtherOutput(context, node))
					return false;

				if (node is VariableDeclarationSyntax local && context.VariableSymbols.ContainsKey(local) != _locals.Contains(local))
					return false;

				if (node is BinaryExpressionSyntax binary && context.Facts.BinaryExpressions.ContainsKey(binary) != _binaries.Contains(binary))
					return false;

				if (node is CallExpressionSyntax call && context.Facts.Calls.ContainsKey(call) != _calls.Contains(call))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Returns whether a node already publishes any output outside the captured body slots.
		/// </summary>
		private static bool HasOtherOutput(BindingContext context, SyntaxNode node)
		{
			if (context.BuiltinBindings.ContainsKey(node))
				return true;

			if (context.Facts.ValueConversions.GetValueOrDefault(node) is { Dereference: true })
				return true;

			if (node is ExpressionSyntax expression)
			{
				if (context.Facts.LayoutConstants.ContainsKey(expression))
					return true;

				if (context.Facts.FunctionConversions.ContainsKey(expression))
					return true;

				if (context.Facts.ReceiverFields.ContainsKey(expression))
					return true;

				if (context.Facts.GlobalPlaces.ContainsKey(expression))
					return true;

				if (expression is IdentifierExpressionSyntax identifier)
				{
					if (context.Facts.EnumVariantIdentifiers.ContainsKey(identifier))
						return true;
				}
			}

			return node switch
			{
				ForEachStatementSyntax loop => context.Facts.ForeachPlans.ContainsKey(loop),
				CallExpressionSyntax call => context.Facts.IsLiveQueries.ContainsKey(call)
					|| context.Facts.FormattingOperations.ContainsKey(call)
					|| context.Facts.FormatterInterpolations.ContainsKey(call)
					|| context.Facts.DelegateCalls.ContainsKey(call)
					|| context.Facts.DelegateTargets.ContainsKey(call),
				BinaryExpressionSyntax binary => context.Facts.Assignments.ContainsKey(binary) || context.Facts.ReferenceRebinds.Contains(binary),
				VariableDeclarationSyntax declaration => context.Facts.DeclarationMoves.ContainsKey(declaration),
				IndexExpressionSyntax index => context.Facts.DynamicMoves.ContainsKey(index),
				CoalesceExpressionSyntax coalesce => context.Facts.CoalesceExpressions.ContainsKey(coalesce),
				MemberAccessExpressionSyntax member => context.Facts.TargetTypedOptionNone.ContainsKey(member)
					|| context.Facts.EnumVariants.ContainsKey(member)
					|| context.Facts.EnumMetadata.ContainsKey(member),
				MemberInitializerSyntax initializer => context.Facts.TaggedInitializers.ContainsKey(initializer),
				OptionalChainExpressionSyntax optional => context.Facts.OptionalChains.ContainsKey(optional),
				LambdaExpressionSyntax lambda => context.Facts.Lambdas.ContainsKey(lambda),
				UnaryExpressionSyntax unary => context.Facts.NativeFunctionAddresses.ContainsKey(unary)
					|| context.Facts.ScalarUnaryExpressions.ContainsKey(unary),
				DefaultExpressionSyntax @default => context.ContextualDefaultTypes.ContainsKey(@default),
				_ => false
			};
		}
	}

	/// <summary>
	/// Admission safeguard for the finite publication format. Other validator
	/// outputs must not grow while producing a reusable result in this domain.
	/// These are builder-local counts, never reusable identities.
	/// </summary>
	private sealed record OutputInventory(int Locals, int Binaries, int Calls, Sequence<int> Other)
	{
		/// <summary>
		/// Captures the current builder-local output counts for reuse admission checks.
		/// </summary>
		internal static OutputInventory Capture(BindingContext context)
		{
			return new OutputInventory(
				context.VariableSymbols.Count,
				context.Facts.BinaryExpressions.Count,
				context.Facts.Calls.Count,
				new Sequence<int>([
					context.Facts.IsLiveQueries.Count, context.Facts.FormattingOperations.Count, context.Facts.FormatterInterpolations.Count,
					context.Facts.CoalesceExpressions.Count, context.Facts.TargetTypedOptionNone.Count, context.Facts.OptionalChains.Count,
					context.Facts.LayoutConstants.Count, context.Facts.Lambdas.Count, context.Facts.DelegateCalls.Count,
					context.Facts.DelegateTargets.Count, context.Facts.FunctionConversions.Count, context.Facts.NativeFunctionAddresses.Count,
					context.ContextualDefaultTypes.Count, context.BuiltinBindings.Count, context.MonomorphizedFunctions.Count,
					context.Facts.ScalarUnaryExpressions.Count, context.Facts.TaggedInitializers.Count, context.Facts.EnumVariants.Count,
					context.Facts.EnumVariantIdentifiers.Count, context.Facts.EnumMetadata.Count,
					context.Facts.ReceiverFields.Count, context.Facts.GlobalPlaces.Count,
					context.Facts.ForeachPlans.Count,
					context.MonomorphizedExtensionNames.Count, context.MaterializedProtocolDefaults.Count,
					context.DeclaredFunctionSymbols.Count, context.StructTypes.Count, context.UnionTypes.Count, context.EnumTypes.Count,
					context.DelegateTypes.Count, context.InterfaceTypes.Count, context.ProtocolTypes.Count,
					context.Facts.DynamicMoves.Count, context.Facts.Assignments.Count, context.Facts.ReferenceRebinds.Count,
					// The current replay format does not serialize selected
					// reference reads at value boundaries. Do not cache a
					// body whose ordinary binding publishes one.
					context.Facts.ValueConversions.Values.Count(conversion => conversion.Dereference),
					context.Facts.DeclarationMoves.Count, context.MonomorphizedFunctionDecls.Count, context.MonomorphizedExtensionDecls.Count,
					context.MonomorphizedExtensionExtendedTypes.Count, context.ConstructorDelegationTargets.Count,
					context.NativeLibraryUsages.Sum(pair => pair.Value.Count), context.ReportedAliasCycles.Count,
					context.ReportedVisibilityLeaks.Count, context.ReportedRefTypeArgumentInstantiations.Count
				]));
		}

		/// <summary>
		/// Returns whether ordinary binding changed only the expected local, binary, and call counts.
		/// </summary>
		internal bool Matches(BindingContext context, int locals, int binaries, int calls)
		{
			var after = Capture(context);
			if (after.Locals - Locals != locals || after.Binaries - Binaries != binaries)
				return false;

			if (after.Calls - Calls != calls)
				return false;

			return Other.Equals(after.Other);
		}
	}

	private sealed record BodyInput(StorageType ReturnType, Sequence<ParameterFact> Parameters, BlockFact Body, Sequence<CallFact> Calls, bool LegacyVisibility);

	private sealed record ParameterFact(string Name, StorageType Type);

	private abstract record StatementFact;

	private sealed record LocalFact(int Index, string Name, StorageType? DeclaredType, ValueFact? Value, bool Occupied, bool Mutable, bool ExplicitVal, bool? ReferenceInference) : StatementFact;

	private sealed record BlockFact(Sequence<StatementFact> Statements) : StatementFact;

	private sealed record IfFact(ValueFact Condition, BlockFact Then, BlockFact? Else) : StatementFact;

	private sealed record WhileFact(ValueFact Condition, BlockFact Body) : StatementFact;

	private sealed record ForFact(LocalFact Initializer, ValueFact Condition, AssignmentFact Increment, BlockFact Body) : StatementFact;

	private sealed record LoopExitFact(SyntaxKind Kind) : StatementFact;

	private sealed record AssignmentFact(ValueFact Target, ValueFact Value, int Index) : StatementFact;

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

	private sealed record WarningFact(int Offset, int Length, string Message, string Id);

	private sealed record BindingPlan(Sequence<LocalBinding> Locals, Sequence<BinaryBinding> Binaries, Sequence<CallFact> Calls, Sequence<WarningFact> Warnings);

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
		public Dictionary<ExpressionSyntax, (StorageType Type, ImmutableArray<int> FieldOrdinals)> Aggregates { get; } = new(ReferenceEqualityComparer.Instance);
		public bool AggregatesComplete { get; set; } = true;

		/// <summary>
		/// Proves that every referenced type is available in the current
		/// remapping table before any local or syntax slot is published.
		/// </summary>
		internal bool CanRestore(StorageType storage)
		{
			if (storage.ReferenceMutable is not null || storage.Length is not null)
				return storage.Item is not null && CanRestore(storage.Item);

			return storage.Structure is { } structure
				? Structures.ContainsKey(structure)
				: TypeSymbol.FromName(storage.Element) is not null;
		}

		/// <summary>
		/// Restores one storage description into current revision semantic types and structure symbols.
		/// </summary>
		internal TypeSymbol Restore(StorageType storage)
		{
			if (storage.ReferenceMutable is { } mutable)
				return new PointerTypeSymbol(Restore(storage.Item!), mutable);

			if (storage.Length is { } size)
				return new ArrayTypeSymbol(Restore(storage.Item!), size);

			return storage.Structure is { } structure
				? Structures[structure]
				: TypeSymbol.FromName(storage.Element)!;
		}
	}

	/// <summary>
	/// Current-revision call invocation restored from a completed call fact.
	/// </summary>
	private sealed record RestoredInvocation(
		CallExpressionSyntax Syntax,
		FunctionSymbol Target,
		IReadOnlyList<BoundDefaultArgument> Defaults,
		IReadOnlyList<ExpressionSyntax> Expressions,
		IReadOnlyList<TypeSymbol> ArgumentTypes);

	private sealed record BinaryBinding(int Index, StorageType Left, StorageType Right, StorageType Operation, StorageType Result,
		ConversionFact LeftConversion, ConversionFact RightConversion, BuiltinBinaryOperatorKind Kind);

	private sealed record ConversionFact(StorageType Source, StorageType Value, StorageType Target, bool Dereference, BinaryNumericConversionKind NumericKind);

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

		/// <summary>
		/// Compares two sequences by ordered element equality.
		/// </summary>
		public bool Equals(Sequence<T>? other)
		{
			if (other is null)
				return false;

			return Items.SequenceEqual(other.Items);
		}

		/// <summary>
		/// Compares this sequence with another object by sequence equality.
		/// </summary>
		public override bool Equals(object? obj)
		{
			return Equals(obj as Sequence<T>);
		}

		/// <summary>
		/// Computes an order-sensitive hash code over the sequence items.
		/// </summary>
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
