using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Whole-module admission for the first physical MIR consumer. This is
/// intentionally not the general VerifiedModule capability. Every root
/// must have an issued proof, concrete physical transport and an entirely
/// supported instruction/terminator inventory before emission begins.
/// </summary>
internal sealed class MirScalarModulePlan
{
	private MirScalarModulePlan(ImmutableArray<Body> bodies, ImmutableDictionary<TypeIdentity, TypeSymbol> types,
		ImmutableDictionary<TypeIdentity, StructLayoutPlan> structures)
	{
		Bodies = bodies;
		Types = types;
		Structures = structures;
		ByCallable = bodies.ToImmutableDictionary(body => body.Graph.Signature.Callable);
	}

	internal sealed record Body(string Name, MirBody Graph, AbiSignaturePlan Abi);

	internal ImmutableArray<Body> Bodies { get; }
	internal ImmutableDictionary<TypeIdentity, TypeSymbol> Types { get; }
	internal ImmutableDictionary<TypeIdentity, StructLayoutPlan> Structures { get; }
	internal ImmutableDictionary<TypeIdentity, Body> ByCallable { get; }

	internal static MirScalarModulePlan Create(PreparedExecutableCompilation compilation)
	{
		if (!compilation.Coverage.Gaps.IsEmpty || compilation.Functions.IsEmpty
			|| compilation.Globals.Any(global => global.IsForeign || !global.DefinesStorage || !ScalarPrimitiveFacts.IsScalar(global.Type.Identity))
			|| !compilation.Dependencies.StaticRelocations.IsEmpty
			|| compilation.PhysicalContracts.HasUnavailableContracts
			|| compilation.Coverage.Proofs.Length != compilation.Functions.Length
			|| compilation.Signatures.Any(signature => signature.IsExternalDeclaration || signature.ForceExternalDefinition
				|| signature.ExportAlias is not null || signature.Initializer is not null
				|| !compilation.Functions.Any(definition => definition.CallableIdentity is not null
					&& definition.CallableIdentity.Equals(signature.CallableIdentity) && definition.EmissionName == signature.EmissionName)))
			throw new InvalidOperationException("Scalar MIR module has unresolved or unsupported module demand.");

		var types = ImmutableDictionary.CreateBuilder<TypeIdentity, TypeSymbol>();
		types.Add(TypeSymbol.Void.Identity, TypeSymbol.Void);
		var bodies = ImmutableArray.CreateBuilder<Body>();
		var structures = ImmutableDictionary.CreateBuilder<TypeIdentity, StructLayoutPlan>();
		foreach (var root in compilation.Dependencies.Roots)
		{
			var graph = root.Graph;
			if (graph is null || !compilation.Coverage.Proofs.Any(proof => ReferenceEquals(proof.Graph, graph)
					&& ReferenceEquals(proof.Source, root.Hir) && proof.MatchesGraph()))
				throw new InvalidOperationException("Scalar MIR root has no exact strict proof.");

			var captured = new HashSet<TypeIdentity>();
			if (graph.Receiver is not null && graph.DestructorOwner is null || graph.ConstructorOwner is not null
				|| graph.DestructorOwner is { } destructorOwner && !IsSupportedOwner(graph, destructorOwner)
				|| graph.NativeExport is not null || graph.LambdaOrigin is not null || graph.ForwardingThunk is not null
				|| graph.HasDelegation || graph.AllowsUnsafe || !graph.CaptureSlots.IsEmpty
				|| graph.CleanupActions.Any(action => action.IsStacked)
				|| graph.GlobalStorage.Values.Any(global => global.IsForeign || !ScalarPrimitiveFacts.IsScalar(global.Type))
				|| graph.Scopes.Any(scope => scope.IsUnsafe)
				|| graph.Locals.Any(local => !CaptureType(graph, local.Type, captured))
				|| !CaptureType(graph, graph.Signature.ReturnType, captured)
				|| graph.Signature.Parameters.Any(parameter => parameter.PassingMode is not (HirPassingMode.Value or HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
					|| !CaptureType(graph, parameter.Type, captured)))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {root.Definition.EmissionName}.");

			foreach (var block in graph.Blocks)
			{
				if (!SupportsTerminator(graph, block.Terminator)
					|| MirControlFlow.Successors(block.Terminator).Any(edge => !SupportsCleanup(graph, edge.CleanupOperations))
					|| MirControlFlow.Successors(block.Terminator).Select(edge => edge.Target).Distinct().Count() != MirControlFlow.Successors(block.Terminator).Count())
					throw new InvalidOperationException($"Unsupported scalar MIR terminator: {block.Terminator.GetType().Name}.");

				foreach (var instruction in block.Instructions)
				{
					if (instruction is MirValueInstruction value && !CaptureType(graph, value.Type, captured)
						|| instruction is MirPlaceInstruction place && !CaptureType(graph, place.Type, captured)
						|| instruction is MirHeapReserve reserve && (!CaptureType(graph, reserve.AllocatedType, captured)
							|| MirTypeContracts.IsOwned(reserve.Type, graph.StorageShapes) && !IsLeafOwner(graph, reserve.Type))
						|| !SupportsInstruction(graph, instruction))
						throw new InvalidOperationException($"Unsupported scalar MIR instruction: {instruction.GetType().Name}.");
				}
			}

			var signature = graph.Signature;
			if (!compilation.TryGetPreparedAbi(types[signature.ReturnType], signature.Parameters.Select(parameter => types[parameter.Type]).ToArray(),
					AbiSignatureKind.Internal, null, false, out var abi)
				|| abi.HasHiddenContext || abi.PhysicalParameterCount != signature.Parameters.Length
				|| !Equals(abi.Return.OwnershipState, signature.ReturnArrayState)
				|| !Enumerable.SequenceEqual(abi.Parameters.Select(parameter => parameter.OwnershipState), signature.Parameters.Select(parameter => parameter.ArrayState)))
				throw new InvalidOperationException("Scalar MIR body has no prepared direct ABI.");

			bodies.Add(new Body(root.Definition.EmissionName, graph, abi));
		}

		var result = new MirScalarModulePlan(bodies.ToImmutable(), types.ToImmutable(), structures.ToImmutable());
		foreach (var node in compilation.Dependencies.Nodes)
		{
			foreach (var edge in node.Dependencies)
			{
				if (edge.Kind == PreparedDependencyKind.GlobalStorage && edge.Resolution == PreparedDependencyResolution.GlobalDefinition)
					continue;

				if (edge.Kind is not (PreparedDependencyKind.Call or PreparedDependencyKind.Destructor) || edge.Resolution != PreparedDependencyResolution.LocalMir
					|| !result.ByCallable.TryGetValue(edge.Target, out var target) || !ReferenceEquals(target.Graph, edge.Body))
					throw new InvalidOperationException("Scalar MIR dependency does not select an admitted local body.");
			}
		}

		return result;

		bool CaptureType(MirBody graph, TypeIdentity identity, HashSet<TypeIdentity> captured)
		{
			if (identity.Equals(TypeSymbol.Void.Identity) || captured.Contains(identity))
				return true;

			if (!compilation.PhysicalContracts.Storage.TryGetValue(identity, out var receipt)
				|| receipt.Symbol is not { } symbol || receipt.Layout is null)
				return false;

			if (!ScalarPrimitiveFacts.IsScalar(identity))
			{
				var shapeContract = graph.StorageShapes.GetValueOrDefault(identity);
				if (shapeContract is not (HirReferenceShape or HirSliceShape or HirOptionShape { IsNpo: true })
					&& !HirCopyableCallValue.SupportsDetachedStorage(identity, graph.StorageShapes) && !IsSupportedOwner(graph, identity))
					return false;

				switch (shapeContract)
				{
					case HirReferenceShape reference when symbol is PointerTypeSymbol pointer:
						if (pointer.IsMutable != reference.IsMutable || !pointer.ReferencedType.Identity.Equals(reference.Referent)
							|| !HirCopyableCallValue.SupportsDetachedStorage(reference.Referent, graph.StorageShapes) && !(graph.StorageShapes.GetValueOrDefault(reference.Referent) is not HirArrayShape && IsSupportedOwner(graph, reference.Referent))
							|| !CaptureType(graph, reference.Referent, captured))
							return false;

						break;

					case HirSliceShape slice when symbol is SliceTypeSymbol sliceSymbol:
						if (!sliceSymbol.ElementType.Identity.Equals(slice.Element) || !ScalarPrimitiveFacts.IsScalar(slice.Element)
							|| !CaptureType(graph, slice.Element, captured))
							return false;

						break;

					case HirOptionShape option when symbol is UnionTypeSymbol optionSymbol:
						if (!optionSymbol.IsCanonicalOption || optionSymbol.IsUnsafe || optionSymbol.Fields.Count != 2
							|| optionSymbol.IsNpoEligible != option.IsNpo
							|| receipt.Union?.Representation != (option.IsNpo ? UnionRepresentation.NullPointer : UnionRepresentation.Tagged)
							|| !optionSymbol.Fields[option.SomeOrdinal].Type.Identity.Equals(option.Payload)
							|| !optionSymbol.Fields[option.NoneOrdinal].IsVoidVariant
							|| !CaptureType(graph, option.Payload, captured))
							return false;

						break;

					case HirResultShape resultShape when symbol is UnionTypeSymbol resultSymbol:
						if (receipt.Union?.Representation != UnionRepresentation.Tagged || HirResultShape.Capture(resultSymbol) != resultShape
							|| !CaptureType(graph, resultShape.Ok.Payload, captured) || !CaptureType(graph, resultShape.Err.Payload, captured))
							return false;

						break;

					case HirUnionShape union when symbol is UnionTypeSymbol unionSymbol:
						if (receipt.Union?.Representation != UnionRepresentation.Tagged || union.Variants.Length != unionSymbol.Fields.Count
							|| union.Variants.Length > 256)
							return false;

						for (var ordinal = 0; ordinal < union.Variants.Length; ordinal++)
						{
							var variant = union.Variants[ordinal];
							var actual = unionSymbol.Fields[ordinal];
							if (actual.Name != variant.Name || !actual.Type.Identity.Equals(variant.Type)
								|| !CaptureType(graph, variant.Type, captured))
								return false;
						}

						break;

					case HirEnumShape enumeration when symbol is EnumTypeSymbol enumSymbol:
						if (!enumSymbol.StorageType.Identity.Equals(enumeration.Storage)
							|| enumSymbol.IsFlags != enumeration.IsFlags
							|| enumSymbol.HasExplicitStorageType != enumeration.HasExplicitStorageType
							|| !Enumerable.SequenceEqual(enumeration.Values, enumSymbol.Variants.Select(variant => variant.Value)))
							return false;

						break;

					case HirArrayShape array when symbol is ArrayTypeSymbol arraySymbol:
						if (array.Extent != arraySymbol.Size || !array.Element.Equals(arraySymbol.ElementType.Identity)
							|| !CaptureType(graph, array.Element, captured))
							return false;

						break;

					case HirStructShape shape when symbol is StructTypeSymbol structure && receipt.Structure is { } layout:
						if (shape.IsSequentialLayout != structure.IsSequentialLayout
							|| shape.Fields.Length != structure.StorageFields.Count || shape.Fields.Length != layout.Fields.Count)
							return false;

						for (var ordinal = 0; ordinal < shape.Fields.Length; ordinal++)
						{
							var field = shape.Fields[ordinal];
							var physical = layout.Fields[ordinal];
							var selected = structure.StorageFields[ordinal];
							if (physical.DeclarationIndex != ordinal || physical.Name != field.Name
								|| selected.Name != field.Name || !selected.Type.Identity.Equals(field.Type)
								|| !CaptureType(graph, field.Type, captured))
								return false;
						}

						structures[identity] = layout;
						break;

					default:
						return false;
				}
			}

			types[identity] = symbol;
			captured.Add(identity);
			return true;
		}
	}

	/// <summary>
	/// Finite detached values, tagged storage and proven non-owning
	/// references and slices. Composite resources use the proven logical
	/// field and variant contracts; partial arrays retain the direct ABI.
	/// </summary>
	private static bool SupportsInstruction(MirBody graph, MirInstruction instruction)
	{
		return instruction switch
		{
			MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant or MirBlockParameter
				or MirLocalAddress or MirGlobalAddress or MirFieldAddress or MirIndexAddress or MirStructValue or MirArrayValue
				or MirDereferenceAddress or MirQualifyReference or MirRebindReference
				or MirSliceView or MirSliceLength or MirSliceAddress
				or MirHeapReserve or MirHeapInitializeField or MirHeapPublish
				or MirFinallyActivate or MirDeferCaptureAddress or MirCleanupValue
				or MirTaggedValue or MirResultValue or MirResultPayload or MirOptionPayload
				or MirVariantTest or MirPatternPayload or MirPayloadAddress or MirValueField
				or MirEnumConstant or MirEnumBinary or MirEnumTest or MirStorageBegin or MirInitialize or MirIntegerConvert => true,
			MirRead read => !MirTypeContracts.IsOwned(read.Type, graph.StorageShapes),
			MirStore store => SupportsDestination(graph, store.Place),
			MirStageMove move => SupportsOwnerPlace(graph, move.Source),
			MirIsLive => true,
			MirBeginReplacement begin => SupportsOwnerPlace(graph, begin.Destination),
			MirDestroyOld destroy => SupportsOwnerPlace(graph, destroy.Destination) && SupportsCleanup(graph, destroy.Operations),
			MirInstallReplacement install => SupportsOwnerPlace(graph, install.Destination),
			MirPublishReplacement publish => SupportsOwnerPlace(graph, publish.Destination),
			MirDiscardOwner discard => SupportsCleanup(graph, discard.Operations),
			MirDeferRegister register => register.Snapshots.All(snapshot => snapshot.Destination is null && snapshot.FieldStateCount == 0),
			MirBorrow borrow => borrow.ConflictingLoans.IsEmpty,
			MirEnumUnary unary => unary.Kind is EnumUnaryKind.FlagsComplement or EnumUnaryKind.EnumToInteger or EnumUnaryKind.EnumToEnum or EnumUnaryKind.CheckedIntegerToEnum,
			MirDefaultConstant constant => ScalarPrimitiveFacts.IsScalar(constant.Type),
			MirFormDefault formation => !MirTypeContracts.IsOwned(formation.Type, graph.StorageShapes)
				|| graph.StorageShapes.GetValueOrDefault(formation.Type) is HirOptionShape { IsNpo: false },
			MirFloatingConvert conversion => conversion.Kind is BinaryNumericConversionKind.IntegerToFloating or BinaryNumericConversionKind.FloatToDouble,
			MirScalarUnary unary => unary.Selection.Kind is ScalarUnaryKind.Plus or ScalarUnaryKind.Negate
				or ScalarUnaryKind.BitwiseNot or ScalarUnaryKind.LogicalNot or ScalarUnaryKind.IntegerCast or ScalarUnaryKind.NumericCast,
			MirScalarBinary binary => binary.Builtin switch
			{
				BuiltinBinaryOperatorKind.IntegerArithmetic or BuiltinBinaryOperatorKind.FloatingArithmetic => binary.Operator is "+" or "-" or "*" or "/" or "%",
				BuiltinBinaryOperatorKind.IntegerComparison or BuiltinBinaryOperatorKind.BooleanComparison or BuiltinBinaryOperatorKind.FloatingComparison => binary.Operator is "==" or "!=" or "<" or ">" or "<=" or ">=",
				BuiltinBinaryOperatorKind.IntegerBitwise => binary.Operator is "&" or "|" or "^",
				BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical => true,
				_ => false
			},
			MirInvoke call => call.Receiver is null && call.Selection.Kind == CallableKind.Free
				&& !call.Selection.IsNative && !call.Selection.IsDelegate && !call.Selection.IsVariadic && call.Selection.Intrinsic is null,
			_ => false
		};
	}

	/// <summary>
	/// Leaf resource arrays retain the direct, separate ABI state domain.
	/// Nested owning array transport is not enabled by composite cleanup.
	/// </summary>
	private static bool IsLeafOwner(MirBody graph, TypeIdentity type)
	{
		return graph.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: not null } structure
			&& structure.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	private static bool IsSupportedOwner(MirBody graph, TypeIdentity type)
	{
		if (!MirTypeContracts.IsOwned(type, graph.StorageShapes))
			return false;

		return graph.StorageShapes.GetValueOrDefault(type) switch
		{
			HirArrayShape array => array.Extent > 0 && IsLeafOwner(graph, array.Element),
			HirStructShape structure => structure.Fields.All(field => SupportsCompletePayload(field.Type))
				&& (structure.Destructor is null || HasChildAuthority(type)),
			HirOptionShape { IsNpo: false } option => SupportsCompletePayload(option.Payload),
			HirResultShape result => SupportsCompletePayload(result.Ok.Payload) && SupportsCompletePayload(result.Err.Payload),
			HirUnionShape union => union.Variants.All(variant => SupportsCompletePayload(variant.Type)),
			_ => false
		};

		bool SupportsCompletePayload(TypeIdentity payload)
		{
			return payload.Equals(TypeSymbol.Void.Identity) || !MirTypeContracts.IsOwned(payload, graph.StorageShapes)
				|| graph.StorageShapes.GetValueOrDefault(payload) is not HirArrayShape && IsSupportedOwner(graph, payload);
		}

		bool HasChildAuthority(TypeIdentity owner)
		{
			return graph.DropRecipes.TryGetValue(owner, out var recipe)
				&& recipe.All(step => step.Kind != MirDropStepKind.RequiresChildAuthority);
		}
	}

	private static bool SupportsDestination(MirBody graph, MirPlaceId id)
	{
		var place = (MirPlaceInstruction)graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
		return !MirTypeContracts.IsOwned(place.Type, graph.StorageShapes) || SupportsOwnerPlace(graph, id);
	}

	private static bool SupportsOwnerPlace(MirBody graph, MirPlaceId id)
	{
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] switch
		{
			MirLocalAddress local => IsSupportedOwner(graph, local.Type),
			MirFieldAddress field => IsSupportedOwner(graph, field.Type)
				&& graph.Blocks[field.Receiver.Block.Ordinal].Instructions[field.Receiver.Ordinal] is MirPlaceInstruction receiver
				&& graph.StorageShapes.GetValueOrDefault(receiver.Type) is HirStructShape { Destructor: null }
				&& SupportsOwnerPlace(graph, field.Receiver),
			MirIndexAddress index => IsLeafOwner(graph, index.Type)
				&& graph.Blocks[index.Receiver.Block.Ordinal].Instructions[index.Receiver.Ordinal] is MirLocalAddress,
			_ => false
		};
	}

