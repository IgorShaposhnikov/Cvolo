using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Which of the two dotted-call modes a call expression is in.
/// </summary>
internal enum DottedCallForm
{
	/// <summary>
	/// Not a dotted call, or the receiver is neither a value nor a resolvable type.
	/// </summary>
	None,
	/// <summary>
	/// <c>value.Member(...)</c> — instance extension dispatch with a synthetic receiver.
	/// </summary>
	ValueReceiver,

	/// <summary>
	/// <c>Type.Member(...)</c> — associated dispatch, receiverless.
	/// </summary>
	TypeReceiver
}

/// <summary>
/// A dotted call whose receiver form contradicts the declared callable kind. Reported separately
/// from "no overload matches" so the diagnostic can name the correct call syntax.
/// </summary>
internal enum DottedCallMismatch
{
	/// <summary>
	/// The call form matches the declared callable kind.
	/// </summary>
	None,
	/// <summary>
	/// Only a receiverless associated function exists but the call went through a value.
	/// </summary>
	AssociatedCalledThroughValue,
	/// <summary>
	/// Only a receiver-backed instance method exists but the call went through the type.
	/// </summary>
	InstanceCalledThroughType
}

/// <summary>
/// Discovers overload candidates and scores callable signatures without depending on validation traversal.
/// </summary>
/// <remarks>
/// The resolver preserves the overload-selection behavior previously embedded in <c>ValidationPass</c>:
/// namespace/using lookup, extension receiver adjustment, constructor receiver insertion, variadic scoring,
/// implicit reference/array/string conversions, and deferred delegate target typing all remain unchanged.
/// </remarks>
/// <remarks>
/// Creates an overload resolver over the shared semantic binding state.
/// </remarks>
/// <param name="context">Binding context that owns overload registries, namespaces, and extension candidates.</param>
internal sealed class OverloadResolver(BindingContext context)
{

	/// <summary>
	/// Semantic sentinel used while a lambda or function group awaits target typing from the selected
	/// delegate-typed parameter.
	/// </summary>
	public static TypeSymbol DeferredCallableArgument { get; } = new TypeSymbol("<lambda-argument>");

	/// <summary>Semantic sentinel for an expression that has already bound to an error. It must never
	/// participate in overload selection as a fabricated primitive type.</summary>
	public static TypeSymbol UnresolvedArgument { get; } = new TypeSymbol("<unresolved-argument>");

	/// <summary>
	/// Resolves the best ordinary function, constructor, or extension-method overload for a call shape.
	/// </summary>
	/// <param name="name">Source-level callable name.</param>
	/// <param name="argumentTypes">Semantic argument types already computed at the call site.</param>
	/// <param name="scope">Lexical scope used to discover dotted receivers and implicit <c>this</c>.</param>
	/// <param name="call">Optional call syntax used to reconstruct generic constructor names.</param>
	/// <returns>The highest-scoring compatible function, or <see langword="null"/> when none matches.</returns>
	public FunctionSymbol? Resolve(string name, IReadOnlyList<TypeSymbol> argumentTypes, SymbolTable scope, CallExpressionSyntax? call = null)
		=> Resolve(name, argumentTypes, scope, call, out _, out _);

	/// <summary>
	/// Resolves a call and additionally reports how a dotted call form disagreed with the declared
	/// callable kind, so the caller can explain "called through the value" versus "called through the
	/// type" instead of falling back to a generic "no overload matches" message.
	/// </summary>
	/// <param name="mismatch">
	/// Set when a receiver of one kind names only callables of the other kind: a value receiver that
	/// only matches associated functions, or a type receiver that only matches instance methods.
	/// </param>
	/// <param name="mismatchOwnerName">
	/// The owner type the mismatched call resolved to, so diagnostics can name the type rather than
	/// whatever receiver expression happened to be written at the call site.
	/// </param>
	/// <param name="allowTypeReceiverInstanceFallback">
	/// Lets a qualified name whose prefix is a type fall back to the plain overload tables when no
	/// associated function carries the member name. This is for the compiler's own protocol queries
	/// (the <c>GetEnumerator</c>/<c>MoveNext</c>/<c>Current</c> triple, which are always addressed by
	/// qualified name and are receiver-backed instance methods), never for a user call site: there a
	/// type receiver naming only instance methods is the "called through the type" error.
	/// </param>
	public FunctionSymbol? Resolve(
		string name,
		IReadOnlyList<TypeSymbol> argumentTypes,
		SymbolTable scope,
		CallExpressionSyntax? call,
		out DottedCallMismatch mismatch,
		out string? mismatchOwnerName,
		bool allowTypeReceiverInstanceFallback = false)
		=> Resolve(name, argumentTypes, scope, call, out mismatch, out mismatchOwnerName, out _, allowTypeReceiverInstanceFallback);

