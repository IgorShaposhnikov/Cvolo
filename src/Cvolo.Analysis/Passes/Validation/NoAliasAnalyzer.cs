using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// A deliberately bounded proof domain for straight-line builtin integer stores through
/// reference parameters. Any other access, call, capture or control flow requires richer
/// effect/provenance facts and produces no automatic guarantee.
/// </summary>
internal sealed class NoAliasAnalyzer
{
	/// <summary>
	/// Query definition for the bounded definition proof over source body identities.
	/// </summary>
	private static readonly QueryDefinition<SourceBodyIdentity, IReadOnlyList<int>?> DefinitionProof =
		new("effect.noalias.definition", EvaluateDefinitionProof, revisionIndependent: true);

	private readonly List<CallObservation> _calls = [];

	/// <summary>
	/// Captures exact repeated local storage identities while the caller's bound scope is available.
	/// Equal addresses alone do not establish a violation; the completed callee effects must agree.
	/// </summary>
	public void RecordCall(
		BindingContext context,
		CallExpressionSyntax call,
		FunctionSymbol function,
		SymbolTable scope,
		FunctionDeclarationSyntax? caller)
	{
		var arguments = context.GetEffectiveCallArguments(call);
		if (function.DeclaredParameterStart != 0 || arguments.Count != function.Parameters.Count)
			return;

		if (IsCallerSuppressed(context, caller))
			return;

		var roots = new VariableSymbol?[arguments.Count];

		for (var index = 0; index < arguments.Count; index++)
		{
			if (!IsIntegerReference(function.Parameters[index]))
				continue;

			if (arguments[index] is not BorrowExpressionSyntax { IsMutable: true } borrow)
				continue;

			if (borrow.Expression is not IdentifierExpressionSyntax identifier)
				continue;

			if (scope.Lookup(identifier.Name) is not VariableSymbol { Origin: OriginKind.Local, IsGlobal: false } variable)
				continue;

			if (!ReferenceEquals(variable.Type, TypeSymbol.Int))
				continue;

			roots[index] = variable;
		}

		for (var first = 0; first < roots.Length; first++)
		{
			if (roots[first] is null)
				continue;

			for (var second = first + 1; second < roots.Length; second++)
			{
				if (!ReferenceEquals(roots[first], roots[second]))
					continue;

				if (function.EmitsNoAliasFor(function.Parameters[first]) || function.EmitsNoAliasFor(function.Parameters[second]))
				{
					_calls.Add(new CallObservation(context.FileContexts[context.CurrentUnit!], call, function, first, second));
				}
			}
		}
	}