	/// <summary>
	/// Strict verification establishes the canonical order. Admit only
	/// complete backing triples and proven recursive drop recipes. Explicit
	/// destructor-child entries retain their receiver authority.
	/// </summary>
	private static bool SupportsCleanup(MirBody graph, ImmutableArray<MirBoundCleanupStep> operations)
	{
		for (var index = 0; index < operations.Length;)
		{
			var root = operations[index];
			if (root.Step.Kind == MirDropStepKind.GuardBacking)
			{
				if (index + 2 >= operations.Length || root.Local is not { } local
					|| !graph.Locals[local.Ordinal].IsHeapAllocated
					|| operations[index + 1].Step.Kind != MirDropStepKind.ReleaseBacking
					|| operations[index + 2].Step.Kind != MirDropStepKind.DischargeBacking)
					return false;

				index += 3;
				continue;
			}

			if (!IsSupportedOwner(graph, root.Step.Type) || root.Step.Parent != -1
				|| !graph.DropRecipes.TryGetValue(root.Step.Type, out var recipe))
				return false;

			var parent = -1;
			if (root.Step.Kind == MirDropStepKind.SelectDestructorChild)
			{
				if (graph.DestructorOwner is not { } owner || graph.Receiver is null || root.Receiver != graph.Receiver
					|| root.Step.Callable != graph.Signature.Callable || root.Step.Slot is not { } field
					|| graph.StorageShapes.GetValueOrDefault(owner) is not HirStructShape structure
					|| field < 0 || field >= structure.Fields.Length || !structure.Fields[field].Type.Equals(root.Step.Type)
					|| root.Local is not null || root.Place is not null || root.Value is not null)
					return false;

				parent = index++;
			}
			else if (root.Receiver is not null || root.Local is null && root.Place is null && root.Value is null
				|| root.Place is { } place && !SupportsOwnerPlace(graph, place))
			{
				return false;
			}

			if (index + recipe.Length > operations.Length)
				return false;

			for (var ordinal = 0; ordinal < recipe.Length; ordinal++)
			{
				var step = recipe[ordinal];
				var actual = operations[index + ordinal];
				if (actual.Step != (step with { Parent = step.Parent < 0 ? parent : index + step.Parent })
					|| actual.Local != root.Local || actual.Place != root.Place || actual.Value != root.Value || actual.Receiver != root.Receiver)
					return false;
			}

			index += recipe.Length;
		}

		return true;
	}

