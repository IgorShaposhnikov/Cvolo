using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Exact interface authorization for the represented native declarations,
/// nominal delegate dispatch and compiler-owned runtime calls. An external
/// receipt verifies the declared transport, never the foreign implementation
/// or a callee effect that would require its source proof.
/// </summary>
internal sealed class VerifiedModuleBoundaries
{
	private VerifiedModuleBoundaries(ImmutableDictionary<TypeIdentity, External> externalDeclarations,
		ImmutableArray<Dispatch> dispatches, ImmutableDictionary<string, AbiSignaturePlan> runtime, External? console,
		ImmutableDictionary<TypeIdentity, ForeignStorage> foreignGlobals, ImmutableDictionary<TypeIdentity, MirScalarModulePlan.ImportedTarget> importedCallables,
		ImmutableDictionary<string, MirScalarModulePlan.Body> exports, ImmutableDictionary<TypeIdentity, LocalDefinition> localDefinitions,
		ImmutableDictionary<string, string> deferredSdkContracts)
	{
		ExternalDeclarations = externalDeclarations;
		Dispatches = dispatches;
		Runtime = runtime;
		Console = console;
		ForeignGlobals = foreignGlobals;
		ImportedCallables = importedCallables;
		Exports = exports;
		LocalDefinitions = localDefinitions;
		DeferredSdkContracts = deferredSdkContracts;
	}

	internal sealed record External(PreparedFunctionSignature Declaration, AbiSignaturePlan Abi, string NativeName);
	internal sealed record LocalDefinition(PreparedFunctionSignature Declaration, MirScalarModulePlan.Body Body,
		PreparedDefinitionPolicy Policy, bool ExternalLinkage);
	internal sealed record ForeignStorage(PreparedGlobalStorage Declaration, PreparedStorageReceipt Physical);
	internal sealed record Dispatch(MirBody Graph, MirValueId Instruction, MirDelegateInvoke Operation, AbiSignaturePlan Abi);

	internal ImmutableDictionary<TypeIdentity, External> ExternalDeclarations { get; }
	internal ImmutableArray<Dispatch> Dispatches { get; }
	internal ImmutableDictionary<string, AbiSignaturePlan> Runtime { get; }
	internal External? Console { get; }
	internal ImmutableDictionary<TypeIdentity, ForeignStorage> ForeignGlobals { get; }
	internal ImmutableDictionary<TypeIdentity, MirScalarModulePlan.ImportedTarget> ImportedCallables { get; }
	internal ImmutableDictionary<string, MirScalarModulePlan.Body> Exports { get; }
	internal ImmutableDictionary<TypeIdentity, LocalDefinition> LocalDefinitions { get; }
	internal ImmutableDictionary<string, string> DeferredSdkContracts { get; }