	/// <summary>
	/// Resolves a call and additionally distinguishes "no applicable candidate" from "two or more
	/// equally-best applicable candidates". A tie between distinct undominated candidates is reported
	/// through <paramref name="ambiguous"/> so the call site can emit an ambiguity diagnostic instead
	/// of a generic no-overload mismatch.
	/// </summary>
	public FunctionSymbol? Resolve(
		string name,
		IReadOnlyList<TypeSymbol> argumentTypes,
		SymbolTable scope,
		CallExpressionSyntax? call,
		out DottedCallMismatch mismatch,
		out string? mismatchOwnerName,
		out bool ambiguous,
		bool allowTypeReceiverInstanceFallback = false,
		FunctionSymbol? genericCandidate = null)
	{
		ambiguous = false;
		var candidates = new List<FunctionSymbol>();
		LookupShape? lookup = null;
		var baseName = name;
		var adjustedArgumentTypes = new List<TypeSymbol>(argumentTypes);
		mismatch = DottedCallMismatch.None;
		mismatchOwnerName = null;

		var form = DottedCallForm.None;
		TypeSymbol? ownerType = null;
		string? memberName = null;
		List<FunctionSymbol>? implicitThisCandidates = null;
		VariableSymbol? receiverVariable = null;
		HirReceiverSource? receiverSource = null;
		List<FunctionSymbol>? witnessCandidates = null;

		if (name.Contains('.') && TrySplitDottedReceiver(name, scope, out var receiver))
		{
			if (receiver.IsValue)
			{
				var receiverType = receiver.ValueType!;
				if (receiverType is PointerTypeSymbol receiverPointer)
					receiverType = receiverPointer.ReferencedType;

				// Aggregate values carry ordinary extension receivers. An open generic type parameter
				// can also carry a receiver when its declaration has a protocol/interface bound: during
				// template binding that bound is the complete callable surface promised for the value.
				if (receiverType is StructTypeSymbol or UnionTypeSymbol or EnumTypeSymbol or TypeParameterSymbol)
				{
					form = DottedCallForm.ValueReceiver;
					ownerType = receiverType;
					memberName = receiver.MemberName;
					receiverVariable = receiver.Variable;
					baseName = $"{receiverType.Name}.{receiver.MemberName}";
					adjustedArgumentTypes.Insert(0, new PointerTypeSymbol(receiverType, isMutable: receiver.IsMutable));
					receiverSource = CaptureValueReceiver(name, receiver);
				}
			}
			else
			{
				// A type receiver has no value to pass, so no receiver argument is inserted and the
				// constructor / implicit-`this` fallbacks below do not apply.
				form = DottedCallForm.TypeReceiver;
				memberName = receiver.MemberName;
				context.TryResolveTypeByLookupName(
					name[..(name.Length - receiver.MemberName.Length - 1)],
					context.CurrentUnit,
					out ownerType);
			}
		}

		if (form == DottedCallForm.None)
		{
			var constructorName = name;
			if (call is not null && call.TypeArguments.Count > 0 && !name.Contains('<'))
			{
				var concreteTypeName = $"{name}<{string.Join(", ", call.TypeArguments)}>";
				var resolvedType = context.ResolveType(concreteTypeName);
				if (resolvedType is not null)
					constructorName = resolvedType.Name;
			}

			var shortConstructorName = constructorName;
			if (shortConstructorName.Contains('.'))
				shortConstructorName = shortConstructorName[(shortConstructorName.LastIndexOf('.') + 1)..];

			if (context.Constructors.ContainsKey(constructorName) || context.Constructors.ContainsKey(shortConstructorName))
			{
				baseName = context.Constructors.ContainsKey(constructorName) ? constructorName : shortConstructorName;
				var constructorType = context.ResolveType(baseName);
				if (constructorType is not null)
				{
					adjustedArgumentTypes.Insert(0, new PointerTypeSymbol(constructorType, isMutable: true));
					receiverSource = new HirReceiverSource(HirReceiverKind.ConstructorDestination, constructorType.Identity, true, null);
				}
			}
			else if (scope.Lookup("this") is VariableSymbol enclosingThis
					 && enclosingThis.Type is PointerTypeSymbol thisPointer
					 && thisPointer.ReferencedType is StructTypeSymbol or UnionTypeSymbol or EnumTypeSymbol)
			{
				var enclosingType = thisPointer.ReferencedType;

				// An unqualified call inside an extension body (for example IsOk() -> IsErr())
				// is an implicit-this instance call. Do not probe OverloadedFunctions with the raw
				// "Type.Member" spelling here: extension registrations may be namespace-qualified,
				// so that probe misses perfectly valid members and later reports CVL1078. Reuse the
				// same owner-aware lookup used by dotted dispatch instead.
				implicitThisCandidates = [];
				AddRangeUnique(implicitThisCandidates, context
					.GetExtensionMethodCandidates(enclosingType, context.CurrentUnit, name)
					.Select(candidate => candidate.Function)
					.ToList());

				// Generic owner extensions are intentionally parked as templates and therefore have no
				// OverloadedFunctions entries until a concrete owner is instantiated. Validation still binds
				// the open template body, so an unqualified sibling call such as Result<T,E>.IsErr() ->
				// IsOk() must be able to see non-generic sibling declarations directly from the enclosing
				// extension. Build temporary semantic candidates for that open-template-only case.
				AddRangeUnique(implicitThisCandidates, GetOpenGenericSiblingCandidates(enclosingType, name));

				if (implicitThisCandidates.Count > 0)
				{
					adjustedArgumentTypes.Insert(0, new PointerTypeSymbol(enclosingType, isMutable: thisPointer.IsMutable));
					receiverSource = new HirReceiverSource(HirReceiverKind.ImplicitThis, enclosingThis.Type.Identity, thisPointer.IsMutable, "this");
				}
			}
		}

		if (form == DottedCallForm.ValueReceiver && ownerType is not null && memberName is not null)
		{
			// Value receiver: ordinary aggregates use registered extension methods. An open generic
			// parameter uses the receiver-backed members guaranteed by its declared contract bound.
			if (ownerType is TypeParameterSymbol typeParameter)
			{
				candidates.AddRange(GetConstrainedGenericReceiverCandidates(typeParameter, memberName, receiverIsMutable: adjustedArgumentTypes[0] is PointerTypeSymbol { IsMutable: true }));
			}
			else
			{
				var selectedWitnesses = receiverVariable?.ProtocolWitnesses
					.Where(witness => witness.Member == memberName)
					.Select(witness => witness.Implementation).Distinct().ToList();

				if (selectedWitnesses is { Count: > 0 })
				{
					witnessCandidates = selectedWitnesses;
					candidates.AddRange(selectedWitnesses);
				}
				else
				{
					candidates.AddRange(context.GetExtensionMethodCandidates(ownerType, context.CurrentUnit, memberName)
						.Select(candidate => candidate.Function));
				}

				if (candidates.Count == 0
					&& context.GetAssociatedFunctionCandidates(ownerType, context.CurrentUnit, memberName).Count > 0)
				{
					mismatch = DottedCallMismatch.AssociatedCalledThroughValue;
					mismatchOwnerName = ownerType.Name;
				}
			}
		}
		else if (form == DottedCallForm.TypeReceiver && ownerType is not null && memberName is not null)
		{
			// Type receiver: only receiverless associated functions are callable this way, and the
			// declared arguments alone participate in scoring.
			candidates.AddRange(context
				.GetAssociatedFunctionCandidates(ownerType, context.CurrentUnit, memberName)
				.Select(candidate => candidate.Function));

			if (candidates.Count == 0)
			{
				if (context.GetExtensionMethodCandidates(ownerType, context.CurrentUnit, memberName).Count > 0)
				{
					mismatch = DottedCallMismatch.InstanceCalledThroughType;
					mismatchOwnerName = ownerType.Name;
				}

				if (allowTypeReceiverInstanceFallback)
					lookup = GatherCandidatesCore(baseName, candidates);
			}
		}
		else if (form == DottedCallForm.None)
		{
			if (implicitThisCandidates is { Count: > 0 })
				candidates.AddRange(implicitThisCandidates);
			else
				lookup = GatherCandidatesCore(baseName, candidates);

			if (genericCandidate is not null && implicitThisCandidates is not { Count: > 0 })
				AddRangeUnique(candidates, [genericCandidate]);
		}


		// Applicable candidates with per-argument conversion ranks computed only over the arguments
		// written at the call site. Defaults fill omitted trailing slots after selection, so they must
		// not participate in conversion ranking. When every applicable candidate is a fixed-arity
		// signature, selection uses the per-argument vector dominance partial order; otherwise the
		// legacy score-sum selection is retained.
		var writtenParameterCount = call is null
			? adjustedArgumentTypes.Count
			: adjustedArgumentTypes.Count - call.Arguments.Count + call.WrittenArgumentCount;
		candidates.RemoveAll(candidate => (candidate.IsInstanceExtension || candidate.IsAssociated)
			&& context.MonomorphizedFunctions.TryGetValue(candidate.Name, out var instance)
			&& ReferenceEquals(instance, candidate));
		var selected = SelectBestCandidateCore(candidates, adjustedArgumentTypes, writtenParameterCount, call, lookup, out ambiguous);
		if (call is not null && selected is { DeclaredParameterStart: 1, IsAssociated: false } && receiverSource is not null)
		{
			if (receiverVariable is not null && ownerType is not null
				&& witnessCandidates?.Any(witness => ReferenceEquals(witness, selected)) == true)
			{
				receiverSource = receiverSource with
				{
					UsesConstraintWitness = true,
					ConstraintWitnesses = context.CaptureSelectedReceiverEvidence(receiverVariable, ownerType, selected)
				};
			}

			context.RecordSelectedReceiver(call, selected, receiverSource);
		}

		return selected;
	}

