using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Layout;

namespace Cvolo.Analysis;

/// <summary>
/// Physical demand of the represented module, not a final admission
/// capability. Retains the authoritative layout query inputs and results
/// for storage, and the existing ABI plans for generated safe thunks.
/// Missing or ambiguous semantic types remain explicit obligations.
/// </summary>
internal sealed class PreparedPhysicalContracts
{
	private readonly ILookup<(TypeIdentity Return, AbiSignatureKind Kind), AbiSignaturePlan> _abiPlans;
	private readonly ImmutableDictionary<TypeSymbol, PreparedPhysicalTypeRevision> _semanticRevisions;

	/// <summary>
	/// Captures the physical storage, layout and callable transport contracts
	/// required by the prepared module without admitting final emission.
	/// </summary>
	internal PreparedPhysicalContracts(BindingContext context, ImmutableArray<MirBody> graphs, ImmutableArray<PreparedGlobalStorage> globals,
		IEnumerable<AbiSignaturePlan>? callableAbi = null)
	{
		Target = context.Target;
		var callablePlans = (callableAbi ?? []).ToArray();
		ReservedRuntimeAbi = CaptureReservedRuntime(context);
		var types = context.CapturePreparedPhysicalTypes();
		Structures = CaptureStructures(context);
		Unions = CaptureUnions(context);
		var declarationDemand = new HashSet<TypeIdentity>();
		var declaredTypes = Structures
			.Cast<TypeSymbol>()
			.Concat(Unions);

		foreach (var type in declaredTypes)
		{
			AddStorageClosure(type, declarationDemand);
		}

		foreach (var abi in callablePlans)
		{
			AddStorageClosure(abi.Return.SemanticType, declarationDemand);

			foreach (var parameter in abi.Parameters)
			{
				AddStorageClosure(parameter.SemanticType, declarationDemand);
			}
		}

		// Runtime signatures use these canonical storage types even
		// in modules with no corresponding source-level call.
		var runtimeStorageTypes = new[]
		{
			TypeSymbol.String,
			TypeSymbol.Int,
			TypeSymbol.UInt,
			TypeSymbol.ULong
		};

		foreach (var type in runtimeStorageTypes)
		{
			AddStorageClosure(type, declarationDemand);
		}

		DeclarationStorage = declarationDemand.ToImmutableDictionary(
			identity => identity,
			identity => CaptureStorage(context, identity, FindType(types, identity)));
		var demand = new HashSet<TypeIdentity>();

		foreach (var graph in graphs)
		{
			demand.UnionWith(graph.StorageShapes.Keys);

			foreach (var shape in graph.StorageShapes.Values.OfType<HirStructShape>())
			{
				demand.UnionWith(shape.Fields.Select(field => field.Type));
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirArrayShape>())
			{
				demand.Add(shape.Element);
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirRawPointerShape>())
			{
				demand.Add(shape.Element);
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirRawUnionShape>())
			{
				demand.UnionWith(shape.Fields.Select(field => field.Type));
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirReferenceShape>())
			{
				demand.Add(shape.Referent);
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirSliceShape>())
			{
				demand.Add(shape.Element);
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirOptionShape>())
			{
				demand.Add(shape.Payload);
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirResultShape>())
			{
				demand.Add(shape.Ok.Payload);
				demand.Add(shape.Err.Payload);
			}

			foreach (var shape in graph.StorageShapes.Values.OfType<HirUnionShape>())
			{
				demand.UnionWith(shape.Variants.Select(variant => variant.Type));
			}

			demand.UnionWith(graph.Locals.Select(local => local.Type));
			demand.UnionWith(graph.GlobalStorage.Values.Select(global => global.Type));
			demand.Add(graph.Signature.ReturnType);
			demand.UnionWith(graph.Signature.Parameters.Select(parameter => parameter.Type));

			foreach (var instruction in graph.Blocks.SelectMany(block => block.Instructions))
			{
				if (instruction is MirValueInstruction value)
				{
					demand.Add(value.Type);
				}
				else if (instruction is MirPlaceInstruction place)
				{
					demand.Add(place.Type);
				}
			}
		}

		var native = graphs
			.SelectMany(CaptureNativeDemand)
			.ToHashSet();

		foreach (var identity in native)
		{
			demand.UnionWith(identity.EnumerateTypes());
		}

		if (HasFormatSink(graphs))
		{
			var formatters = types
				.SelectMany(group => group)
				.OfType<StructTypeSymbol>()
				.Where(type => type.IsCanonicalFormatter)
				.ToArray();
			if (formatters.Length == 1)
			{
				Formatter = formatters[0].Identity;
				demand.Add(formatters[0].Identity);
			}
		}

		foreach (var global in globals)
		{
			AddStorageClosure(global.Type, demand);
		}

		// Shape and operation identities can introduce storage that never
		// appears in a declaration signature. Close those roots over their
		// embedded storage too; an opaque pointer does not embed its referent.
		var storageClosure = new HashSet<TypeIdentity>();

		foreach (var identity in demand)
		{
			if (FindType(types, identity) is { } type)
			{
				AddStorageClosure(type, storageClosure);
			}
		}

		demand.UnionWith(storageClosure);
		demand.Remove(TypeSymbol.Void.Identity);
		Storage = demand.ToImmutableDictionary(
			identity => identity,
			identity => CaptureStorage(context, identity, FindType(types, identity)));
		// Layout queries do not include all semantic facts used by transport.
		// Keep those facts separately, including declaration-only types.
		var roots = Storage.Values
			.Concat(DeclarationStorage.Values)
			.Where(receipt => receipt.Symbol is not null)
			.DistinctBy(receipt => receipt.Identity)
			.ToArray();
		_semanticRevisions = CaptureSemanticRevisions(roots.SelectMany(receipt => types[receipt.Identity]));
		TypeRevisions = roots.ToImmutableDictionary(receipt => receipt.Identity, receipt => _semanticRevisions[receipt.Symbol!]);
		NativeAbi = native.ToImmutableDictionary(identity => identity, identity => CaptureNativeAbi(context, identity, types));
		SafeDelegateAbi = graphs
			.SelectMany(graph => graph.StorageShapes.Values.OfType<HirDelegateShape>())
			.Where(shape => shape.NativeAbi is null)
			.Select(shape => shape.Type)
			.Distinct()
			.ToImmutableDictionary(identity => identity, identity => CaptureSafeDelegateAbi(context, identity, types));
		ConstructorAbi = graphs
			.Where(graph => graph.ConstructorOwner is not null)
			.ToImmutableDictionary(
				graph => graph,
				graph => CaptureBodyAbi(context, graph, types, AbiSignatureKind.Internal),
				(IEqualityComparer<MirBody>)ReferenceEqualityComparer.Instance);
		GeneratedAbi = graphs
			.Where(graph => graph.LambdaOrigin is not null || graph.ForwardingThunk is not null)
			.ToImmutableDictionary(
				graph => graph,
				graph => CaptureThunkAbi(context, graph, types),
				(IEqualityComparer<MirBody>)ReferenceEqualityComparer.Instance);
		_abiPlans = callablePlans
			.Concat(NativeAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(GeneratedAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(SafeDelegateAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(ConstructorAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(ReservedRuntimeAbi.Values.OfType<AbiSignaturePlan>())
			.ToLookup(plan => (plan.Return.SemanticType.Identity, plan.Kind));
	}

	internal TargetContext Target { get; }
	internal TypeIdentity? Formatter { get; }

	/// <summary>
	/// Frozen native contracts for compiler-reserved names. Reservation
	/// does not imply emission; demand is selected by module verification.
	/// </summary>
	internal ImmutableDictionary<string, AbiSignaturePlan?> ReservedRuntimeAbi { get; }
	internal bool HasUnavailableRuntimeContracts
	{
		get => ReservedRuntimeAbi.Values.Any(plan => plan is null);
	}

	internal ImmutableArray<StructTypeSymbol> Structures { get; }
	internal ImmutableArray<UnionTypeSymbol> Unions { get; }
	internal ImmutableDictionary<TypeIdentity, PreparedStorageReceipt> DeclarationStorage { get; }
	internal ImmutableDictionary<TypeIdentity, PreparedPhysicalTypeRevision> TypeRevisions { get; }

	/// <summary>
	/// Retain logical referents and callable component types without
	/// introducing additional physical layout or executable demand.
	/// Recursive type references are visited once by exact symbol identity.
	/// </summary>
	private static ImmutableDictionary<TypeSymbol, PreparedPhysicalTypeRevision> CaptureSemanticRevisions(IEnumerable<TypeSymbol> roots)
	{
		var result = ImmutableDictionary.CreateBuilder<TypeSymbol, PreparedPhysicalTypeRevision>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<TypeSymbol>(roots);

		while (pending.TryPop(out var type))
		{
			if (result.ContainsKey(type))
				continue;

			var revision = PreparedPhysicalTypeRevision.Capture(type);
			result.Add(type, revision);

			if (type.Identity.IsDependent)
				continue;

			foreach (var related in revision.RelatedTypes)
			{
				pending.Push(related);
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Read the frozen logical contract for the exact selected symbol.
	/// A structurally equal replacement is not a receipt for that symbol.
	/// </summary>
	internal bool TryGetTypeRevision(TypeSymbol type, out PreparedPhysicalTypeRevision revision)
	{
		return _semanticRevisions.TryGetValue(type, out revision!);
	}

	/// <summary>
	/// Declaration-only aggregates still need concrete transport even
	/// when no executable graph mentions them.
	/// </summary>
	internal bool HasUnavailableDeclarationContracts
	{
		get => DeclarationStorage.Values.Any(IsUnavailableStorage);
	}

	/// <summary>
	/// Identifies missing concrete storage and ABI families without
	/// manufacturing a contract for a dependent or unavailable type.
	/// </summary>
	internal string DescribeUnavailableContracts()
	{
		var storage = Storage.Values
			.Concat(DeclarationStorage.Values)
			.Where(IsUnavailableStorage)
			.Select(receipt => receipt.Symbol?.Name ?? receipt.Identity.ToString())
			.Distinct();
		var description = $"storage: {string.Join(", ", storage)}; delegate={SafeDelegateAbi.Values.Count(plan => plan is null)}, constructor={ConstructorAbi.Values.Count(plan => plan is null)}, generated={GeneratedAbi.Values.Count(plan => plan is null)}, native={NativeAbi.Values.Count(plan => plan is null)}";

		return description;
	}

	/// <summary>
	/// A concrete size alone cannot authorize aggregate realization.
	/// Both declaration and executable storage require their full plan.
	/// </summary>
	private static bool IsUnavailableStorage(PreparedStorageReceipt receipt)
	{
		if (receipt.Layout is null)
			return true;

		if (receipt.Symbol is StructTypeSymbol && receipt.Structure is null)
			return true;

		return receipt.Symbol is UnionTypeSymbol && receipt.Union is null;
	}

	/// <summary>
	/// Reads the frozen storage receipt from executable or declaration demand.
	/// </summary>
	internal bool TryGetStorage(TypeIdentity identity, out PreparedStorageReceipt receipt)
	{
		if (Storage.TryGetValue(identity, out receipt!))
			return true;

		return DeclarationStorage.TryGetValue(identity, out receipt!);
	}

	/// <summary>
	/// Reads a captured concrete layout for the exact semantic symbol.
	/// Intended for physical consumers after ValidateForEmission.
	/// An absent receipt remains unavailable; it is not a verified fact.
	/// </summary>
	internal bool TryGetLayout(TypeSymbol type, out TypeLayout layout)
	{
		layout = default;

		if (!TryGetStorage(type.Identity, out var receipt))
			return false;

		if (!SameStorageType(receipt.Symbol, type))
			return false;

		if (receipt.Layout is not { } concrete)
			return false;

		layout = concrete;

		return true;
	}

	/// <summary>
	/// Reads the original authoritative struct plan without recomputing
	/// physical field order at the backend boundary.
	/// </summary>
	internal bool TryGetStructPlan(StructTypeSymbol type, out StructLayoutPlan plan)
	{
		plan = null!;

		if (!TryGetStorage(type.Identity, out var receipt))
			return false;

		if (!ReferenceEquals(receipt.Symbol, type))
			return false;

		if (receipt.Structure is not { } concrete)
			return false;

		plan = concrete;

		return true;
	}

	/// <summary>
	/// Reads the captured logical field schedule, not the live symbol list.
	/// Field names and type references are immutable on each selected slot.
	/// </summary>
	internal bool TryGetStructFields(StructTypeSymbol type, out ImmutableArray<StructFieldSymbol> fields)
	{
		fields = default;

		if (!TryGetStorage(type.Identity, out var receipt))
			return false;

		if (!ReferenceEquals(receipt.Symbol, type))
			return false;

		if (receipt.Structure is null)
			return false;

		if (!TypeRevisions.TryGetValue(type.Identity, out var revision))
			return false;

		fields = revision.StructFields;

		return true;
	}

	/// <summary>
	/// Reads the original union representation, including the selected
	/// alignment carrier and tag placement.
	/// </summary>
	internal bool TryGetUnionPlan(UnionTypeSymbol type, out UnionLayoutPlan plan)
	{
		plan = null!;

		if (!TryGetStorage(type.Identity, out var receipt))
			return false;

		if (!ReferenceEquals(receipt.Symbol, type))
			return false;

		if (receipt.Union is not { } concrete)
			return false;

		plan = concrete;

		return true;
	}

	/// <summary>
	/// Resolves a union variant against the prepared declaration order.
	/// </summary>
	internal bool TryGetUnionVariantOrdinal(UnionTypeSymbol type, string name, out int ordinal)
	{
		ordinal = -1;

		if (!TryGetStorage(type.Identity, out var receipt))
			return false;

		if (!ReferenceEquals(receipt.Symbol, type))
			return false;

		if (receipt.Union is null)
			return false;

		if (!TypeRevisions.TryGetValue(type.Identity, out var revision))
			return false;

		return revision.TryGetUnionVariantOrdinal(name, out ordinal);
	}

	/// <summary>
	/// Reads a previously captured physical transport for exact semantic
	/// types, target, ABI family, convention and variadic policy. Sharing
	/// a transport never establishes callable or generated-body identity.
	/// Use only after the enclosing preparation or module has been validated.
	/// </summary>
	internal bool TryGetAbi(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind,
		string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		plan = null!;
		var convention = kind == AbiSignatureKind.Native ? callingConvention ?? "C" : callingConvention;

		foreach (var candidate in _abiPlans[(returnType.Identity, kind)])
		{
			if (!candidate.Target.Equals(Target))
				continue;

			if (!SameStorageType(candidate.Return.SemanticType, returnType))
				continue;

			if (!string.Equals(candidate.CallingConvention, convention, StringComparison.Ordinal))
				continue;

			if (candidate.IsVariadic != isVariadic)
				continue;

			if (candidate.Parameters.Count != parameters.Count)
				continue;

			if (HasParameterMismatch(candidate, parameters))
				continue;

			if (plan is not null && !plan.IsCompatibleWith(candidate))
				throw new InvalidOperationException("Conflicting prepared ABI transport plans.");

			plan ??= candidate;
		}

		return plan is not null;
	}

	/// <summary>
	/// Include every physically embedded field even if no graph uses
	/// the declaration. Opaque pointer referents do not occupy storage.
	/// </summary>
	private static void AddStorageClosure(TypeSymbol type, HashSet<TypeIdentity> demand)
	{
		if (type.Identity.Equals(TypeSymbol.Void.Identity))
			return;

		if (!demand.Add(type.Identity))
			return;

		switch (type)
		{
			case StructTypeSymbol { IsCanonicalFormatter: false } structure:
				foreach (var field in structure.StorageFields)
				{
					AddStorageClosure(field.Type, demand);
				}

				break;

			case UnionTypeSymbol { IsNpoEligible: false } union:
				foreach (var field in union.Fields.Where(field => !field.IsVoidVariant))
				{
					AddStorageClosure(field.Type, demand);
				}

				break;

			case ArrayTypeSymbol array:
				AddStorageClosure(array.ElementType, demand);
				break;

			case EnumTypeSymbol enumeration:
				AddStorageClosure(enumeration.StorageType, demand);
				break;
		}
	}

	/// <summary>
	/// Selects source-declared struct types that are not compile-time-only
	/// or generic templates requiring separate physical contracts.
	/// </summary>
	private static ImmutableArray<StructTypeSymbol> CaptureStructures(BindingContext context)
	{
		return context.StructTypes.Values
			.Where(type => IsPreparedStructType(context, type))
			.ToImmutableArray();
	}

	/// <summary>
	/// Checks whether a struct registration participates in prepared layouts.
	/// </summary>
	private static bool IsPreparedStructType(BindingContext context, StructTypeSymbol type)
	{
		if (context.CompileTimeOnlyBuiltinTypes.Contains(type.Name))
			return false;

		return !context.GenericStructTemplates.ContainsKey(type.Name);
	}

	/// <summary>
	/// Selects source-declared union types that are not compile-time-only
	/// or generic templates requiring separate physical contracts.
	/// </summary>
	private static ImmutableArray<UnionTypeSymbol> CaptureUnions(BindingContext context)
	{
		return context.UnionTypes.Values
			.Where(type => IsPreparedUnionType(context, type))
			.ToImmutableArray();
	}

	/// <summary>
	/// Checks whether a union registration participates in prepared layouts.
	/// </summary>
	private static bool IsPreparedUnionType(BindingContext context, UnionTypeSymbol type)
	{
		if (context.CompileTimeOnlyBuiltinTypes.Contains(type.Name))
			return false;

		return !context.GenericUnionTemplates.ContainsKey(type.Name);
	}

	/// <summary>
	/// Checks whether any represented graph contains a formatting sink that
	/// requires a canonical formatter storage contract.
	/// </summary>
	private static bool HasFormatSink(ImmutableArray<MirBody> graphs)
	{
		foreach (var graph in graphs)
		{
			foreach (var block in graph.Blocks)
			{
				foreach (var instruction in block.Instructions)
				{
					if (instruction is MirFormatSink)
						return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Checks whether the selected transport parameter types diverge from
	/// the requested exact semantic parameter list.
	/// </summary>
	private static bool HasParameterMismatch(AbiSignaturePlan candidate, IReadOnlyList<TypeSymbol> parameters)
	{
		for (var index = 0; index < candidate.Parameters.Count; index++)
		{
			if (!SameStorageType(candidate.Parameters[index].SemanticType, parameters[index]))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Reports whether a fresh plan no longer satisfies the captured plan slot.
	/// </summary>
	private static bool HasAbiMismatch(AbiSignaturePlan? expected, AbiSignaturePlan? current)
	{
		if (expected is null)
			return current is not null;

		return current is null || !expected.IsCompatibleWith(current);
	}

	internal ImmutableDictionary<TypeIdentity, PreparedStorageReceipt> Storage { get; }
	internal ImmutableDictionary<MirBody, AbiSignaturePlan?> GeneratedAbi { get; }
	internal ImmutableDictionary<MirBody, AbiSignaturePlan?> ConstructorAbi { get; }
	internal ImmutableDictionary<AbiSignatureIdentity, AbiSignaturePlan?> NativeAbi { get; }
	internal ImmutableDictionary<TypeIdentity, AbiSignaturePlan?> SafeDelegateAbi { get; }

	/// <summary>
	/// Absence is not concrete layout or ABI evidence. This inventory
	/// is deliberately separate from structural graph coverage.
	/// </summary>
	internal bool HasUnavailableContracts
	{
		get
		{
			if (Storage.Values.Any(IsUnavailableStorage))
				return true;

			if (SafeDelegateAbi.Values.Any(plan => plan is null))
				return true;

			if (ConstructorAbi.Values.Any(plan => plan is null))
				return true;

			if (GeneratedAbi.Values.Any(plan => plan is null))
				return true;

			return NativeAbi.Values.Any(plan => plan is null);
		}
	}

	/// <summary>
	/// Rejects logical type mutations after verification without retaining
	/// the binding context, enumerating only the captured semantic roots.
	/// </summary>
	internal void ValidateFrozenRevisions()
	{
		foreach (var (type, revision) in _semanticRevisions)
		{
			if (!revision.Matches(type))
				throw new InvalidOperationException("Verified module has a changed physical type revision.");
		}
	}

	/// <summary>
	/// The legacy emitter still reads mutable symbols. Reject changed
	/// storage query inputs or generated transport before it can do so.
	/// A previously unavailable contract is not upgraded by this check.
	/// </summary>
	internal bool MatchesCurrent(BindingContext context)
	{
		if (!ReferenceEquals(Target, context.Target))
			return false;

		if (!Enumerable.SequenceEqual<StructTypeSymbol>(Structures, CaptureStructures(context), ReferenceEqualityComparer.Instance))
			return false;

		if (!Enumerable.SequenceEqual<UnionTypeSymbol>(Unions, CaptureUnions(context), ReferenceEqualityComparer.Instance))
			return false;

		var types = context.CapturePreparedPhysicalTypes();

		foreach (var (identity, receipt) in Storage.Concat(DeclarationStorage))
		{
			var type = FindType(types, identity);
			if (!SameStorageType(type, receipt.Symbol))
				return false;

			if (type is not null && receipt.Query != context.LayoutService.CaptureStorageQuery(type))
				return false;
		}

		if (_semanticRevisions.Any(pair => !pair.Value.Matches(pair.Key)))
			return false;

		var runtime = CaptureReservedRuntime(context);

		foreach (var (name, expected) in ReservedRuntimeAbi)
		{
			var current = runtime[name];
			if (HasAbiMismatch(expected, current))
				return false;
		}

		foreach (var (graph, expected) in ConstructorAbi)
		{
			var current = CaptureBodyAbi(context, graph, types, AbiSignatureKind.Internal);
			if (HasAbiMismatch(expected, current))
				return false;
		}

		foreach (var (graph, expected) in GeneratedAbi)
		{
			var current = CaptureThunkAbi(context, graph, types);
			if (HasAbiMismatch(expected, current))
				return false;
		}

		foreach (var (identity, expected) in SafeDelegateAbi)
		{
			var current = CaptureSafeDelegateAbi(context, identity, types);
			if (HasAbiMismatch(expected, current))
				return false;
		}

		foreach (var (identity, expected) in NativeAbi)
		{
			var current = CaptureNativeAbi(context, identity, types);
			if (HasAbiMismatch(expected, current))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Collects explicit native transport from the already selected MIR
	/// operations, native export contract and delegate storage shapes.
	/// The identity includes fixed arguments and variadic policy; actual
	/// variadic promotions remain in the checked operation.
	/// </summary>
	private static IEnumerable<AbiSignatureIdentity> CaptureNativeDemand(MirBody graph)
	{
		if (graph.NativeExport is { } export)
		{
			yield return export.Abi;
		}

		foreach (var shape in graph.StorageShapes.Values.OfType<HirDelegateShape>())
		{
			if (shape.NativeAbi is { } abi)
			{
				yield return abi;
			}
		}

		foreach (var instruction in graph.Blocks.SelectMany(block => block.Instructions))
		{
			var abi = instruction switch
			{
				MirNativeInvoke call => call.Abi,
				MirNativeFunctionAddress address => address.Abi,
				MirDelegateInvoke call => call.NativeAbi,
				_ => null
			};
			if (abi is not null)
			{
				yield return abi;
			}
		}
	}

	/// <summary>
	/// Capture the current reserved runtime transport alongside the other
	/// physical receipts. Unavailable signatures remain explicit gaps;
	/// transitional preparation does not acquire a new runtime policy.
	/// </summary>
	private static ImmutableDictionary<string, AbiSignaturePlan?> CaptureReservedRuntime(BindingContext context)
	{
		var size = context.Target.PointerBytes == 8 ? TypeSymbol.ULong : TypeSymbol.UInt;
		var result = ImmutableDictionary.CreateBuilder<string, AbiSignaturePlan?>(StringComparer.Ordinal);
		Add("malloc", TypeSymbol.String, [size]);
		Add("free", TypeSymbol.Void, [TypeSymbol.String]);
		Add("puts", TypeSymbol.Int, [TypeSymbol.String]);
		Add("exit", TypeSymbol.Void, [TypeSymbol.Int]);
		Add("memset", TypeSymbol.String, [TypeSymbol.String, TypeSymbol.Int, size]);

		return result.ToImmutable();

		// <summary>
		// Resolves one reserved runtime signature without substituting a conflicting plan.
		// </summary>
		void Add(string name, TypeSymbol returnType, TypeSymbol[] parameters)
		{
			AbiSignaturePlan? plan = null;

			try
			{
				if (context.AbiPlans.TryGetSignature(returnType, parameters, AbiSignatureKind.Native, null, false, out var abi))
				{
					if (abi.Target.Equals(context.Target))
					{
						plan = abi;
					}
				}
			}
			catch (LayoutPlanConflictException)
			{
				// Do not substitute a different physical signature.
			}

			result.Add(name, plan);
		}
	}

	/// <summary>
	/// Captures the nominal safe delegate's invocation ABI even when the
	/// current graph receives the callable from another body.
	/// </summary>
	private static AbiSignaturePlan? CaptureSafeDelegateAbi(BindingContext context, TypeIdentity identity, ILookup<TypeIdentity, TypeSymbol> types)
	{
		if (FindType(types, identity) is not DelegateTypeSymbol { IsNative: false } symbol)
			return null;

		try
		{
			var returnType = symbol.ReturnType;
			var parameterTypes = symbol.Parameters
				.Select(parameter => parameter.Type)
				.ToArray();
			if (context.AbiPlans.TryGetSignature(
				returnType,
				parameterTypes,
				AbiSignatureKind.SafeDelegateThunk,
				null,
				false,
				out var abi))
			{
				return abi;
			}

			return null;
		}
		catch (LayoutPlanConflictException)
		{
			return null;
		}
	}

	/// <summary>
	/// Resolves the frozen native signature identity against the prepared
	/// semantic type table without coalescing conflicting plans.
	/// </summary>
	private static AbiSignaturePlan? CaptureNativeAbi(BindingContext context, AbiSignatureIdentity identity, ILookup<TypeIdentity, TypeSymbol> types)
	{
		try
		{
			return identity.ResolvePreparedPlan(context.AbiPlans, type => FindType(types, type));
		}
		catch (LayoutPlanConflictException)
		{
			return null;
		}
	}

	/// <summary>
	/// Selects the single unambiguous semantic symbol for a storage identity.
	/// </summary>
	private static TypeSymbol? FindType(ILookup<TypeIdentity, TypeSymbol> types, TypeIdentity identity)
	{
		var candidates = types[identity].ToArray();
		if (candidates.Length == 0)
			return null;

		var selected = candidates[0];

		return candidates.All(candidate => SameStorageType(selected, candidate)) ? selected : null;
	}

	/// <summary>
	/// Compound descriptors can be constructed independently by binding
	/// and inference. They denote the same storage only when every
	/// wrapper policy agrees and the terminal nominal symbol is exact.
	/// Never equate independent nominal declarations or infer a layout.
	/// </summary>
	private static bool SameStorageType(TypeSymbol? first, TypeSymbol? second)
	{
		if (ReferenceEquals(first, second))
			return true;

		if (first is null || second is null)
			return false;

		if (!first.Identity.Equals(second.Identity))
			return false;

		if (first.Visibility != second.Visibility)
			return false;

		if (first.IsDeclaredError != second.IsDeclaredError)
			return false;

		if (first.OpenApplication is not null || second.OpenApplication is not null)
			return false;

		return (first, second) switch
		{
			(ArrayTypeSymbol left, ArrayTypeSymbol right) => left.Size == right.Size && SameStorageType(left.ElementType, right.ElementType),
			(SliceTypeSymbol left, SliceTypeSymbol right) => SameStorageType(left.ElementType, right.ElementType),
			(PointerTypeSymbol left, PointerTypeSymbol right) => left.IsMutable == right.IsMutable && SameStorageType(left.ReferencedType, right.ReferencedType),
			(RawPointerTypeSymbol left, RawPointerTypeSymbol right) => SameStorageType(left.ElementType, right.ElementType),
			_ => false
		};
	}

	/// <summary>
	/// Captures the concrete layout, aggregate plans and layout query key
	/// for one exact semantic storage identity.
	/// </summary>
	private static PreparedStorageReceipt CaptureStorage(BindingContext context, TypeIdentity identity, TypeSymbol? type)
	{
		if (type is null)
			return new PreparedStorageReceipt(identity, null, null, null, null, null);

		var query = context.LayoutService.CaptureStorageQuery(type);

		try
		{
			if (!context.LayoutService.TryGetLayout(type, out var layout))
				return new PreparedStorageReceipt(identity, type, query, null, null, null);

			var structure = type is StructTypeSymbol structType ? context.LayoutService.GetStructPlan(structType) : null;
			var union = type is UnionTypeSymbol unionType ? context.LayoutService.GetUnionPlan(unionType) : null;

			return new PreparedStorageReceipt(identity, type, query, layout, structure, union);
		}
		catch (LayoutPlanConflictException)
		{
			// Never substitute a consumer layout for a conflicting
			// producer contract. Final admission must reject this gap.
			return new PreparedStorageReceipt(identity, type, query, null, null, null);
		}
	}

	/// <summary>
	/// A generated body uses the safe thunk ABI, including its hidden
	/// context parameter. Its logical visible parameters are unchanged.
	/// </summary>
	private static AbiSignaturePlan? CaptureThunkAbi(BindingContext context, MirBody graph, ILookup<TypeIdentity, TypeSymbol> types)
	{
		return CaptureBodyAbi(context, graph, types, AbiSignatureKind.SafeDelegateThunk);
	}

	/// <summary>
	/// A constructor has a physical void body with an explicit receiver.
	/// Its nominal formation result is not the declaration return ABI.
	/// </summary>
	private static AbiSignaturePlan? CaptureBodyAbi(BindingContext context, MirBody graph, ILookup<TypeIdentity, TypeSymbol> types, AbiSignatureKind kind)
	{
		var result = FindType(types, graph.Signature.ReturnType);
		var parameters = graph.Signature.Parameters.Select(parameter => FindType(types, parameter.Type)).ToArray();
		if (result is null || parameters.Any(parameter => parameter is null))
			return null;

		try
		{
			var selectedParameters = parameters
				.OfType<TypeSymbol>()
				.ToArray();
			if (!context.AbiPlans.TryGetSignature(result, selectedParameters, kind, null, false, out var plan))
				return null;

			if (!Equals(plan.Return.OwnershipState, graph.Signature.ReturnArrayState))
				return null;

			if (HasOwnershipMismatch(plan, graph))
				return null;

			return plan;
		}
		catch (LayoutPlanConflictException)
		{
			return null;
		}
	}

	/// <summary>
	/// Checks whether any transport parameter still carries a different
	/// ownership state than the selected MIR signature requests.
	/// </summary>
	private static bool HasOwnershipMismatch(AbiSignaturePlan plan, MirBody graph)
	{
		for (var index = 0; index < plan.Parameters.Count; index++)
		{
			if (!Equals(plan.Parameters[index].OwnershipState, graph.Signature.Parameters[index].ArrayState))
				return true;
		}

		return false;
	}
}

/// <summary>
/// Exact selected semantic storage identity and frozen physical facts.
/// The query key includes shape, layout policy and imported plan input,
/// rather than only the resulting size and alignment.
/// </summary>
internal sealed record PreparedStorageReceipt(TypeIdentity Identity, TypeSymbol? Symbol, TypeLayoutService.StorageQueryKey? Query,
	TypeLayout? Layout, StructLayoutPlan? Structure, UnionLayoutPlan? Union);

public sealed partial class BindingContext
{
	/// <summary>
	/// Indexes existing canonical type registrations by semantic identity
	/// without resolving a source name or materializing a new type.
	/// Distinct nominal registrations remain ambiguous; storage matching
	/// separately checks equivalent compound descriptors.
	/// </summary>
	internal ILookup<TypeIdentity, TypeSymbol> CapturePreparedPhysicalTypes()
	{
		TypeSymbol[] primitives =
		[
			TypeSymbol.Void, TypeSymbol.Int, TypeSymbol.UInt, TypeSymbol.Long, TypeSymbol.ULong,
			TypeSymbol.Short, TypeSymbol.UShort, TypeSymbol.Byte, TypeSymbol.SByte, TypeSymbol.NInt,
			TypeSymbol.NUInt, TypeSymbol.Float, TypeSymbol.Double, TypeSymbol.Bool, TypeSymbol.String, TypeSymbol.Char, TypeSymbol.NChar
		];
		// Standalone externs and extension methods are registered in the
		// candidate tables even when no body or call expression selects them.
		// Their prepared declaration ABI still demands their exact types.
		var callableSymbols = DeclaredFunctionSymbols.Values
			.Concat(MonomorphizedFunctions.Values)
			.Concat(OverloadedFunctions.Values.SelectMany(candidates => candidates))
			.Concat(AssociatedFunctions.Values.SelectMany(candidates => candidates))
			.Concat(Facts.Calls.Values)
			.Concat(Destructors.Values)
			.Concat(Facts.FunctionConversions.Values)
			.Concat(Facts.NativeFunctionAddresses.Values.Select(address => address.Function))
			.Distinct<FunctionSymbol>(ReferenceEqualityComparer.Instance);
		var callableTypes = callableSymbols.SelectMany(SelectCallableTypes);
		var roots = primitives
			.Concat(StructTypes.Values)
			.Concat(UnionTypes.Values)
			.Concat(EnumTypes.Values)
			.Concat(DelegateTypes.Values)
			.Concat(_constructedTypes.Values)
			.Concat(_compoundSymbols.Values)
			.Concat(GlobalVariables.Select(entry => entry.Symbol.Type))
			.Concat(VariableSymbols.Values.Select(symbol => symbol.Type))
			.Concat(callableTypes);
		var visited = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<TypeSymbol>(roots);

		while (pending.TryPop(out var type))
		{
			if (!visited.Add(type))
				continue;

			if (type.Identity.IsDependent)
				continue;

			foreach (var related in PreparedPhysicalTypeRevision.Capture(type).RelatedTypes)
			{
				pending.Push(related);
			}
		}

		return visited.ToLookup(type => type.Identity);

		// <summary>
		// Projects the return type followed by the parameter types of one callable.
		// </summary>
		IEnumerable<TypeSymbol> SelectCallableTypes(FunctionSymbol symbol)
		{
			return symbol.Parameters
				.Select(parameter => parameter.Type)
				.Prepend(symbol.ReturnType);
		}
	}
}
