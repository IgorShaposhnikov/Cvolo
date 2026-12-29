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
	/// <summary>
	/// Stores the authorized external declarations, dispatches, runtime
	/// signatures, foreign storage, imports, exports, and local definitions.
	/// </summary>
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

	/// <summary>
	/// One authorized external declaration with its exact prepared ABI and native name.
	/// </summary>
	internal sealed record External(PreparedFunctionSignature Declaration, AbiSignaturePlan Abi, string NativeName);

	/// <summary>
	/// One local definition with its issued body, attribute policy, and linkage mode.
	/// </summary>
	internal sealed record LocalDefinition(PreparedFunctionSignature Declaration, MirScalarModulePlan.Body Body,
		PreparedDefinitionPolicy Policy, bool ExternalLinkage);

	/// <summary>
	/// One foreign global declaration with its physical storage receipt.
	/// </summary>
	internal sealed record ForeignStorage(PreparedGlobalStorage Declaration, PreparedStorageReceipt Physical);

	/// <summary>
	/// One authorized nominal delegate dispatch and its transport signature.
	/// </summary>
	internal sealed record Dispatch(MirBody Graph, MirValueId Instruction, MirDelegateInvoke Operation, AbiSignaturePlan Abi);

	/// <summary>
	/// Authorized external declarations indexed by exact callable identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, External> ExternalDeclarations { get; }

	/// <summary>
	/// Authorized nominal delegate dispatches in graph instruction order.
	/// </summary>
	internal ImmutableArray<Dispatch> Dispatches { get; }

	/// <summary>
	/// Compiler-owned runtime signatures required by the retained MIR.
	/// </summary>
	internal ImmutableDictionary<string, AbiSignaturePlan> Runtime { get; }

	/// <summary>
	/// The exact authorized console sink declaration when formatted output is used.
	/// </summary>
	internal External? Console { get; }

	/// <summary>
	/// Authorized foreign global declarations indexed by storage identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, ForeignStorage> ForeignGlobals { get; }

	/// <summary>
	/// Imported callable targets retained from the scalar module plan.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, MirScalarModulePlan.ImportedTarget> ImportedCallables { get; }

	/// <summary>
	/// Authorized native exports indexed by linkage alias.
	/// </summary>
	internal ImmutableDictionary<string, MirScalarModulePlan.Body> Exports { get; }

	/// <summary>
	/// Authorized local definitions indexed by exact callable identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, LocalDefinition> LocalDefinitions { get; }

	/// <summary>
	/// Deferred SDK callable and storage contracts indexed by interface key.
	/// </summary>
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
		var reservedRuntime = preparation.PhysicalContracts.ReservedRuntimeAbi
			.ToImmutableDictionary(
				pair => pair.Key,
				pair => pair.Value
					?? throw new InvalidOperationException($"Reserved runtime function '{pair.Key}' has no exact target ABI."),
				StringComparer.Ordinal);
		var runtime = CaptureRuntime(preparation, plan, reservedRuntime);

		foreach (var signature in preparation.VerifiedDemand.Signatures)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (signature.Declaration is not (ExternDeclarationSyntax or ExternBlockFunctionSyntax))
			{
				if (IsUnauthorizedImportedCallable(signature))
					throw new InvalidOperationException("Imported callable requires validated artifact authorization.");

				if (!signature.IsExternalDeclaration)
				{
					var localDeclarationFailureMessage = "Local declaration has no exact verified body transport and attribute policy.";

					if (signature.CallableIdentity is not { } localIdentity)
						throw new InvalidOperationException(localDeclarationFailureMessage);

					if (signature.Declaration is not FunctionDeclarationSyntax function)
						throw new InvalidOperationException(localDeclarationFailureMessage);

					if (!plan.ByCallable.TryGetValue(localIdentity, out var local))
						throw new InvalidOperationException(localDeclarationFailureMessage);

					if (local.Name != signature.EmissionName)
						throw new InvalidOperationException(localDeclarationFailureMessage);

					if (reservedRuntime.ContainsKey(local.Name))
						throw new InvalidOperationException(localDeclarationFailureMessage);

					var hasPolicy = preparation.TryGetPreparedDefinitionPolicy(localIdentity, local.Abi, out var policy);
					if (!hasPolicy)
						throw new InvalidOperationException(localDeclarationFailureMessage);

					var hasExternalLinkage = HasExternalLinkage(signature, function, policy);
					var wasAdded = localDefinitions.TryAdd(
						localIdentity,
						new LocalDefinition(signature, local, policy, hasExternalLinkage));
					if (!wasAdded)
					{
						var duplicateLocalDefinitionMessage = "Local definition appears more than once in the verified declaration schedule.";

						throw new InvalidOperationException(duplicateLocalDefinitionMessage);
					}
				}

				continue;
			}

			string nativeName;

			if (signature.Declaration is ExternBlockFunctionSyntax native)
			{
				nativeName = signature.SelectedSymbol?.ImportName ?? native.Name;
			}
			else
			{
				nativeName = signature.EmissionName;
			}

			var nativeDeclarationFailureMessage = "Native declaration has no unique exact prepared ABI.";

			if (signature.CallableIdentity is not { } identity)
				throw new InvalidOperationException(nativeDeclarationFailureMessage);

			var hasAbi = preparation.TryGetPreparedCallableAbi(identity, out var abi);
			if (!hasAbi)
				throw new InvalidOperationException(nativeDeclarationFailureMessage);

			if (abi.Kind != AbiSignatureKind.Native)
				throw new InvalidOperationException(nativeDeclarationFailureMessage);

			if (!ReferenceEquals(abi.Target, preparation.Target))
				throw new InvalidOperationException(nativeDeclarationFailureMessage);

			if (external.TryGetValue(identity, out var existing))
			{
				if (!existing.Abi.IsCompatibleWith(abi))
					throw new InvalidOperationException(nativeDeclarationFailureMessage);

				if (!string.Equals(existing.NativeName, nativeName, StringComparison.Ordinal))
					throw new InvalidOperationException(nativeDeclarationFailureMessage);
			}
			else
			{
				var wasAdded = external.TryAdd(identity, new External(signature, abi, nativeName));
				if (!wasAdded)
					throw new InvalidOperationException(nativeDeclarationFailureMessage);
			}

			var reservedRuntimeConflictMessage = "Native declaration conflicts with a compiler runtime signature.";

			if (!reservedRuntime.TryGetValue(nativeName, out var reserved))
				continue;

			if (signature.EmissionName != nativeName)
				throw new InvalidOperationException(reservedRuntimeConflictMessage);

			if (!IsCompatibleReservedRuntimeDeclaration(nativeName, abi, reserved))
				throw new InvalidOperationException(reservedRuntimeConflictMessage);
		}

		// The same native linkage cannot acquire two incompatible types
		// merely because the source declarations have distinct identities.
		foreach (var group in external.Values.GroupBy(entry => entry.NativeName, StringComparer.Ordinal))
		{
			var hasDuplicateDeclarations = group
				.Skip(1)
				.Any();
			if (hasDuplicateDeclarations)
			{
				var duplicateNativeLinkageMessage = "Multiple native declarations share a linkage name without a single declaration receipt.";

				throw new InvalidOperationException(duplicateNativeLinkageMessage);
			}
		}

		foreach (var declared in external.Values)
		{
			if (!runtime.TryGetValue(declared.NativeName, out var reserved))
				continue;

			if (!IsCompatibleReservedRuntimeDeclaration(declared.NativeName, declared.Abi, reserved))
				continue;

			runtime = runtime.SetItem(declared.NativeName, declared.Abi);
		}

		var foreignGlobals = ImmutableDictionary.CreateBuilder<TypeIdentity, ForeignStorage>();
		var sdkStorage = new Dictionary<TypeIdentity, PreparedGlobalStorage>();
		var packageStorage = new Dictionary<TypeIdentity, PreparedGlobalStorage>();
		var sdkContracts = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

		foreach (var target in plan.ImportedTargets.Values)
		{
			if (target.Sdk is not { } receipt)
				continue;

			var wasAdded = sdkContracts.TryAdd(receipt.Key, receipt.Contract);
			if (!wasAdded)
				throw new InvalidOperationException("Duplicate deferred SDK callable requirement.");
		}

		var localNames = plan.Bodies
			.Select(body => body.Name)
			.Concat(plan.ImportedTargets.Values.Select(target => target.Declaration.EmissionName))
			.ToHashSet(StringComparer.Ordinal);
		var hasLocalLinkageConflict = external.Values.Any(ConflictsWithLocalOrImportedCallable);
		var localLinkageConflictMessage = "External declaration conflicts with a local or imported callable linkage.";

		if (hasLocalLinkageConflict)
			throw new InvalidOperationException(localLinkageConflictMessage);

		var linkageNames = external.Values
			.Select(receipt => receipt.NativeName)
			.Concat(preparation.VerifiedDemand.Signatures.Select(signature => signature.EmissionName))
			.Concat(localNames)
			.Concat(reservedRuntime.Keys)
			.ToHashSet(StringComparer.Ordinal);
		var exports = ImmutableDictionary.CreateBuilder<string, MirScalarModulePlan.Body>(StringComparer.Ordinal);

		foreach (var signature in preparation.VerifiedDemand.Signatures.Where(signature => signature.ExportAlias is not null))
		{
			cancellationToken.ThrowIfCancellationRequested();
			var alias = signature.ExportAlias!;
			var nativeExportFailureMessage = "Native export conflicts with another linkage or has no exact verified body.";

			if (signature.CallableIdentity is not { } identity)
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (signature.IsExternalDeclaration)
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (!plan.ByCallable.TryGetValue(identity, out var body))
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (body.Name != signature.EmissionName)
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (body.Graph.NativeExport is not { } export)
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (export.LinkageName != alias)
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (body.Abi.Kind != AbiSignatureKind.Native)
				throw new InvalidOperationException(nativeExportFailureMessage);

			if (!export.Abi.Equals(body.Abi.Identity))
				throw new InvalidOperationException(nativeExportFailureMessage);

			var isLinkageAdded = linkageNames.Add(alias);
			if (!isLinkageAdded)
				throw new InvalidOperationException(nativeExportFailureMessage);

			var isExportAdded = exports.TryAdd(alias, body);
			if (!isExportAdded)
				throw new InvalidOperationException(nativeExportFailureMessage);
		}

		var exportedBodyCount = plan.Bodies.Count(body => body.Graph.NativeExport is not null);
		if (exportedBodyCount != exports.Count)
			throw new InvalidOperationException("Native export inventory differs from the verified bodies.");

		foreach (var global in preparation.VerifiedDemand.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var isLinkageAdded = linkageNames.Add(global.NativeName);
			if (!isLinkageAdded)
				throw new InvalidOperationException("Global storage conflicts with another module linkage name.");

			if (!global.IsForeign)
			{
				if (global.SupportsImportedPackageStorage(preparation))
				{
					var isPackageStorageAdded = packageStorage.TryAdd(global.Storage.Identity, global);
					if (!isPackageStorageAdded)
						throw new InvalidOperationException("Imported package storage has no unique declaration receipt.");

					continue;
				}

				if (global.DefinesStorage)
					continue;

				var hasReceipt = SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out var receipt);
				if (!hasReceipt)
					throw new InvalidOperationException("Deferred SDK storage has no unique interface receipt.");

				var isSdkStorageAdded = sdkStorage.TryAdd(global.Storage.Identity, global);
				if (!isSdkStorageAdded)
					throw new InvalidOperationException("Deferred SDK storage has no unique interface receipt.");

				var isSdkContractAdded = sdkContracts.TryAdd(receipt.Key, receipt.Contract);
				if (!isSdkContractAdded)
					throw new InvalidOperationException("Deferred SDK storage has no unique interface receipt.");

				continue;
			}

			var foreignGlobalFailureMessage = "Foreign global has no unique prepared storage interface.";

			if (!global.SupportsForeignTransport)
				throw new InvalidOperationException(foreignGlobalFailureMessage);

			var hasPhysical = preparation.PhysicalContracts.TryGetStorage(global.Type.Identity, out var physical);
			if (!hasPhysical)
				throw new InvalidOperationException(foreignGlobalFailureMessage);

			if (!ReferenceEquals(physical.Symbol, global.Type))
				throw new InvalidOperationException(foreignGlobalFailureMessage);

			if (physical.Layout is null)
				throw new InvalidOperationException(foreignGlobalFailureMessage);

			var isForeignGlobalAdded = foreignGlobals.TryAdd(
				global.Storage.Identity,
				new ForeignStorage(global, physical));
			if (!isForeignGlobalAdded)
				throw new InvalidOperationException(foreignGlobalFailureMessage);
		}

		External? console = null;
		var requiresConsole = preparation.Dependencies.Nodes
			.SelectMany(node => node.Graph.Blocks)
			.SelectMany(block => block.Instructions)
			.OfType<MirFormatSink>()
			.Any(sink => sink.Context is FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine);
		if (requiresConsole)
		{
			// Preserve the existing SDK declaration policy (void or int
			// result, ignored by the sink), but require the exact fixed
			// string argument and C variadic ABI. No silent missing sink.
			var candidates = external.Values
				.Where(entry => entry.Declaration.EmissionName == "printf")
				.ToArray();
			var nativeFormatType = new RawPointerTypeSymbol(TypeSymbol.NChar).Identity;
			var consoleFailureMessage = "Console runtime sink has no exact prepared printf declaration.";

			if (candidates.Length != 1)
				throw new InvalidOperationException(consoleFailureMessage);

			if (plan.Formatter is null)
				throw new InvalidOperationException(consoleFailureMessage);

			if (candidates[0].Abi.Return.SemanticType.Identity is not { } result)
				throw new InvalidOperationException(consoleFailureMessage);

			if (!result.Equals(TypeSymbol.Void.Identity) && !result.Equals(TypeSymbol.Int.Identity))
				throw new InvalidOperationException(consoleFailureMessage);

			if (!candidates[0].Abi.Identity.MatchesNativeSourceSignature(result, [nativeFormatType], true))
				throw new InvalidOperationException(consoleFailureMessage);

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
							RecordDelegateDispatch(block, ordinal, invoke);

							break;
					}
				}
			}

			// <summary>
			// Verifies and records one nominal delegate invocation's transport
			// signature and matching dependency authorization.
			// </summary>
			void RecordDelegateDispatch(MirBlock block, int ordinal, MirDelegateInvoke invoke)
			{
				var identity = invoke.Selection.Signature.Callable;
				var selected = invoke.Selection.Signature;
				var indirectInvocationFailureMessage = "Indirect invocation has no exact nominal dispatch contract.";

				if (node.Graph.StorageShapes.GetValueOrDefault(identity) is not HirDelegateShape shape)
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!shape.ReturnType.Equals(selected.ReturnType))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!Enumerable.SequenceEqual(shape.Parameters, selected.Parameters.Select(parameter => parameter.Type)))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!Equals(shape.NativeAbi, invoke.NativeAbi))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!plan.DelegateAbi.TryGetValue(identity, out var transport))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!ReferenceEquals(transport.Target, preparation.Target))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				var expectedTransportKind = invoke.NativeAbi is null
					? AbiSignatureKind.SafeDelegateThunk
					: AbiSignatureKind.Native;
				if (transport.Kind != expectedTransportKind)
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (invoke.NativeAbi is { } native)
				{
					if (!native.Equals(transport.Identity))
						throw new InvalidOperationException(indirectInvocationFailureMessage);
				}

				if (!transport.Return.SemanticType.Identity.Equals(selected.ReturnType))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!Enumerable.SequenceEqual(transport.Parameters.Select(parameter => parameter.SemanticType.Identity), shape.Parameters))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				if (!node.Dependencies.Any(edge => IsIndirectCallDependency(edge, selected)))
					throw new InvalidOperationException(indirectInvocationFailureMessage);

				var dispatch = new Dispatch(
					node.Graph,
					new MirValueId(block.Id, ordinal),
					invoke,
					transport);
				dispatches.Add(dispatch);
			}

			// <summary>
			// Verifies that every native operation dependency matches its declared
			// external or local body interface and prepared target transport.
			// </summary>
			void VerifyNative(HirSignature signature, AbiSignatureIdentity identity, PreparedDependencyKind kind)
			{
				var edges = node.Dependencies
					.Where(edge => edge.Kind == kind && ReferenceEquals(edge.Signature, signature))
					.ToArray();
				var nativeOperationFailureMessage = "Native operation has no exact dependency and transport.";

				if (edges.Length == 0)
					throw new InvalidOperationException(nativeOperationFailureMessage);

				if (!plan.NativeTargets.TryGetValue(signature.Callable, out var target))
					throw new InvalidOperationException(nativeOperationFailureMessage);

				if (!identity.Equals(target.Abi.Identity))
					throw new InvalidOperationException(nativeOperationFailureMessage);

				if (!ReferenceEquals(target.Abi.Target, preparation.Target))
					throw new InvalidOperationException(nativeOperationFailureMessage);

				foreach (var edge in edges)
				{
					if (edge.Resolution == PreparedDependencyResolution.ExternalDeclaration)
					{
						var externalInterfaceFailureMessage = "Native operation differs from the declared external interface.";

						if (!external.TryGetValue(edge.Target, out var declaration))
							throw new InvalidOperationException(externalInterfaceFailureMessage);

						if (declaration.Declaration.EmissionName != target.Name)
							throw new InvalidOperationException(externalInterfaceFailureMessage);

						if (!declaration.Abi.IsCompatibleWith(target.Abi))
							throw new InvalidOperationException(externalInterfaceFailureMessage);

						continue;
					}

					var localDefinitionFailureMessage = "Native operation has no verified local definition.";

					if (edge.Resolution != PreparedDependencyResolution.LocalMir)
						throw new InvalidOperationException(localDefinitionFailureMessage);

					if (!plan.ByCallable.TryGetValue(edge.Target, out var body))
						throw new InvalidOperationException(localDefinitionFailureMessage);

					if (!ReferenceEquals(body.Graph, edge.Body))
						throw new InvalidOperationException(localDefinitionFailureMessage);

					if (!body.Abi.IsCompatibleWith(target.Abi))
						throw new InvalidOperationException(localDefinitionFailureMessage);
				}
			}
		}

		foreach (var gap in preparation.Coverage.Gaps)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var authorized = IsGapAuthorized(gap);
			if (!authorized)
			{
				var unresolvedObligationMessage = $"Executable verification has unresolved module obligation: {gap.Kind}.";

				throw new InvalidOperationException(unresolvedObligationMessage);
			}
		}

		return new VerifiedModuleBoundaries(
			external.ToImmutable(),
			dispatches.ToImmutable(),
			runtime,
			console,
			foreignGlobals.ToImmutable(),
			plan.ImportedTargets,
			exports.ToImmutable(),
			localDefinitions.ToImmutable(),
			sdkContracts.ToImmutable());

		// <summary>
		// Checks whether an imported callable request lacks a valid artifact
		// authorization, mismatched declaration identity, or reserved linkage.
		// </summary>
		bool IsUnauthorizedImportedCallable(PreparedFunctionSignature signature)
		{
			if (!signature.IsExternalDeclaration)
				return false;

			if (signature.CallableIdentity is not { } importedIdentity)
				return true;

			if (!plan.ImportedTargets.TryGetValue(importedIdentity, out var imported))
				return true;

			if (!ReferenceEquals(imported.Declaration, signature))
				return true;

			if (reservedRuntime.ContainsKey(signature.EmissionName))
				return true;

			return plan.Bodies.Any(body => body.Name == signature.EmissionName);
		}

		// <summary>
		// Determines whether a local definition needs external linkage for entry
		// point, definition filter, or no-inline attribute guarantees.
		// </summary>
		bool HasExternalLinkage(PreparedFunctionSignature signature, FunctionDeclarationSyntax function, PreparedDefinitionPolicy policy)
		{
			if (signature.EmissionName == "main")
				return true;

			if (signature.ForceExternalDefinition)
				return true;

			if (preparation.HasDefinitionFilter && function.Visibility == Visibility.Public)
				return true;

			return policy.NeverInline;
		}

		// <summary>
		// Checks whether an external declaration shares a native or emission
		// linkage name with a local or imported callable.
		// </summary>
		bool ConflictsWithLocalOrImportedCallable(External receipt)
		{
			if (localNames.Contains(receipt.NativeName))
				return true;

			return localNames.Contains(receipt.Declaration.EmissionName);
		}

		// <summary>
		// Checks whether an edge records an indirect call dependency for the
		// exact selected invocation signature.
		// </summary>
		bool IsIndirectCallDependency(PreparedDependency edge, HirSignature selected)
		{
			if (edge.Kind != PreparedDependencyKind.IndirectCall)
				return false;

			if (edge.Resolution != PreparedDependencyResolution.Indirect)
				return false;

			return ReferenceEquals(edge.Signature, selected);
		}

		// <summary>
		// Determines whether a remaining module obligation is covered by a
		// matching external, storage, or indirect dispatch authorization.
		// </summary>
		bool IsGapAuthorized(PreparedModuleGap gap)
		{
			if (gap.Kind == PreparedModuleGapKind.ExternalBoundary)
				return IsExternalBoundaryAuthorized(gap);

			if (gap.Kind == PreparedModuleGapKind.ExternalStorage)
				return IsExternalStorageAuthorized(gap);

			if (gap.Kind == PreparedModuleGapKind.IndirectBoundary)
				return IsIndirectBoundaryAuthorized(gap);

			return false;
		}

		// <summary>
		// Checks whether an external boundary gap is authorized by a matching
		// native target or imported callable target.
		// </summary>
		bool IsExternalBoundaryAuthorized(PreparedModuleGap gap)
		{
			if (gap.Dependency is not { } edge)
				return false;

			if (external.ContainsKey(edge.Target) && plan.NativeTargets.ContainsKey(edge.Target))
				return true;

			if (edge.Kind != PreparedDependencyKind.Call)
				return false;

			return plan.ImportedTargets.ContainsKey(edge.Target);
		}

		// <summary>
		// Checks whether an external storage gap matches an authorized foreign,
		// deferred SDK, or imported package storage receipt.
		// </summary>
		bool IsExternalStorageAuthorized(PreparedModuleGap gap)
		{
			if (gap.Dependency is not { Kind: PreparedDependencyKind.GlobalStorage, Resolution: PreparedDependencyResolution.GlobalDeclaration } edge)
				return false;

			if (foreignGlobals.TryGetValue(edge.Target, out var foreign))
			{
				if (edge.Storage == foreign.Declaration.Storage)
					return true;
			}

			if (sdkStorage.TryGetValue(edge.Target, out var sdk))
			{
				if (edge.Storage == sdk.Storage)
					return true;
			}

			if (!packageStorage.TryGetValue(edge.Target, out var package))
				return false;

			return edge.Storage == package.Storage;
		}

		// <summary>
		// Checks whether an indirect boundary gap is covered by a dispatch
		// recorded for the same owner graph and selected signature.
		// </summary>
		bool IsIndirectBoundaryAuthorized(PreparedModuleGap gap)
		{
			if (gap.Dependency is not { } edge)
				return false;

			return dispatches.Any(dispatch => IsMatchingIndirectDispatch(dispatch, gap.Owner, edge.Signature));
		}

		// <summary>
		// Checks whether one authorized dispatch matches the gap owner and
		// selected call signature.
		// </summary>
		bool IsMatchingIndirectDispatch(Dispatch dispatch, MirBody? owner, HirSignature? signature)
		{
			if (!ReferenceEquals(dispatch.Graph, owner))
				return false;

			return ReferenceEquals(dispatch.Operation.Selection.Signature, signature);
		}
	}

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

		if (nativeName == "malloc")
			return IsMallocHook(declared);

		if (nativeName == "free")
			return IsFreeHook(declared);

		return false;

		// <summary>
		// Checks whether a declared malloc signature has a pointer return type
		// and one integer size argument.
		// </summary>
		static bool IsMallocHook(AbiSignaturePlan declared)
		{
			if (!IsPointerHook(declared.Return))
				return false;

			if (declared.Parameters.Count != 1)
				return false;

			return TypeSymbol.IsIntegerType(declared.Parameters[0].SemanticType);
		}

		// <summary>
		// Checks whether a declared free signature returns void and accepts one
		// pointer-compatible argument.
		// </summary>
		static bool IsFreeHook(AbiSignaturePlan declared)
		{
			if (!declared.Return.SemanticType.Identity.Equals(TypeSymbol.Void.Identity))
				return false;

			if (declared.Parameters.Count != 1)
				return false;

			return IsPointerHook(declared.Parameters[0]);
		}

		// <summary>
		// Checks whether an ABI value has a raw pointer, typed pointer, or
		// canonical string pointer representation.
		// </summary>
		static bool IsPointerHook(AbiValuePlan value)
		{
			if (value.SemanticType is RawPointerTypeSymbol or PointerTypeSymbol)
				return true;

			return value.SemanticType.Identity.Equals(TypeSymbol.String.Identity);
		}
	}

	/// <summary>
	/// Capture the current compiler-owned allocation transport only when
	/// retained MIR requires heap backing or dynamic defer registrations.
	/// Explicit native calls are authorized separately. This is not the
	/// future versioned allocator hook ABI.
	/// </summary>
	private static ImmutableDictionary<string, AbiSignaturePlan> CaptureRuntime(PreparedExecutableCompilation preparation, MirScalarModulePlan plan,
		ImmutableDictionary<string, AbiSignaturePlan> reservedRuntime)
	{
		var requiresAllocation = plan.Bodies.Any(body => RequiresAllocationRuntime(body));
		var requiresCheckedExit = plan.Bodies.Any(body => RequiresCheckedExitRuntime(body));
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

		// <summary>
		// Checks whether a retained body has stacked cleanup registrations or
		// heap-backing instructions that require the allocation runtime.
		// </summary>
		bool RequiresAllocationRuntime(MirScalarModulePlan.Body body)
		{
			if (body.Graph.CleanupActions.Any(action => action.IsStacked))
				return true;

			return body.Graph.Blocks.Any(block => HasHeapInstruction(block));
		}

		// <summary>
		// Checks whether one block contains an instruction that requires heap
		// backing transport.
		// </summary>
		bool HasHeapInstruction(MirBlock block)
		{
			return block.Instructions.Any(instruction => instruction is MirHeapReserve or MirStringConcatenation or MirStringClone or MirFormatStringFinish);
		}

		// <summary>
		// Checks whether a non-SDK body requires hosted exit and puts receipts
		// for its checked failure paths.
		// </summary>
		bool RequiresCheckedExitRuntime(MirScalarModulePlan.Body body)
		{
			if (IsSdkBody(preparation, body.Graph))
				return false;

			return body.Graph.Blocks.Any(block => RequiresCheckedExit(body.Graph, block));
		}
	}

	/// <summary>
	/// Determines whether a body belongs to a locally emitted SDK
	/// implementation whose checked failure paths remain outside the
	/// application's hosted runtime demand.
	/// </summary>
	private static bool IsSdkBody(PreparedExecutableCompilation preparation, MirBody graph)
	{
		foreach (var root in preparation.Dependencies.Roots)
		{
			if (root.Mir is not MirLoweredBody lowered)
				continue;

			if (!ReferenceEquals(lowered.Body, graph))
				continue;

			var hasSdkOrigin = preparation.TryGetSdkOrigin(root.Definition.Unit, false, out _);
			if (hasSdkOrigin)
				return true;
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
			return false;

		if (trap.Kind is MirTrapKind.UnavailableOwner or MirTrapKind.IndexConflict)
			return true;

		if (trap.Kind != MirTrapKind.Bounds)
			return false;

		foreach (var candidate in graph.Blocks)
		{
			if (candidate.Terminator is MirBoundsBranch bounds)
			{
				if (bounds.Invalid.Target != block.Id)
					continue;

				if (HasOutOfBoundsConstant(graph, bounds))
					return true;

				continue;
			}

			if (candidate.Terminator is MirSliceBoundsBranch sliceBounds)
			{
				if (sliceBounds.Invalid.Target != block.Id)
					continue;

				var hasConstantIndex = TryGetConstantIndex(graph, sliceBounds.Index, out _);
				if (!hasConstantIndex)
					return true;
			}
		}

		return false;

		// <summary>
		// Checks whether a bounds guard's constant index is outside its fixed
		// extent, requiring the hosted checked-exit diagnostic.
		// </summary>
		static bool HasOutOfBoundsConstant(MirBody graph, MirBoundsBranch bounds)
		{
			var hasConstantIndex = TryGetConstantIndex(graph, bounds.Index, out var relative);
			if (!hasConstantIndex)
				return true;

			return relative >= unchecked((ulong)bounds.Extent);
		}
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
			return false;

		if (graph.Blocks[value.Block.Ordinal].Instructions[value.Ordinal] is not MirIntegerConstant literal)
			return false;

		constant = literal.Value;

		return true;
	}
}