	/// <summary>Ranks already discovered callables using only source-written arguments.</summary>
	internal FunctionSymbol? SelectBestCandidate(
		IReadOnlyList<FunctionSymbol> candidates,
		IReadOnlyList<TypeSymbol> adjustedArgumentTypes,
		int writtenParameterCount,
		CallExpressionSyntax? call,
		out bool ambiguous)
	{
		return SelectBestCandidateCore(candidates, adjustedArgumentTypes, writtenParameterCount, call, null, out ambiguous);
	}

	/// <summary>
	/// Ranks only eligible generic extension declarations using the ordinary receiver
	/// adjustment and conversion policy. Already generated instances are not a second
	/// source of candidates for explicit generic arguments.
	/// </summary>
	internal FunctionSymbol? SelectExplicitExtensionCandidate(CallExpressionSyntax call, IReadOnlyList<TypeSymbol> argumentTypes,
		SymbolTable scope, TypeSymbol owner, IReadOnlyList<FunctionSymbol> candidates, out bool ambiguous)
	{
		ambiguous = false;
		if (!TrySplitDottedReceiver(call.FunctionName, scope, out var receiver))
			return null;

		var adjusted = argumentTypes.ToList();
		var writtenCount = call.WrittenArgumentCount;
		if (receiver.IsValue)
		{
			adjusted.Insert(0, new PointerTypeSymbol(owner, isMutable: receiver.IsMutable));
			writtenCount++;
		}

		var selected = SelectBestCandidate(candidates, adjusted, writtenCount, call, out ambiguous);
		if (selected is { DeclaredParameterStart: 1, IsAssociated: false } && receiver.IsValue)
			context.RecordSelectedReceiver(call, selected, CaptureValueReceiver(call.FunctionName, receiver));

		return selected;
	}

	private FunctionSymbol? SelectBestCandidateCore(IReadOnlyList<FunctionSymbol> candidates, IReadOnlyList<TypeSymbol> adjustedArgumentTypes, int writtenParameterCount, CallExpressionSyntax? call, LookupShape? lookup, out bool ambiguous)
	{
		var applicable = new List<(FunctionSymbol Candidate, List<int> Ranks, int OmittedDefaults)>();
		var includeVectorDominance = true;
		foreach (var candidate in candidates)
		{
			var writtenDeclaredCount = writtenParameterCount - candidate.DeclaredParameterStart;
			if (writtenDeclaredCount < 0)
				continue;

			if (candidate.IsVariadic)
			{
				if (writtenDeclaredCount < candidate.RequiredParameterCount)
					continue;
			}
			else if (!candidate.IsApplicableWithDeclaredArgumentCount(writtenDeclaredCount))
			{
				continue;
			}

			var omittedDefaults = Math.Max(0, candidate.TotalDeclaredParameterCount - writtenDeclaredCount);
			var parameterTypes = candidate.Parameters.Select(parameter => parameter.Type).ToList();
			var ranks = CompareSignatureRanks(parameterTypes, adjustedArgumentTypes, candidate.IsVariadic, call, writtenParameterCount, candidate);
			if (ranks is null)
				continue;

			if (ranks.Count != writtenParameterCount)
				includeVectorDominance = false;

			applicable.Add((candidate, ranks, omittedDefaults));
		}

		if (applicable.Select(entry => entry.Candidate).Distinct(ReferenceEqualityComparer.Instance).Count() != applicable.Count)
			return SelectRepeatedCandidates(applicable, includeVectorDominance, out ambiguous);

		var facts = new CandidateFacts(includeVectorDominance, applicable.Select(entry =>
			new RankedCandidate(entry.Ranks.ToArray(), entry.OmittedDefaults)));
		var decision = lookup is null
			? context.SemanticQueries.Get(SelectionQuery, facts)
			: context.SemanticQueries.Get(ResolveVisibleCall, new VisibleCallKey(lookup, facts));
		ambiguous = decision.Ambiguous;
		return decision.Index is { } index ? applicable[index].Candidate : null;
	}