	/// <summary>
	/// Returns whether the caller declaration has suppressed the no-alias contract warning.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the caller is known and its symbol suppresses the warning;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsCallerSuppressed(BindingContext context, FunctionDeclarationSyntax? caller)
	{
		if (caller is null)
			return false;

		if (!context.DeclaredFunctionSymbols.TryGetValue(caller, out var callerSymbol))
			return false;

		return callerSymbol.SuppressedWarnings.Contains(
			DiagnosticIds.NoAliasContractViolation,
			StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Produces definition proofs and warnings only after the semantic assignment bindings are final.
	/// A body that cannot be proved is neither an error nor a violation.
	/// </summary>
	public void Complete(BindingContext context)
	{
		var effects = new Dictionary<FunctionSymbol, IReadOnlyList<int>>(ReferenceEqualityComparer.Instance);

		foreach (var (declaration, function) in context.DeclaredFunctionSymbols)
		{
			if (!CanProveDefinition(context, declaration, function))
				continue;

			var written = GetDefinitionProof(context, declaration, function);
			if (written is null)
				continue;

			effects.Add(function, written);

			if (written.Count == 1)
			{
				function.Parameters[written.Single()].HasProvenNoAlias = true;
			}
		}

		var warned = new HashSet<CallExpressionSyntax>(ReferenceEqualityComparer.Instance);

		foreach (var observation in _calls)
		{
			if (!effects.TryGetValue(observation.Function, out var written))
				continue;

			if (!written.Contains(observation.First))
				continue;

			if (!written.Contains(observation.Second))
				continue;

			if (!warned.Add(observation.Call))
				continue;

			var message = $"Call to '{observation.Call.FunctionName}' violates [NoAlias]: both reference parameters write the same storage.";
			context.Diagnostics.ReportWarning(
				observation.Context,
				observation.Call.ArgumentListSpan,
				message,
				DiagnosticIds.NoAliasContractViolation);
		}
	}

	/// <summary>
	/// Extends the definition proof after the final HIR publication.
	/// The bounded source proof remains responsible for explicit-contract
	/// warnings. A richer CFG is never treated as an explicit promise.
	/// </summary>
	internal static void CompleteMir(BindingContext context)
	{
		if (context.Diagnostics.HasErrors)
			return;

		MirCallEffects? mirEffects = null;

		foreach (var (declaration, function) in context.DeclaredFunctionSymbols)
		{
			if (!declaration.HasBody)
				continue;

			if (function.IsExtern || function.IsNativeAbi)
				continue;

			if (function.IsExported || function.IsVariadic)
				continue;

			if (function.CallableKind != CallableKind.Free || function.DeclaredParameterStart != 0)
				continue;

			if (declaration.GenericParameters.Count != 0 || !ReferenceEquals(function.ReturnType, TypeSymbol.Void))
				continue;

			if (!context.HasLocalEffectImplementation(function.DeclaringUnit))
				continue;

			if (!function.Parameters.Any(IsIntegerReference))
				continue;

			if (context.GetHirBodyResult(declaration) is not HirConcreteBody input)
				continue;

			// Build the closed dependency evidence once for this completed
			// binding universe, not separately for each definition.
			mirEffects ??= MirCallEffects.Analyze(context);

			if (mirEffects.ProveDefinitionNoAlias(input.Body) is not { } ordinal)
				continue;

			if (!IsIntegerReference(function.Parameters[ordinal]))
				continue;

			function.Parameters[ordinal].HasProvenNoAlias = true;
		}
	}

	/// <summary>
	/// Only a locally bound, nongeneric free function with the supported
	/// signature can supply this definition proof. External and richer
	/// callable contracts retain their existing explicit-assertion policy.
	/// </summary>
	private static bool CanProveDefinition(BindingContext context, FunctionDeclarationSyntax declaration, FunctionSymbol function)
	{
		if (!declaration.HasBody)
			return false;

		if (function.IsExtern || function.IsNativeAbi)
			return false;

		if (function.IsExported || function.IsVariadic)
			return false;

		if (function.CallableKind != CallableKind.Free || function.DeclaredParameterStart != 0)
			return false;

		if (declaration.GenericParameters.Count != 0 || !ReferenceEquals(function.ReturnType, TypeSymbol.Void))
			return false;

		if (!context.HasLocalEffectImplementation(function.DeclaringUnit))
			return false;

		if (function.Parameters.Count == 0)
			return false;

		return function.Parameters.All(IsIntegerReference);
	}

	/// <summary>
	/// Captures the actual resolved assignment facts from this universe.
	/// The query owns the proof; it never retains a mutable declaration,
	/// symbol, validator or compilation context from another revision.
	/// </summary>
	private static IReadOnlyList<int>? GetDefinitionProof(BindingContext context, FunctionDeclarationSyntax declaration, FunctionSymbol function)
	{
		var stores = CaptureStores(context, declaration, function);
		var unit = function.DeclaringUnit!;
		var source = context.FileContexts[unit];
		var span = declaration.Span;
		if (!HasCurrentDefinitionSpan(context, function, source.Source, span))
			return EvaluateStores(stores);

		var identity = new SourceBodyIdentity(source.FilePath, function.Name);
		var input = new DefinitionInput(source.Source.Substring(span.Start, span.Length), stores);
		context.SemanticQueries.SetBindingInput(DefinitionInputKey(identity), input);

		return context.SemanticQueries.Get(DefinitionProof, identity);
	}

	/// <summary>
	/// Returns whether the function binding is current and its declaration span lies inside the source.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the binding matches and the span is valid; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool HasCurrentDefinitionSpan(
		BindingContext context,
		FunctionSymbol function,
		string sourceText,
		TextSpan span)
	{
		if (!ReferenceEquals(context.Globals.Lookup(function.Name), function))
			return false;

		if (span.Start < 0)
			return false;

		if (span.Length <= 0)
			return false;

		return span.End <= sourceText.Length;
	}

	/// <summary>
	/// Creates the query input key for one source body's definition input.
	/// </summary>
	private static QueryInput<DefinitionInput> DefinitionInputKey(SourceBodyIdentity identity)
	{
		return new QueryInput<DefinitionInput>("effect.noalias.definition-input", identity);
	}

	/// <summary>
	/// Evaluates the bounded no-alias definition proof from the captured store sequence.
	/// </summary>
	private static IReadOnlyList<int>? EvaluateDefinitionProof(QueryContext query, SourceBodyIdentity identity)
	{
		BodyEnvironmentInputs.Require(query);
		var input = query.Read(DefinitionInputKey(identity));
		var written = EvaluateStores(input.Stores);
		if (written is null)
		{
			query.SetStatus(QueryResultStatus.Unsupported);
		}

		return written;
	}

	/// <summary>
	/// Captures the canonical written parameter ordinals when every statement is a provable store.
	/// </summary>
	private static IReadOnlyList<int>? EvaluateStores(StoreSequence? stores)
	{
		if (stores is null || stores.Items.Count == 0)
			return null;

		var distinctStores = stores.Items
			.Distinct()
			.Order()
			.ToArray();

		return Array.AsReadOnly(distinctStores);
	}

	/// <summary>
	/// Captures only unconditional builtin integer stores through original
	/// reference parameters. A read, call, rebind, escape or other control
	/// flow makes the entire finite proof unavailable, not an empty effect.
	/// </summary>
	private static StoreSequence? CaptureStores(BindingContext context, FunctionDeclarationSyntax declaration, FunctionSymbol function)
	{
		var parameters = new Dictionary<string, int>(StringComparer.Ordinal);

		for (var index = 0; index < function.Parameters.Count; index++)
		{
			if (!parameters.TryAdd(function.Parameters[index].Name, index))
				return null;
		}

		if (declaration.Body is not { } body)
			return null;

		var stores = new List<int>();

		foreach (var statement in body.Statements)
		{
			if (statement is not ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax identifier, Right: IntegerLiteralExpressionSyntax literal } assignment })
				return null;

			if (literal.Value > int.MaxValue || !parameters.TryGetValue(identifier.Name, out var index))
				return null;

			if (!context.Facts.BinaryExpressions.TryGetValue(assignment, out var binding))
				return null;

			if (!binding.IsSuccess || binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment)
				return null;

			if (context.Facts.ReferenceRebinds.Contains(assignment))
				return null;

			stores.Add(index);
		}