	/// <summary>
	/// Resolve every represented boundary against its exact issued operation
	/// and declaration. Coverage remains an honest inventory of boundaries;
	/// only these additional receipts authorize their physical execution.
	/// </summary>
	internal static VerifiedModuleBoundaries Verify(PreparedExecutableCompilation preparation, MirScalarModulePlan plan, CancellationToken cancellationToken)
	{
		var external = ImmutableDictionary.CreateBuilder<TypeIdentity, External>();
		var dispatches = ImmutableArray.CreateBuilder<Dispatch>();
		var localDefinitions = ImmutableDictionary.CreateBuilder<TypeIdentity, LocalDefinition>();
		var reservedRuntime = preparation.PhysicalContracts.ReservedRuntimeAbi.ToImmutableDictionary(pair => pair.Key,
			pair => pair.Value ?? throw new InvalidOperationException($"Reserved runtime function '{pair.Key}' has no exact target ABI."), StringComparer.Ordinal);
		var runtime = CaptureRuntime(preparation, plan, reservedRuntime);
		foreach (var signature in preparation.VerifiedDemand.Signatures)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (signature.Declaration is not (ExternDeclarationSyntax or ExternBlockFunctionSyntax))
			{
				if (signature.IsExternalDeclaration && (signature.CallableIdentity is not { } importedIdentity
					|| !plan.ImportedTargets.TryGetValue(importedIdentity, out var imported) || !ReferenceEquals(imported.Declaration, signature) || reservedRuntime.ContainsKey(signature.EmissionName)
					|| plan.Bodies.Any(body => body.Name == signature.EmissionName)))
					throw new InvalidOperationException("Imported callable requires validated artifact authorization.");

				if (!signature.IsExternalDeclaration)
				{
					if (signature.CallableIdentity is not { } localIdentity || signature.Declaration is not FunctionDeclarationSyntax function
						|| !plan.ByCallable.TryGetValue(localIdentity, out var local) || local.Name != signature.EmissionName
						|| reservedRuntime.ContainsKey(local.Name) || !preparation.TryGetPreparedDefinitionPolicy(localIdentity, local.Abi, out var policy))
						throw new InvalidOperationException("Local declaration has no exact verified body transport and attribute policy.");

					var externalLinkage = signature.EmissionName == "main" || signature.ForceExternalDefinition
						|| preparation.HasDefinitionFilter && function.Visibility == Visibility.Public || policy.NeverInline;
					if (!localDefinitions.TryAdd(localIdentity, new LocalDefinition(signature, local, policy, externalLinkage)))
						throw new InvalidOperationException("Local definition appears more than once in the verified declaration schedule.");
				}

				continue;
			}

			var nativeName = signature.Declaration is ExternBlockFunctionSyntax native
				? signature.SelectedSymbol?.ImportName ?? native.Name : signature.EmissionName;
			if (signature.CallableIdentity is not { } identity || !preparation.TryGetPreparedCallableAbi(identity, out var abi)
				|| abi.Kind != AbiSignatureKind.Native || !ReferenceEquals(abi.Target, preparation.Target))
				throw new InvalidOperationException("Native declaration has no unique exact prepared ABI.");

			if (external.TryGetValue(identity, out var existing))
			{
				if (!existing.Abi.IsCompatibleWith(abi) || !string.Equals(existing.NativeName, nativeName, StringComparison.Ordinal))
					throw new InvalidOperationException("Native declaration has no unique exact prepared ABI.");
			}
			else if (!external.TryAdd(identity, new External(signature, abi, nativeName)))
			{
				throw new InvalidOperationException("Native declaration has no unique exact prepared ABI.");
			}

			if (reservedRuntime.TryGetValue(nativeName, out var reserved)
				&& (signature.EmissionName != nativeName || !IsCompatibleReservedRuntimeDeclaration(nativeName, abi, reserved)))
				throw new InvalidOperationException("Native declaration conflicts with a compiler runtime signature.");
		}

		// The same native linkage cannot acquire two incompatible types
		// merely because the source declarations have distinct identities.
		foreach (var group in external.Values.GroupBy(entry => entry.NativeName, StringComparer.Ordinal))
		{
			if (group.Skip(1).Any())
				throw new InvalidOperationException("Multiple native declarations share a linkage name without a single declaration receipt.");
		}

		foreach (var declared in external.Values)
		{
			if (runtime.TryGetValue(declared.NativeName, out var reserved)
				&& IsCompatibleReservedRuntimeDeclaration(declared.NativeName, declared.Abi, reserved))
				runtime = runtime.SetItem(declared.NativeName, declared.Abi);
		}

