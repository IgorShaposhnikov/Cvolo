using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis;

/// <summary>
/// Preparation-local receipts for the mutable callable inputs still read
/// by the source adapter. This is a stale-product guard, not a verified
/// effect summary or a durable package implementation fingerprint.
/// </summary>
internal sealed class PreparedCallableRevisions
{
	private readonly ImmutableDictionary<FunctionSymbol, CallableRevision> _callables;
	private readonly ILookup<TypeIdentity, FunctionSymbol> _selectedByIdentity;
	private readonly ImmutableDictionary<string, Symbol?> _globalBindings;
	private readonly ImmutableDictionary<string, FunctionSymbol?> _generatedBindings;
	private readonly ImmutableDictionary<SyntaxNode, FunctionSymbol?> _declarationBindings;
	private readonly ImmutableDictionary<CallExpressionSyntax, FunctionSymbol> _calls;
	private readonly ImmutableDictionary<UnaryExpressionSyntax, (FunctionSymbol Function, DelegateTypeSymbol Delegate)> _nativeAddresses;
	private readonly ImmutableDictionary<SyntaxNode, HirBody> _effectPublications;
	private readonly ImmutableDictionary<TypeIdentity, DestructorRevision> _destructors;

	/// <summary>
	/// Captures the callable inputs selected by the prepared schedule before
	/// the transitional source adapter can observe later mutations.
	/// </summary>
	internal PreparedCallableRevisions(BindingContext context, IEnumerable<FunctionSymbol> scheduled, IEnumerable<FunctionSymbol> definitions, IEnumerable<string> names,
		ImmutableDictionary<SyntaxNode, FunctionSymbol?> declarationBindings, IEnumerable<KeyValuePair<FunctionSymbol, TypeIdentity>> selectedIdentities)
	{
		_selectedByIdentity = selectedIdentities.ToLookup(pair => pair.Value, pair => pair.Key);
		_declarationBindings = declarationBindings;
		_calls = context.Facts.Calls.ToImmutableDictionary();
		_nativeAddresses = context.Facts.NativeFunctionAddresses.ToImmutableDictionary();
		_effectPublications = CaptureEffectPublications(context);
		_destructors = context.Destructors.ToImmutableDictionary(pair => pair.Key, pair => new DestructorRevision(context, pair.Value));

		var selected = scheduled.ToHashSet<FunctionSymbol>(ReferenceEqualityComparer.Instance);
		_globalBindings = names
			.Distinct(StringComparer.Ordinal)
			.ToImmutableDictionary(name => name, context.Globals.Lookup, StringComparer.Ordinal);
		_generatedBindings = _globalBindings.Keys.ToImmutableDictionary(
			name => name,
			name => context.MonomorphizedFunctions.GetValueOrDefault(name),
			StringComparer.Ordinal);

		// Include the live linkage selections read by the transitional
		// emitter as well as the original semantic schedule selections.
		selected.UnionWith(_globalBindings.Values.OfType<FunctionSymbol>());
		selected.UnionWith(_generatedBindings.Values.OfType<FunctionSymbol>());
		var callableSymbols = selected
			.Concat(_calls.Values)
			.Concat(_nativeAddresses.Values.Select(address => address.Function))
			.Concat(context.Facts.FunctionConversions.Values)
			.Concat(_declarationBindings.Values.OfType<FunctionSymbol>())
			.Concat(context.Destructors.Values)
			.Distinct<FunctionSymbol>(ReferenceEqualityComparer.Instance);
		var localDefinitions = definitions.ToHashSet<FunctionSymbol>(ReferenceEqualityComparer.Instance);
		_callables = callableSymbols.ToImmutableDictionary(
			symbol => symbol,
			symbol => new CallableRevision(context, symbol, selected.Contains(symbol), localDefinitions.Contains(symbol)),
			(IEqualityComparer<FunctionSymbol>)ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// Enumerates only ABI plans already captured for the prepared
	/// callable schedule. These are transport facts, not body proofs.
	/// </summary>
	internal IEnumerable<AbiSignaturePlan> EnumerateAbiPlans()
	{
		return _callables.Values
			.Select(callable => callable.Abi)
			.OfType<AbiSignaturePlan>();
	}

	/// <summary>
	/// Reads the captured ABI for one exact scheduled declaration.
	/// Equal physical signatures do not establish callable identity.
	/// </summary>
	internal bool TryGetCallableAbi(TypeIdentity identity, out AbiSignaturePlan plan)
	{
		plan = null!;
		var candidates = _selectedByIdentity[identity]
			.Take(2)
			.ToArray();
		if (candidates.Length != 1)
			return false;

		if (!_callables.TryGetValue(candidates[0], out var revision))
			return false;

		if (revision.Abi is not { } abi)
			return false;

		plan = abi;

		return true;
	}

	/// <summary>
	/// Finds the exact scheduled identity of a declaration selected before
	/// executable source expansion. Linkage names and equal ABI shapes
	/// cannot substitute a different callable.
	/// </summary>
	internal bool TryGetScheduledCallableIdentity(FunctionSymbol symbol, out TypeIdentity identity)
	{
		identity = null!;
		var matches = _selectedByIdentity
			.Where(group => ContainsSymbol(group, symbol))
			.Take(2)
			.ToArray();
		if (matches.Length != 1 || matches[0].Count() != 1)
			return false;

		identity = matches[0].Key;

		return true;

		// <summary>
		// Checks whether a selected identity group contains the exact callable instance.
		// </summary>
		bool ContainsSymbol(IGrouping<TypeIdentity, FunctionSymbol> group, FunctionSymbol candidateSymbol)
		{
			return group.Any(candidate => ReferenceEquals(candidate, candidateSymbol));
		}
	}

	/// <summary>
	/// Reads an ordinary parameter default captured from the exact
	/// declaration, including source-backed generic declarations.
	/// A captured absence is distinct from an unknown parameter.
	/// </summary>
	internal bool TryGetDeclaredDefault(FunctionSymbol symbol, int index, out BoundDefaultArgument? argument)
	{
		argument = null;

		if (!_callables.TryGetValue(symbol, out var revision))
			return false;

		return revision.TryGetDeclaredDefault(index, out argument);
	}

	/// <summary>
	/// Detach publication facts from the preparation. An ABI belongs to
	/// a declaration only if its identity is unique in both directions
	/// and the final module contains the corresponding local definition.
	/// Ordinary defaults also belong to unscheduled generic declarations.
	/// </summary>
	internal VerifiedPublicationContracts CapturePublication(VerifiedModuleBoundaries boundaries, TargetContext target,
		ImmutableDictionary<TypeSymbol, (DefaultabilityState State, string? Reason)> defaultability)
	{
		var abis = ImmutableDictionary.CreateBuilder<FunctionSymbol, AbiSignaturePlan>(ReferenceEqualityComparer.Instance);
		var identities = ImmutableDictionary.CreateBuilder<FunctionSymbol, TypeIdentity>(ReferenceEqualityComparer.Instance);
		var selections = _selectedByIdentity
			.SelectMany(SelectSelections)
			.ToLookup(selection => selection.Symbol, (IEqualityComparer<FunctionSymbol>)ReferenceEqualityComparer.Instance);

		foreach (var group in selections)
		{
			var candidates = group
				.Take(2)
				.ToArray();
			if (candidates.Length != 1)
				continue;

			if (_selectedByIdentity[candidates[0].Identity].Count() != 1)
				continue;

			if (!boundaries.LocalDefinitions.TryGetValue(candidates[0].Identity, out var local))
				continue;

			if (!ReferenceEquals(local.Body.Abi.Target, target))
				continue;

			abis.Add(group.Key, local.Body.Abi);
			identities.Add(group.Key, candidates[0].Identity);
		}

		var defaults = _callables.ToImmutableDictionary(
			pair => pair.Key,
			pair => pair.Value.DeclaredDefaults,
			(IEqualityComparer<FunctionSymbol>)ReferenceEqualityComparer.Instance);

		return new VerifiedPublicationContracts(abis.ToImmutable(), defaults, defaultability, identities.ToImmutable());

		// <summary>
		// Pairs each selected callable with its selected identity for uniqueness checks.
		// </summary>
		IEnumerable<(FunctionSymbol Symbol, TypeIdentity Identity)> SelectSelections(IGrouping<TypeIdentity, FunctionSymbol> group)
		{
			return group.Select(symbol => (Symbol: symbol, Identity: group.Key));
		}
	}

	/// <summary>
	/// Captures the definition's physical attribute policy from its
	/// exact callable identity, rather than a linkage-name lookup.
	/// </summary>
	internal bool TryGetDefinitionPolicy(TypeIdentity identity, AbiSignaturePlan abi, out PreparedDefinitionPolicy policy)
	{
		policy = null!;
		var candidates = _selectedByIdentity[identity]
			.Take(2)
			.ToArray();
		if (candidates.Length != 1)
			return false;

		if (!_callables.TryGetValue(candidates[0], out var revision))
			return false;

		return revision.TryGetDefinitionPolicy(abi, out policy);
	}

	/// <summary>
	/// Alias evidence is definition-specific, never shared by physical
	/// signature. The native parameter positions must also agree with
	/// the realized transport. Imported declarations retain only explicit
	/// assertions; inferred attributes require actual local body demand.
	/// </summary>
	internal bool TryGetNoAlias(FunctionSymbol symbol, AbiSignaturePlan? nativeAbi, bool isDefinition, out IReadOnlyList<AbiNoAliasPlan> attributes)
	{
		attributes = [];

		if (!_callables.TryGetValue(symbol, out var revision))
			return false;

		return revision.TryGetNoAlias(nativeAbi, isDefinition, out attributes);
	}

	/// <summary>
	/// Checks registry selection and exact checked effect inputs before
	/// comparing the captured callable contracts. Equal names or ABI
	/// shape alone cannot authorize replacement of a selected symbol.
	/// </summary>
	internal bool MatchesCurrent(BindingContext context)
	{
		if (_globalBindings.Any(pair => !ReferenceEquals(pair.Value, context.Globals.Lookup(pair.Key))))
			return false;

		if (_generatedBindings.Any(pair => !ReferenceEquals(pair.Value, context.MonomorphizedFunctions.GetValueOrDefault(pair.Key))))
			return false;

		if (_declarationBindings.Any(pair => !ReferenceEquals(pair.Value, context.FindPreparedDeclarationCallable(pair.Key))))
			return false;

		if (_calls.Count != context.Facts.Calls.Count)
			return false;

		if (_calls.Any(pair => !ReferenceEquals(pair.Value, context.Facts.Calls.GetValueOrDefault(pair.Key))))
			return false;

		if (_nativeAddresses.Count != context.Facts.NativeFunctionAddresses.Count)
			return false;

		if (_nativeAddresses.Any(pair => !MatchesNativeAddress(pair.Key, pair.Value)))
			return false;

		var publications = CaptureEffectPublications(context);
		if (publications.Count != _effectPublications.Count)
			return false;

		if (_effectPublications.Any(pair => !ReferenceEquals(pair.Value, publications.GetValueOrDefault(pair.Key))))
			return false;

		if (_destructors.Count != context.Destructors.Count)
			return false;

		if (_destructors.Any(pair => !MatchesDestructorRevision(pair)))
			return false;

		return _callables.Values.All(callable => callable.MatchesCurrent(context));

		// <summary>
		// Confirms a captured native address entry still matches the live binding.
		// </summary>
		bool MatchesNativeAddress(UnaryExpressionSyntax node, (FunctionSymbol Function, DelegateTypeSymbol Delegate) expected)
		{
			if (!context.Facts.NativeFunctionAddresses.TryGetValue(node, out var address))
				return false;

			if (!ReferenceEquals(expected.Function, address.Function))
				return false;

			return ReferenceEquals(expected.Delegate, address.Delegate);
		}

		// <summary>
		// Confirms a captured destructor revision still matches the live symbol.
		// </summary>
		bool MatchesDestructorRevision(KeyValuePair<TypeIdentity, DestructorRevision> pair)
		{
			if (!context.Destructors.TryGetValue(pair.Key, out var symbol))
				return false;

			return pair.Value.MatchesCurrent(context, symbol);
		}
	}

	/// <summary>
	/// Uses the same publication families as MirCallEffects.Analyze.
	/// Adding a publication can change closure and ambiguity even when
	/// none of the previously published bodies has been replaced.
	/// </summary>
	private static ImmutableDictionary<SyntaxNode, HirBody> CaptureEffectPublications(BindingContext context)
	{
		return context.GetPublishedFunctionDeclarations()
			.Cast<SyntaxNode>()
			.Concat(context.GetPublishedDestructorDeclarations())
			.ToImmutableDictionary(
				declaration => declaration,
				declaration => context.GetHirBody(declaration)!,
				(IEqualityComparer<SyntaxNode>)ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// The physical cleanup adapter selects destruction through the
	/// owner registry, independently of explicit invocation bindings.
	/// Preserve the admitted epilogue, its ordered child projections and
	/// the actual receiver storage, not just the pointer ABI.
	/// </summary>
	private sealed class DestructorRevision
	{
		private readonly FunctionSymbol _symbol;
		private readonly bool _automaticChildren;
		private readonly bool _emptyCompatibility;
		private readonly ImmutableArray<(int Ordinal, TypeIdentity Type)>? _children;
		private readonly StructTypeSymbol? _owner;
		private readonly bool _ownerHasDestructor;
		private readonly TypeLayoutService.StorageQueryKey? _ownerStorage;

		/// <summary>
		/// Captures the admitted destructor epilogue and owner storage facts.
		/// </summary>
		internal DestructorRevision(BindingContext context, FunctionSymbol symbol)
		{
			_symbol = symbol;
			_automaticChildren = context.HasAutomaticDestructorChildren(symbol);
			_emptyCompatibility = context.IsEmptyLocalDestructorForEmission(symbol);
			_children = context.GetDestructorChildPlan(symbol)?.ToImmutableArray();
			_owner = GetOwner(symbol);
			_ownerHasDestructor = _owner?.HasDestructor == true;
			_ownerStorage = _owner is null ? null : context.LayoutService.CaptureStorageQuery(_owner);
		}

		/// <summary>
		/// Rejects a destructor whose admitted epilogue or owner storage has changed.
		/// </summary>
		internal bool MatchesCurrent(BindingContext context, FunctionSymbol symbol)
		{
			if (!ReferenceEquals(_symbol, symbol))
				return false;

			if (_automaticChildren != context.HasAutomaticDestructorChildren(symbol))
				return false;

			if (_emptyCompatibility != context.IsEmptyLocalDestructorForEmission(symbol))
				return false;

			if (!ReferenceEquals(_owner, GetOwner(symbol)))
				return false;

			if (_owner is not null)
			{
				if (_ownerHasDestructor != _owner.HasDestructor)
					return false;

				if (_ownerStorage != context.LayoutService.CaptureStorageQuery(_owner))
					return false;
			}

			var children = context.GetDestructorChildPlan(symbol);

			if (_children is not { } expected)
				return children is null;

			return children is not null && Enumerable.SequenceEqual(expected, children);
		}

		/// <summary>
		/// Selects the struct owner from the destructor's single pointer receiver.
		/// </summary>
		private static StructTypeSymbol? GetOwner(FunctionSymbol symbol)
		{
			if (symbol.Parameters.Count != 1)
				return null;

			return symbol.Parameters[0].Type is PointerTypeSymbol { ReferencedType: StructTypeSymbol owner }
				? owner
				: null;
		}
	}

	/// <summary>
	/// Exact symbol and parameter identities plus the callable policy
	/// read by binding, ownership and physical emission. ABI availability
	/// remains explicit; an unavailable plan does not become a proof.
	/// </summary>
	private sealed class CallableRevision
	{
		private readonly FunctionSymbol _symbol;
		private readonly TypeSymbol _returnType;
		private readonly CallablePolicy _policy;
		private readonly ImmutableArray<ParameterRevision> _parameters;
		private readonly int _declaredParameterStart;
		private readonly bool _captureAbi;
		private readonly AbiSignaturePlan? _abi;
		private readonly bool _localDefinition;
		private readonly ImmutableArray<AbiNoAliasPlan> _definitionNoAlias;
		private readonly ImmutableArray<AbiNoAliasPlan> _declarationNoAlias;
		private readonly ImmutableArray<TypeLayoutService.StorageQueryKey> _storage;

		/// <summary>
		/// Captures the selected callable policy, parameters, storage keys and ABI.
		/// </summary>
		internal CallableRevision(BindingContext context, FunctionSymbol symbol, bool captureAbi, bool localDefinition)
		{
			_symbol = symbol;
			_returnType = symbol.ReturnType;
			_policy = CallablePolicy.Capture(symbol);
			_parameters = symbol.Parameters
				.Select(ParameterRevision.Capture)
				.ToImmutableArray();
			_declaredParameterStart = symbol.DeclaredParameterStart;
			_captureAbi = captureAbi;
			_abi = captureAbi ? CaptureAbi(context, symbol) : null;
			_localDefinition = localDefinition;
			_storage = captureAbi ? CaptureStorage(context, symbol) : [];
			var nativeAbi = _abi?.Kind == AbiSignatureKind.Native ? _abi : null;
			_definitionNoAlias = _abi is not null && localDefinition ? context.AbiPlans.GetDefinitionNoAlias(symbol, nativeAbi).ToImmutableArray() : [];
			_declarationNoAlias = _abi is not null ? context.AbiPlans.GetDefinitionNoAlias(symbol, nativeAbi, false).ToImmutableArray() : [];
		}

		internal AbiSignaturePlan? Abi
		{
			get => _abi;
		}

		internal ImmutableArray<BoundDefaultArgument?> DeclaredDefaults
		{
			get => _parameters
				.Skip(_declaredParameterStart)
				.Select(parameter => parameter.DefaultArgument)
				.ToImmutableArray();
		}

		/// <summary>
		/// Reads a declared parameter default by its offset after the captured start.
		/// </summary>
		internal bool TryGetDeclaredDefault(int index, out BoundDefaultArgument? argument)
		{
			argument = null;

			if (index < 0 || index >= _parameters.Length - _declaredParameterStart)
				return false;

			argument = _parameters[_declaredParameterStart + index].DefaultArgument;

			return true;
		}

		/// <summary>
		/// Reads the frozen no-alias evidence for the requested definition or declaration role.
		/// </summary>
		internal bool TryGetNoAlias(AbiSignaturePlan? nativeAbi, bool isDefinition, out IReadOnlyList<AbiNoAliasPlan> attributes)
		{
			attributes = [];

			if (_abi is null)
				return false;

			if (isDefinition && !_localDefinition)
				return false;

			if (_abi.Kind == AbiSignatureKind.Native)
			{
				if (nativeAbi is null)
					return false;

				if (!_abi.IsCompatibleWith(nativeAbi))
					return false;
			}
			else if (nativeAbi is not null)
			{
				return false;
			}

			attributes = isDefinition ? _definitionNoAlias : _declarationNoAlias;

			return true;
		}

		/// <summary>
		/// Builds the physical definition policy and validates attribute positions.
		/// </summary>
		internal bool TryGetDefinitionPolicy(AbiSignaturePlan abi, out PreparedDefinitionPolicy policy)
		{
			policy = null!;
			var nativeAbi = abi.Kind == AbiSignatureKind.Native ? abi : null;
			if (!TryGetNoAlias(nativeAbi, true, out var attributes))
				return false;

			if (attributes.Any(attribute => attribute.Index < 1 || attribute.Index > abi.PhysicalParameterCount))
				return false;

			policy = new PreparedDefinitionPolicy(_policy.Inline, _policy.NeverInline, _policy.Exported, attributes.ToImmutableArray());

			return true;
		}

		/// <summary>
		/// Checks whether the captured callable still matches the live declaration.
		/// </summary>
		internal bool MatchesCurrent(BindingContext context)
		{
			if (!ReferenceEquals(_returnType, _symbol.ReturnType))
				return false;

			if (_policy != CallablePolicy.Capture(_symbol))
				return false;

			if (_declaredParameterStart != _symbol.DeclaredParameterStart)
				return false;

			if (_parameters.Length != _symbol.Parameters.Count)
				return false;

			if (HasParameterMismatch())
				return false;

			if (!_captureAbi)
				return true;

			if (!_storage.SequenceEqual(CaptureStorage(context, _symbol)))
				return false;

			var current = CaptureAbi(context, _symbol);

			if (_abi is null)
				return current is null;

			if (current is null)
				return false;

			return _abi.IsCompatibleWith(current);
		}

		/// <summary>
		/// Checks whether any captured parameter differs from the live declaration.
		/// </summary>
		private bool HasParameterMismatch()
		{
			for (var index = 0; index < _parameters.Length; index++)
			{
				if (!_parameters[index].Matches(_symbol.Parameters[index]))
					return true;
			}

			return false;
		}

		/// <summary>
		/// Captures the transport kind and signature selected by the symbol policy.
		/// </summary>
		private static AbiSignaturePlan? CaptureAbi(BindingContext context, FunctionSymbol symbol)
		{
			var kind = symbol.IsExtern || symbol.IsNativeAbi || symbol.IsExported ? AbiSignatureKind.Native : AbiSignatureKind.Internal;
			var returnType = symbol.ReturnType;
			var parameterTypes = symbol.Parameters
				.Select(parameter => parameter.Type)
				.ToArray();
			if (context.AbiPlans.TryGetSignature(
				returnType,
				parameterTypes,
				kind,
				symbol.CallingConvention,
				symbol.IsVariadic,
				out var plan))
			{
				return plan;
			}

			return null;
		}

		/// <summary>
		/// A field rearrangement can preserve ABI width and alignment.
		/// Reuse the actual storage query keys, not a new layout algorithm.
		/// </summary>
		private static ImmutableArray<TypeLayoutService.StorageQueryKey> CaptureStorage(BindingContext context, FunctionSymbol symbol)
		{
			return symbol.Parameters
				.Select(parameter => parameter.Type)
				.Prepend(symbol.ReturnType)
				.Select(context.LayoutService.CaptureStorageQuery)
				.ToImmutableArray();
		}
	}

	/// <summary>
	/// Frozen parameter metadata for detecting later declaration mutation.
	/// </summary>
	private sealed record ParameterRevision(ParameterSymbol Symbol, TypeSymbol Type, bool IsNoAlias, bool HasProvenNoAlias, BoundDefaultArgument? DefaultArgument)
	{
		/// <summary>
		/// Captures one parameter from the live callable declaration.
		/// </summary>
		internal static ParameterRevision Capture(ParameterSymbol parameter)
		{
			return new ParameterRevision(parameter, parameter.Type, parameter.IsNoAlias, parameter.HasProvenNoAlias, parameter.DefaultArgument);
		}

		/// <summary>
		/// Compares the captured metadata while requiring the exact parameter symbol.
		/// </summary>
		internal bool Matches(ParameterSymbol parameter)
		{
			if (!ReferenceEquals(Symbol, parameter))
				return false;

			if (!ReferenceEquals(Type, parameter.Type))
				return false;

			if (IsNoAlias != parameter.IsNoAlias)
				return false;

			if (HasProvenNoAlias != parameter.HasProvenNoAlias)
				return false;

			return Equals(DefaultArgument, parameter.DefaultArgument);
		}
	}

	/// <summary>
	/// Frozen callable policy inputs used for revision checks and definition transport.
	/// </summary>
	private sealed record CallablePolicy(CompilationUnitSyntax? Unit, Visibility Visibility, CallableKind Kind, SafetyTier Tier,
		bool UnsafeBody, bool NoAlias, bool NativeAbi, bool Exported, bool Inline, bool NeverInline, bool MustUse,
		string? Intrinsic, string? Convention, string? ImportName, string? ExposeName, string? Library, string? WinPath, string? LinuxPath, string? MacPath)
	{
		/// <summary>
		/// Captures the current callable policy from the live semantic symbol.
		/// </summary>
		internal static CallablePolicy Capture(FunctionSymbol symbol)
		{
			return new CallablePolicy(
				symbol.DeclaringUnit,
				symbol.Visibility,
				symbol.CallableKind,
				symbol.SafetyTier,
				symbol.IsUnsafeBody,
				symbol.IsNoAlias,
				symbol.IsNativeAbi,
				symbol.IsExported,
				symbol.IsInline,
				symbol.IsNeverInline,
				symbol.IsMustUse,
				symbol.IntrinsicName,
				symbol.CallingConvention,
				symbol.ImportName,
				symbol.ExposeName,
				symbol.LibraryName,
				symbol.WinPath,
				symbol.LinuxPath,
				symbol.MacPath);
		}
	}
}

/// <summary>
/// Definition-only linkage and alias attribute evidence frozen by
/// managed preparation. No emitter-side semantic inference is allowed.
/// </summary>
internal sealed record PreparedDefinitionPolicy(bool Inline, bool NeverInline, bool Exported, ImmutableArray<AbiNoAliasPlan> NoAlias);

public sealed partial class BindingContext
{
	/// <summary>
	/// Captures the selected callable inputs without allocating new
	/// identities or repeating overload resolution. Schedule identities
	/// remain distinct from the source adapter's live linkage registry.
	/// </summary>
	internal PreparedCallableRevisions CapturePreparedCallableRevisions(ImmutableArray<PreparedFunctionBody> functions,
		ImmutableArray<PreparedFunctionSignature> signatures)
	{
		var identities = functions
			.Select(function => function.CallableIdentity)
			.Concat(signatures.Select(signature => signature.CallableIdentity))
			.OfType<TypeIdentity>()
			.ToHashSet();
		var symbols = _selectedCallableIdentities
			.Where(pair => identities.Contains(pair.Value))
			.Select(pair => pair.Key);
		var definitionIdentities = functions
			.Select(function => function.CallableIdentity)
			.OfType<TypeIdentity>()
			.ToHashSet();
		var definitions = _selectedCallableIdentities
			.Where(pair => definitionIdentities.Contains(pair.Value))
			.Select(pair => pair.Key);
		var declarations = functions
			.Select(function => function.Source)
			.Concat(signatures.Select(signature => signature.Declaration))
			.Concat(GetPublishedFunctionDeclarations())
			.Concat(GetPublishedDestructorDeclarations())
			.Concat(DeclaredFunctionSymbols.Keys)
			.Distinct<SyntaxNode>(ReferenceEqualityComparer.Instance)
			.ToImmutableDictionary(
				declaration => declaration,
				FindPreparedDeclarationCallable,
				(IEqualityComparer<SyntaxNode>)ReferenceEqualityComparer.Instance);
		var names = functions
			.Select(function => function.EmissionName)
			.Concat(signatures.Select(signature => signature.EmissionName));

		return new PreparedCallableRevisions(
			this,
			symbols,
			definitions,
			names,
			declarations,
			_selectedCallableIdentities.Where(pair => identities.Contains(pair.Value)));
	}

	/// <summary>
	/// Reads the original declaration binding, including a reconstructed
	/// execution container. Missing bindings stay absent.
	/// </summary>
	internal FunctionSymbol? FindPreparedDeclarationCallable(SyntaxNode declaration)
	{
		return FindPreparedCallable(_executionDeclarationOrigins.GetValueOrDefault(declaration, declaration));
	}
}
