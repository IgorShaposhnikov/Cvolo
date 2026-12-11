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
	private sealed record CallObservation(CompilationContext Context, CallExpressionSyntax Call, FunctionSymbol Function, int First, int Second);

	private readonly List<CallObservation> _calls = [];

	/// <summary>
	/// Captures exact repeated local storage identities while the caller's bound scope is available.
	/// Equal addresses alone do not establish a violation; the completed callee effects must agree.
	/// </summary>
	public void RecordCall(BindingContext context, CallExpressionSyntax call, FunctionSymbol function, SymbolTable scope, FunctionDeclarationSyntax? caller)
	{
		var arguments = context.GetEffectiveCallArguments(call);
		if (function.DeclaredParameterStart != 0 || arguments.Count != function.Parameters.Count)
			return;

		if (caller is not null && context.DeclaredFunctionSymbols.TryGetValue(caller, out var callerSymbol)
			&& callerSymbol.SuppressedWarnings.Contains(DiagnosticIds.NoAliasContractViolation, StringComparer.OrdinalIgnoreCase))
			return;

		var roots = new VariableSymbol?[arguments.Count];
		for (var index = 0; index < arguments.Count; index++)
		{
			if (!IsIntegerReference(function.Parameters[index]))
				continue;

			if (arguments[index] is BorrowExpressionSyntax { IsMutable: true, Expression: IdentifierExpressionSyntax identifier }
				&& scope.Lookup(identifier.Name) is VariableSymbol { Origin: OriginKind.Local, IsGlobal: false } variable
				&& ReferenceEquals(variable.Type, TypeSymbol.Int))
			{
				roots[index] = variable;
			}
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

			if (!written.Contains(observation.First) || !written.Contains(observation.Second) || !warned.Add(observation.Call))
				continue;

			context.Diagnostics.ReportWarning(observation.Context, observation.Call.ArgumentListSpan,
				$"Call to '{observation.Call.FunctionName}' violates [NoAlias]: both reference parameters write the same storage.",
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

		MirCallEffects? effects = null;
		foreach (var (declaration, function) in context.DeclaredFunctionSymbols)
		{
			if (!declaration.HasBody || function.IsExtern || function.IsNativeAbi || function.IsExported
				|| function.IsVariadic || function.CallableKind != CallableKind.Free || function.DeclaredParameterStart != 0
				|| declaration.GenericParameters.Count != 0 || !ReferenceEquals(function.ReturnType, TypeSymbol.Void)
				|| !context.HasLocalEffectImplementation(function.DeclaringUnit)
				|| !function.Parameters.Any(IsIntegerReference)
				|| context.GetHirBodyResult(declaration) is not HirConcreteBody input)
				continue;

			// Build the closed dependency evidence once for this completed
			// binding universe, not separately for each definition.
			effects ??= MirCallEffects.Analyze(context);
			if (effects.ProveDefinitionNoAlias(input.Body) is { } ordinal && IsIntegerReference(function.Parameters[ordinal]))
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
		return declaration.HasBody && !function.IsExtern && !function.IsNativeAbi && !function.IsExported && !function.IsVariadic
			&& function.CallableKind == CallableKind.Free && function.DeclaredParameterStart == 0
			&& declaration.GenericParameters.Count == 0 && ReferenceEquals(function.ReturnType, TypeSymbol.Void)
			&& context.HasLocalEffectImplementation(function.DeclaringUnit)
			&& function.Parameters.Count > 0 && function.Parameters.All(IsIntegerReference);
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
		if (!ReferenceEquals(context.Globals.Lookup(function.Name), function)
			|| span.Start < 0 || span.Length <= 0 || span.End > source.Source.Length)
			return EvaluateStores(stores);

		var identity = new SourceBodyIdentity(source.FilePath, function.Name);
		var input = new DefinitionInput(source.Source.Substring(span.Start, span.Length), stores);
		context.SemanticQueries.SetBindingInput(DefinitionInputKey(identity), input);
		return context.SemanticQueries.Get(DefinitionProof, identity);
	}

	private sealed record DefinitionInput(string Source, StoreSequence? Stores);

	private static QueryInput<DefinitionInput> DefinitionInputKey(SourceBodyIdentity identity)
	{
		return new QueryInput<DefinitionInput>("effect.noalias.definition-input", identity);
	}

	/// <summary>
	/// The bounded proof is over exact source and canonical store facts,
	/// plus the selected target and registered producer contracts. Unknown
	/// stores (including all calls) publish no inferred guarantee.
	/// </summary>
	private static readonly QueryDefinition<SourceBodyIdentity, IReadOnlyList<int>?> DefinitionProof = new("effect.noalias.definition", (query, identity) =>
	{
		BodyEnvironmentInputs.Require(query);
		var input = query.Read(DefinitionInputKey(identity));
		var written = EvaluateStores(input.Stores);
		if (written is null)
			query.SetStatus(QueryResultStatus.Unsupported);

		return written;
	}, revisionIndependent: true);

	private static IReadOnlyList<int>? EvaluateStores(StoreSequence? stores)
	{
		return stores is null || stores.Items.Count == 0
			? null : Array.AsReadOnly(stores.Items.Distinct().Order().ToArray());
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

		var stores = new List<int>();
		foreach (var statement in declaration.Body.Statements)
		{
			if (statement is not ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax identifier, Right: IntegerLiteralExpressionSyntax literal } assignment })
				return null;

			if (literal.Value > int.MaxValue || !parameters.TryGetValue(identifier.Name, out var index))
				return null;

			if (!context.ResolvedBinaryExpressions.TryGetValue(assignment, out var binding)
				|| !binding.IsSuccess || binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
				|| context.ResolvedReferenceRebinds.Contains(assignment))
				return null;

			stores.Add(index);
		}

		return new StoreSequence(stores);
	}

	private sealed class StoreSequence(IEnumerable<int> stores) : IEquatable<StoreSequence>
	{
		public IReadOnlyList<int> Items { get; } = Array.AsReadOnly(stores.ToArray());

		public bool Equals(StoreSequence? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		public override bool Equals(object? obj)
		{
			return Equals(obj as StoreSequence);
		}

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

	private static bool IsIntegerReference(ParameterSymbol parameter)
	{
		return parameter.Type is PointerTypeSymbol { IsMutable: true } pointer && ReferenceEquals(pointer.ReferencedType, TypeSymbol.Int);
	}
}