		var foreignGlobals = ImmutableDictionary.CreateBuilder<TypeIdentity, ForeignStorage>();
		var sdkStorage = new Dictionary<TypeIdentity, PreparedGlobalStorage>();
		var packageStorage = new Dictionary<TypeIdentity, PreparedGlobalStorage>();
		var sdkContracts = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		foreach (var target in plan.ImportedTargets.Values)
		{
			if (target.Sdk is { } receipt && !sdkContracts.TryAdd(receipt.Key, receipt.Contract))
				throw new InvalidOperationException("Duplicate deferred SDK callable requirement.");
		}
		var localNames = plan.Bodies.Select(body => body.Name).Concat(plan.ImportedTargets.Values.Select(target => target.Declaration.EmissionName))
			.ToHashSet(StringComparer.Ordinal);
		if (external.Values.Any(receipt => localNames.Contains(receipt.NativeName)
			|| localNames.Contains(receipt.Declaration.EmissionName)))
			throw new InvalidOperationException("External declaration conflicts with a local or imported callable linkage.");

		var linkageNames = external.Values.Select(receipt => receipt.NativeName)
			.Concat(preparation.VerifiedDemand.Signatures.Select(signature => signature.EmissionName))
			.Concat(localNames).Concat(reservedRuntime.Keys).ToHashSet(StringComparer.Ordinal);
		var exports = ImmutableDictionary.CreateBuilder<string, MirScalarModulePlan.Body>(StringComparer.Ordinal);
		foreach (var signature in preparation.VerifiedDemand.Signatures.Where(signature => signature.ExportAlias is not null))
		{
			cancellationToken.ThrowIfCancellationRequested();
			var alias = signature.ExportAlias!;
			if (signature.CallableIdentity is not { } identity || signature.IsExternalDeclaration
				|| !plan.ByCallable.TryGetValue(identity, out var body) || body.Name != signature.EmissionName
				|| body.Graph.NativeExport is not { } export || export.LinkageName != alias
				|| body.Abi.Kind != AbiSignatureKind.Native || !export.Abi.Equals(body.Abi.Identity)
				|| !linkageNames.Add(alias) || !exports.TryAdd(alias, body))
				throw new InvalidOperationException("Native export conflicts with another linkage or has no exact verified body.");
		}

		if (plan.Bodies.Count(body => body.Graph.NativeExport is not null) != exports.Count)
			throw new InvalidOperationException("Native export inventory differs from the verified bodies.");

		foreach (var global in preparation.VerifiedDemand.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!linkageNames.Add(global.NativeName))
				throw new InvalidOperationException("Global storage conflicts with another module linkage name.");

			if (!global.IsForeign)
			{
				if (global.SupportsImportedPackageStorage(preparation))
				{
					if (!packageStorage.TryAdd(global.Storage.Identity, global))
						throw new InvalidOperationException("Imported package storage has no unique declaration receipt.");

					continue;
				}

				if (!global.DefinesStorage && (!SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out var receipt)
					|| !sdkStorage.TryAdd(global.Storage.Identity, global) || !sdkContracts.TryAdd(receipt.Key, receipt.Contract)))
					throw new InvalidOperationException("Deferred SDK storage has no unique interface receipt.");