	/// <summary>
	/// Retains the existing behavior for repeated physical symbols in caller-provided lists.
	/// Ordinary discovered overload sets are already unique.
	/// </summary>
	private static FunctionSymbol? SelectRepeatedCandidates(List<(FunctionSymbol Candidate, List<int> Ranks, int OmittedDefaults)> applicable, bool includeVectorDominance, out bool ambiguous)
	{
		if (applicable.Count == 0)
		{
			ambiguous = false;
			return null;
		}

		if (includeVectorDominance)
		{
			var undominated = new List<(FunctionSymbol Candidate, List<int> Ranks, int OmittedDefaults)>();
			foreach (var entry in applicable)
			{
				var candidateIsDominated = false;
				foreach (var other in applicable)
				{
					if (ReferenceEquals(entry.Candidate, other.Candidate))
						continue;

					// other dominates candidate iff other is not worse on every argument and strictly
					// better on at least one argument.
					var dominates = true;
					var strictlyBetter = false;
					for (var i = 0; i < entry.Ranks.Count; i++)
					{
						if (other.Ranks[i] < entry.Ranks[i])
						{
							dominates = false;
							break;
						}

						if (other.Ranks[i] > entry.Ranks[i])
							strictlyBetter = true;
					}

					if (dominates && strictlyBetter)
					{
						candidateIsDominated = true;
						break;
					}
				}

				if (!candidateIsDominated)
					undominated.Add(entry);
			}

			if (undominated.Count == 1)
			{
				ambiguous = false;
				return undominated[0].Candidate;
			}

			// Fewer omitted defaults breaks a tie only when the surviving candidates have identical
			// conversion vectors. A better conversion still wins before optionality is considered.
			var firstRanks = undominated[0].Ranks;
			var sameConversionRanks = true;
			foreach (var entry in undominated.Skip(1))
			{
				if (!entry.Ranks.SequenceEqual(firstRanks))
				{
					sameConversionRanks = false;
					break;
				}
			}

			if (sameConversionRanks)
			{
				var fewestDefaults = undominated.Min(entry => entry.OmittedDefaults);
				var best = undominated
					.Where(entry => entry.OmittedDefaults == fewestDefaults)
					.Select(entry => entry.Candidate)
					.ToArray();
				if (best.Length == 1)
				{
					ambiguous = false;
					return best[0];
				}
			}

			// Two or more incomparable undominated candidates: ambiguous; never pick by registration
			// order or total sum.
			ambiguous = true;
			return null;
		}

		FunctionSymbol? bestMatch = null;
		var bestScore = -1;
		var bestOmittedDefaults = int.MaxValue;
		ambiguous = false;
		foreach (var (candidate, ranks, omittedDefaults) in applicable)
		{
			var score = 0;
			foreach (var rank in ranks)
			{
				score += rank;
			}

			if (score > bestScore || (score == bestScore && omittedDefaults < bestOmittedDefaults))
			{
				bestScore = score;
				bestOmittedDefaults = omittedDefaults;
				bestMatch = candidate;
				ambiguous = false;
			}
			else if (score == bestScore && omittedDefaults == bestOmittedDefaults && !ReferenceEquals(bestMatch, candidate))
			{
				bestMatch = null;
				ambiguous = true;
			}
		}

		return ambiguous ? null : bestMatch;
	}

	private sealed record VisibleCallKey(LookupShape Lookup, CandidateFacts Ranking);

	/// <summary>
	/// A free or qualified ordinary call depends on the complete consulted lookup
	/// set, including absent overloads, as well as the current applicability facts.
	/// The returned index is interpreted only against the caller's current list.
	/// </summary>
	private static readonly QueryDefinition<VisibleCallKey, SelectionDecision> ResolveVisibleCall = new("call.resolve.visible", (query, key) =>
	{
		query.Require(LookupQuery, key.Lookup);
		return query.Require(SelectionQuery, key.Ranking);
	}, revisionIndependent: true);

	private static readonly QueryDefinition<CandidateFacts, SelectionDecision> SelectionQuery = new("overload.selection", SelectRankedCandidate, revisionIndependent: true);

	/// <summary>
	/// Selects a candidate using immutable ranking evidence. The index is relative to the
	/// current applicable candidate list; no function symbol crosses a revision boundary.
	/// An empty set is a valid negative result, not a missing cache entry.
	/// </summary>
	private static SelectionDecision SelectRankedCandidate(QueryContext query, CandidateFacts facts)
	{
		var candidates = facts.Candidates;
		if (candidates.Count == 0)
			return new SelectionDecision(null, false);

		if (facts.VectorDominance)
		{
			var undominated = new List<int>();
			for (var index = 0; index < candidates.Count; index++)
			{
				query.CheckCancellation();
				var dominated = false;
				for (var other = 0; other < candidates.Count; other++)
				{
					if (index == other)
						continue;

					var better = false;
					var worse = false;
					for (var rank = 0; rank < candidates[index].Ranks.Count; rank++)
					{
						better |= candidates[other].Ranks[rank] > candidates[index].Ranks[rank];
						worse |= candidates[other].Ranks[rank] < candidates[index].Ranks[rank];
					}

					if (better && !worse)
					{
						dominated = true;
						break;
					}
				}

				if (!dominated)
					undominated.Add(index);
			}

			if (undominated.Count == 1)
				return new SelectionDecision(undominated[0], false);

			var first = candidates[undominated[0]].Ranks;
			if (undominated.All(index => candidates[index].Ranks.SequenceEqual(first)))
			{
				var fewest = undominated.Min(index => candidates[index].OmittedDefaults);
				var best = undominated.Where(index => candidates[index].OmittedDefaults == fewest).ToArray();
				if (best.Length == 1)
					return new SelectionDecision(best[0], false);
			}

			return new SelectionDecision(null, true);
		}

		int? bestIndex = null;
		var bestScore = -1;
		var bestDefaults = int.MaxValue;
		var ambiguous = false;
		for (var index = 0; index < candidates.Count; index++)
		{
			query.CheckCancellation();
			var candidate = candidates[index];
			var score = candidate.Ranks.Sum();
			if (score > bestScore || (score == bestScore && candidate.OmittedDefaults < bestDefaults))
			{
				bestIndex = index;
				bestScore = score;
				bestDefaults = candidate.OmittedDefaults;
				ambiguous = false;
			}
			else if (score == bestScore && candidate.OmittedDefaults == bestDefaults)
			{
				bestIndex = null;
				ambiguous = true;
			}
		}

		return new SelectionDecision(ambiguous ? null : bestIndex, ambiguous);
	}

	private readonly record struct SelectionDecision(int? Index, bool Ambiguous);
	private sealed record RankedCandidate(IReadOnlyList<int> Ranks, int OmittedDefaults);

	/// <summary>
	/// Ordered applicability evidence includes every applicable candidate, not just the
	/// previous winner. Equality compares the complete rank vectors and default counts.
	/// </summary>
	private sealed class CandidateFacts(bool vectorDominance, IEnumerable<RankedCandidate> candidates) : IEquatable<CandidateFacts>
	{
		public bool VectorDominance { get; } = vectorDominance;
		public IReadOnlyList<RankedCandidate> Candidates { get; } = Array.AsReadOnly(candidates.ToArray());

		public bool Equals(CandidateFacts? other)
		{
			if (other is null || VectorDominance != other.VectorDominance || Candidates.Count != other.Candidates.Count)
				return false;

			for (var index = 0; index < Candidates.Count; index++)
			{
				var left = Candidates[index];
				var right = other.Candidates[index];
				if (left.OmittedDefaults != right.OmittedDefaults || !left.Ranks.SequenceEqual(right.Ranks))
					return false;
			}

			return true;
		}

