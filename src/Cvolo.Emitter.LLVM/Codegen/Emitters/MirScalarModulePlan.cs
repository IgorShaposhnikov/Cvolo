using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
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
			|| !compilation.Globals.IsEmpty || !compilation.Dependencies.StaticRelocations.IsEmpty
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
			if (graph.Receiver is not null || graph.ConstructorOwner is not null || graph.DestructorOwner is not null
				|| graph.NativeExport is not null || graph.LambdaOrigin is not null || graph.ForwardingThunk is not null
				|| graph.HasDelegation || graph.AllowsUnsafe || !graph.CaptureSlots.IsEmpty
				|| !graph.CleanupActions.IsEmpty || !graph.ExitCleanup.IsEmpty || !graph.GlobalStorage.IsEmpty
				|| graph.Scopes.Any(scope => scope.IsUnsafe || !scope.OwnedCleanup.IsEmpty)
				|| graph.Locals.Any(local => local.IsHeapAllocated || !CaptureType(graph, local.Type, captured))
				|| !CaptureType(graph, graph.Signature.ReturnType, captured)
				|| graph.Signature.Parameters.Any(parameter => parameter.PassingMode != HirPassingMode.Value
					|| parameter.ArrayState is not null || !CaptureType(graph, parameter.Type, captured))
				|| graph.Signature.ReturnArrayState is not null)
				throw new InvalidOperationException($"Unsupported scalar MIR body: {root.Definition.EmissionName}.");

			foreach (var block in graph.Blocks)
			{
				if (!SupportsTerminator(block.Terminator)
					|| MirControlFlow.Successors(block.Terminator).Any(edge => !edge.CleanupOperations.IsEmpty || edge.CleanupBoundary is not null)
					|| MirControlFlow.Successors(block.Terminator).Select(edge => edge.Target).Distinct().Count() != MirControlFlow.Successors(block.Terminator).Count())
					throw new InvalidOperationException($"Unsupported scalar MIR terminator: {block.Terminator.GetType().Name}.");

				foreach (var instruction in block.Instructions)
				{
					if (instruction is MirValueInstruction value && !CaptureType(graph, value.Type, captured)
						|| instruction is MirPlaceInstruction place && !CaptureType(graph, place.Type, captured)
						|| !SupportsInstruction(instruction))
						throw new InvalidOperationException($"Unsupported scalar MIR instruction: {instruction.GetType().Name}.");
				}
			}

			var signature = graph.Signature;
			if (!compilation.TryGetPreparedAbi(types[signature.ReturnType], signature.Parameters.Select(parameter => types[parameter.Type]).ToArray(),
					AbiSignatureKind.Internal, null, false, out var abi)
				|| abi.HasHiddenContext || abi.PhysicalParameterCount != signature.Parameters.Length)
				throw new InvalidOperationException("Scalar MIR body has no prepared direct ABI.");

			bodies.Add(new Body(root.Definition.EmissionName, graph, abi));
		}

		var result = new MirScalarModulePlan(bodies.ToImmutable(), types.ToImmutable(), structures.ToImmutable());
		foreach (var node in compilation.Dependencies.Nodes)
		{
			foreach (var edge in node.Dependencies)
			{
				if (edge.Kind != PreparedDependencyKind.Call || edge.Resolution != PreparedDependencyResolution.LocalMir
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
				if (graph.StorageShapes.GetValueOrDefault(identity) is not HirStructShape { Destructor: null } shape
					|| !HirCopyableCallValue.Supports(identity, graph.StorageShapes, includeEnums: false)
					|| symbol is not StructTypeSymbol structure || receipt.Structure is not { } layout
					|| shape.IsSequentialLayout != structure.IsSequentialLayout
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
			}

			types[identity] = symbol;
			captured.Add(identity);
			return true;
		}
	}

	/// <summary>
	/// Finite scalar and detached inline-struct physical vocabulary.
	/// Checked numeric guards are explicit terminators; array, tagged,
	/// owner and reference operations remain outside this consumer.
	/// </summary>
	private static bool SupportsInstruction(MirInstruction instruction)
	{
		return instruction switch
		{
			MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant or MirBlockParameter
				or MirLocalAddress or MirFieldAddress or MirStructValue or MirRead or MirStorageBegin or MirInitialize or MirStore or MirIntegerConvert => true,
			MirDefaultConstant constant => ScalarPrimitiveFacts.IsScalar(constant.Type),
			MirFormDefault formation => ScalarPrimitiveFacts.IsScalar(formation.Type),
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

	private static bool SupportsTerminator(MirTerminator terminator)
	{
		return terminator switch
		{
			MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch
				or MirTrap { Kind: MirTrapKind.IntegerDomain or MirTrapKind.FloatingIntegerRange } => true,
			MirReturn returned => returned.CleanupOperations.IsEmpty && returned.TransferredBackings.IsEmpty,
			_ => false
		};
	}
}