				continue;
			}

			if (!global.SupportsForeignTransport || !preparation.PhysicalContracts.TryGetStorage(global.Type.Identity, out var physical)
				|| !ReferenceEquals(physical.Symbol, global.Type) || physical.Layout is null
				|| !foreignGlobals.TryAdd(global.Storage.Identity, new ForeignStorage(global, physical)))
				throw new InvalidOperationException("Foreign global has no unique prepared storage interface.");
		}

		External? console = null;
		if (preparation.Dependencies.Nodes.SelectMany(node => node.Graph.Blocks).SelectMany(block => block.Instructions)
			.OfType<MirFormatSink>().Any(sink => sink.Context is FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine))
		{
			// Preserve the existing SDK declaration policy (void or int
			// result, ignored by the sink), but require the exact fixed
			// string argument and C variadic ABI. No silent missing sink.
			var candidates = external.Values.Where(entry => entry.Declaration.EmissionName == "printf").ToArray();
			var nativeFormatType = new RawPointerTypeSymbol(TypeSymbol.NChar).Identity;
			if (candidates.Length != 1 || plan.Formatter is null
				|| candidates[0].Abi.Return.SemanticType.Identity is not { } result
				|| !result.Equals(TypeSymbol.Void.Identity) && !result.Equals(TypeSymbol.Int.Identity)
				|| !candidates[0].Abi.Identity.MatchesNativeSourceSignature(result, [nativeFormatType], true))
				throw new InvalidOperationException("Console runtime sink has no exact prepared printf declaration.");

			console = candidates[0];
		}

		foreach (var node in preparation.Dependencies.Nodes)
		{
			cancellationToken.ThrowIfCancellationRequested();
			foreach (var block in node.Graph.Blocks)
			{
				for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
				{
					var instruction = block.Instructions[ordinal];
					switch (instruction)
					{
						case MirNativeInvoke call:
							VerifyNative(call.Selection.Signature, call.Abi, PreparedDependencyKind.NativeCall);
							break;

						case MirNativeFunctionAddress address:
							VerifyNative(address.Target, address.Abi, PreparedDependencyKind.FunctionAddress);
							break;

						case MirDelegateInvoke invoke:
							var identity = invoke.Selection.Signature.Callable;
							var selected = invoke.Selection.Signature;
							if (node.Graph.StorageShapes.GetValueOrDefault(identity) is not HirDelegateShape shape
								|| !shape.ReturnType.Equals(selected.ReturnType)
								|| !Enumerable.SequenceEqual(shape.Parameters, selected.Parameters.Select(parameter => parameter.Type))
								|| !Equals(shape.NativeAbi, invoke.NativeAbi)
								|| !plan.DelegateAbi.TryGetValue(identity, out var transport)
								|| !ReferenceEquals(transport.Target, preparation.Target)
								|| transport.Kind != (invoke.NativeAbi is null ? AbiSignatureKind.SafeDelegateThunk : AbiSignatureKind.Native)
								|| invoke.NativeAbi is { } native && !native.Equals(transport.Identity)
								|| !transport.Return.SemanticType.Identity.Equals(selected.ReturnType)
								|| !Enumerable.SequenceEqual(transport.Parameters.Select(parameter => parameter.SemanticType.Identity), shape.Parameters)
								|| !node.Dependencies.Any(edge => edge.Kind == PreparedDependencyKind.IndirectCall
									&& edge.Resolution == PreparedDependencyResolution.Indirect && ReferenceEquals(edge.Signature, selected)))
								throw new InvalidOperationException("Indirect invocation has no exact nominal dispatch contract.");

							dispatches.Add(new Dispatch(node.Graph, new MirValueId(block.Id, ordinal), invoke, transport));
							break;
					}
				}
			}

			void VerifyNative(HirSignature signature, AbiSignatureIdentity identity, PreparedDependencyKind kind)
			{
				var edges = node.Dependencies.Where(edge => edge.Kind == kind && ReferenceEquals(edge.Signature, signature)).ToArray();
				if (edges.Length == 0 || !plan.NativeTargets.TryGetValue(signature.Callable, out var target)
					|| !identity.Equals(target.Abi.Identity) || !ReferenceEquals(target.Abi.Target, preparation.Target))
					throw new InvalidOperationException("Native operation has no exact dependency and transport.");

				foreach (var edge in edges)
				{
					if (edge.Resolution == PreparedDependencyResolution.ExternalDeclaration)
					{
						if (!external.TryGetValue(edge.Target, out var declaration)
							|| declaration.Declaration.EmissionName != target.Name || !declaration.Abi.IsCompatibleWith(target.Abi))
							throw new InvalidOperationException("Native operation differs from the declared external interface.");
					}
					else if (edge.Resolution != PreparedDependencyResolution.LocalMir
						|| !plan.ByCallable.TryGetValue(edge.Target, out var body) || !ReferenceEquals(body.Graph, edge.Body)
						|| !body.Abi.IsCompatibleWith(target.Abi))
					{
						throw new InvalidOperationException("Native operation has no verified local definition.");
					}
				}
			}
		}

		foreach (var gap in preparation.Coverage.Gaps)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var authorized = gap.Kind switch
			{
				PreparedModuleGapKind.ExternalBoundary => gap.Dependency is { } edge
					&& (external.ContainsKey(edge.Target) && plan.NativeTargets.ContainsKey(edge.Target)
						|| edge.Kind == PreparedDependencyKind.Call && plan.ImportedTargets.ContainsKey(edge.Target)),
				PreparedModuleGapKind.ExternalStorage => gap.Dependency is { Kind: PreparedDependencyKind.GlobalStorage, Resolution: PreparedDependencyResolution.GlobalDeclaration } edge
					&& (foreignGlobals.TryGetValue(edge.Target, out var storage) && edge.Storage == storage.Declaration.Storage
						|| sdkStorage.TryGetValue(edge.Target, out var sdk) && edge.Storage == sdk.Storage
						|| packageStorage.TryGetValue(edge.Target, out var package) && edge.Storage == package.Storage),
				PreparedModuleGapKind.IndirectBoundary => gap.Dependency is { } edge
					&& dispatches.Any(dispatch => ReferenceEquals(dispatch.Graph, gap.Owner) && ReferenceEquals(dispatch.Operation.Selection.Signature, edge.Signature)),
				_ => false
			};

			if (!authorized)
				throw new InvalidOperationException($"Executable verification has unresolved module obligation: {gap.Kind}.");
		}

		return new VerifiedModuleBoundaries(external.ToImmutable(), dispatches.ToImmutable(), runtime, console, foreignGlobals.ToImmutable(), plan.ImportedTargets, exports.ToImmutable(), localDefinitions.ToImmutable(), sdkContracts.ToImmutable());
	}

	/// <summary>
	/// Capture the current compiler-owned allocation transport only when
	/// retained MIR requires heap backing or dynamic defer registrations.
	/// Explicit native calls are authorized separately. This is not the
	/// future versioned allocator hook ABI.
	/// </summary>
	/// <summary>
	/// Existing C source declarations of the reserved allocation hooks may
	/// spell the pointer and size arguments with equivalent C storage while
	/// the compiler-owned runtime uses its canonical target width. A wrong
	/// return or argument category remains a hard conflict.
	/// </summary>
	private static bool IsCompatibleReservedRuntimeDeclaration(string nativeName, AbiSignaturePlan declared, AbiSignaturePlan reserved)
	{
		if (reserved.IsCompatibleWith(declared))
			return true;

		return nativeName switch
		{
			"malloc" => IsPointerHook(declared.Return)
				&& declared.Parameters.Count == 1 && TypeSymbol.IsIntegerType(declared.Parameters[0].SemanticType),
			"free" => declared.Return.SemanticType.Identity.Equals(TypeSymbol.Void.Identity)
				&& declared.Parameters.Count == 1 && IsPointerHook(declared.Parameters[0]),
			_ => false
		};

		static bool IsPointerHook(AbiValuePlan value)
		{
			return value.SemanticType is RawPointerTypeSymbol or PointerTypeSymbol
				|| value.SemanticType.Identity.Equals(TypeSymbol.String.Identity);
		}
	}

	private static ImmutableDictionary<string, AbiSignaturePlan> CaptureRuntime(PreparedExecutableCompilation preparation, MirScalarModulePlan plan,
		ImmutableDictionary<string, AbiSignaturePlan> reservedRuntime)
	{
		var requiresAllocation = plan.Bodies.Any(body => body.Graph.CleanupActions.Any(action => action.IsStacked)
			|| body.Graph.Blocks.Any(block => block.Instructions.Any(instruction => instruction is MirHeapReserve or MirStringConcatenation or MirStringClone or MirFormatStringFinish
					|| instruction is MirDestroyOld destroy && HasStringRelease(destroy.Operations)
					|| instruction is MirDiscardOwner discard && HasStringRelease(discard.Operations))
				|| block.Terminator is MirReturn returned && HasStringRelease(returned.CleanupOperations)
				|| MirControlFlow.Successors(block.Terminator).Any(edge => HasStringRelease(edge.CleanupOperations))));
		var requiresCheckedExit = plan.Bodies.Any(body => !IsSdkBody(preparation, body.Graph)
			&& body.Graph.Blocks.Any(block => RequiresCheckedExit(body.Graph, block)));
		var runtime = ImmutableDictionary<string, AbiSignaturePlan>.Empty.WithComparers(StringComparer.Ordinal);
		if (requiresAllocation)
		{
			// Both supported size widths have an exact native signature.
			// The physical allocation adapter checks any required narrowing.
			if (preparation.Target.PointerBytes is not (4 or 8))
				throw new InvalidOperationException("Verified allocation runtime has no supported target size transport.");

			runtime = reservedRuntime.RemoveRange(["puts", "exit", "memset"]);
		}

		if (requiresCheckedExit)
		{
			runtime = runtime.SetItem("exit", reservedRuntime["exit"]);
			runtime = runtime.SetItem("puts", reservedRuntime["puts"]);
		}

		return runtime;
	}

	/// <summary>
	/// Determines whether a body belongs to a locally emitted SDK
	/// implementation whose checked failure paths remain outside the
	/// application's hosted runtime demand.
	/// </summary>
	private static bool HasStringRelease(ImmutableArray<MirBoundCleanupStep> operations)
	{
		return operations.Any(operation => operation.Step.Kind == MirDropStepKind.ReleaseStringPayload);
	}

	private static bool IsSdkBody(PreparedExecutableCompilation preparation, MirBody graph)
	{
		foreach (var root in preparation.Dependencies.Roots)
		{
			if (root.Mir is not MirLoweredBody lowered || !ReferenceEquals(lowered.Body, graph))
			{
				continue;
			}

			if (preparation.TryGetSdkOrigin(root.Definition.Unit, false, out _))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Determines whether a trap requires the hosted panic exit for its
	/// checked failure path. Any admitted bounds guard retains its runtime
	/// diagnostic, including guards whose index is a compile-time constant.
	/// </summary>
	private static bool RequiresCheckedExit(MirBody graph, MirBlock block)
	{
		if (block.Terminator is not MirTrap trap)
		{
			return false;
		}

		if (trap.Kind is MirTrapKind.UnavailableOwner or MirTrapKind.IndexConflict)
		{
			return true;
		}

		if (trap.Kind != MirTrapKind.Bounds)
		{
			return false;
		}

		foreach (var candidate in graph.Blocks)
		{
			if (candidate.Terminator is MirBoundsBranch bounds && bounds.Invalid.Target == block.Id)
			{
				if (!TryGetConstantIndex(graph, bounds.Index, out var relative) || relative >= unchecked((ulong)bounds.Extent))
				{
					return true;
				}

				continue;
			}

			if (candidate.Terminator is MirSliceBoundsBranch sliceBounds && sliceBounds.Invalid.Target == block.Id)
			{
				if (!TryGetConstantIndex(graph, sliceBounds.Index, out _))
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Reads a literal integer index in the frozen graph revision. Constant
	/// guards still retain no runtime diagnostic only when the fixed-array
	/// extent makes the admitted constant in bounds; slice constants keep
	/// the established constant-guard demand policy.
	/// </summary>
	private static bool TryGetConstantIndex(MirBody graph, MirValueId value, out ulong constant)
	{
		constant = 0;
		if (value.Block.Revision != graph.Revision)
		{
			return false;
		}

		if (graph.Blocks[value.Block.Ordinal].Instructions[value.Ordinal] is not MirIntegerConstant literal)
		{
			return false;
		}

		constant = literal.Value;
		return true;
	}
}