		return new StoreSequence(stores);
	}

	/// <summary>
	/// Returns whether a parameter accepts a mutable integer reference through a raw pointer.
	/// </summary>
	private static bool IsIntegerReference(ParameterSymbol parameter)
	{
		if (parameter.Type is not PointerTypeSymbol { IsMutable: true } pointer)
			return false;

		return ReferenceEquals(pointer.ReferencedType, TypeSymbol.Int);
	}

	/// <summary>
	/// Captures one call site whose reference arguments share local storage and carry a no-alias result.
	/// </summary>
	private sealed record CallObservation(CompilationContext Context, CallExpressionSyntax Call, FunctionSymbol Function, int First, int Second);

	/// <summary>
	/// Cached input pair for one source body's definition proof.
	/// </summary>
	private sealed record DefinitionInput(string Source, StoreSequence? Stores);

	/// <summary>
	/// Immutable sequence of parameter ordinals written by a provable definition body.
	/// </summary>
	private sealed class StoreSequence(IEnumerable<int> stores) : IEquatable<StoreSequence>
	{
		/// <summary>
		/// Gets the immutable ordered store ordinals.
		/// </summary>
		public IReadOnlyList<int> Items { get; } = Array.AsReadOnly(stores.ToArray());

		/// <summary>
		/// Compares the store sequences by ordered element equality.
		/// </summary>
		public bool Equals(StoreSequence? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		/// <summary>
		/// Compares this sequence with another object by sequence equality.
		/// </summary>
		public override bool Equals(object? obj)
		{
			return Equals(obj as StoreSequence);
		}

		/// <summary>
		/// Computes an order-sensitive hash code over the stored ordinals.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();

			foreach (var index in Items)
			{
				hash.Add(index);
			}

			return hash.ToHashCode();
		}
	}
}