		public override bool Equals(object? obj)
		{
			return obj is CandidateFacts other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(VectorDominance);
			foreach (var candidate in Candidates)
			{
				hash.Add(candidate.OmittedDefaults);
				hash.Add(candidate.Ranks.Count);
				foreach (var rank in candidate.Ranks)
				{
					hash.Add(rank);
				}
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Resolves the longest prefix of a dotted call path that denotes either a value (instance
	/// dispatch) or a type (associated dispatch). Values win, matching the language rule that
	/// <c>value.Member()</c> is always instance dispatch and only a name that is not a value can be
	/// read as an owner type. The prefix search is longest-first so namespace-qualified owners
	/// (<c>System.Memory.Layout.FromType</c>) resolve to <c>System.Memory.Layout</c>.
	/// </summary>
	private bool TrySplitDottedReceiver(string dottedName, SymbolTable scope, out DottedReceiver receiver)
	{
		receiver = default;

		for (var dot = dottedName.LastIndexOf('.'); dot > 0;)
		{
			var prefix = dottedName[..dot];
			if ((scope.Lookup(prefix) ?? context.ResolveGlobalReference(prefix, out _)) is VariableSymbol value)
			{
				var receiverMutable = value.Type is PointerTypeSymbol reference
					? reference.IsMutable
					: value.IsMutable || IsBareMutableStructLocal(value);
				receiver = new DottedReceiver(true, value.Type, dottedName[(dot + 1)..], receiverMutable, value);
				return true;
			}

			if (TryResolveMemberReceiver(prefix, dottedName[(dot + 1)..], scope, out receiver))
				return true;

			var nextDot = prefix.LastIndexOf('.');
			dot = nextDot;
		}

		if (!context.TrySplitTypeQualifiedName(dottedName, context.CurrentUnit, out _, out var memberName))
			return false;

		receiver = new DottedReceiver(false, null, memberName, false, null);
		return true;
	}

	/// <summary>
	/// Resolves a value receiver that reaches a protocol-constrained subject through
	/// aggregate fields while retaining the rooted variable that carries evidence.
	/// </summary>
	private bool TryResolveMemberReceiver(string prefix, string memberName, SymbolTable scope, out DottedReceiver receiver)
	{
		receiver = default;
		var firstDot = prefix.IndexOf('.');
		if (firstDot <= 0)
			return false;

		var rootName = prefix[..firstDot];
		if (scope.Lookup(rootName) is not VariableSymbol root)
			return false;

		var current = root.Type;
		var mutable = root.IsMutable || IsBareMutableStructLocal(root);
		foreach (var segment in prefix[(firstDot + 1)..].Split('.'))
		{
			if (current is PointerTypeSymbol pointer)
			{
				current = pointer.ReferencedType;
				mutable = pointer.IsMutable;
			}

			TypeSymbol? next = current switch
			{
				StructTypeSymbol structure => structure.FindField(segment)?.Type,
				UnionTypeSymbol union => union.FindField(segment)?.Type,
				_ => null
			};
			if (next is null)
				return false;

			current = next;
		}

		receiver = new DottedReceiver(true, current, memberName, mutable, root);
		return true;
	}

	/// <summary>
	/// Splits a dotted call path into the receiver it dispatches on and the member name, using the same
	/// value-wins rule as ordinary call resolution. Exposed so a call site can recognize a generic
	/// extension member with exactly the dispatch form it wrote: a value receiver selects the
	/// receiver-backed template, a type receiver the receiverless one.
	/// </summary>
	/// <param name="receiverType">The receiver's type for a value receiver; null for a type receiver.</param>
	public bool TrySplitDottedReceiver(
		string dottedName,
		SymbolTable scope,
		out bool receiverIsValue,
		out TypeSymbol? receiverType,
		out string memberName)
	{
		receiverIsValue = false;
		receiverType = null;
		memberName = "";

		if (!TrySplitDottedReceiver(dottedName, scope, out var receiver))
			return false;

		receiverIsValue = receiver.IsValue;
		receiverType = receiver.ValueType;
		memberName = receiver.MemberName;
		return true;
	}

	/// <summary>
	/// Returns the exact variable selected by the ordinary dotted receiver resolver.
	/// Compiler-owned sink operations consume this selection instead of repeating lookup.
	/// </summary>
	internal bool TryGetValueReceiver(string dottedName, SymbolTable scope, out VariableSymbol? variable, out string memberName)
	{
		variable = null;
		memberName = "";
		if (!TrySplitDottedReceiver(dottedName, scope, out var receiver) || !receiver.IsValue)
			return false;

		variable = receiver.Variable;
		memberName = receiver.MemberName;
		return variable is not null;
	}

	/// <summary>
	/// Freezes the same value receiver used to build the adjusted argument
	/// vector, including its original storage type and available mutability.
	/// </summary>
	private static HirReceiverSource CaptureValueReceiver(string name, DottedReceiver receiver)
	{
		var path = name[..(name.Length - receiver.MemberName.Length - 1)];
		return new HirReceiverSource(HirReceiverKind.ExplicitValue, receiver.ValueType!.Identity, receiver.IsMutable, path)
		{
			ReceiverField = receiver.Variable?.ReceiverField
		};
	}

	/// <summary>
	/// Bare typed struct locals remain field-writable unless explicitly
	/// declared val, even though the binding itself cannot be reassigned.
	/// </summary>
	private static bool IsBareMutableStructLocal(VariableSymbol value)
	{
		return !value.IsMutable && !value.IsExplicitVal
			&& value.Origin is OriginKind.Local or OriginKind.Parameter
			&& !value.IsGlobal && !value.IsHeapAllocated && value.Type is StructTypeSymbol;
	}

	private readonly record struct DottedReceiver(bool IsValue, TypeSymbol? ValueType, string MemberName, bool IsMutable, VariableSymbol? Variable);

	/// <summary>
	/// Appends all overloads visible for a name through exact, current-namespace, and active-using lookup.
	/// Duplicate physical symbols are suppressed while preserving discovery order.
	/// </summary>
	public void GatherCandidates(string name, List<FunctionSymbol> targetList)
	{
		GatherCandidatesCore(name, targetList);
	}

	private LookupShape GatherCandidatesCore(string name, List<FunctionSymbol> targetList)
	{
		var names = new List<string>();
		GatherLookupNames(name, names);

		var canonicalName = context.ExpandNamespaceAlias(context.CurrentUnit, name);
		if (!string.Equals(canonicalName, name, StringComparison.Ordinal))
			GatherLookupNames(canonicalName, names);

		var buckets = new List<LookupBucket>();
		var symbols = new List<FunctionSymbol>();
		var identities = new Dictionary<FunctionSymbol, int>(ReferenceEqualityComparer.Instance);
		foreach (var lookupName in names)
		{
			var indices = new List<int>();
			var signatures = new List<CallableLookupEvidence>();
			if (context.OverloadedFunctions.TryGetValue(lookupName, out var matches))
			{
				foreach (var match in matches)
				{
					if (!identities.TryGetValue(match, out var index))
					{
						index = symbols.Count;
						identities.Add(match, index);
						symbols.Add(match);
					}

					indices.Add(index);
					signatures.Add(CallableLookupEvidence.Capture(match));
				}
			}

			// Empty buckets are evidence too: later declarations under this spelling
			// must not inherit the previous negative lookup result.
			buckets.Add(new LookupBucket(lookupName, indices, signatures));
		}

		// The stable lookup identity is the ordered list of searched spellings.
		// Bucket contents are revisioned inputs, not part of the logical query key.
		var shape = new LookupShape(buckets.Select(bucket => bucket.Name), context.CurrentResolution.Key);
		var input = new QueryInput<LookupContents>(shape.InputName);
		context.SemanticQueries.SetBindingInput(input, new LookupContents(buckets));
		var selected = context.SemanticQueries.Get(LookupQuery, shape);
		foreach (var index in selected)
			AddRangeUnique(targetList, [symbols[index]]);

		return shape;
	}

	private void GatherLookupNames(string name, List<string> names)
	{
		names.Add(name);
		names.Add(context.GetMangledName(name, context.CurrentNamespace));

		if (context.CurrentUnit is null)
			return;

		foreach (var importedNamespace in context.GetActiveUsings(context.CurrentUnit))
			names.Add(context.GetMangledName(name, importedNamespace));
	}

	private static readonly QueryDefinition<LookupBucket, IReadOnlyList<int>> BucketQuery = new("lookup.overload.bucket", (_, bucket) => bucket.Indices, revisionIndependent: true);
	private static readonly QueryDefinition<LookupShape, IReadOnlyList<int>> LookupQuery = new("lookup.overload.visible", EvaluateLookup, revisionIndependent: true);

	/// <summary>
	/// Combines the searched buckets in discovery order, including empty buckets.
	/// The cached result contains only indices into the current capture, never symbols.
	/// </summary>
	private static IReadOnlyList<int> EvaluateLookup(QueryContext query, LookupShape shape)
	{
		var seen = new HashSet<int>();
		var result = new List<int>();
		var contents = query.Read(new QueryInput<LookupContents>(shape.InputName));
		foreach (var bucket in contents.Buckets)
		{
			foreach (var index in query.Require(BucketQuery, bucket))
			{
				if (seen.Add(index))
					result.Add(index);
			}
		}

		return result.AsReadOnly();
	}

	private sealed class LookupBucket(string name, IEnumerable<int> indices, IEnumerable<CallableLookupEvidence> signatures) : IEquatable<LookupBucket>
	{
		public string Name { get; } = name;
		public IReadOnlyList<int> Indices { get; } = Array.AsReadOnly(indices.ToArray());
		public IReadOnlyList<CallableLookupEvidence> Signatures { get; } = Array.AsReadOnly(signatures.ToArray());

		public bool Equals(LookupBucket? other)
		{
			return other is not null && Name == other.Name && Indices.SequenceEqual(other.Indices) && Signatures.SequenceEqual(other.Signatures);
		}

		public override bool Equals(object? obj)
		{
			return obj is LookupBucket other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(Name, StringComparer.Ordinal);
			foreach (var index in Indices)
				hash.Add(index);
			foreach (var signature in Signatures)
				hash.Add(signature);

			return hash.ToHashCode();
		}
	}

	private sealed class LookupContents(IEnumerable<LookupBucket> buckets) : IEquatable<LookupContents>
	{
		public IReadOnlyList<LookupBucket> Buckets { get; } = Array.AsReadOnly(buckets.ToArray());

		public bool Equals(LookupContents? other)
		{
			return other is not null && Buckets.SequenceEqual(other.Buckets);
		}

		public override bool Equals(object? obj)
		{
			return obj is LookupContents other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var bucket in Buckets)
				hash.Add(bucket);

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Length-prefixed spellings preserve exact ordered lookup identity without hash collisions.
	/// The input is scoped to this query family and records empty as well as populated buckets.
	/// </summary>
	private sealed record LookupShape(string InputName, string EnvironmentKey = "")
	{
		public LookupShape(IEnumerable<string> names, string environmentKey)
			: this("lookup.overload:" + string.Concat(names.Select(name => name.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + name)), environmentKey)
		{
		}
	}

	/// <summary>
	/// Returns whether at least one overload candidate is visible for a callable name.
	/// </summary>
	public bool HasCandidates(string name)
	{
		var candidates = new List<FunctionSymbol>();
		GatherCandidates(name, candidates);
		return candidates.Count > 0;
	}

	/// <summary>
	/// Scores two same-length signatures using the legacy constructor-initializer compatibility rules.
	/// </summary>
	/// <remarks>
	/// The caller remains responsible for checking arity before invoking this helper.
	/// </remarks>
	public int CompareSignatureExactly(IReadOnlyList<TypeSymbol> parameterTypes, IReadOnlyList<TypeSymbol> argumentTypes)
	{
		var score = 0;
		for (var i = 0; i < parameterTypes.Count; i++)
		{
			if (parameterTypes[i].Equals(argumentTypes[i]))
				score += 4;
			else if (argumentTypes[i].Equals(TypeSymbol.Null)
					 && (parameterTypes[i] is RawPointerTypeSymbol
						 || parameterTypes[i] is UnionTypeSymbol { IsOption: true }
						 || parameterTypes[i] is DelegateTypeSymbol { IsNative: true }))
				score += 3;
			else if (TypeSymbol.IsIntegerType(parameterTypes[i]) && TypeSymbol.IsIntegerType(argumentTypes[i]))
				score += 1;
			else if (NumericConversionSemantics.IsImplicitConversionAllowed(parameterTypes[i], argumentTypes[i]))
				score += 1;
			else
				return -1;
		}

		return score;
	}

	/// <summary>
	/// Scores a candidate signature against call-site argument types and returns <c>-1</c> when the
	/// candidate is incompatible.
	/// </summary>
	public int CompareSignature(IReadOnlyList<TypeSymbol> parameterTypes, IReadOnlyList<TypeSymbol> argumentTypes, bool isVariadic, CallExpressionSyntax? call = null)
	{
		var ranks = CompareSignatureRanks(parameterTypes, argumentTypes, isVariadic, call);
		if (ranks is null)
			return -1;

		var score = 0;
		foreach (var rank in ranks)
			score += rank;
		return score;
	}

	/// <summary>
	/// Returns the per-argument conversion ranks for a candidate signature, or <c>null</c> when any
	/// required parameter pair is incompatible. A variadic candidate contributes a trailing <c>+1</c>
	/// rank element after its fixed parameters.
	/// </summary>
	private List<int>? CompareSignatureRanks(
		IReadOnlyList<TypeSymbol> parameterTypes,
		IReadOnlyList<TypeSymbol> argumentTypes,
		bool isVariadic,
		CallExpressionSyntax? call = null,
		int? writtenParameterCount = null,
		FunctionSymbol? target = null)
	{
		var explicitCount = writtenParameterCount ?? argumentTypes.Count;
		if (!isVariadic && (explicitCount > parameterTypes.Count || (call is null && writtenParameterCount is null && explicitCount != parameterTypes.Count)))
			return null;
		if (isVariadic && explicitCount > argumentTypes.Count)
			return null;

		var ranks = new List<int>(Math.Min(explicitCount, parameterTypes.Count) + (isVariadic ? 1 : 0));
		var expressionOffset = call is null ? 0 : explicitCount - call.WrittenArgumentCount;
		var rankableCount = Math.Min(explicitCount, parameterTypes.Count);
		for (var i = 0; i < rankableCount; i++)
		{
			var parameter = parameterTypes[i];
			var argument = argumentTypes[i];
			var argumentExpression = call is not null && i >= expressionOffset && i - expressionOffset < call.WrittenArgumentCount
				? call.Arguments[i - expressionOffset]
				: null;

			var conversion = CallArgumentSemantics.Classify(parameter, argument, argumentExpression, context, target);
			if (conversion is null)
				return null;

			ranks.Add(conversion.Value.Rank);
		}

		if (isVariadic && explicitCount >= parameterTypes.Count)
			ranks.Add(1);
		return ranks;
	}

	/// <summary>
	/// Resolves the contract bounds promised by the currently active generic owner without requiring
	/// BindingContext to expose a second generic-scope API. GenericParameterScope records the owner
	/// name; generic struct templates are the authoritative source of `where T : Contract` clauses.
	/// </summary>
	private IReadOnlyList<TypeSymbol> GetActiveGenericParameterBounds(string parameterName)
	{
		var activeScope = context.FindGenericParameterScope(parameterName);
		if (activeScope is null)
			return [];

		var normalizedOwner = context.NormalizeGenericName(activeScope.OwnerName);
		// Extension scopes record the written owner (`Buffer<T,A>`), while generic template
		// dictionaries are keyed by the definition (`Buffer`). Compare definition names, not the
		// instantiated/open spelling, otherwise constraints disappear inside generic extensions.
		var ownerDefinition = normalizedOwner;
		var ownerGenericStart = ownerDefinition.IndexOf('<');
		if (ownerGenericStart > 0)
			ownerDefinition = ownerDefinition[..ownerGenericStart];

		var ownerLeaf = ownerDefinition;
		var ownerDot = ownerLeaf.LastIndexOf('.');
		if (ownerDot >= 0)
			ownerLeaf = ownerLeaf[(ownerDot + 1)..];

		var result = new List<TypeSymbol>();
		var seen = new HashSet<TypeIdentity>();

		// The active scope already owns the exact generic declaration identity. Prefer the
		// template carrying that identity so unrelated same-named templates from another
		// namespace or producer cannot contribute their constraints.
		var ownerIdentity = activeScope.ExtendedDefinition?.Identity ?? activeScope.OwnerIdentity;
		var templates = new List<KeyValuePair<string, StructDeclarationSyntax>>();
		foreach (var entry in context.GenericStructTemplates)
		{
			if (context.StructTypes.TryGetValue(entry.Key, out var ownerSymbol) && ownerSymbol.Identity.Equals(ownerIdentity))
			{
				templates.Add(entry);
			}
		}

		// Synthetic test contexts may publish templates without a linked nominal symbol.
		if (templates.Count == 0)
		{
			foreach (var entry in context.GenericStructTemplates)
			{
				var template = entry.Value;
				var templateName = context.NormalizeGenericName(template.Name);
				var keyName = context.NormalizeGenericName(entry.Key);
				var keyLeaf = keyName;
				var keyDot = keyLeaf.LastIndexOf('.');
				if (keyDot >= 0)
					keyLeaf = keyLeaf[(keyDot + 1)..];

				if (string.Equals(templateName, ownerLeaf, StringComparison.Ordinal)
					|| string.Equals(keyName, ownerDefinition, StringComparison.Ordinal)
					|| string.Equals(keyLeaf, ownerLeaf, StringComparison.Ordinal))
				{
					templates.Add(entry);
				}
			}
		}

		foreach (var entry in templates)
		{
			var template = entry.Value;
			if (!template.GenericParameters.Contains(parameterName)
				|| !template.GenericParameterConstraints.TryGetValue(parameterName, out var constraints))
			{
				continue;
			}

			var ownerUnit = context.SymbolUnits.TryGetValue(entry.Key, out var declaredUnit) ? declaredUnit : context.CurrentResolution.DeclaringUnit;
			using var resolution = ownerUnit is null ? null : context.EnterResolutionEnvironment(ownerUnit);
			var substitution = context.CreateDeclarationSubstitution(template, template.GenericParameters);
			foreach (var constraint in constraints)
			{
				var bound = context.ResolveType(context.NormalizeGenericName(constraint), substitution);
				if (bound is null)
				{
					continue;
				}

				if (seen.Add(bound.Identity))
					result.Add(bound);
			}
		}

		return result;
	}

	/// <summary>
	/// Returns non-generic instance methods declared in the current open generic extension. Generic
	/// owner extensions are stored in GenericExtensionTemplates and are not registered in the normal
	/// overload table until a concrete owner exists. Their bodies are nevertheless validated while
	/// T/E/etc. are active type parameters, so sibling calls need this declaration-backed candidate
	/// surface during that validation pass.
	/// </summary>
	private IReadOnlyList<FunctionSymbol> GetOpenGenericSiblingCandidates(TypeSymbol ownerType, string memberName)
	{
		if (context.CurrentUnit is null)
			return [];

		var unit = context.CurrentUnit;
		var members = unit.NamespaceDeclaration is { } ns ? ns.Members : unit.Members;
		var result = new List<FunctionSymbol>();

		foreach (var node in members)
		{
			if (node is not ExtensionDeclarationSyntax extension || extension.GenericParameters.Count == 0)
				continue;

			var resolvedOwner = context.ResolveType(context.NormalizeGenericName(extension.ExtendedTypeName));
			if (resolvedOwner is null || !string.Equals(resolvedOwner.Name, ownerType.Name, StringComparison.Ordinal))
				continue;

			foreach (var method in extension.Methods)
			{
				if (method.IsAssociated
					|| method.GenericParameters.Count != 0
					|| !string.Equals(method.Name, memberName, StringComparison.Ordinal))
				{
					continue;
				}

				var returnType = context.ResolveType(method.ReturnType);
				if (returnType is null)
					continue;

				var parameters = new List<ParameterSymbol>
				{
					new("this", new PointerTypeSymbol(ownerType, isMutable: false))
				};

				var valid = true;
				foreach (var parameter in method.Parameters)
				{
					var parameterType = context.ResolveType(parameter.Type);
					if (parameterType is null)
					{
						valid = false;
						break;
					}

					parameters.Add(new ParameterSymbol(parameter.Name, parameterType));
				}

				if (!valid)
					continue;

				var baseName = context.GetMangledName(
					$"{extension.ExtendedTypeName}.{method.Name}",
					unit.NamespaceDeclaration?.Name);

				result.Add(new FunctionSymbol(baseName, returnType, parameters)
				{
					Visibility = method.Visibility,
					DeclaringUnit = unit,
					CallableKind = CallableKind.InstanceExtension
				});
			}
		}

		return result;
	}

	/// <summary>
	/// Builds the callable surface promised by the active bounds of an open generic receiver.
	/// This is semantic template binding only: no generic is instantiated and no synthetic symbol
	/// is registered globally. The temporary FunctionSymbol exists solely so the normal overload
	/// scorer and argument validator can validate a call such as <c>allocator.Alloc(layout)</c>
	/// when <c>allocator : A</c> and <c>A : Allocator</c>.
	/// </summary>
	private IReadOnlyList<FunctionSymbol> GetConstrainedGenericReceiverCandidates(
		TypeParameterSymbol parameter,
		string memberName,
		bool receiverIsMutable)
	{
		var result = new List<FunctionSymbol>();

		foreach (var bound in GetActiveGenericParameterBounds(parameter.Name))
		{
			if (bound is ProtocolTypeSymbol protocol)
			{
				var members = context.ProtocolEffectiveMembers.TryGetValue(protocol.Name, out var effective)
					? effective.Select(entry => entry.Member)
					: protocol.Members;

				foreach (var member in members.Where(member => string.Equals(member.Name, memberName, StringComparison.Ordinal)))
				{
					if (TryBuildConstrainedMember(parameter, protocol.Name, member.Name, member.ReturnType, member.Parameters, receiverIsMutable, out var function))
						result.Add(function);
				}

				continue;
			}

			if (bound is InterfaceTypeSymbol iface)
			{
				var declaration = context.InterfaceTemplates.TryGetValue(iface.Name, out var exact)
					? exact
					: context.InterfaceTemplates.FirstOrDefault(entry =>
						string.Equals(entry.Key[(entry.Key.LastIndexOf('.') + 1)..], iface.Name[(iface.Name.LastIndexOf('.') + 1)..], StringComparison.Ordinal)).Value;

				if (declaration is null)
					continue;

				foreach (var member in declaration.Members.Where(member => string.Equals(member.Name, memberName, StringComparison.Ordinal)))
				{
					if (TryBuildConstrainedMember(parameter, iface.Name, member.Name, member.ReturnType, member.Parameters, receiverIsMutable, out var function))
						result.Add(function);
				}

				continue;
			}

			// A nominal concrete bound (for example `where A : MallocAllocator`) promises the
			// callable surface of that concrete type to the open type parameter. The normal
			// extension candidates carry `ref Bound` as parameter zero, which cannot score
			// against `ref A`; project only that receiver to the active type parameter while
			// preserving the real candidate's explicit parameter/return types. This is a
			// validation-only symbol, exactly like the protocol/interface projections above.
			if (bound is StructTypeSymbol or UnionTypeSymbol or EnumTypeSymbol)
			{
				foreach (var (_, candidate) in context.GetExtensionMethodCandidates(bound, context.CurrentUnit, memberName))
				{
					if (!candidate.IsInstanceExtension || candidate.Parameters.Count == 0
						|| candidate.Parameters[0].Type is not PointerTypeSymbol boundReceiver)
					{
						continue;
					}

					var projectedParameters = new List<ParameterSymbol>(candidate.Parameters.Count)
					{
						new("this", new PointerTypeSymbol(parameter, boundReceiver.IsMutable))
					};
					projectedParameters.AddRange(candidate.Parameters.Skip(1));

					result.Add(new FunctionSymbol(candidate.Name, candidate.ReturnType, projectedParameters, candidate.IsExtern, candidate.IsVariadic)
					{
						CallableKind = CallableKind.InstanceExtension,
						SafetyTier = candidate.SafetyTier,
						IsUnsafeBody = candidate.IsUnsafeBody
					});
				}
			}
		}

		return result;
	}

	private bool TryBuildConstrainedMember(
		TypeParameterSymbol parameter,
		string boundName,
		string memberName,
		string returnTypeName,
		IReadOnlyList<Cvolo.Core.AST.Declarations.ParameterSyntax> writtenParameters,
		bool receiverIsMutable,
		out FunctionSymbol function)
	{
		function = null!;
		var boundUnit = context.SymbolUnits.TryGetValue(boundName, out var declaredUnit) ? declaredUnit : context.CurrentUnit;
		using var resolution = boundUnit is null ? null : context.EnterResolutionEnvironment(boundUnit);

		// Resolve the contract signature in the contract declaration's namespace, not in the
		// caller's namespace. This matters for stdlib contracts whose parameter types are
		// intentionally written unqualified (Allocator.Alloc(Layout)).
		var returnType = context.ResolveType(returnTypeName);
		if (returnType is null)
			return false;

		var parameters = new List<ParameterSymbol>
		{
			new("this", new PointerTypeSymbol(parameter, isMutable: receiverIsMutable))
		};

		foreach (var written in writtenParameters)
		{
			var type = context.ResolveType(written.Type);
			if (type is null)
				return false;
			parameters.Add(new ParameterSymbol(written.Name, type));
		}

		function = new FunctionSymbol($"{boundName}.{memberName}", returnType, parameters)
		{
			CallableKind = CallableKind.InstanceExtension
		};
		return true;
	}

	/// <summary>
	/// Adds candidates by identity without introducing duplicates into the target list.
	/// </summary>
	private static void AddRangeUnique(List<FunctionSymbol> targetList, IReadOnlyList<FunctionSymbol> candidates)
	{
		foreach (var candidate in candidates)
		{
			if (!targetList.Contains(candidate))
				targetList.Add(candidate);
		}
	}
}
