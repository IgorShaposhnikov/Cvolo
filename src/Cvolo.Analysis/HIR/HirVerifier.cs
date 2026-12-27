using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Core.AST.Expressions;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Verifies typed operations and lexical regions without consulting syntax or resolving
/// a callable again. Later operation families extend this exhaustive boundary.
/// </summary>
internal static class HirVerifier
{
	internal sealed record HirVerifierFailure(
		string BodyCallable,
		string Revision,
		string OperationType,
		string OperationId,
		string OperationOrigin,
		string Stage)
	{
		/// <summary>
		/// Deterministic compiler-invariant diagnostic naming the body, operation and origin.
		/// </summary>
		public override string ToString()
		{
			return $"HIR verification failed at {Stage}: body='{BodyCallable}' revision='{Revision}' operation='{OperationType}' id='{OperationId}' origin='{OperationOrigin}'.";
		}
	}

	private sealed class ValidationTrace
	{
		internal HirOperation? Operation { get; private set; }
		internal string Stage { get; private set; } = "origins";

		internal void BeginOperation(HirOperation operation, string stage = "operations")
		{
			Operation = operation;
			Stage = stage;
		}

		internal void BeginStage(string stage)
		{
			Operation = null;
			Stage = stage;
		}

		internal void BeginSchedule()
		{
			Stage = "schedule";
		}

		internal void BeginScope()
		{
			Stage = "scope";
		}

		internal HirVerifierFailure ToFailure(HirBody body)
		{
			var operation = Operation;
			var origin = operation?.Origin ?? body.Root?.Origin;
			return new HirVerifierFailure(
				body.Signature?.Callable?.ToString() ?? "<unknown>",
				body.SourceExtent?.Revision.Identity?.ToString() ?? "<unknown>",
				operation?.GetType().Name ?? body.Root?.GetType().Name ?? "<unknown>",
				operation is null ? "<none>" : operation.Id.ToString(),
				origin?.ToString() ?? "<none>",
				Stage);
		}
	}

	internal static bool IsValid(HirBody body)
	{
		return IsValid(body, inferBackingTransfers: false);
	}

	/// <summary>
	/// Verifies a frozen body and reports an explicit compiler-invariant failure
	/// naming the operation, body and origin at the earliest failed boundary.
	/// </summary>
	internal static bool TryValidate(HirBody body, bool inferBackingTransfers, out HirVerifierFailure? failure)
	{
		if (body is null)
		{
			failure = new HirVerifierFailure("<unknown>", "<unknown>", "<unknown>", "<none>", "<none>", "body");
			return false;
		}

		var trace = new ValidationTrace();
		if (ValidateCore(body, inferBackingTransfers, trace))
		{
			failure = null;
			return true;
		}

		failure = trace.ToFailure(body);
		return false;
	}

	/// <summary>
	/// A generated operation must use a known purpose and semantic role pair,
	/// and every primary written origin must fall inside the body's source
	/// extent in the same snapshot revision. Related default-parameter and
	/// demand origins remain valid in other documents of that revision.
	/// </summary>
	private static bool VerifyBodyOrigins(HirBody body, ValidationTrace? trace)
	{
		if (body.SourceExtent is not { } extent || extent.Span.Length <= 0)
			return false;

		var active = new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance);
		if (!VerifyOriginChain(extent, extent.Revision, primaryExtent: null, active, primary: false))
			return false;

		var revision = extent.Revision;
		bool Valid(HirOrigin origin)
		{
			return VerifyOriginChain(origin, revision, extent, active, primary: true);
		}

		if (!Valid(body.Root.Origin))
			return false;
		if (body.LambdaOrigin is { } lambdaOrigin
			&& (lambdaOrigin is not HirGeneratedOrigin
			{
				Purpose: HirGeneratedPurpose.LambdaBody,
				Role: HirGeneratedRole.ClosureBody
			}
				|| !Valid(lambdaOrigin)))
			return false;

		foreach (var local in body.Locals)
		{
			if (!Valid(local.Origin))
				return false;
		}

		foreach (var operation in body.Operations)
		{
			trace?.BeginOperation(operation, "origins");
			if (!Valid(operation.Origin) || !VerifyOperationOrigins(operation, Valid, ValidateSelectionArgument)
				|| !MatchesSelectionQueryRevision(body, operation))
				return false;
		}

		if (body.ForwardingThunk is not null
			&& body.Root.Origin is not HirGeneratedOrigin
			{
				Purpose: HirGeneratedPurpose.ForwardingThunk,
				Role: HirGeneratedRole.ForwardingAdapter
			})
			return false;
		if (body.ConstructorOwner is not null
			&& !MatchesGeneratedBodyRoot(body.Root.Origin, HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody))
			return false;
		if (body.DestructorOwner is not null
			&& !MatchesGeneratedBodyRoot(body.Root.Origin, HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody))
			return false;

		return true;