	/// <summary>
	/// LLVM switch requires distinct physical case values. Until ordered
	/// alias dispatch is represented, reject such a graph before emission.
	/// </summary>
	private static bool SupportsTerminator(MirBody graph, MirTerminator terminator)
	{
		return terminator switch
		{
			MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch or MirBoundsBranch or MirArrayIterationBranch
				or MirSliceBoundsBranch or MirSliceIterationBranch or MirOptionBranch or MirResultBranch
				or MirEnterCleanup or MirResumeCleanup or MirDeferPending or MirLiveBranch
				or MirTrap { Kind: MirTrapKind.UnavailableOwner or MirTrapKind.IntegerDomain or MirTrapKind.FloatingIntegerRange or MirTrapKind.Bounds or MirTrapKind.UnmatchedEnum } => true,
			MirSwitch dispatch => graph.StorageShapes.GetValueOrDefault(dispatch.Owner) switch
			{
				HirEnumShape enumeration => dispatch.Cases.Select(arm => enumeration.Values[arm.VariantOrdinal]).Distinct().Count() == dispatch.Cases.Length,
				HirOptionShape or HirResultShape or HirUnionShape => true,
				_ => false
			},
			MirReturn returned => SupportsCleanup(graph, returned.CleanupOperations) && returned.TransferredBackings.IsEmpty,
			_ => false
		};
	}
}