		bool ValidateSelectionArgument(HirCallArgument argument)
		{
			if (!Valid(argument.Origin))
				return false;

			return argument.Origin is not HirDefaultedOrigin defaulted
				|| (defaulted.ParameterOrdinal == argument.ParameterOrdinal
					&& defaulted.ParameterOrdinal >= 0
					&& defaulted.ParameterOrigin is HirWrittenOrigin
					&& defaulted.CallOrigin is HirWrittenOrigin
					&& !Equals(defaulted.ParameterOrigin, defaulted.CallOrigin));
		}
	}

	/// <summary>
	/// Verifies the explicit immutable body identity, environment,
	/// substitution, lexical scope tree, parameter table, canonical source map,
	/// closed operation catalog metadata and non-executable publication status.
	/// Missing, duplicate or foreign identities are rejected before lowering.
	/// </summary>
	private static bool VerifyCanonicalBodyMetadata(HirBody body, ValidationTrace? trace)
	{
		trace?.BeginStage("metadata");
		if (body.ScopeTree.IsDefaultOrEmpty || body.SourceMap.IsDefault || body.Parameters.IsDefault
			|| body.DiagnosticReferences.IsDefault || body.GeneratedBodyRequests.IsDefault
			|| !Equals(body.Status, HirBodyStatus.ValidConcrete) || !body.DiagnosticReferences.IsEmpty
			|| body.BodyInstanceId is not { Snapshot: not null } instance || instance.Ordinal < 0)
			return false;

		if (body.EnvironmentId is not { Snapshot: not null } environment || environment.Snapshot is null
			|| string.IsNullOrWhiteSpace(environment.ResolutionKey) || environment.SubstitutionKey is null
			|| !environment.Snapshot.IsSame(instance.Snapshot)
			|| body.DeclarationEnvironment is not { } declarationEnvironment || declarationEnvironment.FilePath is null
			|| declarationEnvironment.Substitution is null || body.Substitution is null
			|| !string.Equals(environment.SubstitutionKey, body.Substitution.Key, StringComparison.Ordinal)
			|| !string.Equals(declarationEnvironment.Substitution.Key, body.Substitution.Key, StringComparison.Ordinal))
			return false;

		if (!VerifyScopeTree(body, instance.Snapshot))
			return false;

		if (!VerifyBodyRequests(body, instance))
			return false;

		if (body.SourceMap.Length != body.Operations.Length)
			return false;

		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			trace?.BeginOperation(operation, "metadata");
			var entry = body.SourceMap[index];
			var operationId = new HirOperationId(body.Revision, index);
			var originId = new HirSourceOriginId(body.Revision, index);
			if (operation is null || entry is null || !HirOperationCatalog.TryGetDescriptor(operation.GetType(), out var descriptor)
				|| !HirOperationCatalog.IsWellFormed(descriptor) || operation.ValueCategory != descriptor.ResultCategory
				|| operation.SafetyContext != (body.AllowsUnsafe ? HirSafetyContext.CheckedUnsafe : HirSafetyContext.CheckedSafe)
				|| operation.RequiredObligations.IsDefault
				|| !operation.RequiredObligations.SequenceEqual(descriptor.RequiredObligations)
				|| operation.DischargePhase != descriptor.DischargePhase || operation.OriginId != originId
				|| entry.Id != originId || entry.Operation != operationId
				|| !ReferenceEquals(entry.Origin, operation.Origin))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Verifies the frozen directed scope tree: sequential scope identities,
	/// acyclic earlier parents, single local ownership and exact parameter
	/// table projection.
	/// </summary>
	private static bool VerifyScopeTree(HirBody body, HirSnapshotRevision snapshot)
	{
		var scopes = body.ScopeTree;
		var root = scopes[0];
		if (root is null || root.Id != new HirScopeId(body.Revision, 0) || root.Parent is not null
			|| root.Kind is not (HirScopeKind.Body or HirScopeKind.Lambda or HirScopeKind.Forwarding)
			|| root.Region != body.Root.Id)
			return false;

		if (body.LambdaOrigin is not null && root.Kind != HirScopeKind.Lambda
			|| body.ForwardingThunk is not null && root.Kind != HirScopeKind.Forwarding
			|| body.LambdaOrigin is null && body.ForwardingThunk is null && root.Kind != HirScopeKind.Body)
			return false;

		if (body.Locals.IsDefault || body.Parameters.IsDefault
			|| body.Parameters.Length != body.Signature.Parameters.Length || !root.Parameters.SequenceEqual(body.Parameters))
			return false;

		for (var index = 0; index < body.Parameters.Length; index++)
		{
			var parameter = body.Parameters[index];
			if (parameter != new HirLocalId(body.Revision, index) || !body.Locals[index].IsParameter)
				return false;
		}

		var seenLocals = new HashSet<HirLocalId>();
		for (var scopeIndex = 0; scopeIndex < scopes.Length; scopeIndex++)
		{
			var scope = scopes[scopeIndex];
			if (scope is null || scope.Id != new HirScopeId(body.Revision, scopeIndex)
			|| scopeIndex > 0 && (scope.Parent is not { } parent || parent.Revision != body.Revision
				|| parent.Ordinal < 0 || parent.Ordinal >= scopeIndex)
			|| scope.Locals.IsDefault || scope.Parameters.IsDefault
			|| scope.Region is { } region && (region.Revision != body.Revision || region.Ordinal < 0)
			|| scopeIndex > 0 && (scope.Kind is HirScopeKind.Body or HirScopeKind.Lambda or HirScopeKind.Forwarding))
				return false;

			var scopeLocals = new HashSet<HirLocalId>();
			foreach (var localId in scope.Locals)
			{
				if (localId.Revision != body.Revision || localId.Ordinal < 0 || localId.Ordinal >= body.Locals.Length
					|| !scopeLocals.Add(localId) || !seenLocals.Add(localId))
					return false;
			}

			foreach (var parameterId in scope.Parameters)
			{
				if (!scopeLocals.Contains(parameterId) || parameterId.Revision != body.Revision
					|| parameterId.Ordinal < 0 || parameterId.Ordinal >= body.Locals.Length
					|| !body.Locals[parameterId.Ordinal].IsParameter)
					return false;
			}
		}

		return seenLocals.Count == body.Locals.Length
			&& body.Locals.All(local => local.Id.Revision == body.Revision);
	}

	/// <summary>
	/// Verifies generated nested body requests reference existing snapshot
	/// instances with matching typed generated origins and no self or duplicate
	/// request identities.
	/// </summary>
	private static bool VerifyBodyRequests(HirBody body, HirBodyInstanceId instance)
	{
		var seen = new HashSet<HirBodyInstanceId>();
		foreach (var request in body.GeneratedBodyRequests)
		{
			if (request is null || request.InstanceId is not { Snapshot: not null } nested
				|| !instance.Snapshot.IsSame(nested.Snapshot) || nested == instance || nested.Ordinal < 0
				|| request.Callable is null || request.Origin is not HirGeneratedOrigin generated
				|| generated.Purpose != request.Purpose || generated.Role != request.Role || !seen.Add(request.InstanceId))
				return false;
		}

		return true;
	}

	private static bool VerifyOperationOrigins(HirOperation operation, Func<HirOrigin, bool> validateOrigin,
		Func<HirCallArgument, bool> validateArgument)
	{
		switch (operation)
		{
			case HirCall call:
				return VerifySelectionOrigins(call.Selection, validateOrigin, validateArgument);
			case HirOptionalChain { Member: HirOptionalDelegate optional }:
				return VerifySelectionOrigins(optional.Selection, validateOrigin, validateArgument);
			case HirTryStep step:
				return step.Selection.Origin is HirWrittenOrigin
					&& VerifySelectionOrigins(step.Selection.Selection, validateOrigin, validateArgument)
					&& step.Selection.ErrorCleanup.All(origin => origin is HirWrittenOrigin);
			default:
				return true;
		}
	}

	/// <summary>
	/// Rejects missing or stale overload-query provenance on every selected
	/// call occurrence. The selection must belong to the body's exact snapshot
	/// revision; source type inference never rewrites a stale selection.
	/// </summary>
	private static bool MatchesSelectionQueryRevision(HirBody body, HirOperation operation)
	{
		if (body.SourceExtent is not { } extent)
			return false;

		HirCallSelection? selection = operation switch
		{
			HirCall call => call.Selection,
			HirOptionalChain { Member: HirOptionalDelegate optional } => optional.Selection,
			HirTryStep step => step.Selection.Selection,
			_ => null
		};
		return selection is null
			|| selection.QueryRevision is { } revision && revision.IsSame(extent.Revision);
	}

	private static bool VerifySelectionOrigins(HirCallSelection selection, Func<HirOrigin, bool> validateOrigin,
		Func<HirCallArgument, bool> validateArgument)
	{
		if (selection.Receiver is { } receiver && !validateOrigin(receiver.Origin))
			return false;

		return selection.Arguments.All(validateArgument);
	}

	private static bool PrimaryOriginIsValid(HirBody body, HirOrigin origin)
	{
		return body.SourceExtent is { } extent
			&& VerifyOriginChain(origin, extent.Revision, extent,
				new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance), primary: true);
	}

	private static bool VerifyOriginChain(HirOrigin? origin, HirSnapshotRevision revision,
		HirWrittenOrigin? primaryExtent, HashSet<HirOrigin> active, bool primary)
	{
		if (origin is null || !active.Add(origin))
			return false;

		try
		{
			switch (origin)
			{
				case HirWrittenOrigin written:
					if (!written.Revision.IsSame(revision) || string.IsNullOrWhiteSpace(written.DocumentId.FilePath)
						|| written.Span.Start < 0 || written.Span.Length < 0
						|| written.Span.Length == 0 && !IsMetadataDocument(written.DocumentId.FilePath))
						return false;

					if (primary && primaryExtent is not null
						&& (written.Span.Length == 0
							|| !string.Equals(written.DocumentId.FilePath, primaryExtent.DocumentId.FilePath, StringComparison.Ordinal)
							|| written.Span.Start < primaryExtent.Span.Start
							|| written.Span.End > primaryExtent.Span.End))
						return false;

					return true;

				case HirGeneratedOrigin generated:
					return IsKnownGeneratedPair(generated.Purpose, generated.Role)
						&& generated.TriggerOrigin is not null
						&& VerifyOriginChain(generated.TriggerOrigin, revision, primaryExtent, active, primary);

				case HirInstantiatedOrigin instantiated:
					return !instantiated.InstanceKey.IsDependent
						&& instantiated.Definition is not null
						&& VerifyOriginChain(instantiated.Definition, revision, primaryExtent, active, primary)
						&& (instantiated.DemandOrigin is null
							|| VerifyOriginChain(instantiated.DemandOrigin, revision, primaryExtent, active, primary: false));

				case HirDefaultedOrigin defaulted:
					return defaulted.ParameterOrdinal >= 0
						&& defaulted.ParameterOrigin is HirWrittenOrigin parameterOrigin
						&& defaulted.CallOrigin is HirWrittenOrigin callOrigin
						&& !Equals(parameterOrigin, callOrigin)
						&& VerifyOriginChain(callOrigin, revision, primaryExtent, active, primary)
						&& VerifyOriginChain(parameterOrigin, revision, primaryExtent, active, primary: false);

				default:
					return false;
			}
		}
		finally
		{
			active.Remove(origin);
		}
	}

	private static bool IsInsideOrigin(HirOrigin parent, HirWrittenOrigin child)
	{
		return string.Equals(child.DocumentId.FilePath, parent.FilePath, StringComparison.Ordinal)
			&& child.Span.Start >= parent.Span.Start
			&& child.Span.End <= parent.Span.End;
	}

	private static bool IsMetadataDocument(string filePath)
	{
		return filePath.StartsWith("<package:", StringComparison.Ordinal);
	}

	private static bool IsKnownGeneratedPair(HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return (purpose, role) switch
		{
			(HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody) => true,
			(HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter) => true,
			(HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody) => true,
			(HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody) => true,
			(HirGeneratedPurpose.OperatorBody, HirGeneratedRole.OperatorBody) => true,
			(HirGeneratedPurpose.GlobalInitializer, HirGeneratedRole.StaticInitializer) => true,
			(HirGeneratedPurpose.ForeachLowering, HirGeneratedRole.LoopControl) => true,
			(HirGeneratedPurpose.FormattingLowering, HirGeneratedRole.FormattingOperation) => true,
			(HirGeneratedPurpose.DefaultInsertion, HirGeneratedRole.DefaultValue) => true,
			(HirGeneratedPurpose.Specialization, HirGeneratedRole.SpecializedBody) => true,
			(HirGeneratedPurpose.GeneratedBody, HirGeneratedRole.GeneratedBody) => true,
			_ => false
		};
	}

	private static bool MatchesGeneratedBodyRoot(HirOrigin origin, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return origin switch
		{
			HirGeneratedOrigin generated => generated.Purpose == purpose && generated.Role == role,
			HirInstantiatedOrigin => true,
			_ => false
		};
	}

	/// <summary>
	/// The provisional direct-reference return is a typed operand, not
	/// a lifetime proof. Only the unpublished inference path can defer
	/// its backing check; ordinary HIR publication remains strict.
	/// </summary>
	internal static bool IsValid(HirBody body, bool inferBackingTransfers)
	{
		return ValidateCore(body, inferBackingTransfers, null);
	}

	private static bool ValidateCore(HirBody body, bool inferBackingTransfers, ValidationTrace? trace)
	{
		if (!VerifyBodyOrigins(body, trace))
			return false;

		if (!VerifyCanonicalBodyMetadata(body, trace))
			return false;

		if (body.NativeIntegerBits is not (32 or 64))
			return false;

		if (!VerifyStorageShapes(body))
			return false;

		if (body.Signature.Callable.IsDependent)
			return false;

		if (!(IsReturnStorage(body, body.Signature.ReturnType)
			|| body.LambdaOrigin is null && body.ForwardingThunk is null
				&& (IsReferenceReturnStorage(body, body.Signature.ReturnType) || IsNullableBackingReturn(body))))
			return false;

		if (!MatchesArrayState(body, body.Signature.ReturnType, body.Signature.ReturnArrayState))
			return false;

		if (body.Locals.Length < body.Signature.Parameters.Length)
			return false;

		if (body.Specialization is { } specialization && (specialization.IsDependent
			|| !ReferenceEquals(specialization.Universe, body.Signature.Callable.Universe)))
			return false;

		if (body.NativeExport is { } export && (string.IsNullOrWhiteSpace(export.LinkageName)
			|| body.Receiver is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null
			|| body.LambdaOrigin is not null || body.ForwardingThunk is not null || body.Specialization is not null
			|| body.Signature.Parameters.Any(parameter => parameter.PassingMode is not (HirPassingMode.Value or HirPassingMode.RawPointer) || parameter.Default is not null)
			|| !export.Abi.MatchesNativeSourceSignature(body.Signature.ReturnType, body.Signature.Parameters.Select(parameter => parameter.Type))))
			return false;

		if (body.LambdaOrigin is null && !body.CaptureSlots.IsEmpty
			|| body.LambdaOrigin is not null && (body.Receiver is not null || body.ConstructorOwner is not null
				|| body.DestructorOwner is not null || body.Delegation is not null || body.AllowsUnsafe
				|| body.LambdaOrigin.FilePath != body.Root.Origin.FilePath)
			|| body.Locals.Length < body.Signature.Parameters.Length + body.CaptureSlots.Length)
			return false;

		if (body.ForwardingThunk is { } thunk && (body.LambdaOrigin is not null || body.Receiver is not null
			|| body.ConstructorOwner is not null || body.DestructorOwner is not null || body.Delegation is not null
			|| body.AllowsUnsafe || body.Specialization is not null || !body.CaptureSlots.IsEmpty
			|| body.Locals.Length != body.Signature.Parameters.Length + (thunk.ContextReceiver.HasValue ? 1 : 0)
			|| thunk.ContextReceiver is { } contextSlot && contextSlot != new HirLocalId(body.Revision, body.Signature.Parameters.Length)))
			return false;

		var heapLocals = body.Operations.OfType<HirHeapDeclaration>().Select(allocation => allocation.Local).ToHashSet();
		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			if (local.Id != new HirLocalId(body.Revision, index) || !IsStorage(body, local.Type)
				|| local.Origin.FilePath != body.Root.Origin.FilePath || local.Origin.DefaultParameter is not null)
				return false;

			if (local.AllowsProjectionWrite && (local.IsMutable || local.IsHeapAllocated
				|| body.StorageShapes.GetValueOrDefault(local.Type) is not (HirStructShape { Destructor: null } or HirArrayShape or HirRawUnionShape)))
				return false;

			var parameter = index < body.Signature.Parameters.Length;
			var captureIndex = index - body.Signature.Parameters.Length;
			var capture = captureIndex >= 0 && captureIndex < body.CaptureSlots.Length;
			if (local.IsHeapAllocated != heapLocals.Contains(local.Id) || local.IsHeapAllocated && local.IsParameter
				|| !parameter && !local.IsHeapAllocated && body.StorageShapes.GetValueOrDefault(local.Type) is HirSliceShape)
				return false;

			var thunkContext = body.ForwardingThunk?.ContextReceiver == local.Id;
			if (thunkContext && (local.IsMutable || body.StorageShapes.GetValueOrDefault(local.Type) is not HirReferenceShape { IsMutable: false }))
				return false;

			if (local.IsParameter != (parameter || capture || thunkContext) || (parameter && (!local.Type.Equals(body.Signature.Parameters[index].Type)
				|| local.IsMutable || !IsValidParameter(body, body.Signature.Parameters[index]))))
				return false;

			if (capture)
			{
				var slot = body.CaptureSlots[captureIndex];
				if (slot.Local != local.Id || local.IsMutable || !slot.Type.Equals(local.Type) || !HirCopyableCallValue.SupportsCaptureStorage(slot.Type, body.StorageShapes)
					|| slot.Mode is not (LambdaCaptureMode.Default or LambdaCaptureMode.Move or LambdaCaptureMode.Ref))
					return false;
			}
		}

		if (body.Receiver is { } receiverLocal && (body.Signature.Parameters.IsEmpty
			|| receiverLocal != body.Locals[0].Id || body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape))
			return false;

		if (body.ConstructorOwner is { } owner && (body.Receiver is null
			|| !body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			|| body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape { IsMutable: true } constructorReference
			|| !constructorReference.Referent.Equals(owner) || !IsConstructionStorage(body, owner)))
			return false;

		if (body.Delegation is { } delegation && (body.ConstructorOwner is null || body.Root.Statements.IsEmpty
			|| body.Root.Statements[0] != delegation || !ReferenceEquals(delegation.Revision, body.Revision)
			|| delegation.Ordinal < 0 || delegation.Ordinal >= body.Operations.Length
			|| body.Operations[delegation.Ordinal] is not HirExpressionStatement))
			return false;

		if (body.DestructorOwner is { } destructorOwner && (body.ConstructorOwner is not null || body.Delegation is not null
			|| body.Receiver is null || body.Signature.Parameters.Length != 1 || !body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			|| body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape destructorReference
			|| !destructorReference.Referent.Equals(destructorOwner)
			|| body.StorageShapes.GetValueOrDefault(destructorOwner) is not HirStructShape { Destructor: { } destructor }
			|| !destructor.Equals(body.Signature.Callable) || body.Locals.Any(local => local.Type.Equals(destructorOwner))))
			return false;

		if (body.GlobalStorage.Any(pair => !pair.Key.Equals(pair.Value.Identity) || !pair.Key.IsNominalDeclaration
			|| !ReferenceEquals(pair.Key.Universe, body.Signature.Callable.Universe) || string.IsNullOrWhiteSpace(pair.Value.QualifiedName)
			|| !IsValidGlobalLinkage(body, pair.Value) || !IsStorage(body, pair.Value.Type) || IsOwned(body, pair.Value.Type)
			|| body.StorageShapes.GetValueOrDefault(pair.Value.Type) is HirSliceShape))
			return false;

		var uses = new int[body.Operations.Length];
		var regionIds = new HashSet<HirRegionId>();
		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			trace?.BeginOperation(operation);
			if (operation.Id != new HirOperationId(body.Revision, index)
				|| !PrimaryOriginIsValid(body, operation.Origin)
				|| (operation is HirDefault) != (operation.Origin is HirDefaultedOrigin))
				return false;

			if (operation is HirPlace sinkPlace && IsFormatterStorage(body, sinkPlace.Type)
				&& (sinkPlace is not HirLocalPlace || body.StorageShapes.GetValueOrDefault(sinkPlace.Type) is not HirFormatterShape)
				|| operation is HirValue sinkValue && IsFormatterStorage(body, sinkValue.Type)
				&& (sinkValue is not HirBorrow || body.StorageShapes.GetValueOrDefault(sinkValue.Type) is not HirReferenceShape))
				return false;

			if (operation is HirValue value && ((!IsStorage(body, value.Type) && !value.Type.Equals(TypeSymbol.Void.Identity))
				|| value.Type.Equals(body.DestructorOwner)
				|| IsOwned(body, value.Type) && value is not (HirStructValue or HirArrayValue or HirOwnedMove or HirCall or HirOptionValue or HirResultValue or HirUnionValue or HirConditional or HirCoalesce or HirCatchValue or HirOptionalChain or HirString or HirStringConcatenation or HirStringClone or HirStringView or HirTypeDescriptor or HirStringInterpolation)
					&& value is not (HirLocalReference or HirLoad)
					&& !(value is HirFormDefault defaultFormation && HirDefaultRecipe.FormsWithoutActiveResources(defaultFormation.Type, body.StorageShapes))
					&& !(value is HirDefault defaultArgument && IsValidDefault(body, defaultArgument)
						&& HirDefaultRecipe.FormsWithoutActiveResources(defaultArgument.Type, body.StorageShapes))))
				return false;

			HirOperation? Use(HirOperationId id)
			{
				if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= index)
					return null;

				var used = body.Operations[id.Ordinal];
				// Opaque sinks can only supply an explicit borrow to an ordinary
				// call. Their value representation is never materialized.
				if (used is HirPlace sink && IsFormatterStorage(body, sink.Type) && operation is not HirBorrow
					|| used is HirValue borrowedSink && IsFormatterStorage(body, borrowedSink.Type)
						&& (operation is not HirCall sinkCall || sinkCall.Selection.IsNative || sinkCall.Selection.IsDelegate
							|| !sinkCall.Arguments.Contains(id)))
					return null;

				// Heap backing remains a unique allocation obligation. A
				// field projection, checked borrow or selected reference
				// receiver uses the existing object, not a second owner.
				// Value iteration over a scalar heap slice reads its descriptor
				// without transferring or publishing the allocation.
				// Call capability and lifetime are checked independently.
				if (used is HirLocalPlace heapPlace && Local(heapPlace.Local) is { IsHeapAllocated: true }
					&& operation is not HirFieldPlace
					&& operation is not HirBorrow
					&& !(operation is HirForeach loop && loop.Collection == id && !loop.Selection.IsReferenceBinding
						&& body.StorageShapes.GetValueOrDefault(heapPlace.Type) is HirSliceShape slice && IsScalar(slice.Element))
					&& !(body.StorageShapes.GetValueOrDefault(heapPlace.Type) is HirStructShape { Destructor: null }
						&& (operation is HirCall
						{
							Selection: { Kind: CallableKind.InstanceExtension, IsNative: false, IsDelegate: false },
							ReceiverPlace: { } receiver
						} && receiver == id))
					|| used is HirLocalReference heapValue && Local(heapValue.Local) is { IsHeapAllocated: true }
					&& operation is not (HirSliceIndexPlace or HirSliceLength or HirReturn))
					return null;

				if (used is HirFormDefault { Formation: FormationContextKind.Embedded } && operation is not HirStructValue)
					return null;

				if (used is HirConstructionPlace && (operation is not HirCall constructor
					|| constructor.ReceiverPlace != id || constructor.Selection.Receiver?.Source.Kind != HirReceiverKind.ConstructorDestination))
					return null;

				if (used is HirValue ownedValue && IsOwned(body, ownedValue.Type)
					&& operation is not (HirDeclaration or HirHeapDeclaration or HirOwnedReplace or HirOwnedExternalStore or HirCall or HirReturn or HirStructValue or HirArrayValue
						or HirOptionValue or HirResultValue or HirUnionValue or HirUnionStore
						or HirDiscard or HirExpressionStatement or HirConditional or HirCoalesce or HirCatchValue or HirCatchDiscard or HirTryStep
						or HirStringComparison or HirStringConcatenation or HirStringLength or HirStringClone or HirStringAsCString or HirStringAsUtf8Pointer
						or HirStringTryAsCString or HirStringByteView or HirStringScalarAt or HirStringInterpolation
						or HirForeach { CollectionIsStringChars: true } or HirConsoleFormat or HirFormatterWrite
						or HirVariantTest or HirSwitch or HirRawCast))
					return null;

				uses[id.Ordinal]++;
				return used;
			}

			HirValue? Operand(HirOperationId id)
			{
				return Use(id) as HirValue;
			}

			switch (operation)
			{
				case HirInteger integer when integer.Type.Equals(TypeSymbol.Int.Identity) && integer.Value <= int.MaxValue:
				case HirInteger wideInteger when wideInteger.Type.Equals(TypeSymbol.Long.Identity) && wideInteger.Value <= (ulong)long.MaxValue + 1:
				case HirInteger unsignedInteger when unsignedInteger.Type.Equals(TypeSymbol.UInt.Identity) && unsignedInteger.Value <= uint.MaxValue:
				case HirInteger wideUnsigned when wideUnsigned.Type.Equals(TypeSymbol.ULong.Identity):
				case HirBoolean boolean when boolean.Type.Equals(TypeSymbol.Bool.Identity):
				case HirFloating single when single.Type.Equals(TypeSymbol.Float.Identity) && single.Bits <= uint.MaxValue:
				case HirFloating wideFloat when wideFloat.Type.Equals(TypeSymbol.Double.Identity):
				case HirCharacter character when character.Type.Equals(TypeSymbol.Char.Identity):
				case HirString text when text.Type.Equals(TypeSymbol.String.Identity) && text.Value is not null:
				case HirTypeDescriptor descriptor when !descriptor.Subject.IsDependent && !string.IsNullOrWhiteSpace(descriptor.Name)
					&& descriptor.NameId == TypeofConstant.ComputeId(descriptor.Name)
					&& body.StorageShapes.GetValueOrDefault(descriptor.Type) is HirStructShape { Destructor: null } descriptorShape
					&& descriptorShape.Fields.Length == 2 && descriptorShape.Fields[0].Name == "id"
					&& descriptorShape.Fields[0].Type.Equals(TypeSymbol.UInt.Identity) && descriptorShape.Fields[1].Name == "name"
					&& descriptorShape.Fields[1].Type.Equals(TypeSymbol.String.Identity):
				case HirLayoutConstant layout when layout.Type.Equals(TypeSymbol.NUInt.Identity)
					&& (body.NativeIntegerBits == 64 || layout.Value <= uint.MaxValue):
					break;

				case HirDefault argument when IsValidDefault(body, argument):
					break;

				case HirFormDefault formation when formation.Formation is FormationContextKind.General or FormationContextKind.Embedded
					&& HirDefaultRecipe.IsSupported(formation.Type, body.StorageShapes):
					break;

				case HirLocalReference reference when Local(reference.Local) is { } local && local.Type.Equals(reference.Type):
					break;

				case HirOwnedMove move:
					if (!IsOwned(body, move.Type) || Use(move.Place) is not HirPlace movedPlace
						|| !movedPlace.Type.Equals(move.Type) || !MatchesOwnedSourcePlace(body, movedPlace, move.RuntimeSelected)
						|| move.Origin != movedPlace.Origin
						|| !OwnershipArrayStatePlan.Matches(move.ArrayState, body.StorageShapes.GetValueOrDefault(move.Type)))
						return false;

					break;

				case HirIsLive query:
					{
						if (!query.Type.Equals(TypeSymbol.Bool.Identity)
							|| Local(query.Array) is not { } queriedArray || !queriedArray.IsParameter && !queriedArray.IsMutable
							|| body.StorageShapes.GetValueOrDefault(queriedArray.Type) is not HirArrayShape array
							|| !IsOwned(body, array.Element) || query.Extent != array.Extent
							|| Operand(query.Index) is not { } queriedIndex || !ScalarPrimitiveFacts.IsInteger(queriedIndex.Type))
							return false;

						break;
					}

				case HirUnary unary:
					if (Operand(unary.Operand) is not { } unaryOperand || unary.Selection.IsMutation
						|| !unary.Selection.IsValid() || !unaryOperand.Type.Equals(unary.Selection.OperandType)
						|| !unary.Type.Equals(unary.Selection.ResultType))
						return false;

					break;

				case HirMutation mutation:
					if (Use(mutation.Place) is not HirPlace { IsWritable: true } mutationPlace
						|| mutationPlace is HirUnionPayloadPlace or HirConstructionPlace || !mutation.Selection.IsMutation
						|| !mutation.Selection.IsValid() || !mutationPlace.Type.Equals(mutation.Selection.OperandType)
						|| !mutation.Type.Equals(mutation.Selection.ResultType))
						return false;

					break;

				case HirIntegerConversion conversion:
					if (Operand(conversion.Operand) is not { } original || !original.Type.Equals(conversion.SourceType)
						|| !ScalarPrimitiveFacts.IsInteger(conversion.SourceType) || !ScalarPrimitiveFacts.IsInteger(conversion.Type)
						|| conversion.SourceType.Equals(conversion.Type) || original.Origin != conversion.Origin)
						return false;

					break;

				case HirFloatingConversion floatingConversion:
					if (Operand(floatingConversion.Operand) is not { } floatingSource || !floatingSource.Type.Equals(floatingConversion.SourceType)
						|| floatingSource.Origin != floatingConversion.Origin
						|| !IsValidFloatingConversion(floatingConversion))
						return false;

					break;

				case HirBinary binary:
					{
						var left = Operand(binary.Left);
						var right = Operand(binary.Right);
						if (left is null || right is null || !left.Type.Equals(binary.OperationType) || !right.Type.Equals(binary.OperationType)
							|| binary.Left.Ordinal >= binary.Right.Ordinal || !IsValidBuiltinBinary(body, binary, left, right))
							return false;

						break;
					}

				case HirUserBinary user:
					if (!OperatorTokens.IsOverloadable(user.Operator, unary: false)
						|| user.Signature.Callable.IsDependent || !ReferenceEquals(user.Signature.Callable.Universe, body.Signature.Callable.Universe)
						|| user.Signature.Parameters.Length != 2 || !user.Type.Equals(user.Signature.ReturnType)
						|| user.Type.Equals(TypeSymbol.Void.Identity) || !IsReturnStorage(body, user.Type)
						|| user.Signature.Parameters.Any(parameter => parameter.Default is not null || parameter.PassingMode != HirPassingMode.Value
							|| !IsValidParameter(body, parameter))
						|| Operand(user.Left) is not { } leftOperand || !leftOperand.Type.Equals(user.Signature.Parameters[0].Type)
						|| Operand(user.Right) is not { } rightOperand || !rightOperand.Type.Equals(user.Signature.Parameters[1].Type)
						|| user.Left.Ordinal >= user.Right.Ordinal)
						return false;

					break;

				case HirUserUnary userUnary:
					if (!OperatorTokens.IsOverloadable(userUnary.Operator, unary: true)
						|| userUnary.Signature.Callable.IsDependent || !ReferenceEquals(userUnary.Signature.Callable.Universe, body.Signature.Callable.Universe)
						|| userUnary.Signature.Parameters.Length != 1 || !userUnary.Type.Equals(userUnary.Signature.ReturnType)
						|| userUnary.Type.Equals(TypeSymbol.Void.Identity) || !IsReturnStorage(body, userUnary.Type)
						|| userUnary.Signature.Parameters[0] is not { PassingMode: HirPassingMode.Value, Default: null } unaryParameter
						|| !IsValidParameter(body, unaryParameter)
						|| Operand(userUnary.Operand) is not { } userOperand || !userOperand.Type.Equals(unaryParameter.Type))
						return false;

					break;

				case HirEnumUnary enumUnary:
					if (Operand(enumUnary.Operand) is not { } enumOperand || !enumOperand.Type.Equals(enumUnary.SourceType)
						|| !IsValidEnumUnary(body, enumUnary))
						return false;

					break;

				case HirStringComparison comparison:
					if (!comparison.Type.Equals(TypeSymbol.Bool.Identity) || comparison.Operator is not ("==" or "!=")
						|| Operand(comparison.Left) is not { } leftString || !leftString.Type.Equals(TypeSymbol.String.Identity)
						|| Operand(comparison.Right) is not { } rightString || !rightString.Type.Equals(TypeSymbol.String.Identity)
						|| comparison.Left.Ordinal >= comparison.Right.Ordinal)
						return false;

					break;

				case HirStringConcatenation concatenation:
					if (!concatenation.Type.Equals(TypeSymbol.String.Identity)
						|| Operand(concatenation.Left) is not { } leftConcatenated || !leftConcatenated.Type.Equals(TypeSymbol.String.Identity)
						|| Operand(concatenation.Right) is not { } rightConcatenated || !rightConcatenated.Type.Equals(TypeSymbol.String.Identity)
						|| concatenation.Left.Ordinal >= concatenation.Right.Ordinal)
						return false;

					break;

				case HirStringView stringView:
					if (!stringView.Type.Equals(TypeSymbol.String.Identity) || Use(stringView.Storage) is not HirPlace stringBacking
						|| !MatchesStringView(body, stringView, stringBacking.Type) || stringView.Origin != stringBacking.Origin)
						return false;

					break;

				case HirConditional conditional:
					if (Operand(conditional.Condition) is not { } testValue || !testValue.Type.Equals(TypeSymbol.Bool.Identity)
						|| Operand(conditional.Then) is not { } thenValue || !thenValue.Type.Equals(conditional.Type)
						|| Operand(conditional.Else) is not { } elseValue || !elseValue.Type.Equals(conditional.Type)
						|| !IsConditionalValue(body, conditional.Type)
						|| IsOwned(body, conditional.Type) && (!IsConditionalOwner(body, thenValue) || !IsConditionalOwner(body, elseValue))
						|| conditional.Condition.Ordinal >= conditional.Then.Ordinal
						|| conditional.Then.Ordinal >= conditional.Else.Ordinal)
						return false;

					break;

				case HirEnumValue enumValue:
					if (body.StorageShapes.GetValueOrDefault(enumValue.Type) is not HirEnumShape enumShape
						|| enumValue.VariantOrdinal < 0 || enumValue.VariantOrdinal >= enumShape.Values.Length)
						return false;

					break;

				case HirRawUnionValue rawUnionValue:
					{
						if (body.StorageShapes.GetValueOrDefault(rawUnionValue.Type) is not HirRawUnionShape rawUnionShape
							|| rawUnionValue.FieldOrdinal < 0 || rawUnionValue.FieldOrdinal >= rawUnionShape.Fields.Length
							|| Operand(rawUnionValue.Value) is not { } rawUnionMember || !rawUnionMember.Type.Equals(rawUnionShape.Fields[rawUnionValue.FieldOrdinal].Type))
							return false;

						break;
					}

				case HirUnionValue unionValue:
					{
						if (body.StorageShapes.GetValueOrDefault(unionValue.Type) is not HirUnionShape union
							|| unionValue.VariantOrdinal < 0 || unionValue.VariantOrdinal >= union.Variants.Length)
							return false;

						var payloadType = union.Variants[unionValue.VariantOrdinal].Type;
						if (payloadType.Equals(TypeSymbol.Void.Identity))
						{
							if (unionValue.Payload is not null)
								return false;
						}
						else if (unionValue.Payload is not { } unionPayloadId || Operand(unionPayloadId) is not { } unionPayload
							|| !unionPayload.Type.Equals(payloadType))
							return false;

						break;
					}

				case HirVariantTest variantTest:
					if (!variantTest.Type.Equals(TypeSymbol.Bool.Identity) || Operand(variantTest.Operand) is not { } tested
						|| !MatchesPatternSubject(body, tested.Type, variantTest.Union) || GetTaggedVariant(body, variantTest.Union, variantTest.VariantOrdinal) is null)
						return false;

					break;

				case HirResultValue resultValue:
					{
						if (body.StorageShapes.GetValueOrDefault(resultValue.Type) is not HirResultShape resultShape)
							return false;

						var variant = resultValue.VariantOrdinal == resultShape.Ok.Ordinal ? resultShape.Ok
							: resultValue.VariantOrdinal == resultShape.Err.Ordinal ? resultShape.Err : null;
						if (variant is null)
							return false;

						if (variant.Payload.Equals(TypeSymbol.Void.Identity))
						{
							if (resultValue.Payload is not null)
								return false;
						}
						else if (resultValue.Payload is not { } resultPayloadId || Operand(resultPayloadId) is not { } resultPayload
							|| !resultPayload.Type.Equals(variant.Payload))
						{
							return false;
						}

						break;
					}

				case HirCatchValue catcher:
					{
						if (Operand(catcher.Operand) is not { } caught || body.StorageShapes.GetValueOrDefault(caught.Type) is not HirResultShape caughtShape
							|| !catcher.Type.Equals(caughtShape.Ok.Payload) || catcher.Type.Equals(TypeSymbol.Void.Identity)
							|| Operand(catcher.Fallback) is not { } recovery || !recovery.Type.Equals(catcher.Type)
							|| catcher.Operand.Ordinal >= catcher.Fallback.Ordinal
							|| IsOwned(body, caught.Type) && (!IsWholeErrorPayload(body, caughtShape.Err.Payload)
								|| !IsFreshFallbackCall(body, caught)
								|| IsOwned(body, caughtShape.Ok.Payload) && (!IsWholeFallbackPayload(body, caughtShape.Ok.Payload)
									|| !IsCatchRecoveryOwner(body, catcher, recovery))))
							return false;

						if ((catcher.Handler is null) != (catcher.ErrorBinding is null))
							return false;

						if (catcher.Handler is { } handler
							&& (catcher.ErrorBinding is not { } errorId || Local(errorId) is not { IsParameter: false, IsMutable: true } error
								|| !error.Type.Equals(caughtShape.Err.Payload)
								|| !CheckRegion(handler, catcher.Fallback.Ordinal, IsOwned(body, error.Type) ? [errorId] : [])
								|| handler.Statements.Any(statement => statement.Ordinal <= catcher.Operand.Ordinal)))
							return false;

						break;
					}

				case HirCatchDiscard discardedCatch:
					if (Operand(discardedCatch.Operand) is not { } discardedResult
						|| body.StorageShapes.GetValueOrDefault(discardedResult.Type) is not HirResultShape discardShape
						|| IsOwned(body, discardedResult.Type) && (!IsFreshFallbackCall(body, discardedResult)
							|| !IsWholeErrorPayload(body, discardShape.Err.Payload)
							|| IsOwned(body, discardShape.Ok.Payload) && !IsWholeFallbackPayload(body, discardShape.Ok.Payload))
						|| discardedCatch.ErrorBinding is { } discardBinding
							&& (Local(discardBinding) is not { IsParameter: false, IsMutable: true } discardedError
								|| !discardedError.Type.Equals(discardShape.Err.Payload))
						|| !CheckRegion(discardedCatch.Handler, index,
							discardedCatch.ErrorBinding is { } discardOwner && IsOwned(body, discardShape.Err.Payload) ? [discardOwner] : [])
						|| discardedCatch.Handler.Statements.Any(statement => statement.Ordinal <= discardedCatch.Operand.Ordinal))
						return false;

					break;

				case HirOptionValue optionValue:
					if (body.StorageShapes.GetValueOrDefault(optionValue.Type) is not HirOptionShape optionShape)
						return false;

					if (optionValue.VariantOrdinal == optionShape.NoneOrdinal)
					{
						if (optionValue.Payload is not null)
							return false;
					}
					else if (optionValue.VariantOrdinal != optionShape.SomeOrdinal || optionValue.Payload is not { } payloadId
						|| Operand(payloadId) is not { } payload || !payload.Type.Equals(optionShape.Payload))
					{
						return false;
					}

					break;

				case HirOptionPayload optionPayload:
					if (Operand(optionPayload.Option) is not { } optionOperand
						|| body.StorageShapes.GetValueOrDefault(optionOperand.Type) is not HirOptionShape { IsNpo: true } payloadShape
						|| !payloadShape.Payload.Equals(optionPayload.Type))
						return false;

					break;

				case HirCoalesce coalesce:
					if (Operand(coalesce.Left) is not { } optional || Operand(coalesce.Right) is not { } fallback
						|| coalesce.Left.Ordinal >= coalesce.Right.Ordinal || !IsValidCoalesce(body, coalesce, optional, fallback))
						return false;

					break;

				case HirOptionalChain chain:
					{
						if (Operand(chain.Receiver) is not { } chainReceiver
							|| body.StorageShapes.GetValueOrDefault(chainReceiver.Type) is not HirOptionShape chainOption
							|| chain.Arguments.IsDefault || !IsValidOptionalResult(body, chain)
							|| IsOwned(body, chain.MemberType) && (chain.Member is not HirOptionalMethod
								|| IsOwned(body, chainReceiver.Type) || !IsWholeFallbackPayload(body, chain.MemberType)))
							return false;

						var memberOwner = chainOption.Payload;
						if (chainOption.IsNpo)
						{
							if (body.StorageShapes.GetValueOrDefault(memberOwner) is not HirReferenceShape loan
								|| IsOwned(body, loan.Referent))
								return false;

							memberOwner = loan.Referent;
						}

						if (chain.Member is HirOptionalField fieldMember)
						{
							if (body.StorageShapes.GetValueOrDefault(memberOwner) is not HirStructShape chainPayload
								|| !chain.Arguments.IsEmpty || fieldMember.Ordinal < 0 || fieldMember.Ordinal >= chainPayload.Fields.Length
								|| !chain.MemberType.Equals(chainPayload.Fields[fieldMember.Ordinal].Type))
								return false;
						}
						else if (chain.Member is HirOptionalMethod methodMember)
						{
							var signature = methodMember.Signature;
							if (body.StorageShapes.GetValueOrDefault(memberOwner) is not HirStructShape
								|| signature.Callable.IsDependent || !signature.ReturnType.Equals(chain.MemberType)
								|| signature.Parameters.IsDefaultOrEmpty || signature.Parameters.Length != chain.Arguments.Length + 1
								|| signature.Parameters[0].PassingMode != HirPassingMode.ReadOnlyReference
								|| !signature.Parameters[0].Type.MatchesReference(memberOwner, false))
								return false;

							var previous = chain.Receiver.Ordinal;
							for (var argumentIndex = 0; argumentIndex < chain.Arguments.Length; argumentIndex++)
							{
								var parameter = signature.Parameters[argumentIndex + 1];
								var argumentId = chain.Arguments[argumentIndex];
								if (argumentId.Ordinal <= previous || Operand(argumentId) is not { } argument
									|| !HirCopyableCallValue.Supports(parameter.Type, body.StorageShapes)
									|| parameter.PassingMode != HirPassingMode.Value || parameter.ArrayState is not null || !argument.Type.Equals(parameter.Type))
									return false;

								previous = argumentId.Ordinal;
							}
						}
						else if (chain.Member is HirOptionalDelegate delegateMember)
						{
							var selection = delegateMember.Selection;
							if (chainOption.IsNpo || body.StorageShapes.GetValueOrDefault(chainOption.Payload) is not HirDelegateShape { NativeAbi: null } callable
								|| !selection.IsDelegate || selection.IsNative || selection.IsVariadic || selection.Kind != CallableKind.Free
								|| selection.Receiver is not null || selection.DelegateGlobal is not null || selection.Intrinsic is not null
								|| !selection.Signature.Callable.Equals(callable.Type) || !selection.Signature.ReturnType.Equals(chain.MemberType)
								|| selection.Arguments.IsDefault || selection.Signature.Parameters.IsDefault || !selection.IsValid()
								|| !MatchesDelegateSignature(callable, selection.Signature)
								|| selection.WrittenArgumentCount != chain.Arguments.Length || selection.Arguments.Length != chain.Arguments.Length)
								return false;

							var previous = chain.Receiver.Ordinal;
							for (var argumentIndex = 0; argumentIndex < chain.Arguments.Length; argumentIndex++)
							{
								var id = chain.Arguments[argumentIndex];
								var selected = selection.Arguments[argumentIndex];
								if (id.Ordinal <= previous || Operand(id) is not { } argument
									|| !argument.Type.Equals(selected.ParameterType) || argument.Origin != selected.Origin
									|| selected.Conversion is not { Kind: CallArgumentConversionKind.Identity })
									return false;

								previous = id.Ordinal;
							}
						}
						else
						{
							return false;
						}

						break;
					}

				case HirFunctionDelegate function:
					if (body.StorageShapes.GetValueOrDefault(function.Type) is not HirDelegateShape { NativeAbi: null } functionShape
						|| function.Target.Callable.IsDependent || !MatchesDelegateSignature(functionShape, function.Target)
						|| !MatchesForwardingThunk(body, function.Thunk, function.Type, function.Target, function.Origin, false))
						return false;

					break;

				case HirBoundMethodDelegate method:
					if (body.StorageShapes.GetValueOrDefault(method.Type) is not HirDelegateShape { NativeAbi: null } methodShape
						|| method.Target.Callable.IsDependent || method.Target.Parameters.IsEmpty
						|| Operand(method.ReceiverBorrow) is not HirBorrow { IsMutable: false } receiverBorrow
						|| method.Target.Parameters[0] is not { PassingMode: HirPassingMode.ReadOnlyReference, Default: null } receiverParameter
						|| !receiverParameter.Type.Equals(receiverBorrow.Type)
						|| !MatchesDelegateSignature(methodShape, method.Target with { Parameters = method.Target.Parameters.RemoveAt(0) })
						|| !MatchesForwardingThunk(body, method.Thunk, method.Type, method.Target, method.Origin, true))
						return false;

					break;

				case HirNativeFunctionAddress address:
					if (body.StorageShapes.GetValueOrDefault(address.Type) is not HirDelegateShape { NativeAbi: { } abi } nativeShape
						|| !abi.Equals(address.Abi) || address.Target.Callable.IsDependent || !MatchesDelegateSignature(nativeShape, address.Target))
						return false;

					break;

				case HirLambda lambda:
					{
						var implementation = lambda.Implementation;
						if (body.StorageShapes.GetValueOrDefault(lambda.Type) is not HirDelegateShape { NativeAbi: null } lambdaShape
							|| implementation.LambdaOrigin is not HirGeneratedOrigin
							{
								Purpose: HirGeneratedPurpose.LambdaBody,
								Role: HirGeneratedRole.ClosureBody
							} lambdaOrigin
							|| lambdaOrigin.TriggerOrigin != lambda.Origin
							|| ReferenceEquals(body.Revision, implementation.Revision)
							|| !ReferenceEquals(body.Signature.Callable.Universe, implementation.Signature.Callable.Universe)
							|| !MatchesDelegateSignature(lambdaShape, implementation.Signature)
							|| lambda.Captures.Length != implementation.CaptureSlots.Length || !IsValid(implementation))
							return false;

						for (var captureIndex = 0; captureIndex < lambda.Captures.Length; captureIndex++)
						{
							var slot = implementation.CaptureSlots[captureIndex];
							var captured = Operand(lambda.Captures[captureIndex]);
							if (captured is null || !HirCopyableCallValue.SupportsCaptureStorage(slot.Type, body.StorageShapes)
								|| captureIndex > 0 && lambda.Captures[captureIndex - 1].Ordinal >= captured.Id.Ordinal)
								return false;

							if (slot.Mode == LambdaCaptureMode.Ref)
							{
								if (captured is not HirBorrow { IsMutable: false }
									|| !captured.Type.MatchesReference(slot.Type, false))
									return false;
							}
							else if (captured is not HirLocalReference || !captured.Type.Equals(slot.Type))
							{
								return false;
							}
						}

						break;
					}

				case HirInlineAsm assembly:
					{
						if (assembly.Template is null || assembly.Operands.IsDefault || assembly.Clobbers.IsDefault
							|| (assembly.Options & ~(AsmOptions.Volatile | AsmOptions.AlignStack | AsmOptions.Intel)) != 0
							|| !assembly.Clobbers.All(InlineAsmValidator.IsValidClobber))
							return false;

						var outputCount = 0;
						var previousInput = -1;
						foreach (var operand in assembly.Operands)
						{
							if (!IsScalar(operand.Type) || !InlineAsmValidator.IsValidConstraint(operand.Constraint))
								return false;

							if (operand.Constraint.StartsWith('='))
							{
								if (operand.Input is not null || operand.Output is not { } output
									|| Local(output) is not { } slot || slot.IsHeapAllocated || !slot.Type.Equals(operand.Type)
									|| !assembly.Type.Equals(operand.Type) || ++outputCount != 1)
									return false;
							}
							else
							{
								if (operand.Output is not null || operand.Input is not { } input || input.Ordinal <= previousInput
									|| Operand(input) is not { } asmInputValue || !asmInputValue.Type.Equals(operand.Type))
									return false;

								previousInput = input.Ordinal;
							}
						}

						if ((outputCount == 0) != assembly.Type.Equals(TypeSymbol.Void.Identity))
							return false;

						break;
					}

				case HirCall call:
					{
						var constructs = call.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination;
						var delegates = call.Selection.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination;
						if (!call.Selection.IsValid()
							|| call.Selection.Intrinsic is { } intrinsic && !intrinsic.Matches(call.Selection)
							|| call.Selection.IsNative != (call.NativeAbi is not null)
							|| call.NativeAbi is { } callAbi && (call.Selection.ReceiverParameterCount != 0
								|| call.Selection.Intrinsic is not null
								|| !callAbi.MatchesNativeSourceSignature(call.Signature.ReturnType, call.Signature.Parameters.Select(parameter => parameter.Type), call.Selection.IsVariadic))
							|| call.Selection.IsDelegate != call.DelegateValue.HasValue
							|| call.Selection.IsDelegate && (call.Selection.Kind != CallableKind.Free
								|| call.Selection.ReceiverParameterCount != 0 || call.WrittenArgumentCount != call.Arguments.Length)
							|| call.Selection.Kind is not (CallableKind.Free or CallableKind.Associated or CallableKind.InstanceExtension)
							|| (constructs || delegates) && call.Selection.Kind != CallableKind.Free
							|| call.Selection.ReceiverParameterCount != (call.Selection.Kind == CallableKind.InstanceExtension || constructs || delegates ? 1 : 0)
							|| (call.ReceiverPlace is not null) != (call.Selection.ReceiverParameterCount == 1)
							|| call.Selection.IsVariadic && (!call.Selection.IsNative || call.Selection.IsDelegate || call.WrittenArgumentCount != call.Arguments.Length)
							|| call.Signature.Callable.IsDependent
							|| (delegates ? !call.Type.Equals(TypeSymbol.Void.Identity) || !Equals(body.ConstructorOwner, call.Signature.ReturnType)
								|| body.Delegation is not { } initializer || body.Operations[initializer.Ordinal] is not HirExpressionStatement step || step.Value != call.Id
								: !call.Type.Equals(call.Signature.ReturnType))
							|| !(constructs ? IsConstructionStorage(body, call.Type) : IsCallReturnStorage(body, call))
							|| !MatchesArrayState(body, call.Signature.ReturnType, call.Signature.ReturnArrayState)
							|| call.Arguments.Length != call.Selection.Arguments.Length
							|| call.VariadicConversions.IsDefault || call.VariadicConversions.Length != call.Arguments.Length - call.Signature.Parameters.Length
							|| call.WrittenArgumentCount < 0 || call.WrittenArgumentCount > call.Arguments.Length)
							return false;

						if (call.DelegateValue is { } delegateId)
						{
							if (Operand(delegateId) is not { } callable
								|| callable.Origin != call.Origin || !callable.Type.Equals(call.Signature.Callable)
								|| body.StorageShapes.GetValueOrDefault(callable.Type) is not HirDelegateShape delegateShape
								|| !Equals(call.NativeAbi, delegateShape.NativeAbi)
								|| !MatchesDelegateSignature(delegateShape, call.Signature)
								|| call.Arguments.Any(argument => argument.Ordinal <= delegateId.Ordinal))
								return false;

							if (call.Selection.DelegateGlobal is { } global)
							{
								if (global.IsForeign && !call.Selection.IsNative || callable is not HirLoad load
									|| body.GetOperation(load.Place) is not HirGlobalPlace place || !place.Global.Equals(global.Identity)
									|| !Equals(body.GlobalStorage.GetValueOrDefault(global.Identity), global))
									return false;
							}
							else if (callable is not HirLocalReference
								&& !(callable is HirLoad fieldLoad && body.GetOperation(fieldLoad.Place) is HirFieldPlace fieldPlace
									&& fieldPlace.Type.Equals(callable.Type)))
							{
								return false;
							}
						}

						if (call.ReceiverPlace is { } receiverId)
						{
							if (Use(receiverId) is not HirPlace receiverPlace || call.Selection.Receiver is not { } receiver
								|| (constructs
									? receiverPlace is not HirConstructionPlace || !receiverPlace.Type.Equals(call.Type)
										|| !receiverPlace.Type.Equals(receiver.Source.Type) || receiver.PassingMode != HirPassingMode.MutableReference
									: !MatchesReceiverSource(body, receiverPlace, receiver.Source))
								|| receiver.Source.UsesConstraintWitness && (receiver.Source.ConstraintWitnesses.IsEmpty
									|| receiver.Source.ConstraintWitnesses.Any(witness => !witness.Subject.Equals(receiverPlace.Type)))
								|| receiver.Origin != call.Origin || receiverPlace.Origin != receiver.Origin
								|| receiver.PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
								|| !receiver.ParameterType.MatchesReference(receiverPlace.Type, receiver.PassingMode == HirPassingMode.MutableReference)
								|| receiver.PassingMode == HirPassingMode.MutableReference && !receiverPlace.IsWritable
								&& !(receiverPlace is HirLocalPlace projectionSlot
									&& body.Locals[projectionSlot.Local.Ordinal].AllowsProjectionWrite)
								|| call.Arguments.Any(argument => argument.Ordinal <= receiverId.Ordinal))
								return false;
						}

						for (var argumentIndex = 0; argumentIndex < call.Arguments.Length; argumentIndex++)
						{
							var argument = Operand(call.Arguments[argumentIndex]);
							if (argument is null || argument.Origin != call.Selection.Arguments[argumentIndex].Origin
								|| argumentIndex > 0 && call.Arguments[argumentIndex - 1].Ordinal >= call.Arguments[argumentIndex].Ordinal)
								return false;

							var selected = call.Selection.Arguments[argumentIndex].Conversion;
							if (argumentIndex >= call.Signature.Parameters.Length)
							{
								if (selected is not { Kind: CallArgumentConversionKind.Variadic, Source: { } source, Target: null }
									|| !argument.Type.Equals(source) || !IsScalar(source) && !source.Equals(TypeSymbol.String.Identity) || argument is HirDefault
									|| call.VariadicConversions[argumentIndex - call.Signature.Parameters.Length] != AbiPlanService.GetVariadicScalarConversion(source))
									return false;

								continue;
							}

							var parameter = call.Signature.Parameters[argumentIndex];
							if (!argument.Type.Equals(parameter.Type) || !IsValidParameter(body, parameter))
								return false;

							if (argumentIndex < call.WrittenArgumentCount)
							{
								if (argument is HirDefault || selected is null || !MatchesCallConversion(body, argument, selected))
									return false;
							}
							else if (argument is not HirDefault omitted || omitted.Value != parameter.Default
								|| omitted.Origin is not HirDefaultedOrigin defaultOrigin
								|| defaultOrigin.ParameterOrdinal != argumentIndex + call.Selection.ReceiverParameterCount
								|| defaultOrigin.ParameterOrigin is not HirWrittenOrigin
								|| defaultOrigin.CallOrigin is not HirWrittenOrigin defaultCallOrigin
								|| !IsInsideOrigin(call.Origin, defaultCallOrigin)
								|| selected?.Kind != CallArgumentConversionKind.DefaultMaterialization)
							{
								return false;
							}
						}

						break;
					}

				case HirConstructionPlace destination when IsConstructionStorage(body, destination.Type) && destination.IsWritable:
					break;

				case HirLocalPlace place when Local(place.Local) is { } storage && storage.IsMutable == place.IsWritable && storage.Type.Equals(place.Type):
					break;

				case HirGlobalPlace global:
					if (!body.GlobalStorage.TryGetValue(global.Global, out var globalStorage)
						|| !global.Type.Equals(globalStorage.Type) || global.IsWritable != globalStorage.IsMutable)
						return false;

					break;

				case HirFieldPlace field:
					if (Use(field.Receiver) is not HirPlace fieldReceiver || !fieldReceiver.Type.Equals(field.Owner)
						|| field.IsWritable != IsProjectionWritable(body, fieldReceiver)
						|| body.StorageShapes.GetValueOrDefault(field.Owner) is not HirStructShape structure
						|| field.FieldOrdinal < 0 || field.FieldOrdinal >= structure.Fields.Length
						|| !field.Type.Equals(structure.Fields[field.FieldOrdinal].Type))
						return false;

					break;

				case HirRawUnionFieldPlace rawField:
					if (Use(rawField.Receiver) is not HirPlace rawReceiver || !rawReceiver.Type.Equals(rawField.Owner)
						|| rawField.IsWritable != IsProjectionWritable(body, rawReceiver)
						|| body.StorageShapes.GetValueOrDefault(rawField.Owner) is not HirRawUnionShape rawUnion
						|| rawField.FieldOrdinal < 0 || rawField.FieldOrdinal >= rawUnion.Fields.Length
						|| !rawField.Type.Equals(rawUnion.Fields[rawField.FieldOrdinal].Type))
						return false;

					break;

				case HirUnionPayloadPlace payloadPlace:
					if (Use(payloadPlace.Receiver) is not HirPlace unionReceiver || !unionReceiver.Type.Equals(payloadPlace.Owner)
						|| payloadPlace.IsWritable != unionReceiver.IsWritable || payloadPlace.Type.Equals(TypeSymbol.Void.Identity)
						|| body.StorageShapes.GetValueOrDefault(payloadPlace.Owner) is HirOptionShape { IsNpo: true }
						|| !Equals(GetTaggedVariant(body, payloadPlace.Owner, payloadPlace.VariantOrdinal), payloadPlace.Type))
						return false;

					break;

				case HirIndexPlace projection:
					if (Use(projection.Receiver) is not HirPlace arrayReceiver
						|| body.StorageShapes.GetValueOrDefault(arrayReceiver.Type) is not HirArrayShape arrayShape
						|| !projection.Type.Equals(arrayShape.Element) || projection.Extent != arrayShape.Extent
						|| projection.IsWritable != IsProjectionWritable(body, arrayReceiver)
						|| Operand(projection.Index) is not { } subscript || !ScalarPrimitiveFacts.IsInteger(subscript.Type)
						|| projection.Receiver.Ordinal >= projection.Index.Ordinal)
						return false;

					break;

				case HirSliceFromArray view:
					if (Use(view.Array) is not HirPlace backing || body.StorageShapes.GetValueOrDefault(backing.Type) is not HirArrayShape backingShape
						|| body.StorageShapes.GetValueOrDefault(view.Type) is not HirSliceShape viewShape
						|| view.Extent != backingShape.Extent || !viewShape.Element.Equals(backingShape.Element) || view.Origin != backing.Origin)
						return false;

					break;

				case HirSliceLength length:
					if (Operand(length.Slice) is not { } lengthSource || body.StorageShapes.GetValueOrDefault(lengthSource.Type) is not HirSliceShape
						|| !length.Type.Equals(TypeSymbol.Int.Identity))
						return false;

					break;

				case HirStringLength length:
					if (Operand(length.Value) is not { } lengthText || !lengthText.Type.Equals(TypeSymbol.String.Identity)
						|| !length.Type.Equals(TypeSymbol.Int.Identity))
						return false;

					break;

				case HirStringClone clone:
					if (Operand(clone.Value) is not { } clonedText || !clonedText.Type.Equals(TypeSymbol.String.Identity)
						|| !clone.Type.Equals(TypeSymbol.String.Identity))
						return false;

					break;

				case HirStringAsCString cString:
					if (Operand(cString.Value) is not { } cStringText || !cStringText.Type.Equals(TypeSymbol.String.Identity)
						|| !cString.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity))
						return false;

					break;

				case HirStringAsUtf8Pointer utf8Pointer:
					if (Operand(utf8Pointer.Value) is not { } utf8Text || !utf8Text.Type.Equals(TypeSymbol.String.Identity)
						|| !utf8Pointer.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.Byte).Identity))
						return false;

					break;

				case HirStringTryAsCString tryAsCString:
					if (Operand(tryAsCString.Value) is not { } tryText || !tryText.Type.Equals(TypeSymbol.String.Identity)
						|| body.StorageShapes.GetValueOrDefault(tryAsCString.Type) is not HirResultShape tryResult
						|| !tryResult.Ok.Payload.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity))
						return false;

					break;

				case HirStringByteView byteView:
					var expectedElement = byteView.AsNChar ? TypeSymbol.NChar : TypeSymbol.Byte;
					if (Operand(byteView.Value) is not { } viewedText || !viewedText.Type.Equals(TypeSymbol.String.Identity)
						|| !byteView.Type.Equals(new SliceTypeSymbol(expectedElement).Identity))
						return false;

					break;

				case HirStringScalarAt scalarAt:
					if (Operand(scalarAt.Value) is not { } scalarText || !scalarText.Type.Equals(TypeSymbol.String.Identity)
						|| Operand(scalarAt.Index) is not { } scalarIndex || !scalarIndex.Type.Equals(TypeSymbol.Int.Identity)
						|| !scalarAt.Type.Equals(TypeSymbol.Char.Identity)
						|| scalarAt.Value.Ordinal >= scalarAt.Index.Ordinal)
						return false;

					break;

				case HirStringInterpolation interpolation:
					if (!interpolation.Type.Equals(TypeSymbol.String.Identity) || interpolation.Segments.IsDefault)
						return false;

					var previousSegment = -1;
					foreach (var segment in interpolation.Segments)
					{
						if (segment is HirFormatterText { Text: not null })
							continue;

						if (segment is not HirFormatterValue formattedSegment
							|| formattedSegment.Value.Ordinal <= previousSegment
							|| Operand(formattedSegment.Value) is not { } segmentOperand
							|| !segmentOperand.Type.Equals(formattedSegment.Selection.Type)
							|| !IsValidFormatting(body, formattedSegment.Selection))
							return false;

						previousSegment = formattedSegment.Value.Ordinal;
					}

					break;

				case HirSliceIndexPlace sliceIndex:
					if (Operand(sliceIndex.Slice) is not { } sliceSource || body.StorageShapes.GetValueOrDefault(sliceSource.Type) is not HirSliceShape sliceShape
						|| !sliceIndex.Type.Equals(sliceShape.Element) || !sliceIndex.IsWritable
						|| Operand(sliceIndex.Index) is not { } sliceSubscript || !sliceSubscript.Type.Equals(sliceIndex.IndexType)
						|| !ScalarPrimitiveFacts.IsInteger(sliceIndex.IndexType) || sliceIndex.Slice.Ordinal >= sliceIndex.Index.Ordinal)
						return false;

					break;

				case HirRawIndexPlace rawIndex:
					if (Operand(rawIndex.Pointer) is not { } rawSource || body.StorageShapes.GetValueOrDefault(rawSource.Type) is not HirRawPointerShape rawShape
						|| !rawIndex.Type.Equals(rawShape.Element) || !rawIndex.IsWritable
						|| Operand(rawIndex.Index) is not { } rawSubscript || !rawSubscript.Type.Equals(rawIndex.IndexType)
						|| !ScalarPrimitiveFacts.IsInteger(rawIndex.IndexType) || rawIndex.Pointer.Ordinal >= rawIndex.Index.Ordinal)
						return false;

					break;

				case HirRawAddress address:
					if (Use(address.Place) is not HirPlace addressed || body.StorageShapes.GetValueOrDefault(address.Type) is not HirRawPointerShape addressShape
						|| !addressShape.Element.Equals(addressed.Type))
						return false;

					break;

				case HirRawDereferencePlace rawDereference:
					if (Operand(rawDereference.Pointer) is not { } rawValue
						|| body.StorageShapes.GetValueOrDefault(rawValue.Type) is not HirRawPointerShape dereferenceShape
						|| !rawDereference.Type.Equals(dereferenceShape.Element) || !IsStorage(body, rawDereference.Type)
						|| !rawDereference.IsWritable)
						return false;

					break;

				case HirRawNull nil:
					if (body.StorageShapes.GetValueOrDefault(nil.Type) is not (HirRawPointerShape or HirDelegateShape { NativeAbi: not null }))
						return false;

					break;

				case HirRawCast cast:
					if (Operand(cast.Operand) is not { } castOperand || !castOperand.Type.Equals(cast.SourceType)
						|| !IsValidRawCast(body, cast))
						return false;

					break;

				case HirRawBinary rawBinary:
					if (Operand(rawBinary.Left) is not { } rawLeft || Operand(rawBinary.Right) is not { } rawRight
						|| rawBinary.Left.Ordinal >= rawBinary.Right.Ordinal || !IsValidRawBinary(body, rawBinary, rawLeft, rawRight))
						return false;

					break;

				case HirLoad load:
					if (Use(load.Place) is not HirPlace sourcePlace || !sourcePlace.Type.Equals(load.Type))
						return false;

					break;

				case HirBorrow borrow:
					if (Use(borrow.Place) is not HirPlace borrowed
						|| body.StorageShapes.GetValueOrDefault(borrow.Type) is not HirReferenceShape borrowShape
						|| !borrowShape.Referent.Equals(borrowed.Type) || borrow.IsMutable != borrowShape.IsMutable
						|| borrow.IsMutable && !borrowed.IsWritable || !VerifyCapturedIndexLoan(body, borrow, borrowed))
						return false;

					break;

				case HirReferenceQualification qualification:
					if (Operand(qualification.Operand) is not { } qualified || !qualified.Type.Equals(qualification.SourceType)
						|| qualified.Origin != qualification.Origin
						|| body.StorageShapes.GetValueOrDefault(qualification.SourceType) is not HirReferenceShape { IsMutable: true } from
						|| body.StorageShapes.GetValueOrDefault(qualification.Type) is not HirReferenceShape { IsMutable: false } to
						|| !from.Referent.Equals(to.Referent))
						return false;

					break;

				case HirDereferencePlace dereference:
					if (Operand(dereference.Reference) is not { } referenceValue
						|| body.StorageShapes.GetValueOrDefault(referenceValue.Type) is not HirReferenceShape referenceShape
						|| !dereference.Type.Equals(referenceShape.Referent) || dereference.IsWritable != referenceShape.IsMutable
						|| dereference.Origin != referenceValue.Origin)
						return false;

					break;

				case HirStructValue aggregate:
					{
						if (body.StorageShapes.GetValueOrDefault(aggregate.Type) is not HirStructShape shape
							|| aggregate.Fields.Length != shape.Fields.Length)
							return false;

						var initialized = new HashSet<int>();
						var previous = -1;
						foreach (var field in aggregate.Fields)
						{
							if (field.FieldOrdinal < 0 || field.FieldOrdinal >= shape.Fields.Length || !initialized.Add(field.FieldOrdinal)
								|| Operand(field.Value) is not { } fieldValue || !fieldValue.Type.Equals(shape.Fields[field.FieldOrdinal].Type)
								|| IsOwned(body, fieldValue.Type) && fieldValue is not (HirStructValue or HirArrayValue or HirOwnedMove or HirCall
									or HirOptionValue or HirResultValue or HirUnionValue or HirString or HirStringConcatenation
									or HirStringInterpolation or HirStringClone or HirStringView or HirTypeDescriptor or HirConditional)
								|| field.Value.Ordinal <= previous)
								return false;

							previous = field.Value.Ordinal;
						}

						break;
					}

				case HirArrayValue array:
					{
						if (body.StorageShapes.GetValueOrDefault(array.Type) is not HirArrayShape shape || array.Elements.Length != shape.Extent)
							return false;

						var previous = -1;
						foreach (var element in array.Elements)
						{
							if (Operand(element) is not { } elementValue || !elementValue.Type.Equals(shape.Element)
								|| IsOwned(body, elementValue.Type) && elementValue is not (HirStructValue or HirArrayValue or HirOwnedMove or HirCall
								or HirOptionValue or HirResultValue or HirUnionValue or HirString or HirStringConcatenation
								or HirStringInterpolation or HirStringClone or HirStringView or HirTypeDescriptor or HirConditional)
								|| element.Ordinal <= previous)
								return false;

							previous = element.Ordinal;
						}

						break;
					}

				case HirArrayReplication replication:
					if (body.StorageShapes.GetValueOrDefault(replication.Type) is not HirArrayShape repeatedShape
						|| replication.Extent != repeatedShape.Extent || Operand(replication.Element) is not { } repeatedValue
						|| !repeatedValue.Type.Equals(repeatedShape.Element))
						return false;

					break;

				case HirCompoundAssignment compound:
					if (Use(compound.Place) is not HirPlace { IsWritable: true } compoundPlace
						|| Operand(compound.Right) is not { } compoundRight || !compoundRight.Type.Equals(compound.OperationType)
						|| compound.Place.Ordinal >= compound.Right.Ordinal
						|| !IsValidCompoundAssignment(body, compound, compoundPlace.Type, compoundRight))
						return false;

					break;

				case HirUnionStore store:
					if (Use(store.Place) is not HirUnionPayloadPlace { IsWritable: true } replacement
						|| Operand(store.Value) is not { } newPayload || !replacement.Type.Equals(newPayload.Type)
						|| (store.TagAwareCleanup ? store.Place.Ordinal >= store.Value.Ordinal : store.Value.Ordinal >= store.Place.Ordinal)
						|| store.TagAwareCleanup != IsOwned(body, replacement.Owner)
							&& !(!store.TagAwareCleanup && IsConstructorVariantDestination(body, replacement))
						|| store.TagAwareCleanup && !IsVariantStoreRoot(body, replacement, newPayload))
						return false;

					break;

				case HirOwnedReplace ownedReplacement:
					{
						if (Use(ownedReplacement.Place) is not HirPlace { IsWritable: true } ownerPlace
							|| Operand(ownedReplacement.Value) is not { } ownedSource || !ownedSource.Type.Equals(ownerPlace.Type)
							|| ownedReplacement.Place.Ordinal >= ownedReplacement.Value.Ordinal
							|| !IsOwned(body, ownerPlace.Type)
							|| !Equals((body.StorageShapes.GetValueOrDefault(ownerPlace.Type) as HirStructShape)?.Destructor, ownedReplacement.Destructor))
							return false;

						if (ownerPlace is HirFieldPlace child && body.DestructorOwner is { } destroying
							&& body.GetOperation(child.Receiver) is HirDereferencePlace parent
							&& parent.Type.Equals(destroying)
							&& body.GetOperation(parent.Reference) is HirLoad reference
							&& body.GetOperation(reference.Place) is HirLocalPlace receiverSlot && receiverSlot.Local == body.Receiver)
						{
							if (ownedReplacement.RuntimeSelected || ownedSource is not (HirStructValue or HirCall
								{ Selection: { Kind: CallableKind.Free, IsNative: false, IsDelegate: false, IsVariadic: false, Intrinsic: null, Receiver: null } })
								|| ownedReplacement.PreviousState != DestinationOwnershipState.WholeLive
								|| ownedReplacement.Cleanup != DestinationCleanupPlan.WholeLive
								|| child.Type.Equals(destroying)
								|| body.StorageShapes.GetValueOrDefault(child.Type) is not HirStructShape { Destructor: not null } childShape
								|| !childShape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
								return false;

							break;
						}

						if (ownerPlace is HirDereferencePlace)
						{
							// Only a fresh scalar-field resource replacement or a
							// constructor with scalar value arguments is admitted.
							// MIR independently proves the exact live backing.
							if (ownedReplacement.RuntimeSelected || ownedSource is not HirStructValue
								&& !(ownedSource is HirCall { Selection.Receiver.Source.Kind: HirReceiverKind.ConstructorDestination } constructor
									&& constructor.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value
										&& IsScalar(parameter.Type)))
								|| ownedReplacement.PreviousState != DestinationOwnershipState.WholeLive
								|| ownedReplacement.Cleanup != DestinationCleanupPlan.WholeLive
								|| body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is not HirStructShape { Destructor: not null } leaf
								|| !leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
								return false;

							break;
						}

						if (!MatchesOwnedSourcePlace(body, ownerPlace, ownedReplacement.RuntimeSelected)
							|| GetOwnedRoot(body, ownerPlace) is not { } root || Local(root) is not { IsParameter: false })
							return false;

						if (ownedSource is HirOwnedMove move
							&& !AreDisjointOwnedPlaces(body, ownerPlace, (HirPlace)body.GetOperation(move.Place)))
							return false;

						if (ownedSource is HirConditional conditionalSource
							&& new[] { conditionalSource.Then, conditionalSource.Else }.Any(arm => body.GetOperation(arm) is HirOwnedMove branchMove
								&& !AreDisjointOwnedPlaces(body, ownerPlace, (HirPlace)body.GetOperation(branchMove.Place))))
							return false;

						var tagged = body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is HirOptionShape or HirResultShape or HirUnionShape;
						if (ownerPlace is HirIndexPlace)
						{
							if (ownedReplacement.PreviousState != DestinationOwnershipState.Conditional
								|| ownedReplacement.Cleanup != (tagged ? DestinationCleanupPlan.TagAwareUnionCleanup : DestinationCleanupPlan.ConditionalProjectionAware)
								|| ownedReplacement.RuntimeSelected && ownedSource is not (HirStructValue or HirOptionValue or HirResultValue or HirUnionValue
								or HirCall { Selection: { IsNative: false, IsDelegate: false } }))
								return false;
						}
						else if (tagged)
						{
							if (ownedReplacement.Cleanup != (ownedReplacement.PreviousState == DestinationOwnershipState.Unavailable
								? DestinationCleanupPlan.None : DestinationCleanupPlan.TagAwareUnionCleanup))
								return false;
						}
						else if (body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is HirArrayShape)
						{
							if (ownedReplacement.PreviousState != DestinationOwnershipState.Conditional
								|| ownedReplacement.Cleanup != DestinationCleanupPlan.ConditionalProjectionAware)
								return false;
						}
						else if (ownedReplacement.PreviousState == DestinationOwnershipState.Conditional
							&& ownedReplacement.Cleanup == DestinationCleanupPlan.ConditionalProjectionAware
							&& (ownerPlace is HirLocalPlace && body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is HirStructShape { Destructor: not null }
								|| (ownerPlace is HirLocalPlace or HirFieldPlace)
								&& !OwnershipStructStatePlan.Create(body.Locals[root.Ordinal].Type, body.StorageShapes).IsEmpty))
						{
							// The selected drop recipe guards the actual root or field-state flag.
						}
						else if ((ownedReplacement.PreviousState, ownedReplacement.Cleanup) is not
							((DestinationOwnershipState.WholeLive, DestinationCleanupPlan.WholeLive)
							or (DestinationOwnershipState.Unavailable, DestinationCleanupPlan.None)
							or (DestinationOwnershipState.Partial, DestinationCleanupPlan.ProjectionAware)))
						{
							return false;
						}

						if (ownedReplacement.Cleanup == DestinationCleanupPlan.ProjectionAware
							&& body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is not (HirStructShape { Destructor: null } or HirArrayShape))
							return false;

						break;
					}

				case HirOwnedExternalStore externalStore:
					if (Use(externalStore.Place) is not HirPlace { IsWritable: true } externalPlace
						|| Operand(externalStore.Value) is not { } externalValue
						|| !externalPlace.Type.Equals(externalValue.Type) || !IsOwned(body, externalPlace.Type)
						|| externalStore.Place.Ordinal >= externalStore.Value.Ordinal)
						return false;

					break;

				case HirAssignment assignment:
					{
						if (Use(assignment.Place) is not HirPlace { IsWritable: true } destination || destination is HirUnionPayloadPlace
							|| IsOwned(body, destination.Type)
							|| Operand(assignment.Value) is not { } assigned
							|| !destination.Type.Equals(assigned.Type) || assignment.Value.Ordinal >= assignment.Place.Ordinal
							|| body.StorageShapes.GetValueOrDefault(destination.Type) is HirSliceShape)
							return false;

						if (assignment.RebindsReference)
						{
							var validDestination = destination is HirGlobalPlace or HirFieldPlace
								|| destination is HirLocalPlace slot && Local(slot.Local) is { IsParameter: false, IsMutable: true };
							if (!validDestination
								|| body.StorageShapes.GetValueOrDefault(destination.Type) is not HirReferenceShape
								|| assigned is not (HirBorrow or HirLocalReference or HirCall { Selection: { IsNative: false, IsDelegate: false } }))
								return false;
						}
						else if (body.StorageShapes.GetValueOrDefault(destination.Type) is HirReferenceShape)
						{
							return false;
						}

						break;
					}

				case HirTryStep step:
					{
						if (Operand(step.Call) is not HirCall resultCall || !ReferenceEquals(resultCall.Selection, step.Selection.Selection)
							|| resultCall.Origin != step.Selection.Origin
							|| step.Selection.Disposition == HirResultDisposition.Raw && (!step.ErrorDefers.IsEmpty || !step.Selection.ErrorCleanup.IsEmpty)
							|| body.StorageShapes.GetValueOrDefault(resultCall.Type) is not HirResultShape resultShape || resultShape != step.Selection.Shape)
							return false;

						// Checked Result payload transport has no nested partial
						// masks. Whole success and whole tagged error owners retain
						// the existing active-variant responsibility.
						if (IsOwned(body, resultShape.Type)
							&& (IsOwned(body, resultShape.Ok.Payload) && !IsWholeFallbackPayload(body, resultShape.Ok.Payload)
								|| !IsWholeErrorPayload(body, resultShape.Err.Payload)))
							return false;

						var consumed = step.Selection.Disposition == HirResultDisposition.Raw ? resultShape.Type : resultShape.Ok.Payload;
						if (step.Selection.Disposition == HirResultDisposition.CheckedDiscard)
						{
							if (step.Local is not null || step.Place is not null || step.Selection.Destination is not null)
								return false;
						}
						else
						{
							if (step.Selection.Disposition is not (HirResultDisposition.Raw or HirResultDisposition.CheckedValue)
								|| consumed.Equals(TypeSymbol.Void.Identity) || !consumed.Equals(step.Selection.Destination)
								|| (step.Local is null) == (step.Place is null))
								return false;

							if (step.Local is { } destinationId && (Local(destinationId) is not { IsParameter: false } success || !success.Type.Equals(consumed)))
								return false;

							if (step.Place is { } destinationPlace)
							{
								if (Use(destinationPlace) is not HirPlace { IsWritable: true } target
									|| !target.Type.Equals(consumed) || destinationPlace.Ordinal <= step.Call.Ordinal)
									return false;

								if (step.Selection.Disposition == HirResultDisposition.CheckedValue && IsOwned(body, consumed)
									&& (target is not HirLocalPlace direct || Local(direct.Local) is not { IsParameter: false }))
									return false;
							}
						}

						break;
					}

				case HirTry attempt:
					{
						if (!ReferenceEquals(attempt.ControlScope.Revision, body.Revision) || attempt.ControlScope.Ordinal < 0
							|| !regionIds.Add(attempt.ControlScope) || !CheckRegion(attempt.Body, index))
							return false;

						var errors = new List<TypeIdentity>();
						var registered = new List<HirDefer>();
						for (var ordinal = 0; ordinal < attempt.Body.Statements.Length; ordinal++)
						{
							var statement = body.GetOperation(attempt.Body.Statements[ordinal]);
							if (statement is HirDefer defer && defer.Scope == attempt.Body.Id)
								registered.Add(defer);

							if (statement is not HirTryStep step)
								continue;

							var expected = step.Selection.Disposition == HirResultDisposition.Raw ? Array.Empty<HirDefer>()
								: registered.AsEnumerable().Reverse().ToArray();
							if (step.Selection.StatementOrdinal != ordinal
								|| !step.ErrorDefers.SequenceEqual(expected.Select(defer => defer.Id))
								|| !step.Selection.ErrorCleanup.SequenceEqual(expected.Select(defer => defer.Action.Origin)))
								return false;

							if (step.Selection.Disposition != HirResultDisposition.Raw && !errors.Contains(step.Selection.Shape.Err.Payload)
								&& !expected.Any(defer => HirControlCompletion.CannotCompleteCleanup(defer.Action, body.Operations)))
								errors.Add(step.Selection.Shape.Err.Payload);
						}

						if (!errors.SequenceEqual(attempt.ErrorAlternatives))
							return false;

						var covered = new HashSet<TypeIdentity>();
						var whole = new HashSet<TypeIdentity>();
						var variants = new HashSet<(TypeIdentity, int)>();
						var bare = false;
						foreach (var handler in attempt.Catches)
						{
							var pattern = handler.Pattern;
							var incoming = handler.Binding is { } bound && Local(bound) is { } boundLocal && IsOwned(body, boundLocal.Type)
								? ImmutableArray.Create(bound) : ImmutableArray<HirLocalId>.Empty;
							if (bare || !CheckRegion(handler.Body, index, incoming) || pattern.Origin.FilePath != attempt.Origin.FilePath
								|| pattern.Origin.DefaultParameter is not null || (pattern.Binding is null) != (handler.Binding is null))
								return false;

							if (pattern.Error is not { } error)
							{
								if (pattern.VariantOrdinal is not null || handler.Binding is not null)
									return false;

								bare = true;
								continue;
							}

							if (!errors.Contains(error) || whole.Contains(error))
								return false;

							covered.Add(error);
							if (pattern.VariantOrdinal is { } variant)
							{
								if (handler.Binding is not null || body.StorageShapes.GetValueOrDefault(error) is not HirEnumShape enumeration
									|| variant < 0 || variant >= enumeration.Values.Length || !variants.Add((error, variant)))
									return false;
							}
							else
							{
								whole.Add(error);
							}

							if (handler.Binding is { } binding && (Local(binding) is not { IsParameter: false, IsMutable: false } localBinding
								|| !localBinding.Type.Equals(error) || localBinding.Origin != pattern.Origin))
								return false;
						}

						// An owning error must reach a whole-type or bare handler.
						// With no binding the staged temporary is consumed at dispatch.
						if (errors.Any(error => IsOwned(body, error) && !bare && !whole.Contains(error))
							|| !bare && errors.Any(error => !covered.Contains(error))
							|| attempt.Finally is { } cleanup && !CheckRegion(cleanup, index))
							return false;

						break;
					}

				case HirDefer defer:
					if (!ReferenceEquals(defer.Scope.Revision, body.Revision) || defer.Scope.Ordinal < 0
						|| defer.Captures.Distinct().Count() != defer.Captures.Length
						|| defer.Captures.Any(capture => Local(capture) is not { IsParameter: false, IsMutable: false } local
							|| !(IsScalar(local.Type) || local.Type.Equals(TypeSymbol.String.Identity) || IsOwned(body, local.Type)))
						|| !ValidDeferOwners(defer)
						|| !CheckRegion(defer.Action, index, defer.OwnerCaptures.Select(capture => capture.Destination).ToImmutableArray()))
						return false;

					break;

				case HirBlock block:
					if (block.IsUnsafe && block.IsBreakTarget || !CheckRegion(block.Body, index))
						return false;

					if (block.StreamInterpolationSegmentCount is { } count
						&& (block.IsUnsafe || block.IsBreakTarget || count != block.Body.Statements.Length
							|| !block.Body.OwnedCleanup.IsEmpty || !block.Body.Statements.All(IsStreamSegment)))
						return false;

					break;

				case HirIf branch:
					{
						var patternOwners = branch.PatternBinding is { } ownerBinding && Local(ownerBinding) is { } ownerLocal
							&& IsOwned(body, ownerLocal.Type) ? ImmutableArray.Create(ownerBinding) : default;
						if (Operand(branch.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
							|| !CheckRegion(branch.Then, index, patternOwners) || branch.Else is { } otherwise && !CheckRegion(otherwise, index))
							return false;

						if (branch.PatternBinding is { } matchedBinding)
						{
							if (condition is not HirVariantTest match || body.GetOperation(match.Operand) is not HirValue matchSubject
								|| GetTaggedVariant(body, match.Union, match.VariantOrdinal) is not { } matchPayload
								|| matchPayload.Equals(TypeSymbol.Void.Identity)
								|| Local(matchedBinding) is not { IsParameter: false, IsMutable: true } matchedLocal
								|| matchedLocal.Origin != match.Origin
								|| !MatchesPatternBinding(body, matchSubject.Type, match.Union, matchPayload, matchedLocal.Type))
								return false;
						}

						break;
					}

				case HirSwitch dispatch:
					{
						if (Operand(dispatch.Subject) is not { } switchSubject || !MatchesPatternSubject(body, switchSubject.Type, dispatch.SubjectType)
							|| !ReferenceEquals(dispatch.Exit.Revision, body.Revision) || dispatch.Exit.Ordinal < 0 || !regionIds.Add(dispatch.Exit))
							return false;

						var enumeration = body.StorageShapes.GetValueOrDefault(dispatch.SubjectType) as HirEnumShape;
						if (enumeration is null && body.StorageShapes.GetValueOrDefault(dispatch.SubjectType) is not (HirUnionShape or HirOptionShape or HirResultShape))
							return false;

						if (dispatch.TrapUnmatched != (enumeration is not null && dispatch.Arms.All(arm => arm.VariantOrdinal is not null)))
							return false;

						var last = dispatch.Subject.Ordinal;
						foreach (var arm in dispatch.Arms)
						{
							var armOwners = arm.Binding is { } armBinding && Local(armBinding) is { } armLocal
								&& IsOwned(body, armLocal.Type) ? ImmutableArray.Create(armBinding) : default;
							if (arm.Origin != arm.Body.Origin || !CheckRegion(arm.Body, index, armOwners)
								|| arm.Body.Statements.Any(statement => statement.Ordinal <= last))
								return false;

							if (!arm.Body.Statements.IsEmpty)
								last = arm.Body.Statements[^1].Ordinal;

							if (arm.VariantOrdinal is not { } ordinal)
							{
								if (arm.Binding is not null)
									return false;

								continue;
							}

							if (enumeration is not null)
							{
								if (ordinal < 0 || ordinal >= enumeration.Values.Length || arm.Binding is not null)
									return false;

								continue;
							}

							var casePayload = GetTaggedVariant(body, dispatch.SubjectType, ordinal);
							if (casePayload is null || arm.Binding is { } binding && (casePayload.Equals(TypeSymbol.Void.Identity)
								|| Local(binding) is not { IsParameter: false, IsMutable: false } localBinding
								|| body.StorageShapes.GetValueOrDefault(dispatch.SubjectType) is HirOptionShape { IsNpo: true } && switchSubject.Type.Equals(dispatch.SubjectType)
								|| !MatchesPatternBinding(body, switchSubject.Type, dispatch.SubjectType, casePayload, localBinding.Type) || localBinding.Origin != arm.Origin))
								return false;
						}

						break;
					}

				case HirWhile loop:
					if (Operand(loop.Condition) is not { } test || !test.Type.Equals(TypeSymbol.Bool.Identity)
						|| !CheckRegion(loop.Body, index))
						return false;

					break;

				case HirFor loop:
					if (!ReferenceEquals(loop.InitializerScope.Revision, body.Revision) || loop.InitializerScope.Ordinal < 0
						|| !regionIds.Add(loop.InitializerScope) || Use(loop.Initializer) is not (HirDeclaration or HirHeapDeclaration) || Operand(loop.Condition) is not { } forTest
						|| !forTest.Type.Equals(TypeSymbol.Bool.Identity) || !CheckRegion(loop.Body, index)
						|| !IsLoopIncrement(Use(loop.Increment)) || loop.Initializer.Ordinal >= loop.Condition.Ordinal
						|| loop.Condition.Ordinal >= loop.Increment.Ordinal
						|| loop.Body.Statements.Any(statement => statement.Ordinal <= loop.Condition.Ordinal || statement.Ordinal >= loop.Increment.Ordinal))
						return false;

					break;

				case HirForeach loop:
					{
						var selection = loop.Selection;
						if (!ReferenceEquals(loop.LoopScope.Revision, body.Revision) || loop.LoopScope.Ordinal < 0
							|| !regionIds.Add(loop.LoopScope)
							|| selection.Origin is not HirGeneratedOrigin
							{
								Purpose: HirGeneratedPurpose.ForeachLowering,
								Role: HirGeneratedRole.LoopControl
							}
							|| selection.Origin != loop.Origin
							|| Use(loop.Collection) is not { } collectionOperand
							|| !MatchesForeachCollectionOperand(body, loop, collectionOperand)
							|| !MatchesForeachCollection(body, selection.Collection, selection) || !MatchesForeachItem(body, selection)
							|| !MatchesForeachIterator(body, loop)
							|| Local(loop.Item) is not { IsParameter: false } item
							|| !item.Type.Equals(selection.Binding) || item.Origin != loop.Origin
							|| item.IsMutable != (selection.BindingKind is ForEachVariableKind.Var or ForEachVariableKind.RefVar)
							|| !CheckRegion(loop.Body, index) || loop.Body.Statements.Any(statement => statement.Ordinal <= loop.Collection.Ordinal))
						{
							return false;
						}

						break;
					}

				case HirJump jump when ReferenceEquals(jump.Target.Revision, body.Revision) && jump.Target.Ordinal >= 0:
					break;

				case HirHeapDeclaration allocation:
					{
						if (Local(allocation.Local) is not { IsHeapAllocated: true, IsParameter: false } heapOwner
							|| heapOwner.Origin != allocation.Origin || Operand(allocation.Operand) is not { } operand)
							return false;

						if (allocation.Kind == HirHeapKind.Object)
						{
							var formedObject = operand is HirStructValue structureValue && structureValue.Type.Equals(heapOwner.Type)
								|| operand is HirCall constructor && constructor.Type.Equals(heapOwner.Type)
									&& constructor.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination
									&& constructor.Selection.Signature.ReturnType.Equals(heapOwner.Type)
									&& constructor.ReceiverPlace is { } constructionPlace
									&& body.GetOperation(constructionPlace) is HirConstructionPlace construction
									&& construction.Type.Equals(heapOwner.Type);
							if (!heapOwner.Type.Equals(allocation.AllocatedType) || !formedObject
								|| body.StorageShapes.GetValueOrDefault(heapOwner.Type) is not HirStructShape heapStructure
								|| !heapStructure.SupportsHeapFormation(body.StorageShapes))
								return false;
						}
						else if (allocation.Kind != HirHeapKind.Array || !operand.Type.Equals(TypeSymbol.Int.Identity)
							|| body.StorageShapes.GetValueOrDefault(heapOwner.Type) is not HirSliceShape slice
							|| !slice.Element.Equals(allocation.AllocatedType)
							|| !HirDefaultRecipe.FormsWithoutActiveResources(allocation.AllocatedType, body.StorageShapes))
							return false;

						break;
					}

				case HirDeclaration declaration:
					{
						var local = Local(declaration.Local);
						if (local is null || local.IsParameter || local.IsHeapAllocated)
							return false;

						if (IsOwned(body, local.Type) && declaration.Initializer is null
							&& !AllowsUninitializedOwnedLocal(body, local))
							return false;

						if (body.StorageShapes.GetValueOrDefault(local.Type) is HirFormatterShape)
						{
							if (declaration.Initializer is not null)
								return false;

							break;
						}

						if (declaration.Initializer is { } initializer)
						{
							if (Operand(initializer) is not { } initialValue || !local.Type.Equals(initialValue.Type)
								|| body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape
									&& initialValue is not (HirBorrow or HirLocalReference or HirReferenceQualification or HirOptionPayload
										or HirCall { Selection: { IsNative: false, IsDelegate: false } })
									&& !IsLocalReferenceFieldRead(initialValue))
								return false;
						}
						else if (!local.IsMutable && !local.AllowsProjectionWrite || local.Type.Equals(TypeSymbol.String.Identity)
							|| body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape or HirDelegateShape)
						{
							return false;
						}

						break;
					}

				case HirReturn ret:
					if (ret.TransferredBackings.IsDefault)
						return false;

					if (ret.Value is { } returned)
					{
						if (Operand(returned) is not { } returnedValue)
						{
							return false;
						}

						var exactShape = ret.HasExactBackingSelection || !ret.TransferredBackings.IsEmpty
							|| body.StorageShapes.GetValueOrDefault(returnedValue.Type) is HirOptionShape { IsNpo: true };
						var inferenceException = inferBackingTransfers && ret.HasExactBackingSelection && ret.TransferredBackings.IsEmpty
							&& IsBackingInferenceStorage(body, returnedValue.Type);
						if (!returnedValue.Type.Equals(body.Signature.ReturnType)
							|| exactShape && !inferenceException && !MatchesBackingReturn(body, returnedValue, ret.TransferredBackings)
							|| !ret.HasExactBackingSelection && ret.TransferredBackings.IsEmpty
								&& body.StorageShapes.GetValueOrDefault(returnedValue.Type) is HirReferenceShape
								&& !MatchesReferenceReturn(body, returnedValue))
						{
							return false;
						}
					}
					else if (ret.HasExactBackingSelection || !ret.TransferredBackings.IsEmpty || !body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
					{
						return false;
					}

					break;

				case HirFormatterWrite write:
					{
						if (Local(write.Receiver) is not { } receiver || !IsFormatterStorage(body, receiver.Type)
							|| write.Origin is not HirGeneratedOrigin
							{
								Purpose: HirGeneratedPurpose.FormattingLowering,
								Role: HirGeneratedRole.FormattingOperation
							}
							|| write.Segments.IsDefaultOrEmpty)
							return false;

						var previous = -1;
						foreach (var segment in write.Segments)
						{
							if (segment is HirFormatterText { Text: not null })
								continue;

							if (segment is not HirFormatterValue formattedValue || formattedValue.Value.Ordinal <= previous
								|| Operand(formattedValue.Value) is not { } operand || !operand.Type.Equals(formattedValue.Selection.Type)
								|| !IsValidFormatting(body, formattedValue.Selection))
								return false;

							previous = formattedValue.Value.Ordinal;
						}

						break;
					}

				case HirConsoleFormat formatting:
					if (formatting.Context is not (FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine)
						|| formatting.Origin is not HirGeneratedOrigin
						{
							Purpose: HirGeneratedPurpose.FormattingLowering,
							Role: HirGeneratedRole.FormattingOperation
						}
						|| Operand(formatting.Value) is not { } formatted || !formatted.Type.Equals(formatting.Selection.Type)
						|| !IsValidFormatting(body, formatting.Selection))
						return false;

					break;

				case HirDiscard discard:
					if (Operand(discard.Value) is not { } discardedValue
						|| !IsDiscardableResult(body, discardedValue) && !IsFreshResourceDiscard(body, discardedValue))
						return false;

					break;

				case HirExpressionStatement statement:
					{
						var discarded = Operand(statement.Value);
						if (statement.Id == body.Delegation && (discarded is not HirCall initializer
							|| initializer.Selection.Receiver?.Source.Kind != HirReceiverKind.DelegatingDestination))
							return false;

						if (discarded is not (HirMutation or HirInlineAsm)
							&& !(discarded is HirCall callValue && IsDiscardableResult(body, callValue))
							&& !(discarded is HirOptionalChain chainValue && IsDiscardableResult(body, chainValue)))
							return false;

						break;
					}

				default:
					return false;
			}
		}

		trace?.BeginSchedule();
		if (!CheckRegion(body.Root, body.Operations.Length) || uses.Any(count => count != 1) || !Enumerable.Range(0, regionIds.Count).All(index => regionIds.Contains(new HirRegionId(body.Revision, index))))
			return false;

		trace?.BeginScope();
		return VerifyLexicalScope(body) && VerifyForwardingBody(body);

		/// <summary>
		/// Resolves a local identity within this frozen body. Both operation
		/// and region verification must reject foreign or out-of-range IDs.
		/// </summary>
		HirLocal? Local(HirLocalId id)
		{
			if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= body.Locals.Length)
				return null;

			return body.Locals[id.Ordinal];
		}

		/// <summary>
		/// Inspect the already verified load and field operands without
		/// counting their evaluation edges again. Their own operation
		/// cases have checked the identities, types and capabilities.
		/// </summary>
		bool IsLocalReferenceFieldRead(HirValue value)
		{
			return value is HirLoad load && body.GetOperation(load.Place) is HirFieldPlace field
				&& body.GetOperation(field.Receiver) is HirLocalPlace;
		}

		bool IsStreamSegment(HirOperationId id)
		{
			return body.GetOperation(id) switch
			{
				HirExpressionStatement statement => body.GetOperation(statement.Value) is HirCall,
				HirConsoleFormat or HirFormatterWrite => true,
				_ => false
			};
		}

		bool IsLoopIncrement(HirOperation? operation)
		{
			return operation is HirAssignment or HirCompoundAssignment or HirOwnedReplace or HirUnionStore or HirDiscard
				|| operation is HirExpressionStatement statement && body.GetOperation(statement.Value) is HirMutation or HirCall;
		}

		/// <summary>
		/// Checks distinct invocation storage for the currently admitted
		/// whole-owner transport. Direct arrays retain their logical slot
		/// state, and tagged owners retain their selected discriminator.
		/// </summary>
		bool ValidDeferOwners(HirDefer defer)
		{
			if (defer.OwnerCaptures.IsDefault || defer.OwnerCaptures.Any(capture => capture is null)
				|| defer.OwnerCaptures.Select(capture => capture.Source).Distinct().Count() != defer.OwnerCaptures.Length
				|| defer.OwnerCaptures.Select(capture => capture.Destination).Distinct().Count() != defer.OwnerCaptures.Length)
				return false;

			if (!defer.OwnerCaptures.IsEmpty && !defer.OwnerCaptures.Select(capture => capture.Source)
				.SequenceEqual(defer.Captures.Where(capture => IsOwned(body, Local(capture)!.Type))))
				return false;

			return defer.OwnerCaptures.All(capture => defer.Captures.Contains(capture.Source)
				&& !defer.Captures.Contains(capture.Destination)
				&& Local(capture.Source) is { IsHeapAllocated: false } source
				&& Local(capture.Destination) is { IsParameter: false, IsMutable: false, IsHeapAllocated: false } destination
				&& destination.Type.Equals(source.Type)
				&& HirDeferOwnerCapture.SupportsTransport(source.Type, body.StorageShapes));
		}

		bool CheckRegion(HirRegion region, int owner, ImmutableArray<HirLocalId> incomingOwners = default)
		{
			if (!ReferenceEquals(region.Id.Revision, body.Revision) || region.Id.Ordinal < 0 || !regionIds.Add(region.Id)
				|| !PrimaryOriginIsValid(body, region.Origin) || region.Origin.DefaultParameter is not null)
				return false;

			var previous = -1;
			var preceding = new List<HirOperationId>();
			foreach (var statement in region.Statements)
			{
				if (!ReferenceEquals(statement.Revision, body.Revision) || statement.Ordinal <= previous
					|| statement.Ordinal >= owner || body.Operations[statement.Ordinal] is HirValue or HirPlace)
					return false;

				if (body.GetOperation(statement) is HirDefer registration
					&& ((!registration.IsTargeted || registration.Captures.Any(capture => Local(capture) is not { } captured
						|| !IsScalar(captured.Type) && !registration.OwnerCaptures.Any(transfer => transfer.Source == capture))) && registration.Scope != region.Id
						|| registration.Captures.Length > preceding.Count
						|| !preceding.TakeLast(registration.Captures.Length).Select(body.GetOperation)
							.OfType<HirDeclaration>().Where(declaration => declaration.Initializer is { } value
								&& (!IsOwned(body, body.Locals[declaration.Local.Ordinal].Type) || body.GetOperation(value) is HirOwnedMove))
							.Select(declaration => declaration.Local).SequenceEqual(registration.Captures)))
					return false;

				uses[statement.Ordinal]++;
				previous = statement.Ordinal;
				preceding.Add(statement);
			}

			var cleanup = region.Statements.Select(body.GetOperation).Select(operation => operation switch
			{
				HirDeclaration declaration => declaration.Local,
				HirHeapDeclaration allocation => allocation.Local,
				HirTryStep step => step.Local,
				_ => null
			}).OfType<HirLocalId>().Where(local => body.Locals[local.Ordinal].IsHeapAllocated
				|| IsOwned(body, body.Locals[local.Ordinal].Type)).Reverse();

			if (region.Id == body.Root.Id)
				cleanup = cleanup.Concat(body.Locals.Where(local => local.IsParameter && IsOwned(body, local.Type)
					&& !local.Type.Equals(TypeSymbol.String.Identity)).Reverse().Select(local => local.Id));

			if (!incomingOwners.IsDefault)
				cleanup = cleanup.Concat(incomingOwners.Reverse());

			return region.OwnedCleanup.SequenceEqual(cleanup);
		}
	}

	/// <summary>
	/// Validates the finite, acyclic logical storage table before any
	/// operation can use it as a type or projection contract.
	/// </summary>
	private static bool VerifyStorageShapes(HirBody body)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return body.StorageShapes.Keys.All(type => !IsScalar(type) && !type.Equals(TypeSymbol.String.Identity) && Visit(type));

		bool HasOwner(TypeIdentity type)
		{
			var pending = new Stack<TypeIdentity>();
			var seen = new HashSet<TypeIdentity>();
			pending.Push(type);
			while (pending.TryPop(out var candidate))
			{
				if (!seen.Add(candidate))
					continue;

				if (body.Locals.Any(local => local.Type.Equals(candidate)
						|| local.IsParameter && body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape reference
							&& reference.Referent.Equals(candidate)) || body.Signature.ReturnType.Equals(candidate)
					|| body.Operations.OfType<HirValue>().Any(value => value.Type.Equals(candidate)))
					return true;

				foreach (var shape in body.StorageShapes.Values)
				{
					if (shape is HirStructShape structure && structure.Fields.Any(field => field.Type.Equals(candidate))
						|| shape is HirArrayShape array && array.Element.Equals(candidate)
						|| shape is HirOptionShape option && option.Payload.Equals(candidate)
						|| shape is HirResultShape result && (result.Ok.Payload.Equals(candidate) || result.Err.Payload.Equals(candidate))
						|| shape is HirUnionShape union && union.Variants.Any(variant => variant.Type.Equals(candidate)))
						pending.Push(shape.Type);
				}
			}

			return false;
		}

		bool DelegateValue(TypeIdentity value, HirDelegateShape callable)
		{
			return callable.NativeAbi is not null ? IsScalar(value)
				: HirCopyableCallValue.Supports(value, body.StorageShapes) && Visit(value);
		}

		bool Visit(TypeIdentity type)
		{
			if (IsScalar(type) || type.Equals(TypeSymbol.String.Identity) || verified.Contains(type))
				return true;

			if (body.StorageShapes.GetValueOrDefault(type) is HirRawPointerShape && active.Contains(type))
				return true;

			if (type.IsDependent || !active.Add(type) || !body.StorageShapes.TryGetValue(type, out var shape) || !shape.Type.Equals(type))
				return false;

			var valid = shape switch
			{
				HirStructShape structure => (type.IsNominalDeclaration || type.ConstructedArity > 0)
					&& (structure.Destructor is null || !structure.Destructor.IsDependent
						&& ReferenceEquals(structure.Destructor.Universe, body.Signature.Callable.Universe)
						&& (structure.Destructor.Equals(body.Signature.Callable)
							? Equals(body.DestructorOwner, type)
							: !Equals(body.DestructorOwner, type) && HasOwner(type)))
					&& structure.Fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == structure.Fields.Length
					&& structure.Fields.All(field => Visit(field.Type)),
				HirArrayShape array => array.Extent > 0 && type.MatchesArray(array.Element, array.Extent)
					&& body.StorageShapes.GetValueOrDefault(array.Element) is not HirReferenceShape && Visit(array.Element),
				HirSliceShape slice => type.MatchesSlice(slice.Element)
					&& (IsScalar(slice.Element) || slice.Element.Equals(TypeSymbol.String.Identity)
						|| body.StorageShapes.GetValueOrDefault(slice.Element) is HirEnumShape && Visit(slice.Element)),
				HirRawPointerShape pointer => type.MatchesRawPointer(pointer.Element)
					&& (pointer.Element.Equals(TypeSymbol.Void.Identity) || IsScalar(pointer.Element)
						|| body.StorageShapes.GetValueOrDefault(pointer.Element) is (HirArrayShape or HirStructShape)
							&& (active.Contains(pointer.Element) || Visit(pointer.Element))),
				HirOptionShape option => type.MatchesSingleTypeArgument(option.Payload)
					&& option.IsNpo == (body.StorageShapes.GetValueOrDefault(option.Payload) is HirReferenceShape) && Visit(option.Payload)
					&& option.SomeOrdinal is 0 or 1 && option.NoneOrdinal == 1 - option.SomeOrdinal,
				HirUnionShape union => (type.IsNominalDeclaration || type.ConstructedArity > 0)
					&& !union.Variants.IsDefaultOrEmpty && union.Variants.Select(variant => variant.Name).Distinct(StringComparer.Ordinal).Count() == union.Variants.Length
					&& union.Variants.All(variant => variant.Type.Equals(TypeSymbol.Void.Identity)
						|| (IsScalar(variant.Type) || variant.Type.Equals(TypeSymbol.String.Identity)
							|| body.StorageShapes.GetValueOrDefault(variant.Type) is HirStructShape
							or HirArrayShape or HirEnumShape or HirOptionShape or HirResultShape or HirUnionShape or HirRawPointerShape) && Visit(variant.Type)),
				HirRawUnionShape rawUnion => type.IsNominalDeclaration && !rawUnion.Fields.IsDefaultOrEmpty
					&& rawUnion.Fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() == rawUnion.Fields.Length
					&& rawUnion.Fields.All(field => Visit(field.Type) && IsNativeObjectStorage(body, field.Type)),
				HirEnumShape enumeration => type.IsNominalDeclaration && IsValidEnumStorage(enumeration),
				HirResultShape result => (type.IsNominalDeclaration || type.ConstructedArity > 0)
					&& result.Ok.Ordinal is 0 or 1 && result.Err.Ordinal == 1 - result.Ok.Ordinal
					&& body.StorageShapes.GetValueOrDefault(result.Ok.Payload) is not HirReferenceShape
					&& body.StorageShapes.GetValueOrDefault(result.Err.Payload) is not HirReferenceShape
					&& (result.Ok.Payload.Equals(TypeSymbol.Void.Identity) || Visit(result.Ok.Payload)) && Visit(result.Err.Payload),
				HirDelegateShape callable => (type.IsNominalDeclaration || type.ConstructedArity > 0)
					&& (callable.ReturnType.Equals(TypeSymbol.Void.Identity) || DelegateValue(callable.ReturnType, callable))
					&& callable.Parameters.All(parameter => DelegateValue(parameter, callable))
					&& (callable.NativeAbi is null || callable.NativeAbi.MatchesNativeSourceSignature(callable.ReturnType, callable.Parameters)),
				HirFormatterShape => type.IsNominalDeclaration && ReferenceEquals(type.Universe, body.Signature.Callable.Universe),
				HirReferenceShape reference => type.MatchesReference(reference.Referent, reference.IsMutable)
					&& body.StorageShapes.GetValueOrDefault(reference.Referent) is not HirReferenceShape
					&& (IsScalar(reference.Referent) || reference.Referent.Equals(TypeSymbol.String.Identity)
						|| body.StorageShapes.ContainsKey(reference.Referent)),
				_ => false
			};

			active.Remove(type);
			if (valid)
				verified.Add(type);

			return valid;
		}
	}

	/// <summary>
	/// Checks the imported object contract without resolving a native
	/// name or treating source read-only access as immutable external storage.
	/// </summary>
	private static bool IsValidGlobalLinkage(HirBody body, HirGlobalStorage storage)
	{
		if (!storage.IsForeign)
			return storage.ForeignLinkage is null;

		return IsNativeObjectStorage(body, storage.Type)
			&& storage.ForeignLinkage is { } linkage
			&& !string.IsNullOrWhiteSpace(linkage.Library) && !string.IsNullOrWhiteSpace(linkage.Symbol)
			&& linkage.CallingConvention is "C" or "system"
			&& linkage.IsByteBoolean == storage.Type.Equals(TypeSymbol.Bool.Identity);
	}

	/// <summary>
	/// Checks the admitted native object shapes using frozen declaration facts.
	/// Raw unions use overlapping native-compatible field storage.
	/// </summary>
	private static bool IsNativeObjectStorage(HirBody body, TypeIdentity type)
	{
		if (IsScalar(type))
			return true;

		return body.StorageShapes.GetValueOrDefault(type) switch
		{
			HirRawPointerShape or HirDelegateShape { NativeAbi: not null } or HirEnumShape { HasExplicitStorageType: true } => true,
			HirArrayShape array => IsNativeObjectStorage(body, array.Element),
			HirRawUnionShape union => union.Fields.All(field => IsNativeObjectStorage(body, field.Type)),
			HirStructShape { IsSequentialLayout: true, Destructor: null } structure => structure.Fields.All(field => IsNativeObjectStorage(body, field.Type)),
			_ => false
		};
	}

	/// <summary>
	/// A discarded owner must be an actual direct callable temporary, not an
	/// arbitrary owner read.
	/// </summary>
	private static bool IsDiscardableResult(HirBody body, HirValue value)
	{
		if (value is HirOptionalChain)
			return true;

		var type = value.Type;
		if (IsOwned(body, type))
			return value is HirCall { Selection: { IsNative: false, IsDelegate: false } };

		return type.Equals(TypeSymbol.String.Identity) || type.Equals(TypeSymbol.Void.Identity)
			|| HirCopyableCallValue.SupportsOrdinaryStorage(type, body.StorageShapes) || IsReferenceReturnStorage(body, type);
	}

	/// <summary>
	/// Explicit discard can consume a fresh whole resource without
	/// reading or moving from an existing place. Its scalar fields carry
	/// no independent ownership or reference provenance.
	/// </summary>
	private static bool IsFreshResourceDiscard(HirBody body, HirValue value)
	{
		return value is HirStructValue
			&& body.StorageShapes.GetValueOrDefault(value.Type) is HirStructShape { Destructor: not null } shape
			&& shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	/// <summary>
	/// A bare typed aggregate may permit projection writes without whole-binding reassignment.
	/// </summary>
	private static bool IsProjectionWritable(HirBody body, HirPlace receiver)
	{
		return receiver.IsWritable || receiver is HirLocalPlace local && body.Locals[local.Local.Ordinal].AllowsProjectionWrite;
	}

	/// <summary>
	/// A formatter receiver is a sink local or a reference to that sink,
	/// not an ordinary materializable value or place.
	/// </summary>
	private static bool IsFormatterStorage(HirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirFormatterShape
			|| body.StorageShapes.GetValueOrDefault(type) is HirReferenceShape reference
				&& body.StorageShapes.GetValueOrDefault(reference.Referent) is HirFormatterShape;
	}

	/// <summary>
	/// Checks recursive formatting against the same logical storage contracts
	/// used by construction and projection. No conformance lookup is allowed.
	/// </summary>
	private static bool IsValidFormatting(HirBody body, HirFormattingPlan plan)
	{
		return plan switch
		{
			HirPrimitiveFormatting primitive => IsScalar(primitive.Type),
			HirStringFormatting text => text.Type.Equals(TypeSymbol.String.Identity),
			HirMemberFormatting member => IsValidMemberFormatting(body, member),
			HirOptionFormatting option => body.StorageShapes.GetValueOrDefault(option.Type) is HirOptionShape shape
				&& option.SomeOrdinal == shape.SomeOrdinal && option.NoneOrdinal == shape.NoneOrdinal
				&& option.Payload.Type.Equals(shape.Payload) && option.Open == "Some(" && option.Close == ")" && option.NoneText == "None"
				&& IsValidFormatting(body, option.Payload),
			HirResultFormatting result => body.StorageShapes.GetValueOrDefault(result.Type) is HirResultShape shape
				&& result.OkOrdinal == shape.Ok.Ordinal && result.ErrOrdinal == shape.Err.Ordinal
				&& result.Success.Type.Equals(shape.Ok.Payload) && result.Error.Type.Equals(shape.Err.Payload)
				&& result.Open == "Ok(" && result.AlternateOpen == "Err(" && result.Close == ")"
				&& IsValidFormatting(body, result.Success) && IsValidFormatting(body, result.Error),
			_ => false
		};
	}

	/// <summary>
	/// Checks the frozen member's actual receiver, result and implicit sink
	/// signature. The selection is already bound; no conformance lookup occurs.
	/// </summary>
	private static bool IsValidMemberFormatting(HirBody body, HirMemberFormatting member)
	{
		var signature = member.Target;
		if (signature.Callable.IsDependent || !ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe)
			|| signature.Parameters.IsEmpty || signature.Parameters.Any(parameter => parameter.Default is not null)
			|| !IsStorage(body, member.Type))
			return false;

		var receiver = signature.Parameters[0];
		if (receiver.PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
			|| !receiver.Type.MatchesReference(member.Type, receiver.PassingMode == HirPassingMode.MutableReference))
			return false;

		if (member.Kind == FormattingOperationKind.IStringable)
			return member.Formatter is null && signature.Parameters.Length == 1 && signature.ReturnType.Equals(TypeSymbol.String.Identity);

		return member.Kind == FormattingOperationKind.IFormattable && signature.Parameters.Length == 2
			&& signature.ReturnType.Equals(TypeSymbol.Void.Identity) && member.Formatter is { IsNominalDeclaration: true } formatter
			&& ReferenceEquals(formatter.Universe, body.Signature.Callable.Universe)
			&& body.StorageShapes.GetValueOrDefault(formatter) is HirFormatterShape
			&& signature.Parameters[1] is { PassingMode: HirPassingMode.MutableReference } sink
			&& sink.Type.MatchesReference(formatter, true);
	}

	/// <summary>
	/// Validates the declared storage domain. The ulong high half is stored
	/// as an exact signed 64-bit bit carrier, not a negative enum constant.
	/// </summary>
	internal static bool IsValidEnumStorage(HirEnumShape enumeration)
	{
		if (enumeration.Values.IsEmpty || enumeration.IsFlags && ScalarPrimitiveFacts.IsSignedInteger(enumeration.Storage))
			return false;

		return enumeration.Storage.Primitive switch
		{
			PrimitiveKind.SByte => enumeration.Values.All(value => value is >= sbyte.MinValue and <= sbyte.MaxValue),
			PrimitiveKind.Short => enumeration.Values.All(value => value is >= short.MinValue and <= short.MaxValue),
			PrimitiveKind.Int => enumeration.Values.All(value => value is >= int.MinValue and <= int.MaxValue),
			PrimitiveKind.Byte or PrimitiveKind.Char => enumeration.Values.All(value => value is >= 0 and <= byte.MaxValue),
			PrimitiveKind.UShort => enumeration.Values.All(value => value is >= 0 and <= ushort.MaxValue),
			PrimitiveKind.UInt => enumeration.Values.All(value => value is >= 0 and <= uint.MaxValue),
			PrimitiveKind.Long or PrimitiveKind.ULong => true,
			_ => false
		};
	}

	/// <summary>
	/// Validates nominal enum conversions, the canonical checked result and
	/// the exact declared complement mask without looking up a variant name.
	/// </summary>
	private static bool IsValidEnumUnary(HirBody body, HirEnumUnary unary)
	{
		if (body.StorageShapes.GetValueOrDefault(unary.Enum) is not HirEnumShape enumeration)
			return false;

		if (unary.Kind == EnumUnaryKind.FlagsComplement)
		{
			return enumeration.IsFlags && unary.Type.Equals(unary.Enum) && unary.SourceType.Equals(unary.Enum)
				&& unary.Mask == enumeration.Values.Aggregate(0L, (bits, value) => bits | value);
		}

		if (unary.Mask != 0)
			return false;

		return unary.Kind switch
		{
			EnumUnaryKind.EnumToInteger => unary.SourceType.Equals(unary.Enum) && ScalarPrimitiveFacts.IsInteger(unary.Type),
			EnumUnaryKind.EnumToEnum => unary.Type.Equals(unary.Enum) && body.StorageShapes.GetValueOrDefault(unary.SourceType) is HirEnumShape,
			EnumUnaryKind.UncheckedIntegerToEnum => unary.Type.Equals(unary.Enum) && ScalarPrimitiveFacts.IsInteger(unary.SourceType),
			EnumUnaryKind.CheckedIntegerToEnum => ScalarPrimitiveFacts.IsInteger(unary.SourceType)
				&& body.StorageShapes.GetValueOrDefault(unary.Type) is HirOptionShape option && option.Payload.Equals(unary.Enum),
			_ => false
		};
	}

	/// <summary>
	/// Validates how the loop obtains its collection descriptor. Stored
	/// collections use a place; borrowed string views and decoded character
	/// sequences use transient value operands with the captured slice shape.
	/// </summary>
	private static bool MatchesForeachCollectionOperand(HirBody body, HirForeach loop, HirOperation collectionOperand)
	{
		var selection = loop.Selection;
		if (loop.CollectionIsStringChars)
		{
			if (loop.CollectionIsValue || selection.Enumerator is not null || selection.CurrentReturnsReference
				|| selection.Extent is not null
				|| body.StorageShapes.GetValueOrDefault(selection.Collection) is not HirSliceShape { Element: var scalar }
				|| !scalar.Equals(TypeSymbol.Char.Identity))
				return false;

			return collectionOperand is HirValue decodedSource
				&& decodedSource.Type.Equals(TypeSymbol.String.Identity);
		}

		if (loop.CollectionIsValue)
		{
			if (collectionOperand is not HirValue view)
				return false;

			return view.Type.Equals(selection.Collection)
				&& body.StorageShapes.GetValueOrDefault(selection.Collection) is HirSliceShape;
		}

		return collectionOperand is HirPlace collection
			&& collection.Type.Equals(selection.Collection);
	}

	/// <summary>
	/// Fixed arrays and dynamic slices have distinct extent contracts.
	/// Structural iteration instead retains three selected receiver signatures.
	/// </summary>
	private static bool MatchesForeachCollection(HirBody body, TypeIdentity collection, HirForeachPlan selection)
	{
		if (body.StorageShapes.GetValueOrDefault(collection) is HirReferenceShape reference)
			collection = reference.Referent;

		if (selection.Enumerator is { } enumerator)
		{
			var iterator = enumerator.GetEnumerator.ReturnType;
			if (selection.Extent is not null || body.StorageShapes.GetValueOrDefault(collection) is not HirStructShape
				|| IsOwned(body, collection) || body.StorageShapes.GetValueOrDefault(iterator) is not HirStructShape
				|| !MatchesForeachReceiver(body, enumerator.GetEnumerator, collection)
				|| !MatchesForeachReceiver(body, enumerator.MoveNext, iterator)
				|| !MatchesForeachReceiver(body, enumerator.Current, iterator)
				|| !enumerator.MoveNext.ReturnType.Equals(TypeSymbol.Bool.Identity))
				return false;

			if (!selection.CurrentReturnsReference)
				return enumerator.Current.ReturnType.Equals(selection.Element);

			return body.StorageShapes.GetValueOrDefault(enumerator.Current.ReturnType) is HirReferenceShape current
				&& current.Referent.Equals(selection.Element)
				&& (selection.BindingKind != ForEachVariableKind.RefVar || current.IsMutable);
		}

		if (selection.CurrentReturnsReference)
			return false;

		return body.StorageShapes.GetValueOrDefault(collection) switch
		{
			HirArrayShape array => array.Extent == selection.Extent && array.Element.Equals(selection.Element),
			HirSliceShape slice => selection.Extent is null && slice.Element.Equals(selection.Element),
			_ => false
		};
	}

	/// <summary>
	/// The hidden iterator slot is distinct from the item and has exactly
	/// the lifetime obligation implied by its selected return storage.
	/// </summary>
	private static bool MatchesForeachIterator(HirBody body, HirForeach loop)
	{
		if (loop.Selection.Enumerator is not { } selection)
			return loop.Iterator is null && !loop.RequiresIteratorCleanup;

		if (loop.Iterator is not { } iterator || iterator == loop.Item
			|| !ReferenceEquals(iterator.Revision, body.Revision) || iterator.Ordinal < 0 || iterator.Ordinal >= body.Locals.Length)
			return false;

		var local = body.Locals[iterator.Ordinal];
		return !local.IsParameter && local.IsMutable && !local.IsHeapAllocated && !local.AllowsProjectionWrite
			&& local.Origin == loop.Origin && local.Type.Equals(selection.GetEnumerator.ReturnType)
			&& loop.RequiresIteratorCleanup == IsOwned(body, local.Type);
	}

	/// <summary>
	/// Verifies a selected structural invocation's receiver, including its
	/// passing mode and compilation universe, without consulting a symbol table.
	/// </summary>
	private static bool MatchesForeachReceiver(HirBody body, HirSignature signature, TypeIdentity owner)
	{
		return signature.Callable.IsNominalDeclaration && ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe)
			&& signature.Parameters.Length == 1 && IsValidParameter(body, signature.Parameters[0])
			&& body.StorageShapes.GetValueOrDefault(signature.Parameters[0].Type) is HirReferenceShape reference
			&& reference.Referent.Equals(owner);
	}

	/// <summary>
	/// Verifies the selected per-iteration element contract independently
	/// of the local's name or the underlying collection representation.
	/// </summary>
	private static bool MatchesForeachItem(HirBody body, HirForeachPlan selection)
	{
		if (!selection.IsReferenceBinding)
			return (selection.BindingKind == ForEachVariableKind.Var
				|| selection.BindingKind == ForEachVariableKind.Val && !selection.CurrentReturnsReference)
				&& selection.Binding.Equals(selection.Element) && !IsOwned(body, selection.Element);

		var mutable = selection.BindingKind == ForEachVariableKind.RefVar;
		if (!mutable && (selection.BindingKind != ForEachVariableKind.Val || !selection.CurrentReturnsReference)
			|| mutable && selection.Enumerator is not null && !selection.CurrentReturnsReference)
			return false;

		return IsReferenceResultReferent(body, selection.Element) && selection.Binding.MatchesReference(selection.Element, mutable)
			&& body.StorageShapes.GetValueOrDefault(selection.Binding) is HirReferenceShape reference
			&& reference.IsMutable == mutable && reference.Referent.Equals(selection.Element);
	}

	/// <summary>
	/// Returns a logical tagged variant's payload, including void, without
	/// relying on a representation tag or source spelling.
	/// </summary>
	private static bool MatchesPatternSubject(HirBody body, TypeIdentity source, TypeIdentity owner)
	{
		return source.Equals(owner) || body.StorageShapes.GetValueOrDefault(source) is HirReferenceShape reference
			&& reference.Referent.Equals(owner);
	}

	/// <summary>
	/// Promoted loans preserve the subject's access capability and the
	/// selected payload identity. A copy cannot satisfy this contract.
	/// </summary>
	private static bool MatchesPatternBinding(HirBody body, TypeIdentity source, TypeIdentity owner, TypeIdentity payload, TypeIdentity binding)
	{
		if (body.StorageShapes.GetValueOrDefault(owner) is HirOptionShape { IsNpo: true })
			return binding.Equals(payload);

		if (source.Equals(owner))
			return binding.Equals(payload);

		return body.StorageShapes.GetValueOrDefault(source) is HirReferenceShape subject
			&& body.StorageShapes.GetValueOrDefault(binding) is HirReferenceShape promoted
			&& subject.Referent.Equals(owner) && promoted.Referent.Equals(payload)
			&& subject.IsMutable == promoted.IsMutable;
	}

	/// <summary>
	/// Returns the logical payload type of a selected tagged variant.
	/// </summary>
	private static TypeIdentity? GetTaggedVariant(HirBody body, TypeIdentity type, int ordinal)
	{
		return body.StorageShapes.GetValueOrDefault(type) switch
		{
			HirUnionShape union when ordinal >= 0 && ordinal < union.Variants.Length => union.Variants[ordinal].Type,
			HirOptionShape option when ordinal == option.SomeOrdinal => option.Payload,
			HirOptionShape option when ordinal == option.NoneOrdinal => TypeSymbol.Void.Identity,
			HirResultShape result when ordinal == result.Ok.Ordinal => result.Ok.Payload,
			HirResultShape result when ordinal == result.Err.Ordinal => result.Err.Payload,
			_ => null
		};
	}

	/// <summary>
	/// Verifies the frozen identities of the earlier loans without treating
	/// their captured index expressions as new evaluation operands.
	/// </summary>
	private static bool VerifyCapturedIndexLoan(HirBody body, HirBorrow borrow, HirPlace place)
	{
		if (borrow.ConflictingLoans.IsDefault || !borrow.CapturesIndex && !borrow.ConflictingLoans.IsEmpty)
			return false;

		if (!borrow.CapturesIndex)
			return true;

		if (CapturedIndex(place, out var fields) is not { } index
			|| body.GetOperation(index.Receiver) is not HirLocalPlace root || !root.IsWritable
			|| body.Locals[root.Local.Ordinal].IsParameter
			|| borrow.ConflictingLoans.Distinct().Count() != borrow.ConflictingLoans.Length)
			return false;

		foreach (var earlier in borrow.ConflictingLoans)
		{
			if (!ReferenceEquals(earlier.Revision, body.Revision) || earlier.Ordinal < 0 || earlier.Ordinal >= borrow.Id.Ordinal
				|| body.GetOperation(earlier) is not HirBorrow { CapturesIndex: true } prior
				|| !borrow.IsMutable && !prior.IsMutable
				|| body.GetOperation(prior.Place) is not HirPlace priorPlace
				|| CapturedIndex(priorPlace, out var priorFields) is not { } priorIndex
				|| body.GetOperation(priorIndex.Receiver) is not HirLocalPlace priorRoot
				|| priorRoot.Local != root.Local || priorIndex.Extent != index.Extent || !priorIndex.Type.Equals(index.Type)
				|| CapturedIndexLoan.AreFieldsDisjoint(fields, priorFields)
				|| body.GetOperation(index.Index) is HirInteger && body.GetOperation(priorIndex.Index) is HirInteger)
				return false;
		}

		return true;

		// Only ordinary field projections of scalar Copy elements may
		// extend a captured index. Owners retain the whole-slot contract.
		HirIndexPlace? CapturedIndex(HirPlace candidate, out ImmutableArray<int> path)
		{
			var suffix = new Stack<int>();
			while (candidate is HirFieldPlace field && body.GetOperation(field.Receiver) is HirPlace receiver)
			{
				suffix.Push(field.FieldOrdinal);
				candidate = receiver;
			}

			path = [.. suffix];
			if (candidate is not HirIndexPlace selected)
				return null;

			return HirCopyableCallValue.Supports(selected.Type, body.StorageShapes, includeEnums: false)
				|| path.IsEmpty && IsOwned(body, selected.Type) ? selected : null;
		}
	}

	/// <summary>
	/// A mutable uninitialized owned local is admitted when its independent
	/// owned field slots can be tracked explicitly. A whole destructor owner
	/// without owned child fields has no nested resource to discharge from an
	/// unformed value, so its scalar and raw-pointer fields may be assigned
	/// incrementally before the destructor runs.
	/// </summary>
	private static bool AllowsUninitializedOwnedLocal(HirBody body, HirLocal local)
	{
		if (!local.IsMutable)
			return false;

		var shape = body.StorageShapes.GetValueOrDefault(local.Type);
		if (shape is HirArrayShape || !OwnershipStructStatePlan.Create(local.Type, body.StorageShapes).IsEmpty)
			return true;

		return shape is HirStructShape { Destructor: not null } structure
			&& structure.Fields.All(field => !IsOwned(body, field.Type));
	}

	private static bool IsOwned(HirBody body, TypeIdentity type)
	{
		if (type.Equals(TypeSymbol.String.Identity))
			return true;

		return body.StorageShapes.GetValueOrDefault(type) switch
		{
			HirStructShape structure => structure.Destructor is not null || structure.Fields.Any(field => IsOwned(body, field.Type)),
			HirArrayShape array => IsOwned(body, array.Element),
			HirOptionShape option => !option.IsNpo && IsOwned(body, option.Payload),
			HirResultShape result => IsOwned(body, result.Ok.Payload) || IsOwned(body, result.Err.Payload),
			HirUnionShape union => union.Variants.Any(variant => IsOwned(body, variant.Type)),
			_ => false
		};
	}

	/// <summary>
	/// A projected move cannot extract a field from an owner with its own
	/// destructor. A runtime selection must refer to a mutable local array
	/// with per-element metadata; fixed slots must be in-range literals.
	/// </summary>
	private static bool MatchesOwnedSourcePlace(HirBody body, HirPlace place, bool runtimeSelected = false)
	{
		return place switch
		{
			HirLocalPlace => !runtimeSelected,
			HirFieldPlace field => !runtimeSelected && body.GetOperation(field.Receiver) is HirPlace receiver
				&& body.StorageShapes.GetValueOrDefault(receiver.Type) is HirStructShape { Destructor: null }
				&& IsOwned(body, receiver.Type)
				&& receiver is HirLocalPlace or HirFieldPlace && MatchesOwnedSourcePlace(body, receiver),
			HirIndexPlace index => body.GetOperation(index.Receiver) is HirLocalPlace arrayRoot
				&& body.StorageShapes.GetValueOrDefault(arrayRoot.Type) is HirArrayShape array
				&& array.Element.Equals(index.Type) && IsOwned(body, arrayRoot.Type)
				&& (runtimeSelected
					? arrayRoot.IsWritable && !body.Locals[arrayRoot.Local.Ordinal].IsParameter && body.GetOperation(index.Index) is not HirInteger
					: body.GetOperation(index.Index) is HirInteger subscript
						&& subscript.Type.Equals(TypeSymbol.Int.Identity) && subscript.Value < (ulong)array.Extent),
			_ => false
		};
	}

	/// <summary>
	/// Compares lexical storage identities and logical projection slots.
	/// Runtime-selected elements of the same array cannot prove disjointness.
	/// </summary>
	private static bool AreDisjointOwnedPlaces(HirBody body, HirPlace destination, HirPlace source)
	{
		if (GetOwnedRoot(body, destination) != GetOwnedRoot(body, source))
			return true;

		var destinationSlots = GetSlots(destination);
		var sourceSlots = GetSlots(source);
		if (destinationSlots is null || sourceSlots is null)
			return false;

		for (var index = 0; index < Math.Min(destinationSlots.Count, sourceSlots.Count); index++)
		{
			if (destinationSlots[index] != sourceSlots[index])
				return true;
		}

		return false;

		List<int>? GetSlots(HirPlace place)
		{
			var slots = new List<int>();
			while (place is not HirLocalPlace)
			{
				switch (place)
				{
					case HirFieldPlace field:
						slots.Add(field.FieldOrdinal);
						place = (HirPlace)body.GetOperation(field.Receiver);
						break;

					case HirIndexPlace element when body.GetOperation(element.Index) is HirInteger literal:
						slots.Add((int)literal.Value);
						place = (HirPlace)body.GetOperation(element.Receiver);
						break;

					default:
						return null;
				}
			}

			slots.Reverse();
			return slots;
		}
	}

	/// <summary>
	/// Returns the lexical root of a previously verified ownership place.
	/// </summary>
	private static HirLocalId? GetOwnedRoot(HirBody body, HirPlace place)
	{
		return place switch
		{
			HirLocalPlace local => local.Local,
			HirFieldPlace field => GetOwnedRoot(body, (HirPlace)body.GetOperation(field.Receiver)),
			HirIndexPlace index => GetOwnedRoot(body, (HirPlace)body.GetOperation(index.Receiver)),
			_ => null
		};
	}

	private static bool IsStorage(HirBody body, TypeIdentity type)
	{
		return IsScalar(type) || type.Equals(TypeSymbol.String.Identity) || body.StorageShapes.ContainsKey(type);
	}

	/// <summary>
	/// A reference passing mode must agree with its nominal access capability.
	/// This establishes transport shape, not loan validity or unsafe access.
	/// </summary>
	private static bool IsValidParameter(HirBody body, HirParameter parameter)
	{
		if (!MatchesArrayState(body, parameter.Type, parameter.ArrayState))
			return false;

		var validDefault = parameter.Default is null
			|| IsValidDefault(body.NativeIntegerBits, parameter.Type, parameter.Default, body.StorageShapes);

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirArrayShape && IsOwned(body, parameter.Type))
			return parameter.PassingMode == HirPassingMode.Value && validDefault;

		if (IsScalar(parameter.Type))
			return parameter.PassingMode == HirPassingMode.Value && validDefault;

		if (parameter.Type.Equals(TypeSymbol.String.Identity))
			return parameter.PassingMode == HirPassingMode.Value && validDefault;

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirOptionShape or HirResultShape or HirUnionShape or HirRawUnionShape or HirEnumShape or HirDelegateShape or HirSliceShape or HirStructShape or HirArrayShape)
			return parameter.PassingMode == HirPassingMode.Value && validDefault;

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirRawPointerShape)
			return parameter.PassingMode == HirPassingMode.RawPointer && validDefault;

		return body.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference
			&& parameter.Default is null
			&& parameter.PassingMode == (reference.IsMutable ? HirPassingMode.MutableReference : HirPassingMode.ReadOnlyReference);
	}

	/// <summary>
	/// Safe callable signatures contain only source parameters, with no
	/// omitted operands or hidden thunk context.
	/// </summary>
	/// <summary>
	/// Verifies the generated body against the originating delegate formation.
	/// Independent revision, target and nominal delegate identities are mandatory.
	/// </summary>
	private static bool MatchesForwardingThunk(HirBody parent, HirBody child, TypeIdentity type, HirSignature target, HirOrigin origin, bool bound)
	{
		return !ReferenceEquals(parent.Revision, child.Revision)
			&& ReferenceEquals(parent.Signature.Callable.Universe, child.Signature.Callable.Universe)
			&& child.Root.Origin is HirGeneratedOrigin
			{
				Purpose: HirGeneratedPurpose.ForwardingThunk,
				Role: HirGeneratedRole.ForwardingAdapter
			} generated
			&& generated.TriggerOrigin == origin
			&& child.ForwardingThunk is { } thunk
			&& thunk.DelegateType.Equals(type) && SameSignature(thunk.Target, target)
			&& thunk.ContextReceiver.HasValue == bound && IsValid(child);
	}

	private static bool SameSignature(HirSignature left, HirSignature right)
	{
		return left.Callable.Equals(right.Callable) && left.ReturnType.Equals(right.ReturnType)
			&& left.Parameters.SequenceEqual(right.Parameters);
	}

	/// <summary>
	/// The generated body forwards every source parameter once, in order,
	/// to the frozen target. A receiver is supplied only by its context slot.
	/// </summary>
	private static bool VerifyForwardingBody(HirBody body)
	{
		if (body.ForwardingThunk is not { } thunk)
			return true;

		var offset = thunk.ContextReceiver.HasValue ? 1 : 0;
		if (!body.Signature.Callable.IsNominalDeclaration || body.Signature.Callable.Equals(thunk.Target.Callable)
			|| thunk.Target.Callable.IsDependent || thunk.DelegateType.IsDependent
			|| !ReferenceEquals(body.Signature.Callable.Universe, thunk.Target.Callable.Universe)
			|| !body.Signature.ReturnType.Equals(thunk.Target.ReturnType)
			|| thunk.Target.Parameters.Length != body.Signature.Parameters.Length + offset
			|| !body.Signature.Parameters.SequenceEqual(thunk.Target.Parameters.Skip(offset))
			|| body.Root.Statements.Length != 1 || !body.Root.OwnedCleanup.IsEmpty
			|| body.Operations.Length != body.Signature.Parameters.Length + 2 + offset * 3)
			return false;

		var statement = body.GetOperation(body.Root.Statements[0]);
		var invocation = statement switch
		{
			HirReturn { Value: { } value } => body.GetOperation(value),
			HirExpressionStatement expression => body.GetOperation(expression.Value),
			_ => null
		};
		if (invocation is not HirCall call || call.Selection.IsDelegate || call.Selection.IsNative || call.Selection.IsVariadic
			|| call.Selection.Intrinsic is not null || call.Selection.ReceiverParameterCount != offset
			|| !SameSignature(call.Signature, thunk.Target with { Parameters = body.Signature.Parameters })
			|| call.WrittenArgumentCount != body.Signature.Parameters.Length
			|| call.Arguments.Length != body.Signature.Parameters.Length)
			return false;

		for (var index = 0; index < call.Arguments.Length; index++)
		{
			if (body.GetOperation(call.Arguments[index]) is not HirLocalReference argument || argument.Local != body.Locals[index].Id)
				return false;
		}

		if (thunk.ContextReceiver is not { } receiver)
			return call.ReceiverPlace is null;

		return call.ReceiverPlace is { } place && body.GetOperation(place) is HirDereferencePlace dereference
			&& body.GetOperation(dereference.Reference) is HirLoad load
			&& body.GetOperation(load.Place) is HirLocalPlace slot && slot.Local == receiver
			&& call.Selection.Receiver?.ParameterType.Equals(thunk.Target.Parameters[0].Type) == true;
	}

	private static bool MatchesDelegateSignature(HirDelegateShape shape, HirSignature signature)
	{
		return shape.ReturnType.Equals(signature.ReturnType)
			&& signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && parameter.Default is null)
			&& shape.Parameters.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type));
	}

	private static bool IsSignedInteger(TypeIdentity type)
	{
		return type.Equals(TypeSymbol.Int.Identity) || type.Equals(TypeSymbol.Long.Identity);
	}

	private static bool IsScalar(TypeIdentity type)
	{
		return ScalarPrimitiveFacts.IsScalar(type);
	}

	/// <summary>
	/// A fresh destination admits frozen aggregate storage, including owned
	/// structs whose construction result is consumed under the ownership rules.
	/// </summary>
	private static bool IsConstructionStorage(HirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirStructShape or HirOptionShape or HirResultShape;
	}

	/// <summary>
	/// Unmanaged pointer-word results require the native call contract;
	/// ordinary body returns retain their existing storage restrictions.
	/// </summary>
	private static bool IsCallReturnStorage(HirBody body, HirCall call)
	{
		return IsReturnStorage(body, call.Type)
			|| !call.Selection.IsNative && !call.Selection.IsDelegate && IsReferenceReturnStorage(body, call.Type)
			|| !call.Selection.IsNative && !call.Selection.IsDelegate && IsNullableReferenceOption(body, call.Type)
			|| call.Selection.IsNative && body.StorageShapes.GetValueOrDefault(call.Type) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
	}

	private static bool IsNullableReferenceOption(HirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirOptionShape { IsNpo: true } option
			&& body.StorageShapes.GetValueOrDefault(option.Payload) is HirReferenceShape reference
			&& IsReferenceResultReferent(body, reference.Referent);
	}

	/// <summary>
	/// Admits the existing finite reference-return forms without fabricating
	/// a lifetime for a local value. Raw dereference still requires the
	/// enclosing unsafe capability in lexical verification. More general
	/// reference provenance remains a separate safety and MIR obligation.
	/// </summary>
	private static bool MatchesBackingReturn(HirBody body, HirValue value, ImmutableArray<HirLocalId> backings)
	{
		var selected = backings.ToHashSet();
		if (selected.Count != backings.Length || selected.Any(backing =>
			!ReferenceEquals(backing.Revision, body.Revision) || backing.Ordinal < 0 || backing.Ordinal >= body.Locals.Length
			|| !body.Locals[backing.Ordinal].IsHeapAllocated
			|| body.StorageShapes.GetValueOrDefault(body.Locals[backing.Ordinal].Type) is not HirStructShape { Destructor: null }))
			return false;

		var retained = new HashSet<HirLocalId>();
		var requiresFlow = false;
		if (!Collect(value, retained))
			return false;

		// HIR checks lexical identities and statically formed dependencies.
		// An evaluated mutable slot needs the existing MIR activation
		// proof of complete, unexpired and exact returned origins.
		return requiresFlow ? retained.IsSubsetOf(selected) : selected.SetEquals(retained);

		bool Collect(HirValue current, HashSet<HirLocalId> dependencies)
		{
			// Typed scalar values carry no backing. Their ordinary operand
			// verification and the MIR call-effect checks remain mandatory.
			if (IsScalar(current.Type) || body.StorageShapes.GetValueOrDefault(current.Type) is HirEnumShape)
				return true;

			if (current is HirReferenceQualification qualification)
				return CollectOperand(qualification.Operand, dependencies);

			// Follow earlier immutable descriptor initializations.
			// Mutable reference slots are evaluated by MIR dataflow;
			// copying their value must not retain the descriptor storage.
			while (current is HirLocalReference alias)
			{
				if (!ReferenceEquals(alias.Local.Revision, body.Revision) || alias.Local.Ordinal < 0 || alias.Local.Ordinal >= body.Locals.Length)
					return false;

				var local = body.Locals[alias.Local.Ordinal];
				if (local.IsHeapAllocated)
				{
					if (!selected.Contains(alias.Local) || !local.Type.Equals(alias.Type))
						return false;

					dependencies.Add(alias.Local);
					return true;
				}

				if (IsOwned(body, local.Type) || !local.Type.Equals(alias.Type))
					return false;

				// The incoming reference retains caller storage, not its
				// descriptor slot. MIR verifies the evaluated origin.
				if (local.IsParameter)
					return !local.IsMutable && body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape;

				if (local.IsMutable)
				{
					if (body.StorageShapes.GetValueOrDefault(alias.Type) is not (HirReferenceShape or HirStructShape or HirOptionShape or HirResultShape or HirUnionShape))
						return false;

					requiresFlow = true;
					return true;
				}

				var declarations = body.Operations.OfType<HirDeclaration>().Where(declaration => declaration.Local == alias.Local).Take(2).ToArray();
				if (declarations.Length != 1 || declarations[0].Id.Ordinal >= alias.Id.Ordinal
					|| declarations[0].Initializer is not { } initializer || !ReferenceEquals(initializer.Revision, body.Revision)
					|| initializer.Ordinal < 0 || initializer.Ordinal >= declarations[0].Id.Ordinal
					|| body.Operations[initializer.Ordinal] is not HirValue initialValue || !initialValue.Type.Equals(alias.Type))
					return false;

				current = initialValue;
			}

			if (body.StorageShapes.GetValueOrDefault(current.Type) is HirReferenceShape reference)
			{
				if (current is not HirBorrow borrow || body.GetOperation(borrow.Place) is not HirPlace place
					|| !reference.Referent.Equals(place.Type))
					return false;

				if (place is HirGlobalPlace global && body.GlobalStorage.GetValueOrDefault(global.Global) is { IsForeign: false })
					return true;

				while (place is HirFieldPlace field)
				{
					if (body.GetOperation(field.Receiver) is not HirPlace receiver
						|| body.StorageShapes.GetValueOrDefault(receiver.Type) is not HirStructShape { Destructor: null })
						return false;

					place = receiver;
				}

				if (place is not HirLocalPlace root || !selected.Contains(root.Local))
					return false;

				dependencies.Add(root.Local);
				return true;
			}

			return current switch
			{
				HirStructValue structure => structure.Fields.All(field => CollectOperand(field.Value, dependencies)),
				HirOptionValue option => option.Payload is null || CollectOperand(option.Payload.Value, dependencies),
				HirFormDefault formation => body.StorageShapes.GetValueOrDefault(formation.Type) is HirOptionShape { IsNpo: true },
				HirResultValue result => result.Payload is null || CollectOperand(result.Payload.Value, dependencies),
				HirUnionValue union => union.Payload is null || CollectOperand(union.Payload.Value, dependencies),
				HirConditional conditional => CollectConditional(conditional, dependencies),
				HirInteger or HirBoolean => true,
				_ => false
			};
		}

		bool CollectConditional(HirConditional conditional, HashSet<HirLocalId> dependencies)
		{
			var thenBackings = new HashSet<HirLocalId>();
			var elseBackings = new HashSet<HirLocalId>();
			if (!CollectOperand(conditional.Then, thenBackings) || !CollectOperand(conditional.Else, elseBackings)
				|| !thenBackings.SetEquals(elseBackings))
				return false;

			dependencies.UnionWith(thenBackings);
			return true;
		}

		bool CollectOperand(HirOperationId operand, HashSet<HirLocalId> dependencies)
		{
			return body.GetOperation(operand) is HirValue child && Collect(child, dependencies);
		}
	}

	/// <summary>
	/// Nullable returns are restricted to direct formation or a local
	/// descriptor in ordinary definitions. Each return, including None, is independently
	/// checked against its exact backing set in the operation verifier.
	/// </summary>
	private static bool IsNullableBackingReturn(HirBody body)
	{
		return body.Receiver is null && body.NativeExport is null
			&& body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is HirOptionShape { IsNpo: true } option
			&& body.StorageShapes.GetValueOrDefault(option.Payload) is HirReferenceShape reference
			&& IsReferenceResultReferent(body, reference.Referent)
			&& body.Operations.OfType<HirReturn>().Any()
			&& body.Operations.OfType<HirReturn>().All(returned => returned.Value is { } value
				&& ReferenceEquals(value.Revision, body.Revision)
				&& value.Ordinal >= 0 && value.Ordinal < body.Operations.Length
				&& body.Operations[value.Ordinal] is HirOptionValue or HirFormDefault or HirLocalReference or HirConditional);
	}

	/// <summary>
	/// An ordinary union replacement roots its cleanup at the local slot.
	/// A constructor initializes the caller destination through its receiver
	/// pointer, where the previous variant is not owned by the constructor.
	/// </summary>
	private static bool IsVariantStoreRoot(HirBody body, HirUnionPayloadPlace replacement, HirValue newPayload)
	{
		if (body.GetOperation(replacement.Receiver) is HirLocalPlace variantRoot)
			return body.Locals[variantRoot.Local.Ordinal] is { IsParameter: false }
				&& (newPayload is not HirOwnedMove payloadMove
					|| GetOwnedRoot(body, (HirPlace)body.GetOperation(payloadMove.Place)) != variantRoot.Local);

		if (!IsConstructorVariantDestination(body, replacement))
			return false;

		return newPayload is not HirOwnedMove move
			|| GetOwnedRoot(body, (HirPlace)body.GetOperation(move.Place)) != body.Receiver;
	}

	private static bool IsConstructorVariantDestination(HirBody body, HirUnionPayloadPlace replacement)
	{
		return body.ConstructorOwner is { } constructor && constructor.Equals(replacement.Owner)
			&& body.Receiver is { } receiver && receiver == new HirLocalId(body.Revision, 0)
			&& body.GetOperation(replacement.Receiver) is HirDereferencePlace dereference
			&& body.GetOperation(dereference.Reference) is HirLoad load
			&& body.GetOperation(load.Place) is HirLocalPlace slot && slot.Local == receiver;
	}

	private static bool MatchesReferenceReturn(HirBody body, HirValue value)
	{
		if (value is HirLocalReference reference)
			return body.Locals[reference.Local.Ordinal].IsParameter
				|| body.StorageShapes.GetValueOrDefault(body.Locals[reference.Local.Ordinal].Type) is HirReferenceShape;

		if (value is HirCall { Selection: { IsNative: false, IsDelegate: false } } call)
			return call.Type.Equals(body.Signature.ReturnType);

		return value is HirBorrow borrow
			&& body.GetOperation(borrow.Place) is HirPlace place
			&& IsReturnableReferencePlace(body, place);
	}

	/// <summary>
	/// A returned reference may name raw or global storage, heap-owned storage,
	/// or the referent of a checked incoming reference. Local stack storage
	/// remains excluded from direct reference returns.
	/// </summary>
	private static bool IsReturnableReferencePlace(HirBody body, HirPlace place)
	{
		while (place is HirFieldPlace or HirIndexPlace)
		{
			var receiver = place switch
			{
				HirFieldPlace field => field.Receiver,
				HirIndexPlace index => index.Receiver,
				_ => default
			};
			if (body.GetOperation(receiver) is not HirPlace parent)
				return false;

			place = parent;
		}

		if (place is HirRawDereferencePlace or HirRawIndexPlace or HirGlobalPlace)
			return true;

		if (place is HirLocalPlace local)
			return body.Locals[local.Local.Ordinal].IsHeapAllocated;

		return place is HirDereferencePlace dereference
			&& body.GetOperation(dereference.Reference) is HirValue reference
			&& reference switch
			{
				HirLocalReference localReference => body.Locals[localReference.Local.Ordinal].IsParameter,
				HirLoad load => body.GetOperation(load.Place) is HirPlace slot
					&& slot is HirLocalPlace localSlot
					&& (body.Locals[localSlot.Local.Ordinal].IsParameter
						|| body.StorageShapes.GetValueOrDefault(localSlot.Type) is HirReferenceShape),
				_ => false
			};
	}

	/// <summary>
	/// Checks finite reference result storage without admitting resource
	/// referents or opaque formatter handles as returned values.
	/// </summary>
	private static bool IsReferenceReturnStorage(HirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirReferenceShape reference
			&& IsReferenceResultReferent(body, reference.Referent);
	}

	/// <summary>
	/// Admits finite non-owning results for provisional backing inference.
	/// The result may contain no reference at all; that still requires
	/// independent evidence that earlier operations did not retain a
	/// backing. Owning, raw and opaque shapes remain outside this path.
	/// </summary>
	internal static bool IsBackingInferenceStorage(HirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is (HirReferenceShape or HirStructShape or HirOptionShape or HirResultShape or HirUnionShape)
			&& IsDescriptor(type);

		bool IsDescriptor(TypeIdentity candidate)
		{
			return IsScalar(candidate) || (body.StorageShapes.GetValueOrDefault(candidate) switch
			{
				HirReferenceShape => IsReferenceReturnStorage(body, candidate),
				HirStructShape { Destructor: null } structure => structure.Fields.All(field => IsDescriptor(field.Type)),
				HirEnumShape => true,
				HirOptionShape option => IsDescriptor(option.Payload),
				HirResultShape result => (result.Ok.Payload.Equals(TypeSymbol.Void.Identity) || IsDescriptor(result.Ok.Payload))
					&& IsDescriptor(result.Err.Payload),
				HirUnionShape union => union.Variants.All(variant => variant.Type.Equals(TypeSymbol.Void.Identity) || IsDescriptor(variant.Type)),
				_ => false
			});
		}
	}

	/// <summary>
	/// Checks the recursively captured non-owning referent without weakening
	/// the separate reference-return provenance contract.
	/// </summary>
	private static bool IsReferenceResultReferent(HirBody body, TypeIdentity type)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return Visit(type);

		bool Visit(TypeIdentity candidate)
		{
			if (IsScalar(candidate) || verified.Contains(candidate) || active.Contains(candidate))
				return true;

			active.Add(candidate);
			var valid = body.StorageShapes.GetValueOrDefault(candidate) switch
			{
				HirEnumShape => true,
				HirArrayShape array => Visit(array.Element),
				HirStructShape { Destructor: null } structure => structure.Fields.All(field => Visit(field.Type)),
				HirReferenceShape reference => Visit(reference.Referent),
				HirOptionShape { IsNpo: true } option => body.StorageShapes.GetValueOrDefault(option.Payload) is HirReferenceShape reference
					&& Visit(reference.Referent),
				_ => false
			};
			active.Remove(candidate);
			if (valid)
				verified.Add(candidate);

			return valid;
		}
	}

	private static bool MatchesArrayState(HirBody body, TypeIdentity type, OwnershipArrayStatePlan? state)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirArrayShape array && IsOwned(body, type)
			? OwnershipArrayStatePlan.Matches(state, array) : state is null;
	}

	private static bool IsReturnStorage(HirBody body, TypeIdentity type)
	{
		var shape = body.StorageShapes.GetValueOrDefault(type);
		return shape is HirArrayShape
			|| shape is HirRawPointerShape
			|| shape is HirDelegateShape { NativeAbi: not null }
			|| IsScalar(type) || type.Equals(TypeSymbol.Void.Identity) || type.Equals(TypeSymbol.String.Identity)
			|| shape is HirOptionShape { IsNpo: false } or HirResultShape or HirUnionShape or HirRawUnionShape or HirEnumShape or HirStructShape;
	}

	/// <summary>
	/// A conditional value uses the same finite logical storage on both
	/// arms. Whole resources and selected direct array results transfer
	/// through the join; reference-slot joins require their own contracts.
	/// </summary>
	private static bool IsConditionalValue(HirBody body, TypeIdentity type)
	{
		if (IsOwned(body, type))
			return type.Equals(TypeSymbol.String.Identity)
				|| body.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: not null } or HirArrayShape;

		return IsScalar(type) || type.Equals(TypeSymbol.String.Identity)
			|| body.StorageShapes.GetValueOrDefault(type) is HirStructShape or HirEnumShape or HirArrayShape
				or HirOptionShape or HirResultShape or HirUnionShape;
	}

	/// <summary>
	/// Direct whole-local moves retain the selected place of each arm.
	/// Fresh formation operands must not conceal other consuming expressions.
	/// </summary>
	private static bool IsConditionalOwner(HirBody body, HirValue value)
	{
		if (value.Type.Equals(TypeSymbol.String.Identity))
		{
			return value is HirString or HirStringConcatenation or HirStringClone or HirStringInterpolation or HirStringView
				or HirConditional or HirCall { Selection: { IsNative: false, IsDelegate: false } };
		}

		if (body.StorageShapes.GetValueOrDefault(value.Type) is HirArrayShape array)
		{
			return value switch
			{
				HirCall { Selection: { IsNative: false, IsDelegate: false, Intrinsic: null, Receiver: null } } result
					=> result.Arguments.IsEmpty && OwnershipArrayStatePlan.Matches(result.Signature.ReturnArrayState, array),
				HirOwnedMove move => body.GetOperation(move.Place) is HirLocalPlace local
					&& !body.Locals[local.Local.Ordinal].IsParameter && OwnershipArrayStatePlan.Matches(move.ArrayState, array),
				_ => false
			};
		}

		bool ScalarLeaf(HirOperationId id)
		{
			return body.GetOperation(id) is HirValue operand && IsScalar(operand.Type)
				&& operand is HirInteger or HirBoolean or HirFloating or HirCharacter or HirLocalReference or HirDefault;
		}

		return value switch
		{
			HirCall { Selection: { IsNative: false, IsDelegate: false, Intrinsic: null, Receiver: null } } call
				=> call.Arguments.All(ScalarLeaf),
			HirStructValue structure => structure.Fields.All(field => ScalarLeaf(field.Value)),
			HirOwnedMove move => body.GetOperation(move.Place) is HirLocalPlace local && !body.Locals[local.Local.Ordinal].IsParameter,
			_ => false
		};
	}

	/// <summary>
	/// The chain adds exactly one Option layer to the declared member type.
	/// Void is the sole result that is not lifted.
	/// </summary>
	private static bool IsValidOptionalResult(HirBody body, HirOptionalChain chain)
	{
		if (chain.MemberType.Equals(TypeSymbol.Void.Identity))
			return chain.Type.Equals(TypeSymbol.Void.Identity) && chain.Member is (HirOptionalMethod or HirOptionalDelegate);

		return body.StorageShapes.GetValueOrDefault(chain.Type) is HirOptionShape result && result.Payload.Equals(chain.MemberType);
	}

	/// <summary>
	/// Checks both fallback modes against the frozen Option shapes.
	/// A payload fallback in preserve mode is wrapped only on None.
	/// </summary>
	private static bool IsValidCoalesce(HirBody body, HirCoalesce operation, HirValue left, HirValue right)
	{
		if (body.StorageShapes.GetValueOrDefault(left.Type) is not HirOptionShape option
			|| option.IsNpo && operation.Mode != CoalesceResultMode.PreserveOptionalOrFallback)
			return false;

		if (IsOwned(body, left.Type) && (option.IsNpo || !IsWholeFallbackPayload(body, option.Payload)
			|| !IsFreshFallbackCall(body, left) || !IsFreshFallbackCall(body, right)))
			return false;

		if (operation.RightConversion == CoalesceRightConversion.Payload)
		{
			if (!right.Type.Equals(option.Payload))
				return false;
		}
		else if (operation.RightConversion != CoalesceRightConversion.Optional || !right.Type.Equals(left.Type))
		{
			return false;
		}

		return operation.Mode switch
		{
			CoalesceResultMode.ExtractPayloadOrFallback => operation.RightConversion == CoalesceRightConversion.Payload
				&& operation.Type.Equals(option.Payload),
			CoalesceResultMode.PreserveOptionalOrFallback => operation.Type.Equals(left.Type),
			_ => false
		};
	}

	/// <summary>
	/// The existing consuming tagged-result seam carries whole payloads,
	/// not partial child masks. A custom destructor requires whole ownership.
	/// </summary>
	private static bool IsWholeFallbackPayload(HirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: not null } structure
			&& structure.Fields.All(field => !IsOwned(body, field.Type));
	}

	/// <summary>
	/// A fresh internal call produces a temporary owner independently of
	/// the caller's local owners. Restrict the lazy fallback to simple
	/// scalar inputs until alternative argument consumption is analyzed.
	/// </summary>
	private static bool IsFreshFallbackCall(HirBody body, HirValue value)
	{
		return value is HirCall && IsConditionalOwner(body, value);
	}

	/// <summary>
	/// Recovery may form a fresh whole resource or transfer an owner whose
	/// lifetime belongs to the Err handler. Outer owners require a separate
	/// path-sensitive consumption contract and are not admitted here.
	/// </summary>
	private static bool IsCatchRecoveryOwner(HirBody body, HirCatchValue catcher, HirValue recovery)
	{
		if (recovery is HirCall or HirStructValue)
			return IsConditionalOwner(body, recovery);

		return catcher.Handler is { } handler && recovery is HirOwnedMove { RuntimeSelected: false } move
			&& body.GetOperation(move.Place) is HirLocalPlace local && handler.OwnedCleanup.Contains(local.Local)
			&& IsConditionalOwner(body, recovery);
	}

	/// <summary>
	/// The checked error boundary admits whole resources and tagged errors
	/// with whole resource variants, not partially available aggregates.
	/// </summary>
	private static bool IsWholeErrorPayload(HirBody body, TypeIdentity type)
	{
		if (!IsOwned(body, type) || IsWholeFallbackPayload(body, type))
			return true;

		return body.StorageShapes.GetValueOrDefault(type) is HirUnionShape union
			&& union.Variants.All(variant => !IsOwned(body, variant.Type) || IsWholeFallbackPayload(body, variant.Type));
	}

	private static bool IsValidDefault(HirBody body, HirDefault argument)
	{
		return IsValidDefault(body.NativeIntegerBits, argument.Type, argument.Value, body.StorageShapes);
	}

	/// <summary>
	/// Checks a canonical declaration-bound default against the exact parameter
	/// type. Non-scalar defaults are admitted only for string values, existing
	/// enum constants, or formation recipes that require no active cleanup.
	/// </summary>
	internal static bool IsValidDefault(int nativeIntegerBits, TypeIdentity argumentType, BoundDefaultArgument argumentValue,
		IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (!argumentValue.HasValidPayload())
			return false;

		if (IsScalar(argumentType))
			return IsValidScalarDefault(nativeIntegerBits, argumentType, argumentValue);

		if (argumentValue.Kind == BoundDefaultArgumentKind.String)
			return argumentType.Equals(TypeSymbol.String.Identity);

		if (argumentValue.Kind == BoundDefaultArgumentKind.EnumValue)
		{
			return shapes.GetValueOrDefault(argumentType) is HirEnumShape enumeration
				&& argumentValue.EnumBits is { } text
				&& ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var bits)
				&& enumeration.Values.Any(value => unchecked((ulong)value) == bits);
		}

		return argumentValue.Kind == BoundDefaultArgumentKind.DefaultValue
			&& HirDefaultRecipe.IsSupported(argumentType, shapes)
			&& HirDefaultRecipe.FormsWithoutActiveResources(argumentType, shapes);
	}

	/// <summary>
	/// Checks the canonical scalar payload for both HIR and normalized MIR.
	/// Native-width validation uses the binding target in either representation.
	/// </summary>
	internal static bool IsValidScalarDefault(int nativeIntegerBits, TypeIdentity argumentType, BoundDefaultArgument argumentValue)
	{
		if (!argumentValue.HasValidPayload() || TypeSymbol.FromName(argumentValue.TypeName) is not { } type
			|| !type.Identity.Equals(argumentType) || !IsScalar(argumentType))
			return false;

		if (argumentValue.Kind == BoundDefaultArgumentKind.DefaultValue)
			return true;

		if (argumentType.Primitive == PrimitiveKind.Bool)
			return argumentValue.Kind == BoundDefaultArgumentKind.Boolean;

		if (ScalarPrimitiveFacts.IsFloating(argumentType))
			return argumentValue.Kind == BoundDefaultArgumentKind.Floating;

		if (argumentType.Primitive == PrimitiveKind.Char && argumentValue.Kind == BoundDefaultArgumentKind.Character)
			return true;

		if (argumentValue.Kind != BoundDefaultArgumentKind.Integer
			|| !BigInteger.TryParse(argumentValue.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
			return false;

		var width = ScalarPrimitiveFacts.IntegerWidth(argumentType, nativeIntegerBits);
		var signed = ScalarPrimitiveFacts.IsSignedInteger(argumentType);
		var limit = BigInteger.One << (signed ? width - 1 : width);
		return integer >= (signed ? -limit : BigInteger.Zero) && integer < limit;
	}

	/// <summary>
	/// A selected local receiver is either the original place or a single
	/// dereference of a load from that place. Implicit this uses the enclosing
	/// receiver parameter's referent capability, not its slot mutability.
	/// </summary>
	private static bool MatchesReceiverSource(HirBody body, HirPlace place, HirReceiverSource source)
	{
		if (source.ReceiverField is { } field)
		{
			return source.Kind == HirReceiverKind.ExplicitValue && place is HirFieldPlace projection
				&& projection.Owner.Equals(field.Owner) && projection.Type.Equals(field.Type) && projection.FieldOrdinal == field.Ordinal
				&& body.GetOperation(projection.Receiver) is HirDereferencePlace owner
				&& body.GetOperation(owner.Reference) is HirLoad ownerLoad
				&& body.GetOperation(ownerLoad.Place) is HirLocalPlace ownerSlot && body.Receiver == ownerSlot.Local
				&& owner.Origin == place.Origin && ownerLoad.Origin == place.Origin && ownerSlot.Origin == place.Origin;
		}

		if (place is HirGlobalPlace global)
		{
			return source.Kind == HirReceiverKind.ExplicitValue && source.StoragePath is { } globalPath
				&& body.GlobalStorage.TryGetValue(global.Global, out var storage)
				&& global.Type.Equals(source.Type) && global.IsWritable == source.IsMutable
				&& MatchesGlobalStoragePath(storage.QualifiedName, globalPath);
		}

		HirLocalPlace? local = place as HirLocalPlace;
		if (place is HirDereferencePlace dereference
			&& body.GetOperation(dereference.Reference) is HirLoad load
			&& body.GetOperation(load.Place) is HirLocalPlace reference
			&& reference.Origin == place.Origin && load.Origin == place.Origin)
		{
			local = reference;
		}

		if (source.Kind == HirReceiverKind.DelegatingDestination)
		{
			return local is not null && body.Receiver == local.Local && place is HirDereferencePlace
				&& place.IsWritable && place.Type.Equals(source.Type) && Equals(body.ConstructorOwner, place.Type);
		}

		if (local is null || !local.Type.Equals(source.Type))
			return false;

		return source.Kind switch
		{
			HirReceiverKind.ExplicitValue => (place is HirDereferencePlace ? place.IsWritable : local.IsWritable) == source.IsMutable
				|| (source.IsMutable == true && place is HirLocalPlace && body.Locals[local.Local.Ordinal].AllowsProjectionWrite),
			HirReceiverKind.ImplicitThis => source.StoragePath == "this" && body.Receiver == local.Local
				&& place is HirDereferencePlace && place.IsWritable == source.IsMutable,
			_ => false
		};
	}

	/// <summary>
	/// Matches the written receiver path against the frozen global storage
	/// name, allowing a qualified spelling to be written by its short name.
	/// </summary>
	private static bool MatchesGlobalStoragePath(string qualifiedName, string writtenPath)
	{
		return string.Equals(qualifiedName, writtenPath, StringComparison.Ordinal)
			|| qualifiedName.EndsWith("." + writtenPath, StringComparison.Ordinal);
	}

	/// <summary>
	/// A character view is distinct from an arbitrary array or slice and
	/// must retain the original place instead of a detached value copy.
	/// </summary>
	private static bool MatchesStringView(HirBody body, HirStringView view, TypeIdentity source)
	{
		return body.StorageShapes.GetValueOrDefault(source) switch
		{
			HirArrayShape array => view.Kind == CallArgumentConversionKind.ArrayToString && array.Element.Equals(TypeSymbol.Char.Identity),
			HirSliceShape slice => view.Kind == CallArgumentConversionKind.SliceToString && slice.Element.Equals(TypeSymbol.Char.Identity),
			_ => false
		};
	}

	private static bool MatchesCallConversion(HirBody body, HirValue argument, HirArgumentConversion selected)
	{
		if (!argument.Type.Equals(selected.Target))
			return false;

		return selected.Kind switch
		{
			CallArgumentConversionKind.Identity => argument.Type.Equals(selected.Source)
				&& argument is not (HirIntegerConversion or HirFloatingConversion or HirReferenceQualification or HirSliceFromArray or HirStringView),
			CallArgumentConversionKind.ArrayToString or CallArgumentConversionKind.SliceToString => argument is HirStringView viewString
				&& viewString.Kind == selected.Kind && body.GetOperation(viewString.Storage) is HirPlace backing && backing.Type.Equals(selected.Source),
			CallArgumentConversionKind.ContextualNull => argument is HirRawNull && Equals(selected.Source, TypeSymbol.Null.Identity),
			CallArgumentConversionKind.ArrayToSlice => argument is HirSliceFromArray view
				&& body.GetOperation(view.Array) is HirPlace array && array.Type.Equals(selected.Source),
			CallArgumentConversionKind.ReferenceQualification => argument is HirReferenceQualification qualification
				&& qualification.SourceType.Equals(selected.Source),
			CallArgumentConversionKind.Borrow => argument is HirBorrow borrow
				&& body.GetOperation(borrow.Place) is HirPlace place && place.Type.Equals(selected.Source),
			CallArgumentConversionKind.Dereference => (argument is HirLoad load
				&& body.GetOperation(load.Place) is HirDereferencePlace dereference
				&& body.GetOperation(dereference.Reference) is HirValue reference && reference.Type.Equals(selected.Source))
				|| MatchesForwardedBorrow(body, argument, selected),
			CallArgumentConversionKind.IntegerWidth => argument is HirIntegerConversion conversion && conversion.SourceType.Equals(selected.Source),
			CallArgumentConversionKind.IntegerToFloating => argument is HirFloatingConversion { Kind: BinaryNumericConversionKind.IntegerToFloating } toFloat
				&& toFloat.SourceType.Equals(selected.Source),
			CallArgumentConversionKind.FloatToDouble => argument is HirFloatingConversion { Kind: BinaryNumericConversionKind.FloatToDouble } toDouble
				&& toDouble.SourceType.Equals(selected.Source),
			CallArgumentConversionKind.TargetTypedCallable => selected.Source is null
				&& argument is HirFunctionDelegate or HirBoundMethodDelegate or HirLambda or HirNativeFunctionAddress,
			_ => false
		};
	}

	/// <summary>
	/// Checks the normalized borrow/dereference pair against the exact
	/// selected nested reference type and the original descriptor place.
	/// The ordinary borrow verifier still checks the referent capability.
	/// </summary>
	private static bool MatchesForwardedBorrow(HirBody body, HirValue argument, HirArgumentConversion selected)
	{
		return argument is HirBorrow borrow && selected.Source is { } source
			&& source.MatchesReference(borrow.Type, borrow.IsMutable)
			&& body.GetOperation(borrow.Place) is HirDereferencePlace referent
			&& body.GetOperation(referent.Reference) is HirLoad descriptor
			&& descriptor.Type.Equals(borrow.Type)
			&& body.GetOperation(descriptor.Place) is HirPlace slot && slot.Type.Equals(borrow.Type);
	}

	/// <summary>
	/// Verify the admitted signed integer and boolean contracts, including
	/// mandatory guards. Shift width belongs to the unpromoted left operand.
	/// </summary>
	private static bool IsValidFloatingConversion(HirFloatingConversion conversion)
	{
		return conversion.Kind switch
		{
			BinaryNumericConversionKind.IntegerToFloating => ScalarPrimitiveFacts.IsInteger(conversion.SourceType)
				&& ScalarPrimitiveFacts.IsFloating(conversion.Type),
			BinaryNumericConversionKind.FloatToDouble => conversion.SourceType.Equals(TypeSymbol.Float.Identity)
				&& conversion.Type.Equals(TypeSymbol.Double.Identity),
			_ => false
		};
	}

	/// <summary>
	/// Checks the selected raw representation conversion, not provenance.
	/// </summary>
	private static bool IsValidRawCast(HirBody body, HirRawCast cast)
	{
		bool PointerRepresentation(TypeIdentity type)
		{
			return type.Equals(TypeSymbol.String.Identity)
				|| body.StorageShapes.GetValueOrDefault(type) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
		}

		var sourcePointer = PointerRepresentation(cast.SourceType);
		var targetPointer = PointerRepresentation(cast.Type);
		return cast.Kind switch
		{
			HirRawCastKind.Reinterpret => sourcePointer && targetPointer,
			HirRawCastKind.PointerToInteger => sourcePointer && ScalarPrimitiveFacts.IsInteger(cast.Type),
			HirRawCastKind.IntegerToPointer => targetPointer && ScalarPrimitiveFacts.IsInteger(cast.SourceType),
			HirRawCastKind.HandleToPointer => targetPointer
				&& body.StorageShapes.GetValueOrDefault(cast.SourceType) is HirStructShape { Fields.Length: > 0 } handle
				&& body.StorageShapes.GetValueOrDefault(handle.Fields[0].Type) is HirReferenceShape or HirRawPointerShape or HirDelegateShape { NativeAbi: not null },
			_ => false
		};
	}

	/// <summary>
	/// Pointer stepping consumes the original integer operand, never the
	/// promoted pointer type. Comparison preserves the existing heterogeneous
	/// raw-pointer contract; null literals are only valid for equality.
	/// </summary>
	private static bool IsValidRawBinary(HirBody body, HirRawBinary binary, HirValue left, HirValue right)
	{
		if (binary.Builtin == BuiltinBinaryOperatorKind.NativeDelegateEquality)
		{
			return binary.Type.Equals(TypeSymbol.Bool.Identity)
				&& body.StorageShapes.GetValueOrDefault(binary.PointerType) is HirDelegateShape { NativeAbi: not null }
				&& left.Type.Equals(binary.PointerType) && right.Type.Equals(binary.PointerType)
				&& binary.Operator is "==" or "!="
				&& !(left is HirRawNull && right is HirRawNull);
		}

		if (body.StorageShapes.GetValueOrDefault(binary.PointerType) is not HirRawPointerShape pointer)
			return false;

		if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerComparison)
		{
			return binary.Type.Equals(TypeSymbol.Bool.Identity) && left.Type.Equals(binary.PointerType)
				&& body.StorageShapes.GetValueOrDefault(right.Type) is HirRawPointerShape
				&& binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">="
				&& (left is not HirRawNull && right is not HirRawNull || binary.Operator is "==" or "!=")
				&& !(left is HirRawNull && right is HirRawNull);
		}

		if (!binary.Type.Equals(binary.PointerType) || pointer.Element.Equals(TypeSymbol.Void.Identity))
			return false;

		return binary.Builtin switch
		{
			BuiltinBinaryOperatorKind.RawPointerAdd => binary.Operator == "+" && left.Type.Equals(binary.PointerType) && ScalarPrimitiveFacts.IsInteger(right.Type),
			BuiltinBinaryOperatorKind.RawPointerSubtract => binary.Operator == "-" && left.Type.Equals(binary.PointerType) && ScalarPrimitiveFacts.IsInteger(right.Type),
			BuiltinBinaryOperatorKind.RawPointerAddReversed => binary.Operator == "+" && right.Type.Equals(binary.PointerType) && ScalarPrimitiveFacts.IsInteger(left.Type),
			_ => false
		};
	}

	private static bool IsValidBuiltinBinary(HirBody body, HirBinary binary, HirValue left, HirValue right)
	{
		if (binary.Builtin is BuiltinBinaryOperatorKind.EnumComparison or BuiltinBinaryOperatorKind.FlagsBitwise)
		{
			if (body.StorageShapes.GetValueOrDefault(binary.OperationType) is not HirEnumShape enumeration
				|| binary.UseUnsignedIntegerSemantics || binary.EdgeChecks != default)
				return false;

			return binary.Builtin == BuiltinBinaryOperatorKind.EnumComparison
				? binary.Type.Equals(TypeSymbol.Bool.Identity) && binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">="
				: enumeration.IsFlags && binary.Type.Equals(binary.OperationType) && binary.Operator is "&" or "|" or "^";
		}

		var leftType = left is HirIntegerConversion leftConversion ? leftConversion.SourceType : left.Type;
		var rightType = right is HirIntegerConversion rightConversion ? rightConversion.SourceType : right.Type;
		return IsValidPrimitiveBinary(body.NativeIntegerBits, binary.OperationType, binary.Type, binary.Operator, binary.Builtin,
			binary.EdgeChecks, binary.UseUnsignedIntegerSemantics, leftType, rightType);
	}

	/// <summary>
	/// Validates the read/operate/writeback form using the same primitive edge
	/// contract as ordinary binary expressions. The left input is the place.
	/// </summary>
	private static bool IsValidCompoundAssignment(HirBody body, HirCompoundAssignment compound, TypeIdentity destination, HirValue right)
	{
		if (compound.Builtin is not (BuiltinBinaryOperatorKind.IntegerArithmetic or BuiltinBinaryOperatorKind.IntegerBitwise
			or BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical
			or BuiltinBinaryOperatorKind.FloatingArithmetic))
			return false;

		var operation = compound.OperationType;
		var validConversion = compound.LeftConversion switch
		{
			BinaryNumericConversionKind.None => destination.Equals(operation),
			BinaryNumericConversionKind.IntegerWidth => !destination.Equals(operation)
				&& ScalarPrimitiveFacts.IsInteger(destination) && ScalarPrimitiveFacts.IsInteger(operation),
			BinaryNumericConversionKind.FloatToDouble => destination.Equals(TypeSymbol.Float.Identity) && operation.Equals(TypeSymbol.Double.Identity),
			_ => false
		};
		if (!validConversion)
			return false;

		var rightType = right is HirIntegerConversion conversion ? conversion.SourceType : right.Type;
		return IsValidPrimitiveBinary(body.NativeIntegerBits, operation, operation, compound.Operator, compound.Builtin,
			compound.EdgeChecks, compound.UseUnsignedIntegerSemantics, destination, rightType);
	}

	internal static bool IsValidPrimitiveBinary(int nativeIntegerBits, TypeIdentity operationType, TypeIdentity resultType, string spelling,
		BuiltinBinaryOperatorKind builtin, HirIntegerEdgeChecks edgeChecks, bool useUnsignedIntegerSemantics,
		TypeIdentity leftType, TypeIdentity rightType)
	{
		var integer = ScalarPrimitiveFacts.IsInteger(operationType);
		var floating = ScalarPrimitiveFacts.IsFloating(operationType);
		var unsigned = integer && (!ScalarPrimitiveFacts.IsSignedInteger(leftType) || !ScalarPrimitiveFacts.IsSignedInteger(rightType));
		if (useUnsignedIntegerSemantics != unsigned)
			return false;
		var boolean = operationType.Equals(TypeSymbol.Bool.Identity);
		var sameResult = resultType.Equals(operationType);
		var boolResult = resultType.Equals(TypeSymbol.Bool.Identity);

		var valid = builtin switch
		{
			BuiltinBinaryOperatorKind.IntegerArithmetic => integer && sameResult && spelling is "+" or "-" or "*" or "/" or "%",
			BuiltinBinaryOperatorKind.IntegerBitwise => integer && sameResult && spelling is "&" or "|" or "^",
			BuiltinBinaryOperatorKind.IntegerComparison => integer && boolResult && spelling is "==" or "!=" or "<" or "<=" or ">" or ">=",
			BuiltinBinaryOperatorKind.ShiftLeft => integer && sameResult && spelling == "<<",
			BuiltinBinaryOperatorKind.ShiftRightArithmetic => integer && sameResult && spelling == ">>" && ScalarPrimitiveFacts.IsSignedInteger(leftType),
			BuiltinBinaryOperatorKind.ShiftRightLogical => integer && sameResult
				&& (spelling == ">>>" || spelling == ">>" && !ScalarPrimitiveFacts.IsSignedInteger(leftType)),
			BuiltinBinaryOperatorKind.FloatingArithmetic => floating && sameResult && spelling is "+" or "-" or "*" or "/" or "%",
			BuiltinBinaryOperatorKind.FloatingComparison => floating && boolResult && spelling is "==" or "!=" or "<" or "<=" or ">" or ">=",
			BuiltinBinaryOperatorKind.BooleanComparison => boolean && boolResult && spelling is "==" or "!=",
			BuiltinBinaryOperatorKind.BooleanLogicalAnd => boolean && boolResult && spelling == "&&",
			BuiltinBinaryOperatorKind.BooleanLogicalOr => boolean && boolResult && spelling == "||",
			_ => false
		};
		if (!valid)
			return false;

		var division = ScalarPrimitiveFacts.IsNumericInteger(operationType)
			&& builtin == BuiltinBinaryOperatorKind.IntegerArithmetic && spelling is "/" or "%";
		var shift = ScalarPrimitiveFacts.IsNumericInteger(operationType)
			&& builtin is BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical;
		var signedOverflow = division && !unsigned && ScalarPrimitiveFacts.IsSignedInteger(operationType);
		var edgeType = shift ? leftType : operationType;
		var width = division || shift ? ScalarPrimitiveFacts.IntegerWidth(edgeType, nativeIntegerBits) : 0;
		return edgeChecks == new HirIntegerEdgeChecks(division, signedOverflow, shift, width);
	}

	/// <summary>
	/// Postorder alone cannot prove lexical visibility or control ancestry.
	/// Walk the structured regions with live declaration and target sets;
	/// every nonparameter local must be introduced exactly once.
	/// </summary>
	private static bool VerifyLexicalScope(HirBody body)
	{
		var declared = body.Locals.Where(local => local.IsParameter).Select(local => local.Id).ToHashSet();
		var visible = new HashSet<HirLocalId>(declared);
		var targets = new Dictionary<HirRegionId, bool>();
		var unsafeDepth = body.AllowsUnsafe ? 1 : 0;
		var deferDepth = 0;
		return VisitRegion(body.Root) && declared.Count == body.Locals.Length;

		bool VisitRegion(HirRegion region, bool? isLoopTarget = null, bool isTryBody = false, HirOperationId? result = null)
		{
			var introduced = new List<HirLocalId>();
			if (isLoopTarget is { } loop)
				targets.Add(region.Id, loop);

			foreach (var id in region.Statements)
			{
				var operation = body.GetOperation(id);
				if (operation is HirTryStep && !isTryBody || !Visit(id))
					return false;

				var local = operation switch
				{
					HirDeclaration declaration => declaration.Local,
					HirHeapDeclaration allocation => allocation.Local,
					HirTryStep step => step.Local,
					_ => null
				};
				if (local is { } introducedLocal)
				{
					if (!declared.Add(introducedLocal) || !visible.Add(introducedLocal))
						return false;

					introduced.Add(introducedLocal);
				}
			}

			if (result is { } value && !Visit(value))
				return false;

			foreach (var local in introduced)
			{
				visible.Remove(local);
			}

			if (isLoopTarget is not null)
				targets.Remove(region.Id);

			return true;
		}

		bool VisitFor(HirFor loop)
		{
			var local = body.GetOperation(loop.Initializer) switch
			{
				HirDeclaration declaration => declaration.Local,
				HirHeapDeclaration allocation => allocation.Local,
				_ => throw new InvalidOperationException("Invalid verified for initializer.")
			};
			if (!Visit(loop.Initializer) || !declared.Add(local) || !visible.Add(local))
				return false;

			var valid = Visit(loop.Condition) && VisitRegion(loop.Body, true) && Visit(loop.Increment);
			visible.Remove(local);
			return valid;
		}

		bool VisitIf(HirIf branch)
		{
			if (!Visit(branch.Condition))
				return false;

			if (branch.PatternBinding is { } binding && (!declared.Add(binding) || !visible.Add(binding)))
				return false;

			if (!VisitRegion(branch.Then))
				return false;

			if (branch.PatternBinding is { } introduced)
				visible.Remove(introduced);

			return branch.Else is null || VisitRegion(branch.Else);
		}

		bool VisitSwitch(HirSwitch dispatch)
		{
			if (!Visit(dispatch.Subject) || !targets.TryAdd(dispatch.Exit, false))
				return false;

			try
			{
				foreach (var arm in dispatch.Arms)
				{
					if (arm.Binding is { } binding && (!declared.Add(binding) || !visible.Add(binding)))
						return false;

					if (!VisitRegion(arm.Body))
						return false;

					if (arm.Binding is { } introduced)
						visible.Remove(introduced);
				}

				return true;
			}
			finally
			{
				targets.Remove(dispatch.Exit);
			}
		}

		bool VisitForeach(HirForeach loop)
		{
			if (!Visit(loop.Collection) || loop.Iterator is { } iterator && !declared.Add(iterator)
				|| !declared.Add(loop.Item) || !visible.Add(loop.Item))
				return false;

			var valid = VisitRegion(loop.Body, true);
			visible.Remove(loop.Item);
			return valid;
		}

		bool VisitCatch(HirCatchValue catcher)
		{
			if (!Visit(catcher.Operand))
				return false;

			if (catcher.Handler is not { } handler)
				return Visit(catcher.Fallback);

			if (catcher.ErrorBinding is not { } binding || !declared.Add(binding) || !visible.Add(binding))
				return false;

			var valid = VisitRegion(handler, result: catcher.Fallback);
			visible.Remove(binding);
			return valid;
		}

		bool VisitCatchDiscard(HirCatchDiscard catcher)
		{
			if (!Visit(catcher.Operand))
				return false;

			if (catcher.ErrorBinding is not { } binding)
				return VisitRegion(catcher.Handler);

			if (!declared.Add(binding) || !visible.Add(binding))
				return false;

			var valid = VisitRegion(catcher.Handler);
			visible.Remove(binding);
			return valid;
		}

		bool VisitTry(HirTry attempt)
		{
			if (!VisitRegion(attempt.Body, isTryBody: true))
				return false;

			foreach (var handler in attempt.Catches)
			{
				if (handler.Binding is { } binding && (!declared.Add(binding) || !visible.Add(binding)))
					return false;

				if (!VisitRegion(handler.Body))
					return false;

				if (handler.Binding is { } introduced)
					visible.Remove(introduced);
			}

			return attempt.Finally is null || VisitRegion(attempt.Finally);
		}

		bool VisitBlock(HirBlock block)
		{
			if (block.IsUnsafe)
				unsafeDepth++;

			try
			{
				return VisitRegion(block.Body, block.IsBreakTarget ? false : null);
			}
			finally
			{
				if (block.IsUnsafe)
					unsafeDepth--;
			}
		}

		bool VisitDefer(HirDefer defer)
		{
			if (deferDepth != 0 || !defer.Captures.All(visible.Contains)
				|| defer.IsTargeted && !targets.ContainsKey(defer.Scope))
				return false;

			var outer = visible.ToArray();
			visible.Clear();
			visible.UnionWith(defer.Captures.Except(defer.OwnerCaptures.Select(capture => capture.Source)));
			foreach (var capture in defer.OwnerCaptures)
			{
				if (!declared.Add(capture.Destination) || !visible.Add(capture.Destination))
					return false;
			}

			deferDepth++;
			try
			{
				return VisitRegion(defer.Action);
			}
			finally
			{
				deferDepth--;
				visible.Clear();
				visible.UnionWith(outer);
			}
		}

		bool Visit(HirOperationId id)
		{
			if (deferDepth > 0 && body.GetOperation(id) is HirReturn or HirJump or HirTry)
				return false;

			return body.GetOperation(id) switch
			{
				HirLocalReference reference => visible.Contains(reference.Local),
				HirLocalPlace place => visible.Contains(place.Local),
				HirGlobalPlace global => !body.GlobalStorage[global.Global].IsForeign || unsafeDepth > 0,
				HirFieldPlace field => Visit(field.Receiver),
				HirUnionPayloadPlace payload => Visit(payload.Receiver),
				HirRawUnionFieldPlace rawField => unsafeDepth > 0 && Visit(rawField.Receiver),
				HirIndexPlace index => Visit(index.Receiver) && Visit(index.Index),
				HirSliceFromArray view => Visit(view.Array),
				HirSliceLength length => Visit(length.Slice),
				HirStringLength length => Visit(length.Value),
				HirStringClone clone => Visit(clone.Value),
				HirStringAsCString cString => Visit(cString.Value),
				HirStringAsUtf8Pointer utf8Pointer => Visit(utf8Pointer.Value),
				HirStringTryAsCString tryAsCString => Visit(tryAsCString.Value),
				HirStringByteView byteView => Visit(byteView.Value),
				HirStringScalarAt scalarAt => Visit(scalarAt.Value) && Visit(scalarAt.Index),
				HirStringInterpolation interpolation => interpolation.Segments.OfType<HirFormatterValue>()
					.All(segment => Visit(segment.Value)),
				HirSliceIndexPlace sliceIndex => Visit(sliceIndex.Slice) && Visit(sliceIndex.Index),
				HirRawIndexPlace rawIndex => unsafeDepth > 0 && Visit(rawIndex.Pointer) && Visit(rawIndex.Index),
				HirRawAddress address => unsafeDepth > 0 && Visit(address.Place),
				HirRawDereferencePlace rawDereference => unsafeDepth > 0 && Visit(rawDereference.Pointer),
				HirRawNull nil => unsafeDepth > 0 || body.StorageShapes.GetValueOrDefault(nil.Type) is HirDelegateShape { NativeAbi: not null },
				HirRawCast cast => Visit(cast.Operand),
				HirRawBinary rawBinary => Visit(rawBinary.Left) && Visit(rawBinary.Right),
				HirLoad load => Visit(load.Place),
				HirOwnedMove move => Visit(move.Place),
				HirIsLive query => visible.Contains(query.Array) && Visit(query.Index),
				HirBorrow borrow => Visit(borrow.Place),
				HirReferenceQualification qualification => Visit(qualification.Operand),
				HirDereferencePlace dereference => Visit(dereference.Reference),
				HirStructValue aggregate => aggregate.Fields.All(field => Visit(field.Value)),
				HirArrayValue array => array.Elements.All(Visit),
				HirArrayReplication replication => Visit(replication.Element),
				HirUnary unary => Visit(unary.Operand),
				HirMutation mutation => Visit(mutation.Place),
				HirIntegerConversion conversion => Visit(conversion.Operand),
				HirFloatingConversion conversion => Visit(conversion.Operand),
				HirBinary binary => Visit(binary.Left) && Visit(binary.Right),
				HirStringComparison comparison => Visit(comparison.Left) && Visit(comparison.Right),
				HirStringConcatenation concatenation => Visit(concatenation.Left) && Visit(concatenation.Right),
				HirStringView view => Visit(view.Storage),
				HirUserBinary user => Visit(user.Left) && Visit(user.Right),
				HirUserUnary userUnary => Visit(userUnary.Operand),
				HirEnumUnary enumUnary => (enumUnary.Kind != EnumUnaryKind.UncheckedIntegerToEnum || unsafeDepth > 0)
					&& (enumUnary.Kind != EnumUnaryKind.CheckedIntegerToEnum || unsafeDepth == 0) && Visit(enumUnary.Operand),
				HirConditional conditional => Visit(conditional.Condition) && Visit(conditional.Then) && Visit(conditional.Else),
				HirCoalesce coalesce => Visit(coalesce.Left) && Visit(coalesce.Right),
				HirOptionalChain chain => Visit(chain.Receiver) && chain.Arguments.All(Visit),
				HirOptionValue { Payload: { } payload } => Visit(payload),
				HirOptionPayload payload => Visit(payload.Option),
				HirResultValue { Payload: { } payload } => Visit(payload),
				HirUnionValue { Payload: { } payload } => Visit(payload),
				HirRawUnionValue rawValue => Visit(rawValue.Value),
				HirVariantTest test => Visit(test.Operand),
				HirCatchValue catcher => VisitCatch(catcher),
				HirCatchDiscard catcher => VisitCatchDiscard(catcher),
				HirBoundMethodDelegate method => Visit(method.ReceiverBorrow),
				HirLambda lambda => lambda.Captures.All(Visit),
				HirNativeFunctionAddress => unsafeDepth > 0,
				HirInlineAsm assembly => unsafeDepth > 0 && assembly.Operands.All(operand => operand.Input is { } input
					? Visit(input) : operand.Output is { } output && visible.Contains(output)),
				HirCall call => (!call.Selection.IsNative || call.Selection.IsSafeExportCall || call.Selection.IsSafeNativeImport
					|| call.Selection.IsSafeStandaloneExtern || unsafeDepth > 0) && (call.ReceiverPlace is null || Visit(call.ReceiverPlace.Value))
					&& (call.DelegateValue is null || Visit(call.DelegateValue.Value)) && call.Arguments.All(Visit),
				HirAssignment assignment => Visit(assignment.Value) && Visit(assignment.Place),
				HirOwnedReplace replacement => Visit(replacement.Place) && Visit(replacement.Value),
				HirOwnedExternalStore externalStore => Visit(externalStore.Place) && Visit(externalStore.Value),
				HirUnionStore store => Visit(store.Value) && Visit(store.Place),
				HirCompoundAssignment compound => Visit(compound.Place) && Visit(compound.Right),
				HirTryStep step => Visit(step.Call) && (step.Place is null || Visit(step.Place.Value)),
				HirTry attempt => VisitTry(attempt),
				HirHeapDeclaration allocation => Visit(allocation.Operand),
				HirDeclaration declaration => (body.StorageShapes.GetValueOrDefault(body.Locals[declaration.Local.Ordinal].Type) is not HirRawPointerShape || unsafeDepth > 0)
					&& (declaration.Initializer is null || Visit(declaration.Initializer.Value)),
				HirReturn { Value: { } value } returned => returned.TransferredBackings.All(visible.Contains) && Visit(value),
				HirExpressionStatement statement => Visit(statement.Value),
				HirDiscard discard => Visit(discard.Value),
				HirConsoleFormat formatting => Visit(formatting.Value),
				HirFormatterWrite write => visible.Contains(write.Receiver)
					&& write.Segments.OfType<HirFormatterValue>().All(segment => Visit(segment.Value)),
				HirBlock block => VisitBlock(block),
				HirDefer defer => VisitDefer(defer),
				HirIf branch => VisitIf(branch),
				HirSwitch dispatch => VisitSwitch(dispatch),
				HirWhile loop => Visit(loop.Condition) && VisitRegion(loop.Body, true),
				HirFor loop => VisitFor(loop),
				HirForeach loop => VisitForeach(loop),
				HirJump jump => targets.TryGetValue(jump.Target, out var isLoop) && (!jump.IsContinue || isLoop),
				_ => true
			};
		}
	}
}
