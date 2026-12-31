using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Verifies typed operations and lexical regions without consulting syntax or resolving
/// a callable again. Later operation families extend this exhaustive boundary.
/// </summary>
internal static class HirVerifier
{
	/// <summary>
	/// Records the body, operation and stage of one compiler-invariant verification failure.
	/// </summary>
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

	/// <summary>
	/// Tracks the active operation and verifier stage so failures name the
	/// earliest boundary that rejected the body.
	/// </summary>
	private sealed class ValidationTrace
	{
		/// <summary>
		/// Gets the operation currently being verified, when the failure belongs to one operation.
		/// </summary>
		internal HirOperation? Operation { get; private set; }

		/// <summary>
		/// Gets the verifier stage active when the latest failure was detected.
		/// </summary>
		internal string Stage { get; private set; } = "origins";

		/// <summary>
		/// Records that validation entered the given operation and stage.
		/// </summary>
		internal void BeginOperation(HirOperation operation, string stage = "operations")
		{
			Operation = operation;
			Stage = stage;
		}

		/// <summary>
		/// Records that validation entered a body-wide stage without a current operation.
		/// </summary>
		internal void BeginStage(string stage)
		{
			Operation = null;
			Stage = stage;
		}

		/// <summary>
		/// Records the schedule and region ownership verification stage.
		/// </summary>
		internal void BeginSchedule()
		{
			Stage = "schedule";
		}

		/// <summary>
		/// Records the lexical scope verification stage.
		/// </summary>
		internal void BeginScope()
		{
			Stage = "scope";
		}

		/// <summary>
		/// Converts the current trace state into a deterministic failure diagnostic for the body.
		/// </summary>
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

	/// <summary>
	/// Verifies a frozen body under the ordinary publication backing-transfer rules.
	/// </summary>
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

		// <summary>
		// Validates one primary origin against the body extent and active chain set.
		// </summary>
		bool Valid(HirOrigin origin)
		{
			return VerifyOriginChain(origin, revision, extent, active, primary: true);
		}

		if (!Valid(body.Root.Origin))
			return false;

		if (body.LambdaOrigin is { } lambdaOrigin)
		{
			if (lambdaOrigin is not HirGeneratedOrigin
				{
					Purpose: HirGeneratedPurpose.LambdaBody,
					Role: HirGeneratedRole.ClosureBody
				})
			{
				return false;
			}

			if (!Valid(lambdaOrigin))
			{
				return false;
			}
		}

		foreach (var local in body.Locals)
		{
			if (!Valid(local.Origin))
				return false;
		}

		foreach (var operation in body.Operations)
		{
			trace?.BeginOperation(operation, "origins");

			if (!Valid(operation.Origin))
			{
				return false;
			}

			if (!VerifyOperationOrigins(operation, Valid, ValidateSelectionArgument))
			{
				return false;
			}

			if (!MatchesSelectionQueryRevision(body, operation))
			{
				return false;
			}
		}

		if (body.ForwardingThunk is not null)
		{
			if (body.Root.Origin is not HirGeneratedOrigin
				{
					Purpose: HirGeneratedPurpose.ForwardingThunk,
					Role: HirGeneratedRole.ForwardingAdapter
				})
			{
				return false;
			}
		}

		if (body.ConstructorOwner is not null)
		{
			if (!MatchesGeneratedBodyRoot(body.Root.Origin, HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody))
			{
				return false;
			}
		}

		if (body.DestructorOwner is not null)
		{
			if (!MatchesGeneratedBodyRoot(body.Root.Origin, HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody))
			{
				return false;
			}
		}

		return true;

		// <summary>
		// Validates one selected call argument origin and its defaulted-origin relationship.
		// </summary>
		bool ValidateSelectionArgument(HirCallArgument argument)
		{
			if (!Valid(argument.Origin))
			{
				return false;
			}

			if (argument.Origin is not HirDefaultedOrigin defaulted)
			{
				return true;
			}

			if (defaulted.ParameterOrdinal != argument.ParameterOrdinal)
			{
				return false;
			}

			if (defaulted.ParameterOrdinal < 0)
			{
				return false;
			}

			if (defaulted.ParameterOrigin is not HirWrittenOrigin)
			{
				return false;
			}

			if (defaulted.CallOrigin is not HirWrittenOrigin)
			{
				return false;
			}

			return !Equals(defaulted.ParameterOrigin, defaulted.CallOrigin);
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

		if (body.ScopeTree.IsDefaultOrEmpty || body.SourceMap.IsDefault || body.Parameters.IsDefault)
		{
			return false;
		}

		if (body.DiagnosticReferences.IsDefault || body.GeneratedBodyRequests.IsDefault)
		{
			return false;
		}

		if (!Equals(body.Status, HirBodyStatus.ValidConcrete) || !body.DiagnosticReferences.IsEmpty)
		{
			return false;
		}

		if (body.BodyInstanceId is not { Snapshot: not null } instance || instance.Ordinal < 0)
		{
			return false;
		}

		if (body.EnvironmentId is not { Snapshot: not null } environment)
		{
			return false;
		}

		if (environment.Snapshot is null)
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(environment.ResolutionKey) || environment.SubstitutionKey is null)
		{
			return false;
		}

		if (!environment.Snapshot.IsSame(instance.Snapshot))
		{
			return false;
		}

		if (body.DeclarationEnvironment is not { } declarationEnvironment)
		{
			return false;
		}

		if (declarationEnvironment.FilePath is null || declarationEnvironment.Substitution is null)
		{
			return false;
		}

		if (body.Substitution is null)
		{
			return false;
		}

		if (!string.Equals(environment.SubstitutionKey, body.Substitution.Key, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(declarationEnvironment.Substitution.Key, body.Substitution.Key, StringComparison.Ordinal))
		{
			return false;
		}

		if (!VerifyScopeTree(body, instance.Snapshot))
		{
			return false;
		}

		if (!VerifyBodyRequests(body, instance))
		{
			return false;
		}

		if (body.SourceMap.Length != body.Operations.Length)
		{
			return false;
		}

		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			trace?.BeginOperation(operation, "metadata");
			var entry = body.SourceMap[index];
			var operationId = new HirOperationId(body.Revision, index);
			var originId = new HirSourceOriginId(body.Revision, index);

			if (operation is null || entry is null)
			{
				return false;
			}

			if (!HirOperationCatalog.TryGetDescriptor(operation.GetType(), out var descriptor))
			{
				return false;
			}

			if (!HirOperationCatalog.IsWellFormed(descriptor))
			{
				return false;
			}

			if (operation.ValueCategory != descriptor.ResultCategory)
			{
				return false;
			}

			if (operation.SafetyContext != (body.AllowsUnsafe ? HirSafetyContext.CheckedUnsafe : HirSafetyContext.CheckedSafe))
			{
				return false;
			}

			if (operation.RequiredObligations.IsDefault)
			{
				return false;
			}

			if (!operation.RequiredObligations.SequenceEqual(descriptor.RequiredObligations))
			{
				return false;
			}

			if (operation.DischargePhase != descriptor.DischargePhase || operation.OriginId != originId)
			{
				return false;
			}

			if (entry.Id != originId || entry.Operation != operationId)
			{
				return false;
			}

			if (!ReferenceEquals(entry.Origin, operation.Origin))
			{
				return false;
			}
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
		if (root is null)
		{
			return false;
		}

		if (root.Id != new HirScopeId(body.Revision, 0) || root.Parent is not null)
		{
			return false;
		}

		if (root.Kind is not (HirScopeKind.Body or HirScopeKind.Lambda or HirScopeKind.Forwarding))
		{
			return false;
		}

		if (root.Region != body.Root.Id)
		{
			return false;
		}

		if (body.LambdaOrigin is not null && root.Kind != HirScopeKind.Lambda)
		{
			return false;
		}

		if (body.ForwardingThunk is not null && root.Kind != HirScopeKind.Forwarding)
		{
			return false;
		}

		if (body.LambdaOrigin is null && body.ForwardingThunk is null && root.Kind != HirScopeKind.Body)
		{
			return false;
		}

		if (body.Locals.IsDefault || body.Parameters.IsDefault)
		{
			return false;
		}

		if (body.Parameters.Length != body.Signature.Parameters.Length)
		{
			return false;
		}

		if (!root.Parameters.SequenceEqual(body.Parameters))
		{
			return false;
		}

		for (var index = 0; index < body.Parameters.Length; index++)
		{
			var parameter = body.Parameters[index];
			if (parameter != new HirLocalId(body.Revision, index) || !body.Locals[index].IsParameter)
			{
				return false;
			}
		}

		var seenLocals = new HashSet<HirLocalId>();
		for (var scopeIndex = 0; scopeIndex < scopes.Length; scopeIndex++)
		{
			var scope = scopes[scopeIndex];
			if (scope is null)
			{
				return false;
			}

			if (scope.Id != new HirScopeId(body.Revision, scopeIndex))
			{
				return false;
			}

			if (scopeIndex > 0)
			{
				if (scope.Parent is not { } parent)
				{
					return false;
				}

				if (parent.Revision != body.Revision || parent.Ordinal < 0 || parent.Ordinal >= scopeIndex)
				{
					return false;
				}
			}

			if (scope.Locals.IsDefault || scope.Parameters.IsDefault)
			{
				return false;
			}

			if (scope.Region is { } region)
			{
				if (region.Revision != body.Revision || region.Ordinal < 0)
				{
					return false;
				}
			}

			if (scopeIndex > 0)
			{
				if (scope.Kind is HirScopeKind.Body or HirScopeKind.Lambda or HirScopeKind.Forwarding)
				{
					return false;
				}
			}

			var scopeLocals = new HashSet<HirLocalId>();
			foreach (var localId in scope.Locals)
			{
				if (localId.Revision != body.Revision)
				{
					return false;
				}

				if (localId.Ordinal < 0 || localId.Ordinal >= body.Locals.Length)
				{
					return false;
				}

				if (!scopeLocals.Add(localId))
				{
					return false;
				}

				if (!seenLocals.Add(localId))
				{
					return false;
				}
			}

			foreach (var parameterId in scope.Parameters)
			{
				if (!scopeLocals.Contains(parameterId))
				{
					return false;
				}

				if (parameterId.Revision != body.Revision)
				{
					return false;
				}

				if (parameterId.Ordinal < 0 || parameterId.Ordinal >= body.Locals.Length)
				{
					return false;
				}

				if (!body.Locals[parameterId.Ordinal].IsParameter)
				{
					return false;
				}
			}
		}

		if (seenLocals.Count != body.Locals.Length)
		{
			return false;
		}

		return body.Locals.All(local => local.Id.Revision == body.Revision);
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
			if (request is null)
			{
				return false;
			}

			if (request.InstanceId is not { Snapshot: not null } nested)
			{
				return false;
			}

			if (!instance.Snapshot.IsSame(nested.Snapshot))
			{
				return false;
			}

			if (nested == instance || nested.Ordinal < 0)
			{
				return false;
			}

			if (request.Callable is null)
			{
				return false;
			}

			if (request.Origin is not HirGeneratedOrigin generated)
			{
				return false;
			}

			if (generated.Purpose != request.Purpose || generated.Role != request.Role)
			{
				return false;
			}

			if (!seen.Add(request.InstanceId))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Verifies selection origins for operations that carry call selections.
	/// </summary>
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
				if (step.Selection.Origin is not HirWrittenOrigin)
				{
					return false;
				}

				if (!VerifySelectionOrigins(step.Selection.Selection, validateOrigin, validateArgument))
				{
					return false;
				}

				return step.Selection.ErrorCleanup.All(origin => origin is HirWrittenOrigin);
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
		if (selection is null)
		{
			return true;
		}

		if (selection.QueryRevision is not { } revision)
		{
			return false;
		}

		return revision.IsSame(extent.Revision);
	}

	/// <summary>
	/// Validates the receiver and argument origins carried by one call selection.
	/// </summary>
	private static bool VerifySelectionOrigins(HirCallSelection selection, Func<HirOrigin, bool> validateOrigin,
		Func<HirCallArgument, bool> validateArgument)
	{
		if (selection.Receiver is { } receiver)
		{
			if (!validateOrigin(receiver.Origin))
			{
				return false;
			}
		}

		return selection.Arguments.All(validateArgument);
	}

	/// <summary>
	/// Validates an operation origin against the body source extent when one exists.
	/// </summary>
	private static bool PrimaryOriginIsValid(HirBody body, HirOrigin origin)
	{
		if (body.SourceExtent is not { } extent)
		{
			return false;
		}

		return VerifyOriginChain(origin, extent.Revision, extent,
			new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance), primary: true);
	}

	/// <summary>
	/// Validates an origin chain while tracking active recursive nodes to reject cycles.
	/// </summary>
	private static bool VerifyOriginChain(HirOrigin? origin, HirSnapshotRevision revision,
		HirWrittenOrigin? primaryExtent, HashSet<HirOrigin> active, bool primary)
	{
		if (origin is null)
		{
			return false;
		}

		if (!active.Add(origin))
		{
			return false;
		}

		try
		{
			switch (origin)
			{
				case HirWrittenOrigin written:
					if (!written.Revision.IsSame(revision))
					{
						return false;
					}

					if (string.IsNullOrWhiteSpace(written.DocumentId.FilePath))
					{
						return false;
					}

					if (written.Span.Start < 0 || written.Span.Length < 0)
					{
						return false;
					}

					if (written.Span.Length == 0 && !IsMetadataDocument(written.DocumentId.FilePath))
					{
						return false;
					}

					if (primary && primaryExtent is not null)
					{
						if (written.Span.Length == 0)
						{
							return false;
						}

						if (!string.Equals(written.DocumentId.FilePath, primaryExtent.DocumentId.FilePath, StringComparison.Ordinal))
						{
							return false;
						}

						if (written.Span.Start < primaryExtent.Span.Start || written.Span.End > primaryExtent.Span.End)
						{
							return false;
						}
					}

					return true;

				case HirGeneratedOrigin generated:
					if (!IsKnownGeneratedPair(generated.Purpose, generated.Role))
					{
						return false;
					}

					if (generated.TriggerOrigin is null)
					{
						return false;
					}

					return VerifyOriginChain(generated.TriggerOrigin, revision, primaryExtent, active, primary);

				case HirInstantiatedOrigin instantiated:
					if (instantiated.InstanceKey.IsDependent)
					{
						return false;
					}

					if (instantiated.Definition is null)
					{
						return false;
					}

					if (!VerifyOriginChain(instantiated.Definition, revision, primaryExtent, active, primary))
					{
						return false;
					}

					if (instantiated.DemandOrigin is null)
					{
						return true;
					}

					return VerifyOriginChain(instantiated.DemandOrigin, revision, primaryExtent, active, primary: false);

				case HirDefaultedOrigin defaulted:
					if (defaulted.ParameterOrdinal < 0)
					{
						return false;
					}

					if (defaulted.ParameterOrigin is not HirWrittenOrigin parameterOrigin)
					{
						return false;
					}

					if (defaulted.CallOrigin is not HirWrittenOrigin callOrigin)
					{
						return false;
					}

					if (Equals(parameterOrigin, callOrigin))
					{
						return false;
					}

					if (!VerifyOriginChain(callOrigin, revision, primaryExtent, active, primary))
					{
						return false;
					}

					return VerifyOriginChain(parameterOrigin, revision, primaryExtent, active, primary: false);

				default:
					return false;
			}
		}
		finally
		{
			active.Remove(origin);
		}
	}

	/// <summary>
	/// Checks whether a written child span lies inside the parent written span in the same document.
	/// </summary>
	private static bool IsInsideOrigin(HirOrigin parent, HirWrittenOrigin child)
	{
		if (!string.Equals(child.DocumentId.FilePath, parent.FilePath, StringComparison.Ordinal))
		{
			return false;
		}

		if (child.Span.Start < parent.Span.Start)
		{
			return false;
		}

		return child.Span.End <= parent.Span.End;
	}

	/// <summary>
	/// Reports whether a file path denotes a metadata document rather than a source document.
	/// </summary>
	private static bool IsMetadataDocument(string filePath)
	{
		return filePath.StartsWith("<package:", StringComparison.Ordinal);
	}

	/// <summary>
	/// Reports whether a generated purpose and role form an admitted compiler-authored pair.
	/// </summary>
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

	/// <summary>
	/// Checks that a generated body root uses the requested purpose and role, while
	/// instantiated origins remain admissible.
	/// </summary>
	private static bool MatchesGeneratedBodyRoot(HirOrigin origin, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		if (origin is HirGeneratedOrigin generated)
		{
			if (generated.Purpose != purpose)
			{
				return false;
			}

			return generated.Role == role;
		}

		return origin is HirInstantiatedOrigin;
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

	/// <summary>
	/// Verifies the canonical metadata, storage domains, lexical regions, and every
	/// typed operation of a frozen body in validation order.
	/// </summary>
	private static bool ValidateCore(HirBody body, bool inferBackingTransfers, ValidationTrace? trace)
	{
		if (!VerifyBodyOrigins(body, trace))
		{
			return false;
		}

		if (!VerifyCanonicalBodyMetadata(body, trace))
		{
			return false;
		}

		if (body.NativeIntegerBits is not (32 or 64))
		{
			return false;
		}

		if (!VerifyStorageShapes(body))
		{
			return false;
		}

		if (body.Signature.Callable.IsDependent)
		{
			return false;
		}

		if (!IsReturnStorage(body, body.Signature.ReturnType))
		{
			if (body.LambdaOrigin is not null || body.ForwardingThunk is not null)
			{
				return false;
			}

			if (!IsReferenceReturnStorage(body, body.Signature.ReturnType) && !IsNullableBackingReturn(body))
			{
				return false;
			}
		}

		if (!MatchesArrayState(body, body.Signature.ReturnType, body.Signature.ReturnArrayState))
		{
			return false;
		}

		if (body.Locals.Length < body.Signature.Parameters.Length)
		{
			return false;
		}

		if (body.Specialization is { } specialization)
		{
			if (specialization.IsDependent)
			{
				return false;
			}

			if (!ReferenceEquals(specialization.Universe, body.Signature.Callable.Universe))
			{
				return false;
			}
		}

		if (body.NativeExport is { } export)
		{
			if (string.IsNullOrWhiteSpace(export.LinkageName))
			{
				return false;
			}

			if (body.Receiver is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null)
			{
				return false;
			}

			if (body.LambdaOrigin is not null || body.ForwardingThunk is not null || body.Specialization is not null)
			{
				return false;
			}

			if (body.Signature.Parameters.Any(parameter => !IsNativeExportParameter(parameter)))
			{
				return false;
			}

			var parameterTypes = body.Signature.Parameters.Select(parameter => parameter.Type);
			if (!export.Abi.MatchesNativeSourceSignature(body.Signature.ReturnType, parameterTypes))
			{
				return false;
			}
		}

		if (body.LambdaOrigin is null && !body.CaptureSlots.IsEmpty)
		{
			return false;
		}

		if (body.LambdaOrigin is { } lambdaOrigin)
		{
			if (body.Receiver is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null)
			{
				return false;
			}

			if (body.Delegation is not null || body.AllowsUnsafe || lambdaOrigin.FilePath != body.Root.Origin.FilePath)
			{
				return false;
			}
		}

		if (body.Locals.Length < body.Signature.Parameters.Length + body.CaptureSlots.Length)
		{
			return false;
		}

		if (body.ForwardingThunk is { } thunk)
		{
			if (body.LambdaOrigin is not null || body.Receiver is not null)
			{
				return false;
			}

			if (body.ConstructorOwner is not null || body.DestructorOwner is not null || body.Delegation is not null)
			{
				return false;
			}

			if (body.AllowsUnsafe || body.Specialization is not null || !body.CaptureSlots.IsEmpty)
			{
				return false;
			}

			if (body.Locals.Length != body.Signature.Parameters.Length + (thunk.ContextReceiver.HasValue ? 1 : 0))
			{
				return false;
			}

			if (thunk.ContextReceiver is { } contextSlot)
			{
				if (contextSlot != new HirLocalId(body.Revision, body.Signature.Parameters.Length))
				{
					return false;
				}
			}
		}

		var heapLocals = body.Operations
			.OfType<HirHeapDeclaration>()
			.Select(allocation => allocation.Local)
			.ToHashSet();
		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			if (local.Id != new HirLocalId(body.Revision, index) || !IsStorage(body, local.Type))
			{
				return false;
			}

			if (local.Origin.FilePath != body.Root.Origin.FilePath || local.Origin.DefaultParameter is not null)
			{
				return false;
			}

			if (local.AllowsProjectionWrite)
			{
				if (local.IsMutable || local.IsHeapAllocated)
				{
					return false;
				}

				if (body.StorageShapes.GetValueOrDefault(local.Type) is not (HirStructShape { Destructor: null } or HirArrayShape or HirRawUnionShape))
				{
					return false;
				}
			}

			var parameter = index < body.Signature.Parameters.Length;
			var captureIndex = index - body.Signature.Parameters.Length;
			var capture = captureIndex >= 0 && captureIndex < body.CaptureSlots.Length;
			if (local.IsHeapAllocated != heapLocals.Contains(local.Id))
			{
				return false;
			}

			if (local.IsHeapAllocated && local.IsParameter)
			{
				return false;
			}

			var thunkContext = body.ForwardingThunk?.ContextReceiver == local.Id;
			if (thunkContext)
			{
				if (local.IsMutable || body.StorageShapes.GetValueOrDefault(local.Type) is not HirReferenceShape { IsMutable: false })
				{
					return false;
				}
			}

			if (local.IsParameter != (parameter || capture || thunkContext))
			{
				return false;
			}

			if (parameter)
			{
				if (!local.Type.Equals(body.Signature.Parameters[index].Type) || local.IsMutable)
				{
					return false;
				}

				if (!IsValidParameter(body, body.Signature.Parameters[index]))
				{
					return false;
				}
			}

			if (capture)
			{
				var slot = body.CaptureSlots[captureIndex];
				if (slot.Local != local.Id || local.IsMutable)
				{
					return false;
				}

				if (!slot.Type.Equals(local.Type))
				{
					return false;
				}

				if (!HirCopyableCallValue.SupportsCaptureStorage(slot.Type, body.StorageShapes))
				{
					return false;
				}

				if (slot.Mode is not (LambdaCaptureMode.Default or LambdaCaptureMode.Move or LambdaCaptureMode.Ref))
				{
					return false;
				}
			}
		}

		if (body.Receiver is { } receiverLocal)
		{
			if (body.Signature.Parameters.IsEmpty)
			{
				return false;
			}

			if (receiverLocal != body.Locals[0].Id)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape)
			{
				return false;
			}
		}

		if (body.ConstructorOwner is { } owner)
		{
			if (body.Receiver is null)
			{
				return false;
			}

			if (!body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape { IsMutable: true } constructorReference)
			{
				return false;
			}

			if (!constructorReference.Referent.Equals(owner))
			{
				return false;
			}

			if (!IsConstructionStorage(body, owner))
			{
				return false;
			}
		}

		if (body.Delegation is { } delegation)
		{
			if (body.ConstructorOwner is null || body.Root.Statements.IsEmpty)
			{
				return false;
			}

			if (body.Root.Statements[0] != delegation)
			{
				return false;
			}

			if (!ReferenceEquals(delegation.Revision, body.Revision))
			{
				return false;
			}

			if (delegation.Ordinal < 0 || delegation.Ordinal >= body.Operations.Length)
			{
				return false;
			}

			if (body.Operations[delegation.Ordinal] is not HirExpressionStatement)
			{
				return false;
			}
		}

		if (body.DestructorOwner is { } destructorOwner)
		{
			if (body.ConstructorOwner is not null || body.Delegation is not null)
			{
				return false;
			}

			if (body.Receiver is null)
			{
				return false;
			}

			if (body.Signature.Parameters.Length != 1)
			{
				return false;
			}

			if (!body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape destructorReference)
			{
				return false;
			}

			if (!destructorReference.Referent.Equals(destructorOwner))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(destructorOwner) is not HirStructShape { Destructor: { } destructor })
			{
				return false;
			}

			if (!destructor.Equals(body.Signature.Callable))
			{
				return false;
			}

			if (body.Locals.Any(local => local.Type.Equals(destructorOwner)))
			{
				return false;
			}
		}

		if (body.GlobalStorage.Any(pair => !IsValidGlobalStorageEntry(body, pair)))
		{
			return false;
		}

		var uses = new int[body.Operations.Length];
		var regionIds = new HashSet<HirRegionId>();
		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			trace?.BeginOperation(operation);
			if (operation.Id != new HirOperationId(body.Revision, index))
			{
				return false;
			}

			if (!PrimaryOriginIsValid(body, operation.Origin))
			{
				return false;
			}

			if ((operation is HirDefault) != (operation.Origin is HirDefaultedOrigin))
			{
				return false;
			}

			if (operation is HirPlace sinkPlace && IsFormatterStorage(body, sinkPlace.Type))
			{
				if (sinkPlace is not HirLocalPlace)
				{
					return false;
				}

				if (body.StorageShapes.GetValueOrDefault(sinkPlace.Type) is not HirFormatterShape)
				{
					return false;
				}
			}

			if (operation is HirValue sinkValue && IsFormatterStorage(body, sinkValue.Type))
			{
				if (sinkValue is not HirBorrow)
				{
					return false;
				}

				if (body.StorageShapes.GetValueOrDefault(sinkValue.Type) is not HirReferenceShape)
				{
					return false;
				}
			}

			if (operation is HirValue value)
			{
				if (!IsStorage(body, value.Type) && !value.Type.Equals(TypeSymbol.Void.Identity))
				{
					return false;
				}

				if (value.Type.Equals(body.DestructorOwner))
				{
					return false;
				}

				if (IsOwned(body, value.Type) && !IsAdmittedOwnedValue(body, value))
				{
					return false;
				}
			}

			// <summary>
			// Resolves and consumes one earlier operation reference while rejecting
			// opaque sink and heap-owner uses that do not transfer ownership.
			// </summary>
			HirOperation? Use(HirOperationId id)
			{
				if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= index)
				{
					return null;
				}

				var used = body.Operations[id.Ordinal];
				// Opaque sinks can only supply an explicit borrow to an ordinary
				// call. Their value representation is never materialized.
				if (used is HirPlace sink && IsFormatterStorage(body, sink.Type))
				{
					if (operation is not HirBorrow)
					{
						return null;
					}
				}

				if (used is HirValue borrowedSink && IsFormatterStorage(body, borrowedSink.Type))
				{
					if (operation is not HirCall sinkCall)
					{
						return null;
					}

					if (sinkCall.Selection.IsNative)
					{
						return null;
					}

					if (sinkCall.Selection.IsDelegate)
					{
						return null;
					}

					if (!sinkCall.Arguments.Contains(id))
					{
						return null;
					}
				}

				// Heap backing remains a unique allocation obligation. A
				// field projection, checked borrow or selected reference
				// receiver uses the existing object, not a second owner.
				// Value iteration over a scalar heap slice reads its descriptor
				// without transferring or publishing the allocation.
				// Call capability and lifetime are checked independently.
				if (used is HirLocalPlace heapPlace && Local(heapPlace.Local) is { IsHeapAllocated: true })
				{
					if (IsRejectedHeapPlaceUse(body, heapPlace, operation, id))
					{
						return null;
					}
				}

				if (used is HirLocalReference heapValue && Local(heapValue.Local) is { IsHeapAllocated: true })
				{
					if (operation is not (HirSliceIndexPlace or HirSliceLength or HirReturn or HirForeach or HirOptionValue))
					{
						return null;
					}
				}

				if (used is HirFormDefault { Formation: FormationContextKind.Embedded })
				{
					if (operation is not HirStructValue)
					{
						return null;
					}
				}

				if (used is HirConstructionPlace)
				{
					if (operation is not HirCall constructor)
					{
						return null;
					}

					if (constructor.ReceiverPlace != id)
					{
						return null;
					}

					if (constructor.Selection.Receiver?.Source.Kind != HirReceiverKind.ConstructorDestination)
					{
						return null;
					}
				}

				if (used is HirValue ownedValue && IsOwned(body, ownedValue.Type))
				{
					if (operation is not (HirDeclaration or HirHeapDeclaration or HirOwnedReplace or HirOwnedExternalStore or HirCall or HirReturn or HirStructValue or HirArrayValue
						or HirOptionValue or HirResultValue or HirUnionValue or HirUnionStore
						or HirDiscard or HirExpressionStatement or HirConditional or HirCoalesce or HirCatchValue or HirCatchDiscard or HirTryStep
						or HirStringComparison or HirStringConcatenation or HirStringLength or HirStringClone or HirStringAsCString or HirStringAsUtf8Pointer
						or HirStringTryAsCString or HirStringByteView or HirStringScalarAt or HirStringInterpolation
						or HirForeach { CollectionIsStringChars: true } or HirConsoleFormat or HirFormatterWrite
						or HirVariantTest or HirSwitch or HirRawCast))
					{
						return null;
					}
				}

				uses[id.Ordinal]++;

				return used;
			}

			// <summary>
			// Resolves one earlier operation reference as a typed value operand.
			// </summary>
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
				case HirTypeDescriptor descriptor when IsValidTypeDescriptorOperation(body, descriptor):
				case HirLayoutConstant layout when IsValidLayoutConstant(body, layout):
					break;

				case HirDefault argument when IsValidDefault(body, argument):
					break;

				case HirFormDefault formation when IsSupportedFormDefault(body, formation):
					break;

				case HirLocalReference reference when Local(reference.Local) is { } local && local.Type.Equals(reference.Type):
					break;

				case HirOwnedMove move:
					if (!IsOwned(body, move.Type))
					{
						return false;
					}

					if (Use(move.Place) is not HirPlace movedPlace)
					{
						return false;
					}

					if (!movedPlace.Type.Equals(move.Type))
					{
						return false;
					}

					if (!MatchesOwnedSourcePlace(body, movedPlace, move.RuntimeSelected))
					{
						return false;
					}

					if (move.Origin != movedPlace.Origin)
					{
						return false;
					}

					if (!OwnershipArrayStatePlan.Matches(move.ArrayState, body.StorageShapes.GetValueOrDefault(move.Type)))
					{
						return false;
					}

					break;

				case HirIsLive query:
					{
						if (!query.Type.Equals(TypeSymbol.Bool.Identity))
						{
							return false;
						}

						if (Local(query.Array) is not { } queriedArray)
						{
							return false;
						}

						if (!queriedArray.IsParameter && !queriedArray.IsMutable)
						{
							return false;
						}

						if (body.StorageShapes.GetValueOrDefault(queriedArray.Type) is not HirArrayShape array)
						{
							return false;
						}

						if (!IsOwned(body, array.Element))
						{
							return false;
						}

						if (query.Extent != array.Extent)
						{
							return false;
						}

						if (Operand(query.Index) is not { } queriedIndex)
						{
							return false;
						}

						if (!ScalarPrimitiveFacts.IsInteger(queriedIndex.Type))
						{
							return false;
						}

						break;
					}

				case HirUnary unary:
					if (Operand(unary.Operand) is not { } unaryOperand)
					{
						return false;
					}

					if (unary.Selection.IsMutation)
					{
						return false;
					}

					if (!unary.Selection.IsValid())
					{
						return false;
					}

					if (!unaryOperand.Type.Equals(unary.Selection.OperandType))
					{
						return false;
					}

					if (!unary.Type.Equals(unary.Selection.ResultType))
					{
						return false;
					}

					break;

				case HirMutation mutation:
					if (Use(mutation.Place) is not HirPlace { IsWritable: true } mutationPlace)
					{
						return false;
					}

					if (mutationPlace is HirUnionPayloadPlace or HirConstructionPlace)
					{
						return false;
					}

					if (!mutation.Selection.IsMutation)
					{
						return false;
					}

					if (!mutation.Selection.IsValid())
					{
						return false;
					}

					if (!mutationPlace.Type.Equals(mutation.Selection.OperandType))
					{
						return false;
					}

					if (!mutation.Type.Equals(mutation.Selection.ResultType))
					{
						return false;
					}

					break;

				case HirIntegerConversion conversion:
					if (Operand(conversion.Operand) is not { } original)
					{
						return false;
					}

					if (!original.Type.Equals(conversion.SourceType))
					{
						return false;
					}

					if (!ScalarPrimitiveFacts.IsInteger(conversion.SourceType))
					{
						return false;
					}

					if (!ScalarPrimitiveFacts.IsInteger(conversion.Type))
					{
						return false;
					}

					if (conversion.SourceType.Equals(conversion.Type))
					{
						return false;
					}

					if (original.Origin != conversion.Origin)
					{
						return false;
					}

					break;

				case HirFloatingConversion floatingConversion:
					if (Operand(floatingConversion.Operand) is not { } floatingSource)
					{
						return false;
					}

					if (!floatingSource.Type.Equals(floatingConversion.SourceType))
					{
						return false;
					}

					if (floatingSource.Origin != floatingConversion.Origin)
					{
						return false;
					}

					if (!IsValidFloatingConversion(floatingConversion))
					{
						return false;
					}

					break;

				case HirBinary binary:
					{
						var left = Operand(binary.Left);
						var right = Operand(binary.Right);
						if (left is null || right is null)
						{
							return false;
						}

						if (!left.Type.Equals(binary.OperationType))
						{
							return false;
						}

						if (!right.Type.Equals(binary.OperationType))
						{
							return false;
						}

						if (binary.Left.Ordinal >= binary.Right.Ordinal)
						{
							return false;
						}

						if (!IsValidBuiltinBinary(body, binary, left, right))
						{
							return false;
						}

						break;
					}

				case HirUserBinary user:
					if (!OperatorTokens.IsOverloadable(user.Operator, unary: false))
					{
						return false;
					}

					if (user.Signature.Callable.IsDependent)
					{
						return false;
					}

					if (!ReferenceEquals(user.Signature.Callable.Universe, body.Signature.Callable.Universe))
					{
						return false;
					}

					if (user.Signature.Parameters.Length != 2)
					{
						return false;
					}

					if (!user.Type.Equals(user.Signature.ReturnType))
					{
						return false;
					}

					if (user.Type.Equals(TypeSymbol.Void.Identity))
					{
						return false;
					}

					if (!IsReturnStorage(body, user.Type))
					{
						return false;
					}

					if (user.Signature.Parameters.Any(parameter => !IsValidOperatorParameter(body, parameter)))
					{
						return false;
					}

					if (Operand(user.Left) is not { } leftOperand)
					{
						return false;
					}

					if (!leftOperand.Type.Equals(user.Signature.Parameters[0].Type))
					{
						return false;
					}

					if (Operand(user.Right) is not { } rightOperand)
					{
						return false;
					}

					if (!rightOperand.Type.Equals(user.Signature.Parameters[1].Type))
					{
						return false;
					}

					if (user.Left.Ordinal >= user.Right.Ordinal)
					{
						return false;
					}

					break;

				case HirUserUnary userUnary:
					if (!OperatorTokens.IsOverloadable(userUnary.Operator, unary: true))
					{
						return false;
					}

					if (userUnary.Signature.Callable.IsDependent)
					{
						return false;
					}

					if (!ReferenceEquals(userUnary.Signature.Callable.Universe, body.Signature.Callable.Universe))
					{
						return false;
					}

					if (userUnary.Signature.Parameters.Length != 1)
					{
						return false;
					}

					if (!userUnary.Type.Equals(userUnary.Signature.ReturnType))
					{
						return false;
					}

					if (userUnary.Type.Equals(TypeSymbol.Void.Identity))
					{
						return false;
					}

					if (!IsReturnStorage(body, userUnary.Type))
					{
						return false;
					}

					if (userUnary.Signature.Parameters[0] is not { PassingMode: HirPassingMode.Value, Default: null } unaryParameter)
					{
						return false;
					}

					if (!IsValidParameter(body, unaryParameter))
					{
						return false;
					}

					if (Operand(userUnary.Operand) is not { } userOperand)
					{
						return false;
					}

					if (!userOperand.Type.Equals(unaryParameter.Type))
					{
						return false;
					}

					break;

				case HirEnumUnary enumUnary:
					if (Operand(enumUnary.Operand) is not { } enumOperand)
					{
						return false;
					}

					if (!enumOperand.Type.Equals(enumUnary.SourceType))
					{
						return false;
					}

					if (!IsValidEnumUnary(body, enumUnary))
					{
						return false;
					}

					break;

				case HirStringComparison comparison:
					if (!comparison.Type.Equals(TypeSymbol.Bool.Identity))
					{
						return false;
					}

					if (comparison.Operator is not ("==" or "!="))
					{
						return false;
					}

					if (Operand(comparison.Left) is not { } leftString)
					{
						return false;
					}

					if (!leftString.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (Operand(comparison.Right) is not { } rightString)
					{
						return false;
					}

					if (!rightString.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (comparison.Left.Ordinal >= comparison.Right.Ordinal)
					{
						return false;
					}

					break;

				case HirStringConcatenation concatenation:
					if (!concatenation.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (Operand(concatenation.Left) is not { } leftConcatenated)
					{
						return false;
					}

					if (!leftConcatenated.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (Operand(concatenation.Right) is not { } rightConcatenated)
					{
						return false;
					}

					if (!rightConcatenated.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (concatenation.Left.Ordinal >= concatenation.Right.Ordinal)
					{
						return false;
					}

					break;

				case HirStringView stringView:
					if (!stringView.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (Use(stringView.Storage) is not HirPlace stringBacking)
					{
						return false;
					}

					if (!MatchesStringView(body, stringView, stringBacking.Type))
					{
						return false;
					}

					if (stringView.Origin != stringBacking.Origin)
					{
						return false;
					}

					break;

				case HirConditional conditional:
					if (Operand(conditional.Condition) is not { } testValue)
					{
						return false;
					}

					if (!testValue.Type.Equals(TypeSymbol.Bool.Identity))
					{
						return false;
					}

					if (Operand(conditional.Then) is not { } thenValue)
					{
						return false;
					}

					if (!thenValue.Type.Equals(conditional.Type))
					{
						return false;
					}

					if (Operand(conditional.Else) is not { } elseValue)
					{
						return false;
					}

					if (!elseValue.Type.Equals(conditional.Type))
					{
						return false;
					}

					if (!IsConditionalValue(body, conditional.Type))
					{
						return false;
					}

					if (IsOwned(body, conditional.Type))
					{
						if (!IsConditionalOwner(body, thenValue))
						{
							return false;
						}

						if (!IsConditionalOwner(body, elseValue))
						{
							return false;
						}
					}

					if (conditional.Condition.Ordinal >= conditional.Then.Ordinal)
					{
						return false;
					}

					if (conditional.Then.Ordinal >= conditional.Else.Ordinal)
					{
						return false;
					}

					break;

				case HirEnumValue enumValue:
					if (body.StorageShapes.GetValueOrDefault(enumValue.Type) is not HirEnumShape enumShape)
					{
						return false;
					}

					if (enumValue.VariantOrdinal < 0 || enumValue.VariantOrdinal >= enumShape.Values.Length)
					{
						return false;
					}

					break;

				case HirRawUnionValue rawUnionValue:
					{
						if (body.StorageShapes.GetValueOrDefault(rawUnionValue.Type) is not HirRawUnionShape rawUnionShape)
						{
							return false;
						}

						if (rawUnionValue.FieldOrdinal < 0 || rawUnionValue.FieldOrdinal >= rawUnionShape.Fields.Length)
						{
							return false;
						}

						if (Operand(rawUnionValue.Value) is not { } rawUnionMember)
						{
							return false;
						}

						if (!rawUnionMember.Type.Equals(rawUnionShape.Fields[rawUnionValue.FieldOrdinal].Type))
						{
							return false;
						}

						break;
					}

				case HirUnionValue unionValue:
					{
						if (body.StorageShapes.GetValueOrDefault(unionValue.Type) is not HirUnionShape union)
						{
							return false;
						}

						if (unionValue.VariantOrdinal < 0 || unionValue.VariantOrdinal >= union.Variants.Length)
						{
							return false;
						}

						var payloadType = union.Variants[unionValue.VariantOrdinal].Type;
						if (payloadType.Equals(TypeSymbol.Void.Identity))
						{
							if (unionValue.Payload is not null)
							{
								return false;
							}
						}
						else
						{
							if (unionValue.Payload is not { } unionPayloadId)
							{
								return false;
							}

							if (Operand(unionPayloadId) is not { } unionPayload)
							{
								return false;
							}

							if (!unionPayload.Type.Equals(payloadType))
							{
								return false;
							}
						}

						break;
					}

				case HirVariantTest variantTest:
					if (!variantTest.Type.Equals(TypeSymbol.Bool.Identity))
					{
						return false;
					}

					if (Operand(variantTest.Operand) is not { } tested)
					{
						return false;
					}

					if (!MatchesPatternSubject(body, tested.Type, variantTest.Union))
					{
						return false;
					}

					if (GetTaggedVariant(body, variantTest.Union, variantTest.VariantOrdinal) is null)
					{
						return false;
					}

					break;

				case HirResultValue resultValue:
					{
						if (body.StorageShapes.GetValueOrDefault(resultValue.Type) is not HirResultShape resultShape)
						{
							return false;
						}

						var variant = resultValue.VariantOrdinal == resultShape.Ok.Ordinal ? resultShape.Ok
							: resultValue.VariantOrdinal == resultShape.Err.Ordinal ? resultShape.Err : null;
						if (variant is null)
						{
							return false;
						}

						if (variant.Payload.Equals(TypeSymbol.Void.Identity))
						{
							if (resultValue.Payload is not null)
							{
								return false;
							}
						}
						else
						{
							if (resultValue.Payload is not { } resultPayloadId)
							{
								return false;
							}

							if (Operand(resultPayloadId) is not { } resultPayload)
							{
								return false;
							}

							if (!resultPayload.Type.Equals(variant.Payload))
							{
								return false;
							}
						}

						break;
					}

				case HirCatchValue catcher:
					{
						if (Operand(catcher.Operand) is not { } caught)
						{
							return false;
						}

						if (body.StorageShapes.GetValueOrDefault(caught.Type) is not HirResultShape caughtShape)
						{
							return false;
						}

						if (!catcher.Type.Equals(caughtShape.Ok.Payload))
						{
							return false;
						}

						if (catcher.Type.Equals(TypeSymbol.Void.Identity))
						{
							return false;
						}

						if (Operand(catcher.Fallback) is not { } recovery)
						{
							return false;
						}

						if (!recovery.Type.Equals(catcher.Type))
						{
							return false;
						}

						if (catcher.Operand.Ordinal >= catcher.Fallback.Ordinal)
						{
							return false;
						}

						if (IsOwned(body, caught.Type))
						{
							if (!IsWholeErrorPayload(body, caughtShape.Err.Payload))
							{
								return false;
							}

							if (!IsFreshFallbackCall(body, caught))
							{
								return false;
							}

							if (IsOwned(body, caughtShape.Ok.Payload))
							{
								if (!IsWholeFallbackPayload(body, caughtShape.Ok.Payload))
								{
									return false;
								}

								if (!IsCatchRecoveryOwner(body, catcher, recovery))
								{
									return false;
								}
							}
						}

						if ((catcher.Handler is null) != (catcher.ErrorBinding is null))
						{
							return false;
						}

						if (catcher.Handler is { } handler)
						{
							if (catcher.ErrorBinding is not { } errorId)
							{
								return false;
							}

							if (Local(errorId) is not { IsParameter: false, IsMutable: true } error)
							{
								return false;
							}

							if (!error.Type.Equals(caughtShape.Err.Payload))
							{
								return false;
							}

							if (!CheckRegion(handler, catcher.Fallback.Ordinal, IsOwned(body, error.Type) ? [errorId] : []))
							{
								return false;
							}

							if (handler.Statements.Any(statement => statement.Ordinal <= catcher.Operand.Ordinal))
							{
								return false;
							}
						}

						break;
					}

				case HirCatchDiscard discardedCatch:
					if (Operand(discardedCatch.Operand) is not { } discardedResult)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(discardedResult.Type) is not HirResultShape discardShape)
					{
						return false;
					}

					if (IsOwned(body, discardedResult.Type))
					{
						if (!IsFreshFallbackCall(body, discardedResult))
						{
							return false;
						}

						if (!IsWholeErrorPayload(body, discardShape.Err.Payload))
						{
							return false;
						}

						if (IsOwned(body, discardShape.Ok.Payload) && !IsWholeFallbackPayload(body, discardShape.Ok.Payload))
						{
							return false;
						}
					}

					if (discardedCatch.ErrorBinding is { } discardBinding)
					{
						if (Local(discardBinding) is not { IsParameter: false, IsMutable: true } discardedError)
						{
							return false;
						}

						if (!discardedError.Type.Equals(discardShape.Err.Payload))
						{
							return false;
						}
					}

					if (!CheckRegion(
						discardedCatch.Handler,
						index,
						discardedCatch.ErrorBinding is { } discardOwner && IsOwned(body, discardShape.Err.Payload) ? [discardOwner] : []))
					{
						return false;
					}

					if (discardedCatch.Handler.Statements.Any(statement => statement.Ordinal <= discardedCatch.Operand.Ordinal))
					{
						return false;
					}

					break;

				case HirOptionValue optionValue:
					if (body.StorageShapes.GetValueOrDefault(optionValue.Type) is not HirOptionShape optionShape)
					{
						return false;
					}

					if (optionValue.VariantOrdinal == optionShape.NoneOrdinal)
					{
						if (optionValue.Payload is not null)
						{
							return false;
						}
					}
					else
					{
						if (optionValue.VariantOrdinal != optionShape.SomeOrdinal)
						{
							return false;
						}

						if (optionValue.Payload is not { } payloadId)
						{
							return false;
						}

						if (Operand(payloadId) is not { } payload)
						{
							return false;
						}

						if (!payload.Type.Equals(optionShape.Payload))
						{
							return false;
						}
					}

					break;

				case HirOptionPayload optionPayload:
					if (Operand(optionPayload.Option) is not { } optionOperand)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(optionOperand.Type) is not HirOptionShape { IsNpo: true } payloadShape)
					{
						return false;
					}

					if (!payloadShape.Payload.Equals(optionPayload.Type))
					{
						return false;
					}

					break;

				case HirCoalesce coalesce:
					if (Operand(coalesce.Left) is not { } optional)
					{
						return false;
					}

					if (Operand(coalesce.Right) is not { } fallback)
					{
						return false;
					}

					if (coalesce.Left.Ordinal >= coalesce.Right.Ordinal)
					{
						return false;
					}

					if (!IsValidCoalesce(body, coalesce, optional, fallback))
					{
						return false;
					}

					break;

				case HirOptionalChain chain:
					{
						if (Operand(chain.Receiver) is not { } chainReceiver)
						{
							return false;
						}

						if (body.StorageShapes.GetValueOrDefault(chainReceiver.Type) is not HirOptionShape chainOption)
						{
							return false;
						}

						if (chain.Arguments.IsDefault)
						{
							return false;
						}

						if (!IsValidOptionalResult(body, chain))
						{
							return false;
						}

						if (IsOwned(body, chain.MemberType))
						{
							if (chain.Member is not HirOptionalMethod)
							{
								return false;
							}

							if (IsOwned(body, chainReceiver.Type))
							{
								return false;
							}

							if (!IsWholeFallbackPayload(body, chain.MemberType))
							{
								return false;
							}
						}

						var memberOwner = chainOption.Payload;
						if (chainOption.IsNpo)
						{
							if (body.StorageShapes.GetValueOrDefault(memberOwner) is not HirReferenceShape loan)
							{
								return false;
							}

							if (IsOwned(body, loan.Referent))
							{
								return false;
							}

							memberOwner = loan.Referent;
						}

						if (chain.Member is HirOptionalField fieldMember)
						{
							if (body.StorageShapes.GetValueOrDefault(memberOwner) is not HirStructShape chainPayload)
							{
								return false;
							}

							if (!chain.Arguments.IsEmpty)
							{
								return false;
							}

							if (fieldMember.Ordinal < 0 || fieldMember.Ordinal >= chainPayload.Fields.Length)
							{
								return false;
							}

							if (!chain.MemberType.Equals(chainPayload.Fields[fieldMember.Ordinal].Type))
							{
								return false;
							}
						}
						else if (chain.Member is HirOptionalMethod methodMember)
						{
							var signature = methodMember.Signature;
							if (body.StorageShapes.GetValueOrDefault(memberOwner) is not HirStructShape)
							{
								return false;
							}

							if (signature.Callable.IsDependent)
							{
								return false;
							}

							if (!signature.ReturnType.Equals(chain.MemberType))
							{
								return false;
							}

							if (signature.Parameters.IsDefaultOrEmpty)
							{
								return false;
							}

							if (signature.Parameters.Length != chain.Arguments.Length + 1)
							{
								return false;
							}

							if (signature.Parameters[0].PassingMode != HirPassingMode.ReadOnlyReference)
							{
								return false;
							}

							if (!signature.Parameters[0].Type.MatchesReference(memberOwner, false))
							{
								return false;
							}

							var previous = chain.Receiver.Ordinal;
							for (var argumentIndex = 0; argumentIndex < chain.Arguments.Length; argumentIndex++)
							{
								var parameter = signature.Parameters[argumentIndex + 1];
								var argumentId = chain.Arguments[argumentIndex];
								if (argumentId.Ordinal <= previous)
								{
									return false;
								}

								if (Operand(argumentId) is not { } argument)
								{
									return false;
								}

								if (!HirCopyableCallValue.Supports(parameter.Type, body.StorageShapes))
								{
									return false;
								}

								if (parameter.PassingMode != HirPassingMode.Value)
								{
									return false;
								}

								if (parameter.ArrayState is not null)
								{
									return false;
								}

								if (!argument.Type.Equals(parameter.Type))
								{
									return false;
								}

								previous = argumentId.Ordinal;
							}
						}
						else if (chain.Member is HirOptionalDelegate delegateMember)
						{
							var selection = delegateMember.Selection;
							if (chainOption.IsNpo)
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(chainOption.Payload) is not HirDelegateShape { NativeAbi: null } callable)
							{
								return false;
							}

							if (!selection.IsDelegate)
							{
								return false;
							}

							if (selection.IsNative)
							{
								return false;
							}

							if (selection.IsVariadic)
							{
								return false;
							}

							if (selection.Kind != CallableKind.Free)
							{
								return false;
							}

							if (selection.Receiver is not null)
							{
								return false;
							}

							if (selection.DelegateGlobal is not null)
							{
								return false;
							}

							if (selection.Intrinsic is not null)
							{
								return false;
							}

							if (!selection.Signature.Callable.Equals(callable.Type))
							{
								return false;
							}

							if (!selection.Signature.ReturnType.Equals(chain.MemberType))
							{
								return false;
							}

							if (selection.Arguments.IsDefault)
							{
								return false;
							}

							if (selection.Signature.Parameters.IsDefault)
							{
								return false;
							}

							if (!selection.IsValid())
							{
								return false;
							}

							if (!MatchesDelegateSignature(callable, selection.Signature))
							{
								return false;
							}

							if (selection.WrittenArgumentCount != chain.Arguments.Length)
							{
								return false;
							}

							if (selection.Arguments.Length != chain.Arguments.Length)
							{
								return false;
							}

							var previous = chain.Receiver.Ordinal;
							for (var argumentIndex = 0; argumentIndex < chain.Arguments.Length; argumentIndex++)
							{
								var id = chain.Arguments[argumentIndex];
								var selected = selection.Arguments[argumentIndex];
								if (id.Ordinal <= previous)
								{
									return false;
								}

								if (Operand(id) is not { } argument)
								{
									return false;
								}

								if (!argument.Type.Equals(selected.ParameterType))
								{
									return false;
								}

								if (argument.Origin != selected.Origin)
								{
									return false;
								}

								if (selected.Conversion is not { Kind: CallArgumentConversionKind.Identity })
								{
									return false;
								}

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
					if (body.StorageShapes.GetValueOrDefault(function.Type) is not HirDelegateShape { NativeAbi: null } functionShape)
					{
						return false;
					}

					if (function.Target.Callable.IsDependent)
					{
						return false;
					}

					if (!MatchesDelegateSignature(functionShape, function.Target))
					{
						return false;
					}

					if (!MatchesForwardingThunk(body, function.Thunk, function.Type, function.Target, function.Origin, false))
					{
						return false;
					}

					break;

				case HirBoundMethodDelegate method:
					if (body.StorageShapes.GetValueOrDefault(method.Type) is not HirDelegateShape { NativeAbi: null } methodShape)
					{
						return false;
					}

					if (method.Target.Callable.IsDependent)
					{
						return false;
					}

					if (method.Target.Parameters.IsEmpty)
					{
						return false;
					}

					if (Operand(method.ReceiverBorrow) is not HirBorrow { IsMutable: false } receiverBorrow)
					{
						return false;
					}

					if (method.Target.Parameters[0] is not { PassingMode: HirPassingMode.ReadOnlyReference, Default: null } receiverParameter)
					{
						return false;
					}

					if (!receiverParameter.Type.Equals(receiverBorrow.Type))
					{
						return false;
					}

					if (!MatchesDelegateSignature(methodShape, method.Target with { Parameters = method.Target.Parameters.RemoveAt(0) }))
					{
						return false;
					}

					if (!MatchesForwardingThunk(body, method.Thunk, method.Type, method.Target, method.Origin, true))
					{
						return false;
					}

					break;

				case HirNativeFunctionAddress address:
					if (body.StorageShapes.GetValueOrDefault(address.Type) is not HirDelegateShape { NativeAbi: { } abi } nativeShape)
					{
						return false;
					}

					if (!abi.Equals(address.Abi))
					{
						return false;
					}

					if (address.Target.Callable.IsDependent)
					{
						return false;
					}

					if (!MatchesDelegateSignature(nativeShape, address.Target))
					{
						return false;
					}

					break;

				case HirLambda lambda:
					{
						var implementation = lambda.Implementation;
						if (body.StorageShapes.GetValueOrDefault(lambda.Type) is not HirDelegateShape { NativeAbi: null } lambdaShape)
						{
							return false;
						}

						if (implementation.LambdaOrigin is not HirGeneratedOrigin
							{
								Purpose: HirGeneratedPurpose.LambdaBody,
								Role: HirGeneratedRole.ClosureBody
							} closureOrigin)
						{
							return false;
						}

						if (closureOrigin.TriggerOrigin != lambda.Origin)
						{
							return false;
						}

						if (ReferenceEquals(body.Revision, implementation.Revision))
						{
							return false;
						}

						if (!ReferenceEquals(body.Signature.Callable.Universe, implementation.Signature.Callable.Universe))
						{
							return false;
						}

						if (!MatchesDelegateSignature(lambdaShape, implementation.Signature))
						{
							return false;
						}

						if (lambda.Captures.Length != implementation.CaptureSlots.Length)
						{
							return false;
						}

						if (!IsValid(implementation))
						{
							return false;
						}

						for (var captureIndex = 0; captureIndex < lambda.Captures.Length; captureIndex++)
						{
							var slot = implementation.CaptureSlots[captureIndex];
							var captured = Operand(lambda.Captures[captureIndex]);
							if (captured is null)
							{
								return false;
							}

							if (!HirCopyableCallValue.SupportsCaptureStorage(slot.Type, body.StorageShapes))
							{
								return false;
							}

							if (captureIndex > 0 && lambda.Captures[captureIndex - 1].Ordinal >= captured.Id.Ordinal)
							{
								return false;
							}

							if (slot.Mode == LambdaCaptureMode.Ref)
							{
								if (captured is not HirBorrow { IsMutable: false })
								{
									return false;
								}

								if (!captured.Type.MatchesReference(slot.Type, false))
								{
									return false;
								}
							}
							else
							{
								if (captured is not HirLocalReference)
								{
									return false;
								}

								if (!captured.Type.Equals(slot.Type))
								{
									return false;
								}
							}
						}

						break;
					}

				case HirInlineAsm assembly:
					{
						if (assembly.Template is null || assembly.Operands.IsDefault || assembly.Clobbers.IsDefault)
						{
							return false;
						}

						if ((assembly.Options & ~(AsmOptions.Volatile | AsmOptions.AlignStack | AsmOptions.Intel)) != 0)
						{
							return false;
						}

						if (!assembly.Clobbers.All(InlineAsmValidator.IsValidClobber))
						{
							return false;
						}

						var outputCount = 0;
						var previousInput = -1;
						foreach (var operand in assembly.Operands)
						{
							if (!IsScalar(operand.Type) || !InlineAsmValidator.IsValidConstraint(operand.Constraint))
							{
								return false;
							}

							if (operand.Constraint.StartsWith('='))
							{
								if (operand.Input is not null)
								{
									return false;
								}

								if (operand.Output is not { } output)
								{
									return false;
								}

								if (Local(output) is not { } slot)
								{
									return false;
								}

								if (slot.IsHeapAllocated)
								{
									return false;
								}

								if (!slot.Type.Equals(operand.Type))
								{
									return false;
								}

								if (!assembly.Type.Equals(operand.Type))
								{
									return false;
								}

								outputCount++;
								if (outputCount != 1)
								{
									return false;
								}
							}
							else
							{
								if (operand.Output is not null)
								{
									return false;
								}

								if (operand.Input is not { } input)
								{
									return false;
								}

								if (input.Ordinal <= previousInput)
								{
									return false;
								}

								if (Operand(input) is not { } asmInputValue)
								{
									return false;
								}

								if (!asmInputValue.Type.Equals(operand.Type))
								{
									return false;
								}

								previousInput = input.Ordinal;
							}
						}

						if ((outputCount == 0) != assembly.Type.Equals(TypeSymbol.Void.Identity))
						{
							return false;
						}

						break;
					}

				case HirCall call:
					{
						var constructs = call.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination;
						var delegates = call.Selection.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination;
						if (!call.Selection.IsValid())
						{
							return false;
						}

						if (call.Selection.Intrinsic is { } intrinsic)
						{
							if (!intrinsic.Matches(call.Selection))
							{
								return false;
							}
						}

						if (call.Selection.IsNative != (call.NativeAbi is not null))
						{
							return false;
						}

						if (call.NativeAbi is { } callAbi)
						{
							if (call.Selection.ReceiverParameterCount != 0)
							{
								return false;
							}

							if (call.Selection.Intrinsic is not null)
							{
								return false;
							}

							var parameterTypes = call.Signature.Parameters.Select(parameter => parameter.Type);
							if (!callAbi.MatchesNativeSourceSignature(call.Signature.ReturnType, parameterTypes, call.Selection.IsVariadic))
							{
								return false;
							}
						}

						if (call.Selection.IsDelegate != call.DelegateValue.HasValue)
						{
							return false;
						}

						if (call.Selection.IsDelegate)
						{
							if (call.Selection.Kind != CallableKind.Free)
							{
								return false;
							}

							if (call.Selection.ReceiverParameterCount != 0)
							{
								return false;
							}

							if (call.WrittenArgumentCount != call.Arguments.Length)
							{
								return false;
							}
						}

						if (call.Selection.Kind is not (CallableKind.Free or CallableKind.Associated or CallableKind.InstanceExtension))
						{
							return false;
						}

						if (constructs || delegates)
						{
							if (call.Selection.Kind != CallableKind.Free)
							{
								return false;
							}
						}

						var expectsReceiver = call.Selection.Kind == CallableKind.InstanceExtension || constructs || delegates;
						var expectedReceiverCount = expectsReceiver ? 1 : 0;
						if (call.Selection.ReceiverParameterCount != expectedReceiverCount)
						{
							return false;
						}

						var hasReceiverPlace = call.ReceiverPlace is not null;
						var hasReceiverParameter = call.Selection.ReceiverParameterCount == 1;
						if (hasReceiverPlace != hasReceiverParameter)
						{
							return false;
						}

						if (call.Selection.IsVariadic)
						{
							if (!call.Selection.IsNative)
							{
								return false;
							}

							if (call.Selection.IsDelegate)
							{
								return false;
							}

							if (call.WrittenArgumentCount != call.Arguments.Length)
							{
								return false;
							}
						}

						if (call.Signature.Callable.IsDependent)
						{
							return false;
						}

						if (delegates)
						{
							if (!call.Type.Equals(TypeSymbol.Void.Identity))
							{
								return false;
							}

							if (!Equals(body.ConstructorOwner, call.Signature.ReturnType))
							{
								return false;
							}

							if (body.Delegation is not { } initializer)
							{
								return false;
							}

							if (body.Operations[initializer.Ordinal] is not HirExpressionStatement step)
							{
								return false;
							}

							if (step.Value != call.Id)
							{
								return false;
							}
						}
						else
						{
							if (!call.Type.Equals(call.Signature.ReturnType))
							{
								return false;
							}
						}

						var hasValidReturnStorage = constructs
							? IsConstructionStorage(body, call.Type)
							: IsCallReturnStorage(body, call);
						if (!hasValidReturnStorage)
						{
							return false;
						}

						if (!MatchesArrayState(body, call.Signature.ReturnType, call.Signature.ReturnArrayState))
						{
							return false;
						}

						if (call.Arguments.Length != call.Selection.Arguments.Length)
						{
							return false;
						}

						if (call.VariadicConversions.IsDefault)
						{
							return false;
						}

						if (call.VariadicConversions.Length != call.Arguments.Length - call.Signature.Parameters.Length)
						{
							return false;
						}

						if (call.WrittenArgumentCount < 0 || call.WrittenArgumentCount > call.Arguments.Length)
						{
							return false;
						}

						if (call.DelegateValue is { } delegateId)
						{
							if (Operand(delegateId) is not { } callable)
							{
								return false;
							}

							if (callable.Origin != call.Origin)
							{
								return false;
							}

							if (!callable.Type.Equals(call.Signature.Callable))
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(callable.Type) is not HirDelegateShape delegateShape)
							{
								return false;
							}

							if (!Equals(call.NativeAbi, delegateShape.NativeAbi))
							{
								return false;
							}

							if (!MatchesDelegateSignature(delegateShape, call.Signature))
							{
								return false;
							}

							if (call.Arguments.Any(argument => argument.Ordinal <= delegateId.Ordinal))
							{
								return false;
							}

							if (call.Selection.DelegateGlobal is { } global)
							{
								if (global.IsForeign && !call.Selection.IsNative)
								{
									return false;
								}

								if (callable is not HirLoad load)
								{
									return false;
								}

								if (body.GetOperation(load.Place) is not HirGlobalPlace place)
								{
									return false;
								}

								if (!place.Global.Equals(global.Identity))
								{
									return false;
								}

								if (!Equals(body.GlobalStorage.GetValueOrDefault(global.Identity), global))
								{
									return false;
								}
							}
							else if (callable is not HirLocalReference)
							{
								if (callable is not HirLoad fieldLoad)
								{
									return false;
								}

								if (body.GetOperation(fieldLoad.Place) is not HirFieldPlace fieldPlace)
								{
									return false;
								}

								if (!fieldPlace.Type.Equals(callable.Type))
								{
									return false;
								}
							}
						}

						if (call.ReceiverPlace is { } receiverId)
						{
							if (Use(receiverId) is not HirPlace receiverPlace)
							{
								return false;
							}

							if (call.Selection.Receiver is not { } receiver)
							{
								return false;
							}

							if (constructs)
							{
								if (receiverPlace is not HirConstructionPlace)
								{
									return false;
								}

								if (!receiverPlace.Type.Equals(call.Type))
								{
									return false;
								}

								if (!receiverPlace.Type.Equals(receiver.Source.Type))
								{
									return false;
								}

								if (receiver.PassingMode != HirPassingMode.MutableReference)
								{
									return false;
								}
							}
							else
							{
								if (!MatchesReceiverSource(body, receiverPlace, receiver.Source))
								{
									return false;
								}
							}

							if (receiver.Source.UsesConstraintWitness)
							{
								if (receiver.Source.ConstraintWitnesses.IsEmpty)
								{
									return false;
								}

								if (receiver.Source.ConstraintWitnesses.Any(witness => !witness.Subject.Equals(receiverPlace.Type)))
								{
									return false;
								}
							}

							if (receiver.Origin != call.Origin)
							{
								return false;
							}

							if (receiverPlace.Origin != receiver.Origin)
							{
								return false;
							}

							if (receiver.PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference))
							{
								return false;
							}

							if (!receiver.ParameterType.MatchesReference(receiverPlace.Type, receiver.PassingMode == HirPassingMode.MutableReference))
							{
								return false;
							}

							if (receiver.PassingMode == HirPassingMode.MutableReference)
							{
								if (!receiverPlace.IsWritable)
								{
									if (receiverPlace is not HirLocalPlace projectionSlot)
									{
										return false;
									}

									if (!body.Locals[projectionSlot.Local.Ordinal].AllowsProjectionWrite)
									{
										return false;
									}
								}
							}

							if (call.Arguments.Any(argument => argument.Ordinal <= receiverId.Ordinal))
							{
								return false;
							}
						}

						for (var argumentIndex = 0; argumentIndex < call.Arguments.Length; argumentIndex++)
						{
							var argument = Operand(call.Arguments[argumentIndex]);
							if (argument is null)
							{
								return false;
							}

							if (argument.Origin != call.Selection.Arguments[argumentIndex].Origin)
							{
								return false;
							}

							if (argumentIndex > 0)
							{
								if (call.Arguments[argumentIndex - 1].Ordinal >= call.Arguments[argumentIndex].Ordinal)
								{
									return false;
								}
							}

							var selected = call.Selection.Arguments[argumentIndex].Conversion;
							if (argumentIndex >= call.Signature.Parameters.Length)
							{
								if (selected is not { Kind: CallArgumentConversionKind.Variadic, Source: { } source, Target: null })
								{
									return false;
								}

								if (!argument.Type.Equals(source))
								{
									return false;
								}

								if (!IsScalar(source) && !source.Equals(TypeSymbol.String.Identity))
								{
									return false;
								}

								if (argument is HirDefault)
								{
									return false;
								}

								if (call.VariadicConversions[argumentIndex - call.Signature.Parameters.Length] != AbiPlanService.GetVariadicScalarConversion(source))
								{
									return false;
								}

								continue;
							}

							var parameter = call.Signature.Parameters[argumentIndex];
							if (!argument.Type.Equals(parameter.Type))
							{
								return false;
							}

							if (!IsValidParameter(body, parameter))
							{
								return false;
							}

							if (argumentIndex < call.WrittenArgumentCount)
							{
								if (argument is HirDefault)
								{
									return false;
								}

								if (selected is null)
								{
									return false;
								}

								if (!MatchesCallConversion(body, argument, selected))
								{
									return false;
								}
							}
							else
							{
								if (argument is not HirDefault omitted)
								{
									return false;
								}

								if (omitted.Value != parameter.Default)
								{
									return false;
								}

								if (omitted.Origin is not HirDefaultedOrigin defaultOrigin)
								{
									return false;
								}

								if (defaultOrigin.ParameterOrdinal != argumentIndex + call.Selection.ReceiverParameterCount)
								{
									return false;
								}

								if (defaultOrigin.ParameterOrigin is not HirWrittenOrigin)
								{
									return false;
								}

								if (defaultOrigin.CallOrigin is not HirWrittenOrigin defaultCallOrigin)
								{
									return false;
								}

								if (!IsInsideOrigin(call.Origin, defaultCallOrigin))
								{
									return false;
								}

								if (selected?.Kind != CallArgumentConversionKind.DefaultMaterialization)
								{
									return false;
								}
							}
						}

						break;
					}

				case HirConstructionPlace destination:
					if (!IsConstructionStorage(body, destination.Type))
					{
						return false;
					}

					if (!destination.IsWritable)
					{
						return false;
					}

					break;

				case HirLocalPlace place:
					if (Local(place.Local) is not { } storage)
					{
						return false;
					}

					if (storage.IsMutable != place.IsWritable)
					{
						return false;
					}

					if (!storage.Type.Equals(place.Type))
					{
						return false;
					}

					break;

				case HirGlobalPlace global:
					if (!body.GlobalStorage.TryGetValue(global.Global, out var globalStorage))
					{
						return false;
					}

					if (!global.Type.Equals(globalStorage.Type))
					{
						return false;
					}

					if (global.IsWritable != globalStorage.IsMutable)
					{
						return false;
					}

					break;

				case HirFieldPlace field:
					if (Use(field.Receiver) is not HirPlace fieldReceiver)
					{
						return false;
					}

					if (!fieldReceiver.Type.Equals(field.Owner))
					{
						return false;
					}

					if (field.IsWritable != IsProjectionWritable(body, fieldReceiver))
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(field.Owner) is not HirStructShape structure)
					{
						return false;
					}

					if (field.FieldOrdinal < 0 || field.FieldOrdinal >= structure.Fields.Length)
					{
						return false;
					}

					if (!field.Type.Equals(structure.Fields[field.FieldOrdinal].Type))
					{
						return false;
					}

					break;

				case HirRawUnionFieldPlace rawField:
					if (Use(rawField.Receiver) is not HirPlace rawReceiver)
					{
						return false;
					}

					if (!rawReceiver.Type.Equals(rawField.Owner))
					{
						return false;
					}

					if (rawField.IsWritable != IsProjectionWritable(body, rawReceiver))
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(rawField.Owner) is not HirRawUnionShape rawUnion)
					{
						return false;
					}

					if (rawField.FieldOrdinal < 0 || rawField.FieldOrdinal >= rawUnion.Fields.Length)
					{
						return false;
					}

					if (!rawField.Type.Equals(rawUnion.Fields[rawField.FieldOrdinal].Type))
					{
						return false;
					}

					break;

				case HirUnionPayloadPlace payloadPlace:
					if (Use(payloadPlace.Receiver) is not HirPlace unionReceiver)
					{
						return false;
					}

					if (!unionReceiver.Type.Equals(payloadPlace.Owner))
					{
						return false;
					}

					if (payloadPlace.IsWritable != unionReceiver.IsWritable)
					{
						return false;
					}

					if (payloadPlace.Type.Equals(TypeSymbol.Void.Identity))
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(payloadPlace.Owner) is HirOptionShape { IsNpo: true })
					{
						return false;
					}

					if (!Equals(GetTaggedVariant(body, payloadPlace.Owner, payloadPlace.VariantOrdinal), payloadPlace.Type))
					{
						return false;
					}

					break;

				case HirIndexPlace projection:
					if (Use(projection.Receiver) is not HirPlace arrayReceiver)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(arrayReceiver.Type) is not HirArrayShape arrayShape)
					{
						return false;
					}

					if (!projection.Type.Equals(arrayShape.Element))
					{
						return false;
					}

					if (projection.Extent != arrayShape.Extent)
					{
						return false;
					}

					if (projection.IsWritable != IsProjectionWritable(body, arrayReceiver))
					{
						return false;
					}

					if (Operand(projection.Index) is not { } subscript)
					{
						return false;
					}

					if (!ScalarPrimitiveFacts.IsInteger(subscript.Type))
					{
						return false;
					}

					if (projection.Receiver.Ordinal >= projection.Index.Ordinal)
					{
						return false;
					}

					break;

				case HirSliceFromArray view:
					if (Use(view.Array) is not HirPlace backing)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(backing.Type) is not HirArrayShape backingShape)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(view.Type) is not HirSliceShape viewShape)
					{
						return false;
					}

					if (view.Extent != backingShape.Extent)
					{
						return false;
					}

					if (!viewShape.Element.Equals(backingShape.Element))
					{
						return false;
					}

					if (view.Origin != backing.Origin)
					{
						return false;
					}

					break;

				case HirSliceLength length:
					if (Operand(length.Slice) is not { } lengthSource)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(lengthSource.Type) is not HirSliceShape)
					{
						return false;
					}

					if (!length.Type.Equals(TypeSymbol.Int.Identity))
					{
						return false;
					}

					break;

				case HirStringLength length:
					if (Operand(length.Value) is not { } lengthText)
					{
						return false;
					}

					if (!lengthText.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (!length.Type.Equals(TypeSymbol.Int.Identity))
					{
						return false;
					}

					break;

				case HirStringClone clone:
					if (Operand(clone.Value) is not { } clonedText)
					{
						return false;
					}

					if (!clonedText.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (!clone.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					break;

				case HirStringAsCString cString:
					if (Operand(cString.Value) is not { } cStringText)
					{
						return false;
					}

					if (!cStringText.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (!cString.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity))
					{
						return false;
					}

					break;

				case HirStringAsUtf8Pointer utf8Pointer:
					if (Operand(utf8Pointer.Value) is not { } utf8Text)
					{
						return false;
					}

					if (!utf8Text.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (!utf8Pointer.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.Byte).Identity))
					{
						return false;
					}

					break;

				case HirStringTryAsCString tryAsCString:
					if (Operand(tryAsCString.Value) is not { } tryText)
					{
						return false;
					}

					if (!tryText.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(tryAsCString.Type) is not HirResultShape tryResult)
					{
						return false;
					}

					if (!tryResult.Ok.Payload.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity))
					{
						return false;
					}

					break;

				case HirStringByteView byteView:
					{
						var expectedElement = byteView.AsNChar ? TypeSymbol.NChar : TypeSymbol.Byte;
						if (Operand(byteView.Value) is not { } viewedText)
						{
							return false;
						}

						if (!viewedText.Type.Equals(TypeSymbol.String.Identity))
						{
							return false;
						}

						if (!byteView.Type.Equals(new SliceTypeSymbol(expectedElement).Identity))
						{
							return false;
						}

						break;
					}

				case HirStringScalarAt scalarAt:
					if (Operand(scalarAt.Value) is not { } scalarText)
					{
						return false;
					}

					if (!scalarText.Type.Equals(TypeSymbol.String.Identity))
					{
						return false;
					}

					if (Operand(scalarAt.Index) is not { } scalarIndex)
					{
						return false;
					}

					if (!scalarIndex.Type.Equals(TypeSymbol.Int.Identity))
					{
						return false;
					}

					if (!scalarAt.Type.Equals(TypeSymbol.Char.Identity))
					{
						return false;
					}

					if (scalarAt.Value.Ordinal >= scalarAt.Index.Ordinal)
					{
						return false;
					}

					break;

				case HirStringInterpolation interpolation:
					if (!interpolation.Type.Equals(TypeSymbol.String.Identity) || interpolation.Segments.IsDefault)
					{
						return false;
					}

					var previousSegment = -1;
					foreach (var segment in interpolation.Segments)
					{
						if (segment is HirFormatterText { Text: not null })
							continue;

						if (segment is not HirFormatterValue formattedSegment)
						{
							return false;
						}

						if (formattedSegment.Value.Ordinal <= previousSegment)
						{
							return false;
						}

						if (Operand(formattedSegment.Value) is not { } segmentOperand)
						{
							return false;
						}

						if (!segmentOperand.Type.Equals(formattedSegment.Selection.Type))
						{
							return false;
						}

						if (!IsValidFormatting(body, formattedSegment.Selection))
						{
							return false;
						}

						previousSegment = formattedSegment.Value.Ordinal;
					}

					break;

				case HirSliceIndexPlace sliceIndex:
					if (Operand(sliceIndex.Slice) is not { } sliceSource)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(sliceSource.Type) is not HirSliceShape sliceShape)
					{
						return false;
					}

					if (!sliceIndex.Type.Equals(sliceShape.Element))
					{
						return false;
					}

					if (!sliceIndex.IsWritable)
					{
						return false;
					}

					if (Operand(sliceIndex.Index) is not { } sliceSubscript)
					{
						return false;
					}

					if (!sliceSubscript.Type.Equals(sliceIndex.IndexType))
					{
						return false;
					}

					if (!ScalarPrimitiveFacts.IsInteger(sliceIndex.IndexType))
					{
						return false;
					}

					if (sliceIndex.Slice.Ordinal >= sliceIndex.Index.Ordinal)
					{
						return false;
					}

					break;

				case HirRawIndexPlace rawIndex:
					if (Operand(rawIndex.Pointer) is not { } rawSource)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(rawSource.Type) is not HirRawPointerShape rawShape)
					{
						return false;
					}

					if (!rawIndex.Type.Equals(rawShape.Element))
					{
						return false;
					}

					if (!rawIndex.IsWritable)
					{
						return false;
					}

					if (Operand(rawIndex.Index) is not { } rawSubscript)
					{
						return false;
					}

					if (!rawSubscript.Type.Equals(rawIndex.IndexType))
					{
						return false;
					}

					if (!ScalarPrimitiveFacts.IsInteger(rawIndex.IndexType))
					{
						return false;
					}

					if (rawIndex.Pointer.Ordinal >= rawIndex.Index.Ordinal)
					{
						return false;
					}

					break;

				case HirRawAddress address:
					if (Use(address.Place) is not HirPlace addressed)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(address.Type) is not HirRawPointerShape addressShape)
					{
						return false;
					}

					if (!addressShape.Element.Equals(addressed.Type))
					{
						return false;
					}

					break;

				case HirRawDereferencePlace rawDereference:
					if (Operand(rawDereference.Pointer) is not { } rawValue)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(rawValue.Type) is not HirRawPointerShape dereferenceShape)
					{
						return false;
					}

					if (!rawDereference.Type.Equals(dereferenceShape.Element))
					{
						return false;
					}

					if (!IsStorage(body, rawDereference.Type))
					{
						return false;
					}

					if (!rawDereference.IsWritable)
					{
						return false;
					}

					break;

				case HirRawNull nil:
					if (body.StorageShapes.GetValueOrDefault(nil.Type) is not (HirRawPointerShape or HirDelegateShape { NativeAbi: not null }))
					{
						return false;
					}

					break;

				case HirRawCast cast:
					if (Operand(cast.Operand) is not { } castOperand)
					{
						return false;
					}

					if (!castOperand.Type.Equals(cast.SourceType))
					{
						return false;
					}

					if (!IsValidRawCast(body, cast))
					{
						return false;
					}

					break;

				case HirRawBinary rawBinary:
					if (Operand(rawBinary.Left) is not { } rawLeft)
					{
						return false;
					}

					if (Operand(rawBinary.Right) is not { } rawRight)
					{
						return false;
					}

					if (rawBinary.Left.Ordinal >= rawBinary.Right.Ordinal)
					{
						return false;
					}

					if (!IsValidRawBinary(body, rawBinary, rawLeft, rawRight))
					{
						return false;
					}

					break;

				case HirLoad load:
					if (Use(load.Place) is not HirPlace sourcePlace)
					{
						return false;
					}

					if (!sourcePlace.Type.Equals(load.Type))
					{
						return false;
					}

					break;

				case HirBorrow borrow:
					if (Use(borrow.Place) is not HirPlace borrowed)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(borrow.Type) is not HirReferenceShape borrowShape)
					{
						return false;
					}

					if (!borrowShape.Referent.Equals(borrowed.Type))
					{
						return false;
					}

					if (borrow.IsMutable != borrowShape.IsMutable)
					{
						return false;
					}

					if (borrow.IsMutable && !borrowed.IsWritable)
					{
						return false;
					}

					if (!VerifyCapturedIndexLoan(body, borrow, borrowed))
					{
						return false;
					}

					break;

				case HirReferenceQualification qualification:
					if (Operand(qualification.Operand) is not { } qualified)
					{
						return false;
					}

					if (!qualified.Type.Equals(qualification.SourceType))
					{
						return false;
					}

					if (qualified.Origin != qualification.Origin)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(qualification.SourceType) is not HirReferenceShape { IsMutable: true } from)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(qualification.Type) is not HirReferenceShape { IsMutable: false } to)
					{
						return false;
					}

					if (!from.Referent.Equals(to.Referent))
					{
						return false;
					}

					break;

				case HirDereferencePlace dereference:
					if (Operand(dereference.Reference) is not { } referenceValue)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(referenceValue.Type) is not HirReferenceShape referenceShape)
					{
						return false;
					}

					if (!dereference.Type.Equals(referenceShape.Referent))
					{
						return false;
					}

					if (dereference.IsWritable != referenceShape.IsMutable)
					{
						return false;
					}

					if (dereference.Origin != referenceValue.Origin)
					{
						return false;
					}

					break;

				case HirStructValue aggregate:
					{
						if (body.StorageShapes.GetValueOrDefault(aggregate.Type) is not HirStructShape shape)
						{
							return false;
						}

						if (aggregate.Fields.Length != shape.Fields.Length)
						{
							return false;
						}

						var initialized = new HashSet<int>();
						var previous = -1;
						foreach (var field in aggregate.Fields)
						{
							if (field.FieldOrdinal < 0 || field.FieldOrdinal >= shape.Fields.Length)
							{
								return false;
							}

							if (!initialized.Add(field.FieldOrdinal))
							{
								return false;
							}

							if (Operand(field.Value) is not { } fieldValue)
							{
								return false;
							}

							if (!fieldValue.Type.Equals(shape.Fields[field.FieldOrdinal].Type))
							{
								return false;
							}

							if (!IsAdmittedAggregateMemberValue(body, fieldValue))
							{
								return false;
							}

							if (field.Value.Ordinal <= previous)
							{
								return false;
							}

							previous = field.Value.Ordinal;
						}

						break;
					}

				case HirArrayValue array:
					{
						if (body.StorageShapes.GetValueOrDefault(array.Type) is not HirArrayShape shape)
						{
							return false;
						}

						if (array.Elements.Length != shape.Extent)
						{
							return false;
						}

						var previous = -1;
						foreach (var element in array.Elements)
						{
							if (Operand(element) is not { } elementValue)
							{
								return false;
							}

							if (!elementValue.Type.Equals(shape.Element))
							{
								return false;
							}

							if (!IsAdmittedAggregateMemberValue(body, elementValue))
							{
								return false;
							}

							if (element.Ordinal <= previous)
							{
								return false;
							}

							previous = element.Ordinal;
						}

						break;
					}

				case HirArrayReplication replication:
					if (body.StorageShapes.GetValueOrDefault(replication.Type) is not HirArrayShape repeatedShape)
					{
						return false;
					}

					if (replication.Extent != repeatedShape.Extent)
					{
						return false;
					}

					if (Operand(replication.Element) is not { } repeatedValue)
					{
						return false;
					}

					if (!repeatedValue.Type.Equals(repeatedShape.Element))
					{
						return false;
					}

					break;

				case HirCompoundAssignment compound:
					if (Use(compound.Place) is not HirPlace { IsWritable: true } compoundPlace)
					{
						return false;
					}

					if (Operand(compound.Right) is not { } compoundRight)
					{
						return false;
					}

					if (!compoundRight.Type.Equals(compound.OperationType))
					{
						return false;
					}

					if (compound.Place.Ordinal >= compound.Right.Ordinal)
					{
						return false;
					}

					if (!IsValidCompoundAssignment(body, compound, compoundPlace.Type, compoundRight))
					{
						return false;
					}

					break;

				case HirUnionStore store:
					if (Use(store.Place) is not HirUnionPayloadPlace { IsWritable: true } replacement)
					{
						return false;
					}

					if (Operand(store.Value) is not { } newPayload)
					{
						return false;
					}

					if (!replacement.Type.Equals(newPayload.Type))
					{
						return false;
					}

					var orderingViolated = store.TagAwareCleanup
						? store.Place.Ordinal >= store.Value.Ordinal
						: store.Value.Ordinal >= store.Place.Ordinal;
					if (orderingViolated)
					{
						return false;
					}

					var isOwnerOwned = IsOwned(body, replacement.Owner);
					if (store.TagAwareCleanup != isOwnerOwned)
					{
						if (store.TagAwareCleanup)
						{
							return false;
						}

						if (!IsConstructorVariantDestination(body, replacement))
						{
							return false;
						}
					}

					if (store.TagAwareCleanup)
					{
						if (!IsVariantStoreRoot(body, replacement, newPayload))
						{
							return false;
						}
					}

					break;

				case HirOwnedReplace ownedReplacement:
					{
						if (Use(ownedReplacement.Place) is not HirPlace { IsWritable: true } ownerPlace)
						{
							return false;
						}

						if (Operand(ownedReplacement.Value) is not { } ownedSource)
						{
							return false;
						}

						if (!ownedSource.Type.Equals(ownerPlace.Type))
						{
							return false;
						}

						if (ownedReplacement.Place.Ordinal >= ownedReplacement.Value.Ordinal)
						{
							return false;
						}

						if (!IsOwned(body, ownerPlace.Type))
						{
							return false;
						}

						if (!Equals((body.StorageShapes.GetValueOrDefault(ownerPlace.Type) as HirStructShape)?.Destructor, ownedReplacement.Destructor))
						{
							return false;
						}

						if (ownerPlace is HirFieldPlace child)
						{
							if (body.DestructorOwner is { } destroying)
							{
								if (IsDestroyerReceiverField(body, child, destroying))
								{
									if (!IsAdmittedDestroyerFieldReplacement(body, ownedReplacement, ownedSource, child, destroying))
									{
										return false;
									}

									break;
								}
							}
						}

						if (ownerPlace is HirDereferencePlace)
						{
							// Only a fresh scalar-field resource replacement or a
							// constructor with scalar value arguments is admitted.
							// MIR independently proves the exact live backing.
							if (ownedReplacement.RuntimeSelected)
							{
								return false;
							}

							if (ownedSource is not HirStructValue)
							{
								if (ownedSource is not HirCall
									{ Selection.Receiver.Source.Kind: HirReceiverKind.ConstructorDestination } constructor)
								{
									return false;
								}

								if (!constructor.Selection.Signature.Parameters.All(IsScalarValueParameter))
								{
									return false;
								}
							}

							if (ownedReplacement.PreviousState != DestinationOwnershipState.WholeLive)
							{
								return false;
							}

							if (ownedReplacement.Cleanup != DestinationCleanupPlan.WholeLive)
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is not HirStructShape { Destructor: not null } leaf)
							{
								return false;
							}

							if (!leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
							{
								return false;
							}

							break;
						}

						if (!MatchesOwnedSourcePlace(body, ownerPlace, ownedReplacement.RuntimeSelected))
						{
							return false;
						}

						if (GetOwnedRoot(body, ownerPlace) is not { } root)
						{
							return false;
						}

						if (Local(root) is not { IsParameter: false })
						{
							return false;
						}

						if (ownedSource is HirOwnedMove move)
						{
							if (!AreDisjointOwnedPlaces(body, ownerPlace, (HirPlace)body.GetOperation(move.Place)))
							{
								return false;
							}
						}

						if (ownedSource is HirConditional conditionalSource)
						{
							if (HasOverlappingConditionalMove(body, ownerPlace, conditionalSource))
							{
								return false;
							}
						}

						var tagged = body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is HirOptionShape or HirResultShape or HirUnionShape;
						if (ownerPlace is HirIndexPlace)
						{
							if (ownedReplacement.PreviousState != DestinationOwnershipState.Conditional)
							{
								return false;
							}

							var expectedCleanup = tagged
								? DestinationCleanupPlan.TagAwareUnionCleanup
								: DestinationCleanupPlan.ConditionalProjectionAware;
							if (ownedReplacement.Cleanup != expectedCleanup)
							{
								return false;
							}

							if (ownedReplacement.RuntimeSelected)
							{
								if (ownedSource is not (HirStructValue or HirOptionValue or HirResultValue or HirUnionValue
									or HirCall { Selection: { IsNative: false, IsDelegate: false } }))
								{
									return false;
								}
							}
						}
						else if (tagged)
						{
							var expectedCleanup = ownedReplacement.PreviousState == DestinationOwnershipState.Unavailable
								? DestinationCleanupPlan.None
								: DestinationCleanupPlan.TagAwareUnionCleanup;
							if (ownedReplacement.Cleanup != expectedCleanup)
							{
								return false;
							}
						}
						else if (body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is HirArrayShape)
						{
							if (ownedReplacement.PreviousState != DestinationOwnershipState.Conditional)
							{
								return false;
							}

							if (ownedReplacement.Cleanup != DestinationCleanupPlan.ConditionalProjectionAware)
							{
								return false;
							}
						}
						else
						{
							var isGuardedConditional = IsGuardedConditionalProjectionState(body, ownerPlace, root,
								ownedReplacement.PreviousState, ownedReplacement.Cleanup);
							if (!isGuardedConditional)
							{
								if ((ownedReplacement.PreviousState, ownedReplacement.Cleanup) is not
									((DestinationOwnershipState.WholeLive, DestinationCleanupPlan.WholeLive)
									or (DestinationOwnershipState.Unavailable, DestinationCleanupPlan.None)
									or (DestinationOwnershipState.Partial, DestinationCleanupPlan.ProjectionAware)))
								{
									return false;
								}
							}
						}

						if (ownedReplacement.Cleanup == DestinationCleanupPlan.ProjectionAware)
						{
							if (body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is not (HirStructShape { Destructor: null } or HirArrayShape))
							{
								return false;
							}
						}

						break;
					}

				case HirOwnedExternalStore externalStore:
					if (Use(externalStore.Place) is not HirPlace { IsWritable: true } externalPlace)
					{
						return false;
					}

					if (Operand(externalStore.Value) is not { } externalValue)
					{
						return false;
					}

					if (!externalPlace.Type.Equals(externalValue.Type))
					{
						return false;
					}

					if (!IsOwned(body, externalPlace.Type))
					{
						return false;
					}

					if (externalStore.Place.Ordinal >= externalStore.Value.Ordinal)
					{
						return false;
					}

					break;

				case HirAssignment assignment:
					{
						if (Use(assignment.Place) is not HirPlace { IsWritable: true } destination)
						{
							return false;
						}

						if (destination is HirUnionPayloadPlace)
						{
							return false;
						}

						if (IsOwned(body, destination.Type))
						{
							return false;
						}

						if (Operand(assignment.Value) is not { } assigned)
						{
							return false;
						}

						if (!destination.Type.Equals(assigned.Type))
						{
							return false;
						}

						if (assignment.Value.Ordinal >= assignment.Place.Ordinal)
						{
							return false;
						}

						if (body.StorageShapes.GetValueOrDefault(destination.Type) is HirSliceShape)
						{
							return false;
						}

						if (assignment.RebindsReference)
						{
							if (!IsReferenceRebindDestination(body, destination))
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(destination.Type) is not HirReferenceShape)
							{
								return false;
							}

							if (assigned is not (HirBorrow or HirLocalReference or HirCall { Selection: { IsNative: false, IsDelegate: false } }))
							{
								return false;
							}
						}
						else if (body.StorageShapes.GetValueOrDefault(destination.Type) is HirReferenceShape)
						{
							return false;
						}

						break;
					}

				case HirTryStep step:
					{
						if (Operand(step.Call) is not HirCall resultCall)
						{
							return false;
						}

						if (!ReferenceEquals(resultCall.Selection, step.Selection.Selection))
						{
							return false;
						}

						if (resultCall.Origin != step.Selection.Origin)
						{
							return false;
						}

						if (step.Selection.Disposition == HirResultDisposition.Raw)
						{
							if (!step.ErrorDefers.IsEmpty)
							{
								return false;
							}

							if (!step.Selection.ErrorCleanup.IsEmpty)
							{
								return false;
							}
						}

						if (body.StorageShapes.GetValueOrDefault(resultCall.Type) is not HirResultShape resultShape)
						{
							return false;
						}

						if (resultShape != step.Selection.Shape)
						{
							return false;
						}

						// Checked Result payload transport has no nested partial
						// masks. Whole success and whole tagged error owners retain
						// the existing active-variant responsibility.
						if (IsOwned(body, resultShape.Type))
						{
							if (IsOwned(body, resultShape.Ok.Payload))
							{
								if (!IsWholeFallbackPayload(body, resultShape.Ok.Payload))
								{
									return false;
								}
							}

							if (!IsWholeErrorPayload(body, resultShape.Err.Payload))
							{
								return false;
							}
						}

						var consumed = step.Selection.Disposition == HirResultDisposition.Raw ? resultShape.Type : resultShape.Ok.Payload;
						if (step.Selection.Disposition == HirResultDisposition.CheckedDiscard)
						{
							if (step.Local is not null || step.Place is not null || step.Selection.Destination is not null)
							{
								return false;
							}
						}
						else
						{
							if (step.Selection.Disposition is not (HirResultDisposition.Raw or HirResultDisposition.CheckedValue))
							{
								return false;
							}

							if (consumed.Equals(TypeSymbol.Void.Identity))
							{
								return false;
							}

							if (!consumed.Equals(step.Selection.Destination))
							{
								return false;
							}

							if ((step.Local is null) == (step.Place is null))
							{
								return false;
							}

							if (step.Local is { } destinationId)
							{
								if (Local(destinationId) is not { IsParameter: false } success)
								{
									return false;
								}

								if (!success.Type.Equals(consumed))
								{
									return false;
								}
							}

							if (step.Place is { } destinationPlace)
							{
								if (Use(destinationPlace) is not HirPlace { IsWritable: true } target)
								{
									return false;
								}

								if (!target.Type.Equals(consumed))
								{
									return false;
								}

								if (destinationPlace.Ordinal <= step.Call.Ordinal)
								{
									return false;
								}

								if (step.Selection.Disposition == HirResultDisposition.CheckedValue)
								{
									if (IsOwned(body, consumed))
									{
										if (target is not HirLocalPlace direct)
										{
											return false;
										}

										if (Local(direct.Local) is not { IsParameter: false })
										{
											return false;
										}
									}
								}
							}
						}

						break;
					}

				case HirTry attempt:
					{
						if (!ReferenceEquals(attempt.ControlScope.Revision, body.Revision))
						{
							return false;
						}

						if (attempt.ControlScope.Ordinal < 0)
						{
							return false;
						}

						if (!regionIds.Add(attempt.ControlScope))
						{
							return false;
						}

						if (!CheckRegion(attempt.Body, index))
						{
							return false;
						}

						var errors = new List<TypeIdentity>();
						var registered = new List<HirDefer>();
						for (var ordinal = 0; ordinal < attempt.Body.Statements.Length; ordinal++)
						{
							var statement = body.GetOperation(attempt.Body.Statements[ordinal]);
							if (statement is HirDefer defer && defer.Scope == attempt.Body.Id)
							{
								registered.Add(defer);
							}

							if (statement is not HirTryStep step)
								continue;

							var expected = step.Selection.Disposition == HirResultDisposition.Raw
								? Array.Empty<HirDefer>()
								: registered
									.AsEnumerable()
									.Reverse()
									.ToArray();
							if (step.Selection.StatementOrdinal != ordinal)
							{
								return false;
							}

							if (!step.ErrorDefers.SequenceEqual(expected.Select(defer => defer.Id)))
							{
								return false;
							}

							if (!step.Selection.ErrorCleanup.SequenceEqual(expected.Select(defer => defer.Action.Origin)))
							{
								return false;
							}

							if (step.Selection.Disposition != HirResultDisposition.Raw)
							{
								var payload = step.Selection.Shape.Err.Payload;
								if (!errors.Contains(payload))
								{
									if (!expected.Any(defer => HirControlCompletion.CannotCompleteCleanup(defer.Action, body.Operations)))
									{
										errors.Add(payload);
									}
								}
							}
						}

						if (!errors.SequenceEqual(attempt.ErrorAlternatives))
						{
							return false;
						}

						var covered = new HashSet<TypeIdentity>();
						var whole = new HashSet<TypeIdentity>();
						var variants = new HashSet<(TypeIdentity, int)>();
						var bare = false;
						foreach (var handler in attempt.Catches)
						{
							var pattern = handler.Pattern;
							var incoming = ImmutableArray<HirLocalId>.Empty;
							if (handler.Binding is { } bound)
							{
								if (Local(bound) is { } boundLocal)
								{
									if (IsOwned(body, boundLocal.Type))
									{
										incoming = ImmutableArray.Create(bound);
									}
								}
							}

							if (bare)
							{
								return false;
							}

							if (!CheckRegion(handler.Body, index, incoming))
							{
								return false;
							}

							if (pattern.Origin.FilePath != attempt.Origin.FilePath)
							{
								return false;
							}

							if (pattern.Origin.DefaultParameter is not null)
							{
								return false;
							}

							if ((pattern.Binding is null) != (handler.Binding is null))
							{
								return false;
							}

							if (pattern.Error is not { } error)
							{
								if (pattern.VariantOrdinal is not null)
								{
									return false;
								}

								if (handler.Binding is not null)
								{
									return false;
								}

								bare = true;

								continue;
							}

							if (!errors.Contains(error))
							{
								return false;
							}

							if (whole.Contains(error))
							{
								return false;
							}

							covered.Add(error);
							if (pattern.VariantOrdinal is { } variant)
							{
								if (handler.Binding is not null)
								{
									return false;
								}

								if (body.StorageShapes.GetValueOrDefault(error) is not HirEnumShape enumeration)
								{
									return false;
								}

								if (variant < 0 || variant >= enumeration.Values.Length)
								{
									return false;
								}

								if (!variants.Add((error, variant)))
								{
									return false;
								}
							}
							else
							{
								whole.Add(error);
							}

							if (handler.Binding is { } binding)
							{
								if (Local(binding) is not { IsParameter: false, IsMutable: false } localBinding)
								{
									return false;
								}

								if (!localBinding.Type.Equals(error))
								{
									return false;
								}

								if (localBinding.Origin != pattern.Origin)
								{
									return false;
								}
							}
						}

						// <summary>
						// Reports whether a handler error needs a whole or bare handler
						// because no owning payload was admitted.
						// </summary>
						bool IsUnhandledOwningError(TypeIdentity error)
						{
							if (!IsOwned(body, error))
							{
								return false;
							}

							if (bare)
							{
								return false;
							}

							return !whole.Contains(error);
						}

						// An owning error must reach a whole-type or bare handler.
						// With no binding the staged temporary is consumed at dispatch.
						if (errors.Any(IsUnhandledOwningError))
						{
							return false;
						}

						if (!bare)
						{
							if (errors.Any(error => !covered.Contains(error)))
							{
								return false;
							}
						}

						if (attempt.Finally is { } cleanup)
						{
							if (!CheckRegion(cleanup, index))
							{
								return false;
							}
						}

						break;
					}

				case HirDefer defer:
					if (!ReferenceEquals(defer.Scope.Revision, body.Revision))
					{
						return false;
					}

					if (defer.Scope.Ordinal < 0)
					{
						return false;
					}

					var distinctCaptureCount = defer.Captures
						.Distinct()
						.Count();
					if (distinctCaptureCount != defer.Captures.Length)
					{
						return false;
					}

					if (defer.Captures.Any(capture => !IsValidDeferCapture(body, capture)))
					{
						return false;
					}

					if (!ValidDeferOwners(defer))
					{
						return false;
					}

					var ownerCaptureDestinations = defer.OwnerCaptures
						.Select(capture => capture.Destination)
						.ToImmutableArray();
					if (!CheckRegion(defer.Action, index, ownerCaptureDestinations))
					{
						return false;
					}

					break;

				case HirBlock block:
					if (block.IsUnsafe && block.IsBreakTarget)
					{
						return false;
					}

					if (!CheckRegion(block.Body, index))
					{
						return false;
					}

					if (block.StreamInterpolationSegmentCount is { } count)
					{
						if (block.IsUnsafe)
						{
							return false;
						}

						if (block.IsBreakTarget)
						{
							return false;
						}

						if (count != block.Body.Statements.Length)
						{
							return false;
						}

						if (!block.Body.OwnedCleanup.IsEmpty)
						{
							return false;
						}

						if (!block.Body.Statements.All(IsStreamSegment))
						{
							return false;
						}
					}

					break;

				case HirIf branch:
					{
						ImmutableArray<HirLocalId> patternOwners = default;
						if (branch.PatternBinding is { } ownerBinding)
						{
							if (Local(ownerBinding) is { } ownerLocal)
							{
								if (IsOwned(body, ownerLocal.Type))
								{
									patternOwners = ImmutableArray.Create(ownerBinding);
								}
							}
						}

						if (Operand(branch.Condition) is not { } condition)
						{
							return false;
						}

						if (!condition.Type.Equals(TypeSymbol.Bool.Identity))
						{
							return false;
						}

						if (!CheckRegion(branch.Then, index, patternOwners))
						{
							return false;
						}

						if (branch.Else is { } otherwise)
						{
							if (!CheckRegion(otherwise, index))
							{
								return false;
							}
						}

						if (branch.PatternBinding is { } matchedBinding)
						{
							if (condition is not HirVariantTest match)
							{
								return false;
							}

							if (body.GetOperation(match.Operand) is not HirValue matchSubject)
							{
								return false;
							}

							if (GetTaggedVariant(body, match.Union, match.VariantOrdinal) is not { } matchPayload)
							{
								return false;
							}

							if (matchPayload.Equals(TypeSymbol.Void.Identity))
							{
								return false;
							}

							if (Local(matchedBinding) is not { IsParameter: false, IsMutable: true } matchedLocal)
							{
								return false;
							}

							if (matchedLocal.Origin != match.Origin)
							{
								return false;
							}

							if (!MatchesPatternBinding(body, matchSubject.Type, match.Union, matchPayload, matchedLocal.Type))
							{
								return false;
							}
						}

						break;
					}

				case HirSwitch dispatch:
					{
						if (Operand(dispatch.Subject) is not { } switchSubject)
						{
							return false;
						}

						if (!MatchesPatternSubject(body, switchSubject.Type, dispatch.SubjectType))
						{
							return false;
						}

						if (!ReferenceEquals(dispatch.Exit.Revision, body.Revision))
						{
							return false;
						}

						if (dispatch.Exit.Ordinal < 0)
						{
							return false;
						}

						if (!regionIds.Add(dispatch.Exit))
						{
							return false;
						}

						var enumeration = body.StorageShapes.GetValueOrDefault(dispatch.SubjectType) as HirEnumShape;
						if (enumeration is null)
						{
							if (body.StorageShapes.GetValueOrDefault(dispatch.SubjectType) is not (HirUnionShape or HirOptionShape or HirResultShape))
							{
								return false;
							}
						}

						var allArmsTagged = enumeration is not null && dispatch.Arms.All(arm => arm.VariantOrdinal is not null);
						if (dispatch.TrapUnmatched != allArmsTagged)
						{
							return false;
						}

						var last = dispatch.Subject.Ordinal;
						foreach (var arm in dispatch.Arms)
						{
							ImmutableArray<HirLocalId> armOwners = default;
							if (arm.Binding is { } armBinding)
							{
								if (Local(armBinding) is { } armLocal)
								{
									if (IsOwned(body, armLocal.Type))
									{
										armOwners = ImmutableArray.Create(armBinding);
									}
								}
							}

							if (arm.Origin != arm.Body.Origin)
							{
								return false;
							}

							if (!CheckRegion(arm.Body, index, armOwners))
							{
								return false;
							}

							if (arm.Body.Statements.Any(statement => statement.Ordinal <= last))
							{
								return false;
							}

							if (!arm.Body.Statements.IsEmpty)
							{
								last = arm.Body.Statements[^1].Ordinal;
							}

							if (arm.VariantOrdinal is not { } ordinal)
							{
								if (arm.Binding is not null)
									return false;

								continue;
							}

							if (enumeration is not null)
							{
								if (ordinal < 0 || ordinal >= enumeration.Values.Length || arm.Binding is not null)
								{
									return false;
								}

								continue;
							}

							var casePayload = GetTaggedVariant(body, dispatch.SubjectType, ordinal);
							if (casePayload is null)
							{
								return false;
							}

							if (arm.Binding is { } binding)
							{
								if (casePayload.Equals(TypeSymbol.Void.Identity))
								{
									return false;
								}

								if (Local(binding) is not { IsParameter: false, IsMutable: false } localBinding)
								{
									return false;
								}

								if (body.StorageShapes.GetValueOrDefault(dispatch.SubjectType) is HirOptionShape { IsNpo: true })
								{
									if (switchSubject.Type.Equals(dispatch.SubjectType))
									{
										return false;
									}
								}

								if (!MatchesPatternBinding(body, switchSubject.Type, dispatch.SubjectType, casePayload, localBinding.Type))
								{
									return false;
								}

								if (localBinding.Origin != arm.Origin)
								{
									return false;
								}
							}
						}

						break;
					}

				case HirWhile loop:
					if (Operand(loop.Condition) is not { } test)
					{
						return false;
					}

					if (!test.Type.Equals(TypeSymbol.Bool.Identity))
					{
						return false;
					}

					if (!CheckRegion(loop.Body, index))
					{
						return false;
					}

					break;

				case HirFor loop:
					if (!ReferenceEquals(loop.InitializerScope.Revision, body.Revision))
					{
						return false;
					}

					if (loop.InitializerScope.Ordinal < 0)
					{
						return false;
					}

					if (!regionIds.Add(loop.InitializerScope))
					{
						return false;
					}

					if (Use(loop.Initializer) is not (HirDeclaration or HirHeapDeclaration))
					{
						return false;
					}

					if (Operand(loop.Condition) is not { } forTest)
					{
						return false;
					}

					if (!forTest.Type.Equals(TypeSymbol.Bool.Identity))
					{
						return false;
					}

					if (!CheckRegion(loop.Body, index))
					{
						return false;
					}

					if (!IsLoopIncrement(Use(loop.Increment)))
					{
						return false;
					}

					if (loop.Initializer.Ordinal >= loop.Condition.Ordinal)
					{
						return false;
					}

					if (loop.Condition.Ordinal >= loop.Increment.Ordinal)
					{
						return false;
					}

					if (loop.Body.Statements.Any(statement => IsOutsideForControlRange(loop, statement)))
					{
						return false;
					}

					break;

				case HirForeach loop:
					{
						var selection = loop.Selection;
						if (!ReferenceEquals(loop.LoopScope.Revision, body.Revision))
						{
							return false;
						}

						if (loop.LoopScope.Ordinal < 0)
						{
							return false;
						}

						if (!regionIds.Add(loop.LoopScope))
						{
							return false;
						}

						if (selection.Origin is not HirGeneratedOrigin
							{
								Purpose: HirGeneratedPurpose.ForeachLowering,
								Role: HirGeneratedRole.LoopControl
							})
						{
							return false;
						}

						if (selection.Origin != loop.Origin)
						{
							return false;
						}

						if (Use(loop.Collection) is not { } collectionOperand)
						{
							return false;
						}

						if (!MatchesForeachCollectionOperand(body, loop, collectionOperand))
						{
							return false;
						}

						if (!MatchesForeachCollection(body, selection.Collection, selection))
						{
							return false;
						}

						if (!MatchesForeachItem(body, selection))
						{
							return false;
						}

						if (!MatchesForeachIterator(body, loop))
						{
							return false;
						}

						if (Local(loop.Item) is not { IsParameter: false } item)
						{
							return false;
						}

						if (!item.Type.Equals(selection.Binding))
						{
							return false;
						}

						if (item.Origin != loop.Origin)
						{
							return false;
						}

						if (item.IsMutable != (selection.BindingKind is ForEachVariableKind.Var or ForEachVariableKind.RefVar))
						{
							return false;
						}

						if (!CheckRegion(loop.Body, index))
						{
							return false;
						}

						if (loop.Body.Statements.Any(statement => statement.Ordinal <= loop.Collection.Ordinal))
						{
							return false;
						}

						break;
					}

				case HirJump jump:
					if (!ReferenceEquals(jump.Target.Revision, body.Revision))
					{
						return false;
					}

					if (jump.Target.Ordinal < 0)
					{
						return false;
					}

					break;

				case HirHeapDeclaration allocation:
					{
						if (Local(allocation.Local) is not { IsHeapAllocated: true, IsParameter: false } heapOwner)
						{
							return false;
						}

						if (heapOwner.Origin != allocation.Origin)
						{
							return false;
						}

						if (Operand(allocation.Operand) is not { } operand)
						{
							return false;
						}

						if (allocation.Kind == HirHeapKind.Object)
						{
							var formedObject = IsFormedHeapObject(body, operand, heapOwner.Type);
							if (!heapOwner.Type.Equals(allocation.AllocatedType))
							{
								return false;
							}

							if (!formedObject)
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(heapOwner.Type) is not HirStructShape heapStructure)
							{
								return false;
							}

							if (!heapStructure.SupportsHeapFormation(body.StorageShapes))
							{
								return false;
							}
						}
						else
						{
							if (allocation.Kind != HirHeapKind.Array)
							{
								return false;
							}

							if (!operand.Type.Equals(TypeSymbol.Int.Identity))
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(heapOwner.Type) is not HirSliceShape slice)
							{
								return false;
							}

							if (!slice.Element.Equals(allocation.AllocatedType))
							{
								return false;
							}

							if (!HirDefaultRecipe.FormsWithoutActiveResources(allocation.AllocatedType, body.StorageShapes))
							{
								return false;
							}
						}

						break;
					}

				case HirDeclaration declaration:
					{
						var local = Local(declaration.Local);
						if (local is null)
						{
							return false;
						}

						if (local.IsParameter)
						{
							return false;
						}

						if (local.IsHeapAllocated)
						{
							return false;
						}

						if (IsOwned(body, local.Type))
						{
							if (declaration.Initializer is null)
							{
								if (!AllowsUninitializedOwnedLocal(body, local))
								{
									return false;
								}
							}
						}

						if (body.StorageShapes.GetValueOrDefault(local.Type) is HirFormatterShape)
						{
							if (declaration.Initializer is not null)
							{
								return false;
							}

							break;
						}

						if (declaration.Initializer is { } initializer)
						{
							if (Operand(initializer) is not { } initialValue)
							{
								return false;
							}

							if (!local.Type.Equals(initialValue.Type))
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape)
							{
								if (initialValue is not (HirBorrow or HirLocalReference or HirReferenceQualification or HirOptionPayload
									or HirCall { Selection: { IsNative: false, IsDelegate: false } }))
								{
									if (!IsLocalReferenceFieldRead(initialValue))
									{
										return false;
									}
								}
							}
						}
						else
						{
							if (!local.IsMutable && !local.AllowsProjectionWrite)
							{
								return false;
							}

							if (local.Type.Equals(TypeSymbol.String.Identity))
							{
								return false;
							}

							if (body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape or HirDelegateShape)
							{
								return false;
							}
						}

						break;
					}

				case HirReturn ret:
					if (ret.TransferredBackings.IsDefault)
					{
						return false;
					}

					if (ret.Value is { } returned)
					{
						if (Operand(returned) is not { } returnedValue)
						{
							return false;
						}

						var exactShape = HasExactBackingShape(body, ret, returnedValue);
						var inferenceException = IsBackingInferenceException(body, ret, returnedValue, inferBackingTransfers);
						if (!returnedValue.Type.Equals(body.Signature.ReturnType))
						{
							return false;
						}

						if (exactShape && !inferenceException)
						{
							if (!MatchesBackingReturn(body, returnedValue, ret.TransferredBackings))
							{
								return false;
							}
						}

						if (!ret.HasExactBackingSelection && ret.TransferredBackings.IsEmpty)
						{
							if (body.StorageShapes.GetValueOrDefault(returnedValue.Type) is HirReferenceShape)
							{
								if (!MatchesReferenceReturn(body, returnedValue))
								{
									return false;
								}
							}
						}
					}
					else
					{
						if (ret.HasExactBackingSelection || !ret.TransferredBackings.IsEmpty)
						{
							return false;
						}

						if (!body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
						{
							return false;
						}
					}

					break;

				case HirFormatterWrite write:
					{
						if (Local(write.Receiver) is not { } receiver)
						{
							return false;
						}

						if (!IsFormatterStorage(body, receiver.Type))
						{
							return false;
						}

						if (write.Origin is not HirGeneratedOrigin
							{
								Purpose: HirGeneratedPurpose.FormattingLowering,
								Role: HirGeneratedRole.FormattingOperation
							})
						{
							return false;
						}

						if (write.Segments.IsDefaultOrEmpty)
						{
							return false;
						}

						var previous = -1;
						foreach (var segment in write.Segments)
						{
							if (segment is HirFormatterText { Text: not null })
								continue;

							if (segment is not HirFormatterValue formattedValue)
							{
								return false;
							}

							if (formattedValue.Value.Ordinal <= previous)
							{
								return false;
							}

							if (Operand(formattedValue.Value) is not { } operand)
							{
								return false;
							}

							if (!operand.Type.Equals(formattedValue.Selection.Type))
							{
								return false;
							}

							if (!IsValidFormatting(body, formattedValue.Selection))
							{
								return false;
							}

							previous = formattedValue.Value.Ordinal;
						}

						break;
					}

				case HirConsoleFormat formatting:
					if (formatting.Context is not (FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine))
					{
						return false;
					}

					if (formatting.Origin is not HirGeneratedOrigin
						{
							Purpose: HirGeneratedPurpose.FormattingLowering,
							Role: HirGeneratedRole.FormattingOperation
						})
					{
						return false;
					}

					if (Operand(formatting.Value) is not { } formatted)
					{
						return false;
					}

					if (!formatted.Type.Equals(formatting.Selection.Type))
					{
						return false;
					}

					if (!IsValidFormatting(body, formatting.Selection))
					{
						return false;
					}

					break;

				case HirDiscard discard:
					if (Operand(discard.Value) is not { } discardedValue)
					{
						return false;
					}

					if (!IsDiscardableResult(body, discardedValue))
					{
						if (!IsFreshResourceDiscard(body, discardedValue))
						{
							return false;
						}
					}

					break;

				case HirExpressionStatement statement:
					{
						var discarded = Operand(statement.Value);
						if (statement.Id == body.Delegation)
						{
							if (discarded is not HirCall initializer)
							{
								return false;
							}

							if (initializer.Selection.Receiver?.Source.Kind != HirReceiverKind.DelegatingDestination)
							{
								return false;
							}
						}

						if (!IsDiscardedStatementResult(body, discarded))
						{
							return false;
						}

						break;
					}

				default:
					return false;
			}
		}

		trace?.BeginSchedule();
		if (!CheckRegion(body.Root, body.Operations.Length))
		{
			return false;
		}

		if (uses.Any(count => count != 1))
		{
			return false;
		}

		if (!HasContiguousRegionIds(body, regionIds))
		{
			return false;
		}

		trace?.BeginScope();
		if (!VerifyLexicalScope(body))
		{
			return false;
		}

		return VerifyForwardingBody(body);

		// <summary>
		// Resolves a local identity within this frozen body. Both operation
		// and region verification must reject foreign or out-of-range IDs.
		// </summary>
		HirLocal? Local(HirLocalId id)
		{
			if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= body.Locals.Length)
			{
				return null;
			}

			return body.Locals[id.Ordinal];
		}

		// <summary>
		// Inspect the already verified load and field operands without
		// counting their evaluation edges again. Their own operation
		// cases have checked the identities, types and capabilities.
		// </summary>
		bool IsLocalReferenceFieldRead(HirValue value)
		{
			if (value is not HirLoad load)
			{
				return false;
			}

			if (body.GetOperation(load.Place) is not HirFieldPlace field)
			{
				return false;
			}

			return body.GetOperation(field.Receiver) is HirLocalPlace;
		}

		// <summary>
		// Classifies an operation admitted as the stream interpolation segment
		// alongside its counted formatting segment list.
		// </summary>
		bool IsStreamSegment(HirOperationId id)
		{
			return body.GetOperation(id) switch
			{
				HirExpressionStatement statement => body.GetOperation(statement.Value) is HirCall,
				HirConsoleFormat or HirFormatterWrite => true,
				_ => false
			};
		}

		// <summary>
		// Checks whether a for-loop increment operation is one of the admitted
		// assignment or mutating call forms.
		// </summary>
		bool IsLoopIncrement(HirOperation? operation)
		{
			if (operation is HirAssignment or HirCompoundAssignment or HirOwnedReplace or HirUnionStore or HirDiscard)
			{
				return true;
			}

			if (operation is not HirExpressionStatement statement)
			{
				return false;
			}

			return body.GetOperation(statement.Value) is HirMutation or HirCall;
		}

		// <summary>
		// Checks distinct invocation storage for the currently admitted
		// whole-owner transport. Direct arrays retain their logical slot
		// state, and tagged owners retain their selected discriminator.
		// </summary>
		bool ValidDeferOwners(HirDefer defer)
		{
			if (defer.OwnerCaptures.IsDefault)
			{
				return false;
			}

			if (defer.OwnerCaptures.Any(capture => capture is null))
			{
				return false;
			}

			var distinctSourceCount = defer.OwnerCaptures
				.Select(capture => capture.Source)
				.Distinct()
				.Count();
			if (distinctSourceCount != defer.OwnerCaptures.Length)
			{
				return false;
			}

			var distinctDestinationCount = defer.OwnerCaptures
				.Select(capture => capture.Destination)
				.Distinct()
				.Count();
			if (distinctDestinationCount != defer.OwnerCaptures.Length)
			{
				return false;
			}

			if (!defer.OwnerCaptures.IsEmpty)
			{
				var capturedSources = defer.OwnerCaptures
					.Select(capture => capture.Source);
				// Invariant: captures were resolved by IsValidDeferCapture before owner transport checks.
				var ownedCaptures = defer.Captures
					.Where(capture => IsOwned(body, Local(capture)!.Type));
				if (!capturedSources.SequenceEqual(ownedCaptures))
				{
					return false;
				}
			}

			return defer.OwnerCaptures.All(capture => IsValidOwnerCapture(defer, capture));
		}

		// <summary>
		// Checks that one deferred owner capture joins two captured locals whose
		// type admits the owner transport contract.
		// </summary>
		bool IsValidOwnerCapture(HirDefer defer, HirDeferOwnerCapture capture)
		{
			if (capture is null)
			{
				return false;
			}

			if (!defer.Captures.Contains(capture.Source))
			{
				return false;
			}

			if (defer.Captures.Contains(capture.Destination))
			{
				return false;
			}

			if (Local(capture.Source) is not { IsHeapAllocated: false } source)
			{
				return false;
			}

			if (Local(capture.Destination) is not { IsParameter: false, IsMutable: false, IsHeapAllocated: false } destination)
			{
				return false;
			}

			if (!destination.Type.Equals(source.Type))
			{
				return false;
			}

			return HirDeferOwnerCapture.SupportsTransport(source.Type, body.StorageShapes);
		}

		// <summary>
		// Checks that a defer registration targets the current scope and derives its
		// capture list from the immediately preceding declarations in order.
		// </summary>
		bool HasInvalidDeferRegistration(HirDefer registration, HirRegionId scopeId, List<HirOperationId> preceding)
		{
			if (HasInvalidDeferTarget(registration))
			{
				if (registration.Scope != scopeId)
				{
					return true;
				}
			}

			if (registration.Captures.Length > preceding.Count)
			{
				return true;
			}

			return HasMismatchedDeferCaptureDeclarations(registration, preceding);
		}

		// <summary>
		// Checks whether a targeted defer registration uses a capture that is not a
		// valid scalar or owner transfer declaration.
		// </summary>
		bool HasInvalidDeferTarget(HirDefer registration)
		{
			if (!registration.IsTargeted)
			{
				return true;
			}

			return registration.Captures.Any(capture => IsInvalidTargetedDeferCapture(registration, capture));
		}

		// <summary>
		// Checks one targeted defer capture for resolution, scalar locality, or a
		// matching owner transfer pair.
		// </summary>
		bool IsInvalidTargetedDeferCapture(HirDefer registration, HirLocalId capture)
		{
			if (Local(capture) is not { } captured)
			{
				return true;
			}

			if (IsScalar(captured.Type))
			{
				return false;
			}

			return !registration.OwnerCaptures.Any(transfer => transfer.Source == capture);
		}

		// <summary>
		// Checks that the declarations immediately before a defer registration
		// project the captured locals in the same reverse order.
		// </summary>
		bool HasMismatchedDeferCaptureDeclarations(HirDefer registration, List<HirOperationId> preceding)
		{
			var declaredCaptureLocals = preceding
				.TakeLast(registration.Captures.Length)
				.Select(body.GetOperation)
				.OfType<HirDeclaration>()
				.Where(declaration => IsDeferCaptureDeclaration(body, declaration))
				.Select(declaration => declaration.Local);

			return !declaredCaptureLocals.SequenceEqual(registration.Captures);
		}

		// <summary>
		// Verifies one statement region, its ordering, capture declarations, and
		// exact owned-cleanup projection in lexical order.
		// </summary>
		bool CheckRegion(HirRegion region, int owner, ImmutableArray<HirLocalId> incomingOwners = default)
		{
			if (!ReferenceEquals(region.Id.Revision, body.Revision))
			{
				return false;
			}

			if (region.Id.Ordinal < 0)
			{
				return false;
			}

			if (!regionIds.Add(region.Id))
			{
				return false;
			}

			if (!PrimaryOriginIsValid(body, region.Origin))
			{
				return false;
			}

			if (region.Origin.DefaultParameter is not null)
			{
				return false;
			}

			var previous = -1;
			var preceding = new List<HirOperationId>();
			foreach (var statement in region.Statements)
			{
				if (!ReferenceEquals(statement.Revision, body.Revision))
				{
					return false;
				}

				if (statement.Ordinal <= previous)
				{
					return false;
				}

				if (statement.Ordinal >= owner)
				{
					return false;
				}

				if (body.Operations[statement.Ordinal] is HirValue or HirPlace)
				{
					return false;
				}

				if (body.GetOperation(statement) is HirDefer registration)
				{
					if (HasInvalidDeferRegistration(registration, region.Id, preceding))
					{
						return false;
					}
				}

				uses[statement.Ordinal]++;
				previous = statement.Ordinal;
				preceding.Add(statement);
			}

			var cleanup = region.Statements
				.Select(body.GetOperation)
				.Select(GetDeclaredCleanupLocal)
				.OfType<HirLocalId>()
				.Where(local => RequiresCleanup(body, local))
				.Reverse();

			if (region.Id == body.Root.Id)
			{
				cleanup = cleanup.Concat(
					body.Locals
						.Where(local => IsOwnedRootParameter(body, local))
						.Reverse()
						.Select(local => local.Id));
			}

			if (!incomingOwners.IsDefault)
			{
				cleanup = cleanup.Concat(incomingOwners.Reverse());
			}

			return region.OwnedCleanup.SequenceEqual(cleanup);
		}
	}

	/// <summary>
	/// Checks whether a native export parameter is passed by value or raw pointer
	/// without a default value.
	/// </summary>
	private static bool IsNativeExportParameter(HirParameter parameter)
	{
		if (parameter.PassingMode is not (HirPassingMode.Value or HirPassingMode.RawPointer))
		{
			return false;
		}

		return parameter.Default is null;
	}

	/// <summary>
	/// Checks that one global storage entry names its nominal type and satisfies
	/// linkage, storage and ownership constraints.
	/// </summary>
	private static bool IsValidGlobalStorageEntry(HirBody body, KeyValuePair<TypeIdentity, HirGlobalStorage> pair)
	{
		if (!pair.Key.Equals(pair.Value.Identity))
		{
			return false;
		}

		if (!pair.Key.IsNominalDeclaration)
		{
			return false;
		}

		if (!ReferenceEquals(pair.Key.Universe, body.Signature.Callable.Universe))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(pair.Value.QualifiedName))
		{
			return false;
		}

		if (!IsValidGlobalLinkage(body, pair.Value))
		{
			return false;
		}

		if (!IsStorage(body, pair.Value.Type))
		{
			return false;
		}

		if (IsOwned(body, pair.Value.Type))
		{
			return false;
		}

		return body.StorageShapes.GetValueOrDefault(pair.Value.Type) is not HirSliceShape;
	}

	/// <summary>
	/// Checks whether an owned value operation may be admitted directly or through
	/// a valid default formation.
	/// </summary>
	private static bool IsAdmittedOwnedValue(HirBody body, HirValue value)
	{
		if (value is HirStructValue or HirArrayValue or HirOwnedMove or HirCall
			or HirOptionValue or HirResultValue or HirUnionValue or HirConditional
			or HirCoalesce or HirCatchValue or HirOptionalChain or HirString
			or HirStringConcatenation or HirStringClone or HirStringView
			or HirTypeDescriptor or HirStringInterpolation)
		{
			return true;
		}

		if (value is HirLocalReference or HirLoad)
		{
			return true;
		}

		if (value is HirFormDefault defaultFormation)
		{
			return HirDefaultRecipe.FormsWithoutActiveResources(defaultFormation.Type, body.StorageShapes);
		}

		if (value is HirDefault defaultArgument)
		{
			if (!IsValidDefault(body, defaultArgument))
			{
				return false;
			}

			return HirDefaultRecipe.FormsWithoutActiveResources(defaultArgument.Type, body.StorageShapes);
		}

		return false;
	}

	/// <summary>
	/// Checks whether a type descriptor names the canonical two-field typeof
	/// structure with matching identity, field names and field types.
	/// </summary>
	private static bool IsValidTypeDescriptorOperation(HirBody body, HirTypeDescriptor descriptor)
	{
		if (descriptor.Subject.IsDependent)
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(descriptor.Name))
		{
			return false;
		}

		if (descriptor.NameId != TypeofConstant.ComputeId(descriptor.Name))
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(descriptor.Type) is not HirStructShape { Destructor: null } descriptorShape)
		{
			return false;
		}

		if (descriptorShape.Fields.Length != 2)
		{
			return false;
		}

		if (descriptorShape.Fields[0].Name != "id")
		{
			return false;
		}

		if (!descriptorShape.Fields[0].Type.Equals(TypeSymbol.UInt.Identity))
		{
			return false;
		}

		if (descriptorShape.Fields[1].Name != "name")
		{
			return false;
		}

		return descriptorShape.Fields[1].Type.Equals(TypeSymbol.String.Identity);
	}

	/// <summary>
	/// Checks that a layout constant has the native unsigned type and fits the
	/// active native integer width.
	/// </summary>
	private static bool IsValidLayoutConstant(HirBody body, HirLayoutConstant layout)
	{
		if (!layout.Type.Equals(TypeSymbol.NUInt.Identity))
		{
			return false;
		}

		if (body.NativeIntegerBits == 64)
		{
			return true;
		}

		return layout.Value <= uint.MaxValue;
	}

	/// <summary>
	/// Checks that a form default uses the general or embedded formation context
	/// and an admitted default formation recipe.
	/// </summary>
	private static bool IsSupportedFormDefault(HirBody body, HirFormDefault formation)
	{
		if (formation.Formation is not (FormationContextKind.General or FormationContextKind.Embedded))
		{
			return false;
		}

		return HirDefaultRecipe.IsSupported(formation.Type, body.StorageShapes);
	}

	/// <summary>
	/// Checks that an operator parameter has no default and uses value passing
	/// with the ordinary parameter contract.
	/// </summary>
	private static bool IsValidOperatorParameter(HirBody body, HirParameter parameter)
	{
		if (parameter.Default is not null)
		{
			return false;
		}

		if (parameter.PassingMode != HirPassingMode.Value)
		{
			return false;
		}

		return IsValidParameter(body, parameter);
	}

	/// <summary>
	/// Checks whether a use of a heap-allocated place would duplicate the unique
	/// allocation obligation instead of projecting or borrowing from it.
	/// </summary>
	private static bool IsRejectedHeapPlaceUse(HirBody body, HirLocalPlace heapPlace, HirOperation operation, HirOperationId id)
	{
		if (operation is HirFieldPlace or HirBorrow)
		{
			return false;
		}

		if (operation is HirForeach loop && loop.Collection == id && !loop.Selection.IsReferenceBinding)
		{
			if (body.StorageShapes.GetValueOrDefault(heapPlace.Type) is HirSliceShape slice
				&& IsIterableSliceElement(slice.Element))
			{
				return false;
			}
		}

		if (body.StorageShapes.GetValueOrDefault(heapPlace.Type) is HirStructShape { Destructor: null })
		{
			if (operation is HirCall
				{
					Selection: { Kind: CallableKind.InstanceExtension, IsNative: false, IsDelegate: false },
					ReceiverPlace: { } receiver
				})
			{
				if (receiver == id)
				{
					return false;
				}
			}
		}

		return true;

		// <summary>
		// Checks that a heap slice can be iterated by value without transferring
		// or publishing its allocation.
		// </summary>
		bool IsIterableSliceElement(TypeIdentity element)
		{
			if (IsScalar(element) || element.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			return body.StorageShapes.GetValueOrDefault(element) is HirEnumShape or HirOptionShape;
		}
	}

	/// <summary>
	/// Checks that a destroyed field receiver projects through the destructor's
	/// own receiver slot.
	/// </summary>
	private static bool IsDestroyerReceiverField(HirBody body, HirFieldPlace child, TypeIdentity destroying)
	{
		if (body.GetOperation(child.Receiver) is not HirDereferencePlace parent)
		{
			return false;
		}

		if (!parent.Type.Equals(destroying))
		{
			return false;
		}

		if (body.GetOperation(parent.Reference) is not HirLoad reference)
		{
			return false;
		}

		if (body.GetOperation(reference.Place) is not HirLocalPlace receiverSlot)
		{
			return false;
		}

		return receiverSlot.Local == body.Receiver;
	}

	/// <summary>
	/// Checks that a destructor-owned field replacement has a fresh scalar-field
	/// source and whole-live cleanup state.
	/// </summary>
	private static bool IsAdmittedDestroyerFieldReplacement(HirBody body, HirOwnedReplace ownedReplacement,
		HirValue ownedSource, HirFieldPlace child, TypeIdentity destroying)
	{
		if (ownedReplacement.RuntimeSelected)
		{
			return false;
		}

		if (ownedSource is not (HirStructValue or HirCall
			{ Selection: { Kind: CallableKind.Free, IsNative: false, IsDelegate: false, IsVariadic: false, Intrinsic: null, Receiver: null } }))
		{
			return false;
		}

		if (ownedReplacement.PreviousState != DestinationOwnershipState.WholeLive)
		{
			return false;
		}

		if (ownedReplacement.Cleanup != DestinationCleanupPlan.WholeLive)
		{
			return false;
		}

		if (child.Type.Equals(destroying))
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(child.Type) is not HirStructShape { Destructor: not null } childShape)
		{
			return false;
		}

		return childShape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	/// <summary>
	/// Checks that a parameter is passed by value and stores a scalar type.
	/// </summary>
	private static bool IsScalarValueParameter(HirParameter parameter)
	{
		if (parameter.PassingMode != HirPassingMode.Value)
		{
			return false;
		}

		return IsScalar(parameter.Type);
	}

	/// <summary>
	/// Checks whether either arm of a conditional value transfers an owned place
	/// that overlaps the replacement destination.
	/// </summary>
	private static bool HasOverlappingConditionalMove(HirBody body, HirPlace ownerPlace, HirConditional conditional)
	{
		if (IsOverlappingConditionalArm(body, ownerPlace, conditional.Then))
		{
			return true;
		}

		return IsOverlappingConditionalArm(body, ownerPlace, conditional.Else);
	}

	/// <summary>
	/// Checks whether one conditional arm is an owned move overlapping the
	/// replacement destination.
	/// </summary>
	private static bool IsOverlappingConditionalArm(HirBody body, HirPlace ownerPlace, HirOperationId arm)
	{
		if (body.GetOperation(arm) is not HirOwnedMove branchMove)
		{
			return false;
		}

		return !AreDisjointOwnedPlaces(body, ownerPlace, (HirPlace)body.GetOperation(branchMove.Place));
	}

	/// <summary>
	/// Checks the guarded conditional projection state selected for a destructured
	/// owner root or field-state flag.
	/// </summary>
	private static bool IsGuardedConditionalProjectionState(HirBody body, HirPlace ownerPlace, HirLocalId root,
		DestinationOwnershipState previousState, DestinationCleanupPlan cleanup)
	{
		if (previousState != DestinationOwnershipState.Conditional)
		{
			return false;
		}

		if (cleanup != DestinationCleanupPlan.ConditionalProjectionAware)
		{
			return false;
		}

		if (ownerPlace is HirLocalPlace && body.StorageShapes.GetValueOrDefault(ownerPlace.Type) is HirStructShape { Destructor: not null })
		{
			return true;
		}

		if (ownerPlace is not (HirLocalPlace or HirFieldPlace))
		{
			return false;
		}

		return !OwnershipStructStatePlan.Create(body.Locals[root.Ordinal].Type, body.StorageShapes).IsEmpty;
	}

	/// <summary>
	/// Checks whether a reference rebind destination is a writable place form
	/// whose local slot is mutable and non-parameter.
	/// </summary>
	private static bool IsReferenceRebindDestination(HirBody body, HirPlace destination)
	{
		if (destination is HirGlobalPlace or HirFieldPlace)
		{
			return true;
		}

		if (destination is not HirLocalPlace slot)
		{
			return false;
		}

		if (!ReferenceEquals(slot.Local.Revision, body.Revision))
		{
			return false;
		}

		if (slot.Local.Ordinal < 0 || slot.Local.Ordinal >= body.Locals.Length)
		{
			return false;
		}

		var local = body.Locals[slot.Local.Ordinal];
		if (local.IsParameter)
		{
			return false;
		}

		return local.IsMutable;
	}

	/// <summary>
	/// Checks whether a deferred local capture resolves to an immutable
	/// non-parameter local of scalar, string, or owned storage.
	/// </summary>
	private static bool IsValidDeferCapture(HirBody body, HirLocalId capture)
	{
		if (!ReferenceEquals(capture.Revision, body.Revision))
		{
			return false;
		}

		if (capture.Ordinal < 0 || capture.Ordinal >= body.Locals.Length)
		{
			return false;
		}

		var local = body.Locals[capture.Ordinal];
		if (local.IsParameter || local.IsMutable)
		{
			return false;
		}

		if (IsScalar(local.Type) || local.Type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return IsOwned(body, local.Type);
	}

	/// <summary>
	/// Checks whether a statement ordinal lies outside the controlled condition
	/// and increment range of a for loop.
	/// </summary>
	private static bool IsOutsideForControlRange(HirFor loop, HirOperationId statement)
	{
		if (statement.Ordinal <= loop.Condition.Ordinal)
		{
			return true;
		}

		return statement.Ordinal >= loop.Increment.Ordinal;
	}

	/// <summary>
	/// Checks whether a heap object operand is a matching struct value or a
	/// destination constructor call on a verified construction place.
	/// </summary>
	private static bool IsFormedHeapObject(HirBody body, HirValue operand, TypeIdentity heapType)
	{
		if (operand is HirStructValue structureValue)
		{
			return structureValue.Type.Equals(heapType);
		}

		if (operand is not HirCall constructor)
		{
			return false;
		}

		if (!constructor.Type.Equals(heapType))
		{
			return false;
		}

		if (constructor.Selection.Receiver?.Source.Kind != HirReceiverKind.ConstructorDestination)
		{
			return false;
		}

		if (!constructor.Selection.Signature.ReturnType.Equals(heapType))
		{
			return false;
		}

		if (constructor.ReceiverPlace is not { } constructionPlace)
		{
			return false;
		}

		if (body.GetOperation(constructionPlace) is not HirConstructionPlace construction)
		{
			return false;
		}

		return construction.Type.Equals(heapType);
	}

	/// <summary>
	/// Checks whether a return selects the exact backing shape either explicitly,
	/// through transferred backings, or through a non-owning option return.
	/// </summary>
	private static bool HasExactBackingShape(HirBody body, HirReturn ret, HirValue returnedValue)
	{
		if (ret.HasExactBackingSelection || !ret.TransferredBackings.IsEmpty)
		{
			return true;
		}

		return body.StorageShapes.GetValueOrDefault(returnedValue.Type) is HirOptionShape { IsNpo: true };
	}

	/// <summary>
	/// Checks whether the provisional backing inference path defers the backing
	/// check for an exact-shape transfer in one body.
	/// </summary>
	private static bool IsBackingInferenceException(HirBody body, HirReturn ret, HirValue returnedValue, bool inferBackingTransfers)
	{
		if (!inferBackingTransfers)
		{
			return false;
		}

		if (!ret.HasExactBackingSelection)
		{
			return false;
		}

		if (!ret.TransferredBackings.IsEmpty)
		{
			return false;
		}

		return IsBackingInferenceStorage(body, returnedValue.Type);
	}

	/// <summary>
	/// Checks whether an expression statement may discard its result as a
	/// mutation, inline assembly, or discardable call or optional chain.
	/// </summary>
	private static bool IsDiscardedStatementResult(HirBody body, HirValue? discarded)
	{
		if (discarded is HirMutation or HirInlineAsm)
		{
			return true;
		}

		if (discarded is HirCall call)
		{
			return IsDiscardableResult(body, call);
		}

		if (discarded is HirOptionalChain chain)
		{
			return IsDiscardableResult(body, chain);
		}

		return false;
	}

	/// <summary>
	/// Checks that the scheduled region identities cover every ordinal up to
	/// the observed region count without a gap.
	/// </summary>
	private static bool HasContiguousRegionIds(HirBody body, HashSet<HirRegionId> regionIds)
	{
		return Enumerable.Range(0, regionIds.Count)
			.All(index => regionIds.Contains(new HirRegionId(body.Revision, index)));
	}

	/// <summary>
	/// Checks whether a declaration initializes a non-owned local or an owned
	/// local moved from another place for defer capture registration.
	/// </summary>
	private static bool IsDeferCaptureDeclaration(HirBody body, HirDeclaration declaration)
	{
		if (declaration.Initializer is not { } value)
		{
			return false;
		}

		if (!IsOwned(body, body.Locals[declaration.Local.Ordinal].Type))
		{
			return true;
		}

		return body.GetOperation(value) is HirOwnedMove;
	}

	/// <summary>
	/// Extracts the local identifier declared by an operation for cleanup projection.
	/// </summary>
	private static HirLocalId? GetDeclaredCleanupLocal(HirOperation operation)
	{
		return operation switch
		{
			HirDeclaration declaration => declaration.Local,
			HirHeapDeclaration allocation => allocation.Local,
			HirTryStep step => step.Local,
			_ => null
		};
	}

	/// <summary>
	/// Checks whether a local requires an owned cleanup projection slot.
	/// </summary>
	private static bool RequiresCleanup(HirBody body, HirLocalId local)
	{
		var stored = body.Locals[local.Ordinal];
		if (stored.IsHeapAllocated)
		{
			return true;
		}

		return IsOwned(body, stored.Type);
	}

	/// <summary>
	/// Checks whether an enclosing parameter contributes an owned non-string
	/// cleanup slot to the root region projection.
	/// </summary>
	private static bool IsOwnedRootParameter(HirBody body, HirLocal local)
	{
		if (!local.IsParameter)
		{
			return false;
		}

		if (!IsOwned(body, local.Type))
		{
			return false;
		}

		return !local.Type.Equals(TypeSymbol.String.Identity);
	}

	/// <summary>
	/// Checks whether an owned aggregate member value is directly admitted or
	/// admitted through a valid default formation recipe.
	/// </summary>
	private static bool IsAdmittedAggregateMemberValue(HirBody body, HirValue value)
	{
		if (!IsOwned(body, value.Type))
		{
			return true;
		}

		return value is HirStructValue or HirArrayValue or HirOwnedMove or HirCall
			or HirOptionValue or HirResultValue or HirUnionValue or HirString
			or HirStringConcatenation or HirStringInterpolation or HirStringClone
			or HirStringView or HirTypeDescriptor or HirConditional;
	}

	/// <summary>
	/// Validates the finite, acyclic logical storage table before any
	/// operation can use it as a type or projection contract.
	/// </summary>
	private static bool VerifyStorageShapes(HirBody body)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();

		return body.StorageShapes.Keys.All(IsValidStorageShapeKey);

		// <summary>
		// Checks that a storage shape key is neither scalar nor string and that
		// its shape validates recursively.
		// </summary>
		bool IsValidStorageShapeKey(TypeIdentity type)
		{
			if (IsScalar(type))
			{
				return false;
			}

			if (type.Equals(TypeSymbol.String.Identity))
			{
				return false;
			}

			return Visit(type);
		}

		// <summary>
		// Checks whether a local directly stores the candidate type or holds a
		// parameter reference to it.
		// </summary>
		bool IsLocalOwner(HirLocal local, TypeIdentity candidate)
		{
			if (local.Type.Equals(candidate))
			{
				return true;
			}

			if (!local.IsParameter)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(local.Type) is not HirReferenceShape reference)
			{
				return false;
			}

			return reference.Referent.Equals(candidate);
		}

		// <summary>
		// Checks whether the candidate type is reachable from a local, the return
		// type, or an operation value during owner-search traversal.
		// </summary>
		bool HasOwner(TypeIdentity type)
		{
			var pending = new Stack<TypeIdentity>();
			var seen = new HashSet<TypeIdentity>();
			pending.Push(type);
			while (pending.TryPop(out var candidate))
			{
				if (!seen.Add(candidate))
				{
					continue;
				}

				if (body.Locals.Any(local => IsLocalOwner(local, candidate)))
				{
					return true;
				}

				if (body.Signature.ReturnType.Equals(candidate))
				{
					return true;
				}

				if (body.Operations
					.OfType<HirValue>()
					.Any(value => value.Type.Equals(candidate)))
				{
					return true;
				}

				foreach (var shape in body.StorageShapes.Values)
				{
					if (ShapeReferencesCandidate(shape, candidate))
					{
						pending.Push(shape.Type);
					}
				}
			}

			return false;
		}

		// <summary>
		// Checks whether a delegate value uses scalar storage for a native ABI or
		// otherwise satisfies copyable call storage and validates its type.
		// </summary>
		bool DelegateValue(TypeIdentity value, HirDelegateShape callable)
		{
			if (callable.NativeAbi is not null)
			{
				return IsScalar(value);
			}

			if (!HirCopyableCallValue.Supports(value, body.StorageShapes))
			{
				return false;
			}

			return Visit(value);
		}

		// <summary>
		// Validates one storage shape recursively while breaking active cycles and
		// caching verified types.
		// </summary>
		bool Visit(TypeIdentity type)
		{
			if (IsScalar(type))
			{
				return true;
			}

			if (type.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			if (verified.Contains(type))
			{
				return true;
			}

			if (body.StorageShapes.GetValueOrDefault(type) is HirRawPointerShape && active.Contains(type))
			{
				return true;
			}

			if (type.IsDependent)
			{
				return false;
			}

			if (!active.Add(type))
			{
				return false;
			}

			if (!body.StorageShapes.TryGetValue(type, out var shape))
			{
				return false;
			}

			if (!shape.Type.Equals(type))
			{
				return false;
			}

			bool valid;
			if (shape is HirStructShape structure)
			{
				valid = IsValidStructShape(type, structure);
			}
			else if (shape is HirArrayShape array)
			{
				valid = IsValidArrayShape(type, array);
			}
			else if (shape is HirSliceShape slice)
			{
				valid = IsValidSliceShape(type, slice);
			}
			else if (shape is HirRawPointerShape pointer)
			{
				valid = IsValidRawPointerShape(type, pointer);
			}
			else if (shape is HirOptionShape option)
			{
				valid = IsValidOptionShape(type, option);
			}
			else if (shape is HirUnionShape union)
			{
				valid = IsValidUnionShape(type, union);
			}
			else if (shape is HirRawUnionShape rawUnion)
			{
				valid = IsValidRawUnionShape(type, rawUnion);
			}
			else if (shape is HirEnumShape enumeration)
			{
				valid = type.IsNominalDeclaration && IsValidEnumStorage(enumeration);
			}
			else if (shape is HirResultShape result)
			{
				valid = IsValidResultShape(type, result);
			}
			else if (shape is HirDelegateShape callable)
			{
				valid = IsValidDelegateShape(type, callable);
			}
			else if (shape is HirFormatterShape)
			{
				valid = type.IsNominalDeclaration && ReferenceEquals(type.Universe, body.Signature.Callable.Universe);
			}
			else if (shape is HirReferenceShape reference)
			{
				valid = IsValidReferenceShape(type, reference);
			}
			else
			{
				valid = false;
			}

			active.Remove(type);
			if (valid)
			{
				verified.Add(type);
			}

			return valid;
		}

		// <summary>
		// Checks that a struct shape has an admitted nominal identity, destructor
		// ownership, unique field names, and valid field storage types.
		// </summary>
		bool IsValidStructShape(TypeIdentity type, HirStructShape structure)
		{
			if (!IsAdmittedNominalShape(type))
			{
				return false;
			}

			if (structure.Destructor is { } destructor)
			{
				if (destructor.IsDependent)
				{
					return false;
				}

				if (!ReferenceEquals(destructor.Universe, body.Signature.Callable.Universe))
				{
					return false;
				}

				if (destructor.Equals(body.Signature.Callable))
				{
					if (!Equals(body.DestructorOwner, type))
					{
						return false;
					}
				}
				else
				{
					if (Equals(body.DestructorOwner, type))
					{
						return false;
					}

					if (!HasOwner(type))
					{
						return false;
					}
				}
			}

			var distinctFieldNameCount = structure.Fields
				.Select(field => field.Name)
				.Distinct(StringComparer.Ordinal)
				.Count();
			if (distinctFieldNameCount != structure.Fields.Length)
			{
				return false;
			}

			return structure.Fields.All(field => Visit(field.Type));
		}

		// <summary>
		// Checks that an array shape has a positive extent, matching type identity,
		// non-reference element storage, and a valid element type.
		// </summary>
		bool IsValidArrayShape(TypeIdentity type, HirArrayShape array)
		{
			if (array.Extent <= 0)
			{
				return false;
			}

			if (!type.MatchesArray(array.Element, array.Extent))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(array.Element) is HirReferenceShape)
			{
				return false;
			}

			return Visit(array.Element);
		}

		// <summary>
		// Checks that a slice shape matches its element type and admits scalar,
		// string, validated enum, or validated option element storage.
		// </summary>
		bool IsValidSliceShape(TypeIdentity type, HirSliceShape slice)
		{
			if (!type.MatchesSlice(slice.Element))
			{
				return false;
			}

			if (IsScalar(slice.Element))
			{
				return true;
			}

			if (slice.Element.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			if (body.StorageShapes.GetValueOrDefault(slice.Element) is not (HirEnumShape or HirOptionShape))
			{
				return false;
			}

			return Visit(slice.Element);
		}

		// <summary>
		// Checks that a raw pointer shape matches its element and admits void,
		// scalar, or recursively active array and struct element storage.
		// </summary>
		bool IsValidRawPointerShape(TypeIdentity type, HirRawPointerShape pointer)
		{
			if (!type.MatchesRawPointer(pointer.Element))
			{
				return false;
			}

			if (pointer.Element.Equals(TypeSymbol.Void.Identity))
			{
				return true;
			}

			if (IsScalar(pointer.Element))
			{
				return true;
			}

			if (body.StorageShapes.GetValueOrDefault(pointer.Element) is not (HirArrayShape or HirStructShape))
			{
				return false;
			}

			if (active.Contains(pointer.Element))
			{
				return true;
			}

			return Visit(pointer.Element);
		}

		// <summary>
		// Checks that an option shape has one matching payload type argument,
		// consistent NPO reference classification, valid ordinals, and payload storage.
		// </summary>
		bool IsValidOptionShape(TypeIdentity type, HirOptionShape option)
		{
			if (!type.MatchesSingleTypeArgument(option.Payload))
			{
				return false;
			}

			var payloadIsReference = body.StorageShapes.GetValueOrDefault(option.Payload) is HirReferenceShape;
			if (option.IsNpo != payloadIsReference)
			{
				return false;
			}

			if (!Visit(option.Payload))
			{
				return false;
			}

			if (option.SomeOrdinal is not (0 or 1))
			{
				return false;
			}

			return option.NoneOrdinal == 1 - option.SomeOrdinal;
		}

		// <summary>
		// Checks that a union shape has a nominal identity, unique variant names,
		// and valid variant payload storage.
		// </summary>
		bool IsValidUnionShape(TypeIdentity type, HirUnionShape union)
		{
			if (!IsAdmittedNominalShape(type))
			{
				return false;
			}

			if (union.Variants.IsDefaultOrEmpty)
			{
				return false;
			}

			var distinctVariantNameCount = union.Variants
				.Select(variant => variant.Name)
				.Distinct(StringComparer.Ordinal)
				.Count();
			if (distinctVariantNameCount != union.Variants.Length)
			{
				return false;
			}

			return union.Variants.All(IsValidUnionVariant);
		}

		// <summary>
		// Checks one union variant as void, scalar, string, or a supported
		// recursively formed storage shape.
		// </summary>
		bool IsValidUnionVariant(HirStorageField variant)
		{
			if (variant.Type.Equals(TypeSymbol.Void.Identity))
			{
				return true;
			}

			if (IsScalar(variant.Type))
			{
				return Visit(variant.Type);
			}

			if (variant.Type.Equals(TypeSymbol.String.Identity))
			{
				return Visit(variant.Type);
			}

			if (body.StorageShapes.GetValueOrDefault(variant.Type) is not (HirStructShape
				or HirArrayShape or HirEnumShape or HirOptionShape or HirResultShape or HirUnionShape or HirRawPointerShape))
			{
				return false;
			}

			return Visit(variant.Type);
		}

		// <summary>
		// Checks that a raw union shape is a nominal declaration with unique fields
		// whose types are valid native object storage.
		// </summary>
		bool IsValidRawUnionShape(TypeIdentity type, HirRawUnionShape rawUnion)
		{
			if (!type.IsNominalDeclaration)
			{
				return false;
			}

			if (rawUnion.Fields.IsDefaultOrEmpty)
			{
				return false;
			}

			var distinctFieldNameCount = rawUnion.Fields
				.Select(field => field.Name)
				.Distinct(StringComparer.Ordinal)
				.Count();
			if (distinctFieldNameCount != rawUnion.Fields.Length)
			{
				return false;
			}

			return rawUnion.Fields.All(IsValidRawUnionField);
		}

		// <summary>
		// Checks that one raw union field has valid storage and native object layout.
		// </summary>
		bool IsValidRawUnionField(HirStorageField field)
		{
			if (!Visit(field.Type))
			{
				return false;
			}

			return IsNativeObjectStorage(body, field.Type);
		}

		// <summary>
		// Checks that a result shape has a nominal identity, complementary ok and
		// error ordinals, non-reference payloads, and valid payload storage.
		// </summary>
		bool IsValidResultShape(TypeIdentity type, HirResultShape result)
		{
			if (!IsAdmittedNominalShape(type))
			{
				return false;
			}

			if (result.Ok.Ordinal is not (0 or 1))
			{
				return false;
			}

			if (result.Err.Ordinal != 1 - result.Ok.Ordinal)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(result.Ok.Payload) is HirReferenceShape)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(result.Err.Payload) is HirReferenceShape)
			{
				return false;
			}

			if (!result.Ok.Payload.Equals(TypeSymbol.Void.Identity))
			{
				if (!Visit(result.Ok.Payload))
				{
					return false;
				}
			}

			return Visit(result.Err.Payload);
		}

		// <summary>
		// Checks that a delegate shape has a nominal identity, valid return and
		// parameter storage, and a matching native ABI signature when present.
		// </summary>
		bool IsValidDelegateShape(TypeIdentity type, HirDelegateShape callable)
		{
			if (!IsAdmittedNominalShape(type))
			{
				return false;
			}

			if (!callable.ReturnType.Equals(TypeSymbol.Void.Identity))
			{
				if (!DelegateValue(callable.ReturnType, callable))
				{
					return false;
				}
			}

			if (!callable.Parameters.All(parameter => DelegateValue(parameter, callable)))
			{
				return false;
			}

			if (callable.NativeAbi is null)
			{
				return true;
			}

			return callable.NativeAbi.MatchesNativeSourceSignature(callable.ReturnType, callable.Parameters);
		}

		// <summary>
		// Checks that a reference shape matches its referent mutability, does not
		// directly wrap another reference, and targets admitted storage.
		// </summary>
		bool IsValidReferenceShape(TypeIdentity type, HirReferenceShape reference)
		{
			if (!type.MatchesReference(reference.Referent, reference.IsMutable))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(reference.Referent) is HirReferenceShape)
			{
				return false;
			}

			if (IsScalar(reference.Referent))
			{
				return true;
			}

			if (reference.Referent.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			return body.StorageShapes.ContainsKey(reference.Referent);
		}

		// <summary>
		// Checks that a shape type is a nominal declaration or has constructed type
		// arguments while preserving the short-circuit source-type test order.
		// </summary>
		bool IsAdmittedNominalShape(TypeIdentity type)
		{
			if (type.IsNominalDeclaration)
			{
				return true;
			}

			return type.ConstructedArity > 0;
		}
	}

	/// <summary>
	/// Checks whether a storage shape directly references the candidate type.
	/// </summary>
	private static bool ShapeReferencesCandidate(HirStorageShape shape, TypeIdentity candidate)
	{
		if (shape is HirStructShape structure)
		{
			return structure.Fields.Any(field => field.Type.Equals(candidate));
		}

		if (shape is HirArrayShape array)
		{
			return array.Element.Equals(candidate);
		}

		if (shape is HirOptionShape option)
		{
			return option.Payload.Equals(candidate);
		}

		if (shape is HirResultShape result)
		{
			if (result.Ok.Payload.Equals(candidate))
			{
				return true;
			}

			return result.Err.Payload.Equals(candidate);
		}

		if (shape is HirUnionShape union)
		{
			return union.Variants.Any(variant => variant.Type.Equals(candidate));
		}

		return false;
	}

	/// <summary>
	/// Checks the imported object contract without resolving a native
	/// name or treating source read-only access as immutable external storage.
	/// </summary>
	private static bool IsValidGlobalLinkage(HirBody body, HirGlobalStorage storage)
	{
		if (!storage.IsForeign)
		{
			return storage.ForeignLinkage is null;
		}

		if (!IsNativeObjectStorage(body, storage.Type))
		{
			return false;
		}

		if (storage.ForeignLinkage is not { } linkage)
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(linkage.Library) || string.IsNullOrWhiteSpace(linkage.Symbol))
		{
			return false;
		}

		if (linkage.CallingConvention is not ("C" or "system"))
		{
			return false;
		}

		return linkage.IsByteBoolean == storage.Type.Equals(TypeSymbol.Bool.Identity);
	}

	/// <summary>
	/// Checks the admitted native object shapes using frozen declaration facts.
	/// Raw unions use overlapping native-compatible field storage.
	/// </summary>
	private static bool IsNativeObjectStorage(HirBody body, TypeIdentity type)
	{
		if (IsScalar(type))
		{
			return true;
		}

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
		{
			return true;
		}

		var type = value.Type;
		if (IsOwned(body, type))
		{
			return value is HirCall { Selection: { IsNative: false, IsDelegate: false } };
		}

		if (type.Equals(TypeSymbol.String.Identity) || type.Equals(TypeSymbol.Void.Identity))
		{
			return true;
		}

		if (HirCopyableCallValue.SupportsOrdinaryStorage(type, body.StorageShapes))
		{
			return true;
		}

		return IsReferenceReturnStorage(body, type);
	}

	/// <summary>
	/// Explicit discard can consume a fresh whole resource without
	/// reading or moving from an existing place. Its scalar fields carry
	/// no independent ownership or reference provenance.
	/// </summary>
	private static bool IsFreshResourceDiscard(HirBody body, HirValue value)
	{
		if (value is not HirStructValue)
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(value.Type) is not HirStructShape { Destructor: not null } shape)
		{
			return false;
		}

		return shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	/// <summary>
	/// A bare typed aggregate may permit projection writes without whole-binding reassignment.
	/// </summary>
	private static bool IsProjectionWritable(HirBody body, HirPlace receiver)
	{
		if (receiver.IsWritable)
		{
			return true;
		}

		if (receiver is HirLocalPlace local)
		{
			return body.Locals[local.Local.Ordinal].AllowsProjectionWrite;
		}

		return false;
	}

	/// <summary>
	/// A formatter receiver is a sink local or a reference to that sink,
	/// not an ordinary materializable value or place.
	/// </summary>
	private static bool IsFormatterStorage(HirBody body, TypeIdentity type)
	{
		if (body.StorageShapes.GetValueOrDefault(type) is HirFormatterShape)
		{
			return true;
		}

		if (body.StorageShapes.GetValueOrDefault(type) is HirReferenceShape reference)
		{
			return body.StorageShapes.GetValueOrDefault(reference.Referent) is HirFormatterShape;
		}

		return false;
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
			HirOptionFormatting option => IsValidOptionFormatting(body, option),
			HirResultFormatting result => IsValidResultFormatting(body, result),
			_ => false
		};
	}

	/// <summary>
	/// Checks an option formatting plan against its frozen option shape, delimiters
	/// and recursive payload formatting contract.
	/// </summary>
	private static bool IsValidOptionFormatting(HirBody body, HirOptionFormatting option)
	{
		if (body.StorageShapes.GetValueOrDefault(option.Type) is not HirOptionShape shape)
		{
			return false;
		}

		if (option.SomeOrdinal != shape.SomeOrdinal || option.NoneOrdinal != shape.NoneOrdinal)
		{
			return false;
		}

		if (!option.Payload.Type.Equals(shape.Payload))
		{
			return false;
		}

		if (option.Open != "Some(" || option.Close != ")" || option.NoneText != "None")
		{
			return false;
		}

		return IsValidFormatting(body, option.Payload);
	}

	/// <summary>
	/// Checks a result formatting plan against its frozen result shape, delimiters
	/// and recursive success and error formatting contracts.
	/// </summary>
	private static bool IsValidResultFormatting(HirBody body, HirResultFormatting result)
	{
		if (body.StorageShapes.GetValueOrDefault(result.Type) is not HirResultShape shape)
		{
			return false;
		}

		if (result.OkOrdinal != shape.Ok.Ordinal || result.ErrOrdinal != shape.Err.Ordinal)
		{
			return false;
		}

		if (!result.Success.Type.Equals(shape.Ok.Payload))
		{
			return false;
		}

		if (!result.Error.Type.Equals(shape.Err.Payload))
		{
			return false;
		}

		if (result.Open != "Ok(" || result.AlternateOpen != "Err(" || result.Close != ")")
		{
			return false;
		}

		if (!IsValidFormatting(body, result.Success))
		{
			return false;
		}

		return IsValidFormatting(body, result.Error);
	}

	/// <summary>
	/// Checks the frozen member's actual receiver, result and implicit sink
	/// signature. The selection is already bound; no conformance lookup occurs.
	/// </summary>
	private static bool IsValidMemberFormatting(HirBody body, HirMemberFormatting member)
	{
		var signature = member.Target;
		if (signature.Callable.IsDependent)
		{
			return false;
		}

		if (!ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe))
		{
			return false;
		}

		if (signature.Parameters.IsEmpty)
		{
			return false;
		}

		if (signature.Parameters.Any(parameter => parameter.Default is not null))
		{
			return false;
		}

		if (!IsStorage(body, member.Type))
		{
			return false;
		}

		var receiver = signature.Parameters[0];
		if (receiver.PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference))
		{
			return false;
		}

		if (!receiver.Type.MatchesReference(member.Type, receiver.PassingMode == HirPassingMode.MutableReference))
		{
			return false;
		}

		if (member.Kind == FormattingOperationKind.IStringable)
		{
			if (member.Formatter is not null)
			{
				return false;
			}

			if (signature.Parameters.Length != 1)
			{
				return false;
			}

			return signature.ReturnType.Equals(TypeSymbol.String.Identity);
		}

		if (member.Kind != FormattingOperationKind.IFormattable)
		{
			return false;
		}

		if (signature.Parameters.Length != 2)
		{
			return false;
		}

		if (!signature.ReturnType.Equals(TypeSymbol.Void.Identity))
		{
			return false;
		}

		if (member.Formatter is not { IsNominalDeclaration: true } formatter)
		{
			return false;
		}

		if (!ReferenceEquals(formatter.Universe, body.Signature.Callable.Universe))
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(formatter) is not HirFormatterShape)
		{
			return false;
		}

		if (signature.Parameters[1] is not { PassingMode: HirPassingMode.MutableReference } sink)
		{
			return false;
		}

		return sink.Type.MatchesReference(formatter, true);
	}

	/// <summary>
	/// Validates the declared storage domain. The ulong high half is stored
	/// as an exact signed 64-bit bit carrier, not a negative enum constant.
	/// </summary>
	internal static bool IsValidEnumStorage(HirEnumShape enumeration)
	{
		if (enumeration.Values.IsEmpty)
		{
			return false;
		}

		if (enumeration.IsFlags)
		{
			if (ScalarPrimitiveFacts.IsSignedInteger(enumeration.Storage))
			{
				return false;
			}
		}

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
		{
			return false;
		}

		if (unary.Kind == EnumUnaryKind.FlagsComplement)
		{
			if (!enumeration.IsFlags)
			{
				return false;
			}

			if (!unary.Type.Equals(unary.Enum))
			{
				return false;
			}

			if (!unary.SourceType.Equals(unary.Enum))
			{
				return false;
			}

			return unary.Mask == enumeration.Values.Aggregate(0L, (bits, value) => bits | value);
		}

		if (unary.Mask != 0)
		{
			return false;
		}

		if (unary.Kind == EnumUnaryKind.EnumToInteger)
		{
			if (!unary.SourceType.Equals(unary.Enum))
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(unary.Type);
		}

		if (unary.Kind == EnumUnaryKind.EnumToEnum)
		{
			if (!unary.Type.Equals(unary.Enum))
			{
				return false;
			}

			return body.StorageShapes.GetValueOrDefault(unary.SourceType) is HirEnumShape;
		}

		if (unary.Kind == EnumUnaryKind.UncheckedIntegerToEnum)
		{
			if (!unary.Type.Equals(unary.Enum))
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(unary.SourceType);
		}

		if (unary.Kind == EnumUnaryKind.CheckedIntegerToEnum)
		{
			if (!ScalarPrimitiveFacts.IsInteger(unary.SourceType))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(unary.Type) is not HirOptionShape option)
			{
				return false;
			}

			return option.Payload.Equals(unary.Enum);
		}

		return false;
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
			if (loop.CollectionIsValue)
			{
				return false;
			}

			if (selection.Enumerator is not null)
			{
				return false;
			}

			if (selection.CurrentReturnsReference)
			{
				return false;
			}

			if (selection.Extent is not null)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(selection.Collection) is not HirSliceShape { Element: var scalar })
			{
				return false;
			}

			if (!scalar.Equals(TypeSymbol.Char.Identity))
			{
				return false;
			}

			if (collectionOperand is not HirValue decodedSource)
			{
				return false;
			}

			return decodedSource.Type.Equals(TypeSymbol.String.Identity);
		}

		if (loop.CollectionIsValue)
		{
			if (collectionOperand is not HirValue view)
			{
				return false;
			}

			if (!view.Type.Equals(selection.Collection))
			{
				return false;
			}

			return body.StorageShapes.GetValueOrDefault(selection.Collection) is HirSliceShape;
		}

		if (collectionOperand is not HirPlace collection)
		{
			return false;
		}

		return collection.Type.Equals(selection.Collection);
	}

	/// <summary>
	/// Fixed arrays and dynamic slices have distinct extent contracts.
	/// Structural iteration instead retains three selected receiver signatures.
	/// </summary>
	private static bool MatchesForeachCollection(HirBody body, TypeIdentity collection, HirForeachPlan selection)
	{
		if (body.StorageShapes.GetValueOrDefault(collection) is HirReferenceShape reference)
		{
			collection = reference.Referent;
		}

		if (selection.Enumerator is { } enumerator)
		{
			var iterator = enumerator.GetEnumerator.ReturnType;
			if (selection.Extent is not null)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(collection) is not HirStructShape)
			{
				return false;
			}

			if (IsOwned(body, collection))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(iterator) is not HirStructShape)
			{
				return false;
			}

			if (!MatchesForeachReceiver(body, enumerator.GetEnumerator, collection))
			{
				return false;
			}

			if (!MatchesForeachReceiver(body, enumerator.MoveNext, iterator))
			{
				return false;
			}

			if (!MatchesForeachReceiver(body, enumerator.Current, iterator))
			{
				return false;
			}

			if (!enumerator.MoveNext.ReturnType.Equals(TypeSymbol.Bool.Identity))
			{
				return false;
			}

			if (!selection.CurrentReturnsReference)
			{
				return enumerator.Current.ReturnType.Equals(selection.Element);
			}

			if (body.StorageShapes.GetValueOrDefault(enumerator.Current.ReturnType) is not HirReferenceShape current)
			{
				return false;
			}

			if (!current.Referent.Equals(selection.Element))
			{
				return false;
			}

			if (selection.BindingKind != ForEachVariableKind.RefVar)
			{
				return true;
			}

			return current.IsMutable;
		}

		if (selection.CurrentReturnsReference)
		{
			return false;
		}

		var shape = body.StorageShapes.GetValueOrDefault(collection);
		if (shape is HirArrayShape array)
		{
			if (array.Extent != selection.Extent)
			{
				return false;
			}

			return array.Element.Equals(selection.Element);
		}

		if (shape is HirSliceShape slice)
		{
			if (selection.Extent is not null)
			{
				return false;
			}

			return slice.Element.Equals(selection.Element);
		}

		return false;
	}

	/// <summary>
	/// The hidden iterator slot is distinct from the item and has exactly
	/// the lifetime obligation implied by its selected return storage.
	/// </summary>
	private static bool MatchesForeachIterator(HirBody body, HirForeach loop)
	{
		if (loop.Selection.Enumerator is not { } selection)
		{
			if (loop.Iterator is not null)
			{
				return false;
			}

			return !loop.RequiresIteratorCleanup;
		}

		if (loop.Iterator is not { } iterator)
		{
			return false;
		}

		if (iterator == loop.Item)
		{
			return false;
		}

		if (!ReferenceEquals(iterator.Revision, body.Revision))
		{
			return false;
		}

		if (iterator.Ordinal < 0 || iterator.Ordinal >= body.Locals.Length)
		{
			return false;
		}

		var local = body.Locals[iterator.Ordinal];
		if (local.IsParameter)
		{
			return false;
		}

		if (!local.IsMutable)
		{
			return false;
		}

		if (local.IsHeapAllocated)
		{
			return false;
		}

		if (local.AllowsProjectionWrite)
		{
			return false;
		}

		if (local.Origin != loop.Origin)
		{
			return false;
		}

		if (!local.Type.Equals(selection.GetEnumerator.ReturnType))
		{
			return false;
		}

		return loop.RequiresIteratorCleanup == IsOwned(body, local.Type);
	}

	/// <summary>
	/// Verifies a selected structural invocation's receiver, including its
	/// passing mode and compilation universe, without consulting a symbol table.
	/// </summary>
	private static bool MatchesForeachReceiver(HirBody body, HirSignature signature, TypeIdentity owner)
	{
		if (!signature.Callable.IsNominalDeclaration)
		{
			return false;
		}

		if (!ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe))
		{
			return false;
		}

		if (signature.Parameters.Length != 1)
		{
			return false;
		}

		if (!IsValidParameter(body, signature.Parameters[0]))
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(signature.Parameters[0].Type) is not HirReferenceShape reference)
		{
			return false;
		}

		return reference.Referent.Equals(owner);
	}

	/// <summary>
	/// Verifies the selected per-iteration element contract independently
	/// of the local's name or the underlying collection representation.
	/// </summary>
	private static bool MatchesForeachItem(HirBody body, HirForeachPlan selection)
	{
		if (!selection.IsReferenceBinding)
		{
			if (selection.BindingKind != ForEachVariableKind.Var)
			{
				if (selection.BindingKind != ForEachVariableKind.Val)
				{
					return false;
				}

				if (selection.CurrentReturnsReference)
				{
					return false;
				}
			}

			if (!selection.Binding.Equals(selection.Element))
			{
				return false;
			}

			return !IsOwned(body, selection.Element);
		}

		var mutable = selection.BindingKind == ForEachVariableKind.RefVar;
		if (!mutable)
		{
			if (selection.BindingKind != ForEachVariableKind.Val)
			{
				return false;
			}

			if (!selection.CurrentReturnsReference)
			{
				return false;
			}
		}
		else
		{
			if (selection.Enumerator is not null)
			{
				if (!selection.CurrentReturnsReference)
				{
					return false;
				}
			}
		}

		if (!IsReferenceResultReferent(body, selection.Element))
		{
			return false;
		}

		if (!selection.Binding.MatchesReference(selection.Element, mutable))
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(selection.Binding) is not HirReferenceShape reference)
		{
			return false;
		}

		if (reference.IsMutable != mutable)
		{
			return false;
		}

		return reference.Referent.Equals(selection.Element);
	}

	/// <summary>
	/// Returns a logical tagged variant's payload, including void, without
	/// relying on a representation tag or source spelling.
	/// </summary>
	private static bool MatchesPatternSubject(HirBody body, TypeIdentity source, TypeIdentity owner)
	{
		if (source.Equals(owner))
		{
			return true;
		}

		if (body.StorageShapes.GetValueOrDefault(source) is not HirReferenceShape reference)
		{
			return false;
		}

		return reference.Referent.Equals(owner);
	}

	/// <summary>
	/// Promoted loans preserve the subject's access capability and the
	/// selected payload identity. A copy cannot satisfy this contract.
	/// </summary>
	private static bool MatchesPatternBinding(HirBody body, TypeIdentity source, TypeIdentity owner, TypeIdentity payload, TypeIdentity binding)
	{
		if (body.StorageShapes.GetValueOrDefault(owner) is HirOptionShape { IsNpo: true })
		{
			return binding.Equals(payload);
		}

		if (source.Equals(owner))
		{
			return binding.Equals(payload);
		}

		if (body.StorageShapes.GetValueOrDefault(source) is not HirReferenceShape subject)
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(binding) is not HirReferenceShape promoted)
		{
			return false;
		}

		if (!subject.Referent.Equals(owner))
		{
			return false;
		}

		if (!promoted.Referent.Equals(payload))
		{
			return false;
		}

		return subject.IsMutable == promoted.IsMutable;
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
		if (borrow.ConflictingLoans.IsDefault)
		{
			return false;
		}

		if (!borrow.CapturesIndex && !borrow.ConflictingLoans.IsEmpty)
		{
			return false;
		}

		if (!borrow.CapturesIndex)
		{
			return true;
		}

		var capturedIndex = CapturedIndex(place, out var fields);
		if (capturedIndex is not { } index)
		{
			return false;
		}

		if (body.GetOperation(index.Receiver) is not HirLocalPlace root)
		{
			return false;
		}

		if (!root.IsWritable)
		{
			return false;
		}

		if (body.Locals[root.Local.Ordinal].IsParameter)
		{
			return false;
		}

		var distinctConflictCount = borrow.ConflictingLoans
			.Distinct()
			.Count();
		if (distinctConflictCount != borrow.ConflictingLoans.Length)
		{
			return false;
		}

		foreach (var earlier in borrow.ConflictingLoans)
		{
			if (!ReferenceEquals(earlier.Revision, body.Revision))
			{
				return false;
			}

			if (earlier.Ordinal < 0 || earlier.Ordinal >= borrow.Id.Ordinal)
			{
				return false;
			}

			if (body.GetOperation(earlier) is not HirBorrow { CapturesIndex: true } prior)
			{
				return false;
			}

			if (!borrow.IsMutable && !prior.IsMutable)
			{
				return false;
			}

			if (body.GetOperation(prior.Place) is not HirPlace priorPlace)
			{
				return false;
			}

			var priorCapturedIndex = CapturedIndex(priorPlace, out var priorFields);
			if (priorCapturedIndex is not { } priorIndex)
			{
				return false;
			}

			if (body.GetOperation(priorIndex.Receiver) is not HirLocalPlace priorRoot)
			{
				return false;
			}

			if (priorRoot.Local != root.Local || priorIndex.Extent != index.Extent)
			{
				return false;
			}

			if (!priorIndex.Type.Equals(index.Type))
			{
				return false;
			}

			if (CapturedIndexLoan.AreFieldsDisjoint(fields, priorFields))
			{
				return false;
			}

			if (body.GetOperation(index.Index) is HirInteger)
			{
				if (body.GetOperation(priorIndex.Index) is HirInteger)
				{
					return false;
				}
			}
		}

		return true;

		// <summary>
		// Only ordinary field projections of scalar Copy elements may
		// extend a captured index. Owners retain the whole-slot contract.
		// </summary>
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
			{
				return null;
			}

			if (HirCopyableCallValue.Supports(selected.Type, body.StorageShapes, includeEnums: false))
			{
				return selected;
			}

			if (path.IsEmpty && IsOwned(body, selected.Type))
			{
				return selected;
			}

			return null;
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
		{
			return false;
		}

		var shape = body.StorageShapes.GetValueOrDefault(local.Type);
		if (shape is HirArrayShape)
		{
			return true;
		}

		if (!OwnershipStructStatePlan.Create(local.Type, body.StorageShapes).IsEmpty)
		{
			return true;
		}

		if (shape is not HirStructShape { Destructor: not null } structure)
		{
			return false;
		}

		return structure.Fields.All(field => !IsOwned(body, field.Type));
	}

	/// <summary>
	/// Checks whether a type owns cleanup resources directly or through its
	/// storage shape children.
	/// </summary>
	private static bool IsOwned(HirBody body, TypeIdentity type)
	{
		if (type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		var shape = body.StorageShapes.GetValueOrDefault(type);
		if (shape is HirStructShape structure)
		{
			if (structure.Destructor is not null)
			{
				return true;
			}

			return structure.Fields.Any(field => IsOwned(body, field.Type));
		}

		if (shape is HirArrayShape array)
		{
			return IsOwned(body, array.Element);
		}

		if (shape is HirOptionShape option)
		{
			if (option.IsNpo)
			{
				return false;
			}

			return IsOwned(body, option.Payload);
		}

		if (shape is HirResultShape result)
		{
			if (IsOwned(body, result.Ok.Payload))
			{
				return true;
			}

			return IsOwned(body, result.Err.Payload);
		}

		if (shape is HirUnionShape union)
		{
			return union.Variants.Any(variant => IsOwned(body, variant.Type));
		}

		return false;
	}

	/// <summary>
	/// A projected move cannot extract a field from an owner with its own
	/// destructor. A runtime selection must refer to a mutable local array
	/// with per-element metadata; fixed slots must be in-range literals.
	/// </summary>
	private static bool MatchesOwnedSourcePlace(HirBody body, HirPlace place, bool runtimeSelected = false)
	{
		if (place is HirLocalPlace)
		{
			return !runtimeSelected;
		}

		if (place is HirFieldPlace field)
		{
			if (runtimeSelected)
			{
				return false;
			}

			if (body.GetOperation(field.Receiver) is not HirPlace receiver)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(receiver.Type) is not HirStructShape { Destructor: null })
			{
				return false;
			}

			if (!IsOwned(body, receiver.Type))
			{
				return false;
			}

			if (receiver is not (HirLocalPlace or HirFieldPlace))
			{
				return false;
			}

			return MatchesOwnedSourcePlace(body, receiver);
		}

		if (place is HirIndexPlace index)
		{
			if (body.GetOperation(index.Receiver) is not HirLocalPlace arrayRoot)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(arrayRoot.Type) is not HirArrayShape array)
			{
				return false;
			}

			if (!array.Element.Equals(index.Type))
			{
				return false;
			}

			if (!IsOwned(body, arrayRoot.Type))
			{
				return false;
			}

			if (runtimeSelected)
			{
				if (!arrayRoot.IsWritable)
				{
					return false;
				}

				if (body.Locals[arrayRoot.Local.Ordinal].IsParameter)
				{
					return false;
				}

				return body.GetOperation(index.Index) is not HirInteger;
			}

			if (body.GetOperation(index.Index) is not HirInteger subscript)
			{
				return false;
			}

			if (!subscript.Type.Equals(TypeSymbol.Int.Identity))
			{
				return false;
			}

			return subscript.Value < (ulong)array.Extent;
		}

		return false;
	}

	/// <summary>
	/// Compares lexical storage identities and logical projection slots.
	/// Runtime-selected elements of the same array cannot prove disjointness.
	/// </summary>
	private static bool AreDisjointOwnedPlaces(HirBody body, HirPlace destination, HirPlace source)
	{
		if (GetOwnedRoot(body, destination) != GetOwnedRoot(body, source))
		{
			return true;
		}

		var destinationSlots = GetSlots(destination);
		var sourceSlots = GetSlots(source);
		if (destinationSlots is null || sourceSlots is null)
		{
			return false;
		}

		for (var index = 0; index < Math.Min(destinationSlots.Count, sourceSlots.Count); index++)
		{
			if (destinationSlots[index] != sourceSlots[index])
			{
				return true;
			}
		}

		return false;

		// <summary>
		// Flattens field and literal-index projections into slot ordinals until
		// the lexical root place is reached.
		// </summary>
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

	/// <summary>
	/// Checks whether a type has scalar, string, or frozen shape storage.
	/// </summary>
	private static bool IsStorage(HirBody body, TypeIdentity type)
	{
		if (IsScalar(type))
		{
			return true;
		}

		if (type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return body.StorageShapes.ContainsKey(type);
	}

	/// <summary>
	/// A reference passing mode must agree with its nominal access capability.
	/// This establishes transport shape, not loan validity or unsafe access.
	/// </summary>
	private static bool IsValidParameter(HirBody body, HirParameter parameter)
	{
		if (!MatchesArrayState(body, parameter.Type, parameter.ArrayState))
		{
			return false;
		}

		var validDefault = true;
		if (parameter.Default is not null)
		{
			validDefault = IsValidDefault(body.NativeIntegerBits, parameter.Type, parameter.Default, body.StorageShapes);
		}

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirArrayShape)
		{
			if (IsOwned(body, parameter.Type))
			{
				if (parameter.PassingMode != HirPassingMode.Value)
				{
					return false;
				}

				return validDefault;
			}
		}

		if (IsScalar(parameter.Type))
		{
			if (parameter.PassingMode != HirPassingMode.Value)
			{
				return false;
			}

			return validDefault;
		}

		if (parameter.Type.Equals(TypeSymbol.String.Identity))
		{
			if (parameter.PassingMode != HirPassingMode.Value)
			{
				return false;
			}

			return validDefault;
		}

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirOptionShape or HirResultShape or HirUnionShape or HirRawUnionShape or HirEnumShape or HirDelegateShape or HirSliceShape or HirStructShape or HirArrayShape)
		{
			if (parameter.PassingMode != HirPassingMode.Value)
			{
				return false;
			}

			return validDefault;
		}

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirRawPointerShape)
		{
			if (parameter.PassingMode != HirPassingMode.RawPointer)
			{
				return false;
			}

			return validDefault;
		}

		if (body.StorageShapes.GetValueOrDefault(parameter.Type) is not HirReferenceShape reference)
		{
			return false;
		}

		if (parameter.Default is not null)
		{
			return false;
		}

		return parameter.PassingMode == (reference.IsMutable ? HirPassingMode.MutableReference : HirPassingMode.ReadOnlyReference);
	}

	/// <summary>
	/// Verifies the generated body against the originating delegate formation.
	/// Independent revision, target and nominal delegate identities are mandatory.
	/// </summary>
	private static bool MatchesForwardingThunk(HirBody parent, HirBody child, TypeIdentity type, HirSignature target, HirOrigin origin, bool bound)
	{
		if (ReferenceEquals(parent.Revision, child.Revision))
		{
			return false;
		}

		if (!ReferenceEquals(parent.Signature.Callable.Universe, child.Signature.Callable.Universe))
		{
			return false;
		}

		if (child.Root.Origin is not HirGeneratedOrigin
			{
				Purpose: HirGeneratedPurpose.ForwardingThunk,
				Role: HirGeneratedRole.ForwardingAdapter
			} generated)
		{
			return false;
		}

		if (generated.TriggerOrigin != origin)
		{
			return false;
		}

		if (child.ForwardingThunk is not { } thunk)
		{
			return false;
		}

		if (!thunk.DelegateType.Equals(type))
		{
			return false;
		}

		if (!SameSignature(thunk.Target, target))
		{
			return false;
		}

		if (thunk.ContextReceiver.HasValue != bound)
		{
			return false;
		}

		return IsValid(child);
	}

	/// <summary>
	/// Compares two callable signatures by callable identity, return type and
	/// parameter sequence.
	/// </summary>
	private static bool SameSignature(HirSignature left, HirSignature right)
	{
		if (!left.Callable.Equals(right.Callable))
		{
			return false;
		}

		if (!left.ReturnType.Equals(right.ReturnType))
		{
			return false;
		}

		return left.Parameters.SequenceEqual(right.Parameters);
	}

	/// <summary>
	/// The generated body forwards every source parameter once, in order,
	/// to the frozen target. A receiver is supplied only by its context slot.
	/// </summary>
	private static bool VerifyForwardingBody(HirBody body)
	{
		if (body.ForwardingThunk is not { } thunk)
		{
			return true;
		}

		var offset = thunk.ContextReceiver.HasValue ? 1 : 0;
		if (!body.Signature.Callable.IsNominalDeclaration)
		{
			return false;
		}

		if (body.Signature.Callable.Equals(thunk.Target.Callable))
		{
			return false;
		}

		if (thunk.Target.Callable.IsDependent)
		{
			return false;
		}

		if (thunk.DelegateType.IsDependent)
		{
			return false;
		}

		if (!ReferenceEquals(body.Signature.Callable.Universe, thunk.Target.Callable.Universe))
		{
			return false;
		}

		if (!body.Signature.ReturnType.Equals(thunk.Target.ReturnType))
		{
			return false;
		}

		if (thunk.Target.Parameters.Length != body.Signature.Parameters.Length + offset)
		{
			return false;
		}

		if (!body.Signature.Parameters.SequenceEqual(thunk.Target.Parameters.Skip(offset)))
		{
			return false;
		}

		if (body.Root.Statements.Length != 1)
		{
			return false;
		}

		if (!body.Root.OwnedCleanup.IsEmpty)
		{
			return false;
		}

		if (body.Operations.Length != body.Signature.Parameters.Length + 2 + offset * 3)
		{
			return false;
		}

		var statement = body.GetOperation(body.Root.Statements[0]);
		var invocation = statement switch
		{
			HirReturn { Value: { } value } => body.GetOperation(value),
			HirExpressionStatement expression => body.GetOperation(expression.Value),
			_ => null
		};
		if (invocation is not HirCall call)
		{
			return false;
		}

		if (call.Selection.IsDelegate)
		{
			return false;
		}

		if (call.Selection.IsNative)
		{
			return false;
		}

		if (call.Selection.IsVariadic)
		{
			return false;
		}

		if (call.Selection.Intrinsic is not null)
		{
			return false;
		}

		if (call.Selection.ReceiverParameterCount != offset)
		{
			return false;
		}

		if (!SameSignature(call.Signature, thunk.Target with { Parameters = body.Signature.Parameters }))
		{
			return false;
		}

		if (call.WrittenArgumentCount != body.Signature.Parameters.Length)
		{
			return false;
		}

		if (call.Arguments.Length != body.Signature.Parameters.Length)
		{
			return false;
		}

		for (var index = 0; index < call.Arguments.Length; index++)
		{
			if (body.GetOperation(call.Arguments[index]) is not HirLocalReference argument)
			{
				return false;
			}

			if (argument.Local != body.Locals[index].Id)
			{
				return false;
			}
		}

		if (thunk.ContextReceiver is not { } receiver)
		{
			return call.ReceiverPlace is null;
		}

		if (call.ReceiverPlace is not { } place)
		{
			return false;
		}

		if (body.GetOperation(place) is not HirDereferencePlace dereference)
		{
			return false;
		}

		if (body.GetOperation(dereference.Reference) is not HirLoad load)
		{
			return false;
		}

		if (body.GetOperation(load.Place) is not HirLocalPlace slot)
		{
			return false;
		}

		if (slot.Local != receiver)
		{
			return false;
		}

		return call.Selection.Receiver?.ParameterType.Equals(thunk.Target.Parameters[0].Type) == true;
	}

	/// <summary>
	/// Checks that a delegate shape matches a callable signature with value
	/// parameters and identical parameter types.
	/// </summary>
	private static bool MatchesDelegateSignature(HirDelegateShape shape, HirSignature signature)
	{
		if (!shape.ReturnType.Equals(signature.ReturnType))
		{
			return false;
		}

		if (!signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value))
		{
			return false;
		}

		var parameterTypes = signature.Parameters.Select(parameter => parameter.Type);

		return shape.Parameters.SequenceEqual(parameterTypes);
	}

	/// <summary>
	/// Checks whether a type is one of the signed integer primitives.
	/// </summary>
	private static bool IsSignedInteger(TypeIdentity type)
	{
		if (type.Equals(TypeSymbol.Int.Identity))
		{
			return true;
		}

		return type.Equals(TypeSymbol.Long.Identity);
	}

	/// <summary>
	/// Checks whether a type is a scalar primitive type.
	/// </summary>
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
		if (IsReturnStorage(body, call.Type))
		{
			return true;
		}

		if (!call.Selection.IsNative && !call.Selection.IsDelegate)
		{
			if (IsReferenceReturnStorage(body, call.Type))
			{
				return true;
			}

			if (IsNullableReferenceOption(body, call.Type))
			{
				return true;
			}

			return false;
		}

		if (call.Selection.IsNative)
		{
			return body.StorageShapes.GetValueOrDefault(call.Type) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
		}

		return false;
	}

	/// <summary>
	/// Checks whether a nullable option payload is a reference to an admitted
	/// reference result referent.
	/// </summary>
	private static bool IsNullableReferenceOption(HirBody body, TypeIdentity type)
	{
		if (body.StorageShapes.GetValueOrDefault(type) is not HirOptionShape { IsNpo: true } option)
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(option.Payload) is not HirReferenceShape reference)
		{
			return false;
		}

		return IsReferenceResultReferent(body, reference.Referent);
	}

	/// <summary>
	/// Admits the existing finite reference-return forms without fabricating
	/// a lifetime for a local value. Raw dereference still requires the
	/// enclosing unsafe capability in lexical verification. More general
	/// reference provenance remains a separate safety and MIR obligation.
	/// </summary>
	private static bool MatchesBackingReturn(HirBody body, HirValue value, ImmutableArray<HirLocalId> backings)
	{
		// <summary>
		// Checks that one returned backing local resolves in this body, belongs
		// to a heap allocation, and retains destructor-free struct storage.
		// </summary>
		bool IsAdmittedBacking(HirLocalId backing)
		{
			if (!ReferenceEquals(backing.Revision, body.Revision))
			{
				return false;
			}

			if (backing.Ordinal < 0 || backing.Ordinal >= body.Locals.Length)
			{
				return false;
			}

			if (!body.Locals[backing.Ordinal].IsHeapAllocated)
			{
				return false;
			}

			return body.StorageShapes.GetValueOrDefault(body.Locals[backing.Ordinal].Type) is HirStructShape { Destructor: null };
		}

		var selected = backings.ToHashSet();
		if (selected.Count != backings.Length)
		{
			return false;
		}

		if (selected.Any(backing => !IsAdmittedBacking(backing)))
		{
			return false;
		}

		var retained = new HashSet<HirLocalId>();
		var requiresFlow = false;
		if (!Collect(value, retained))
		{
			return false;
		}

		// HIR checks lexical identities and statically formed dependencies.
		// An evaluated mutable slot needs the existing MIR activation
		// proof of complete, unexpired and exact returned origins.
		if (requiresFlow)
		{
			return retained.IsSubsetOf(selected);
		}

		return selected.SetEquals(retained);

		// <summary>
		// Collects the lexical backing dependencies of a returned value while
		// rejecting unconsumed aliases and non-descriptor aggregates.
		// </summary>
		bool Collect(HirValue current, HashSet<HirLocalId> dependencies)
		{
			// Typed scalar values carry no backing. Their ordinary operand
			// verification and the MIR call-effect checks remain mandatory.
			if (IsScalar(current.Type))
			{
				return true;
			}

			if (body.StorageShapes.GetValueOrDefault(current.Type) is HirEnumShape)
			{
				return true;
			}

			if (current is HirReferenceQualification qualification)
			{
				return CollectOperand(qualification.Operand, dependencies);
			}

			// Follow earlier immutable descriptor initializations.
			// Mutable reference slots are evaluated by MIR dataflow;
			// copying their value must not retain the descriptor storage.
			while (current is HirLocalReference alias)
			{
				if (!ReferenceEquals(alias.Local.Revision, body.Revision))
				{
					return false;
				}

				if (alias.Local.Ordinal < 0 || alias.Local.Ordinal >= body.Locals.Length)
				{
					return false;
				}

				var local = body.Locals[alias.Local.Ordinal];
				if (local.IsHeapAllocated)
				{
					if (!selected.Contains(alias.Local))
					{
						return false;
					}

					if (!local.Type.Equals(alias.Type))
					{
						return false;
					}

					dependencies.Add(alias.Local);

					return true;
				}

				if (IsOwned(body, local.Type))
				{
					return false;
				}

				if (!local.Type.Equals(alias.Type))
				{
					return false;
				}

				// The incoming reference retains caller storage, not its
				// descriptor slot. MIR verifies the evaluated origin.
				if (local.IsParameter)
				{
					if (local.IsMutable)
					{
						return false;
					}

					return body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape;
				}

				if (local.IsMutable)
				{
					if (body.StorageShapes.GetValueOrDefault(alias.Type) is not (HirReferenceShape or HirStructShape or HirOptionShape or HirResultShape or HirUnionShape))
					{
						return false;
					}

					requiresFlow = true;

					return true;
				}

				var declarations = body.Operations
					.OfType<HirDeclaration>()
					.Where(declaration => declaration.Local == alias.Local)
					.Take(2)
					.ToArray();
				if (declarations.Length != 1)
				{
					return false;
				}

				if (declarations[0].Id.Ordinal >= alias.Id.Ordinal)
				{
					return false;
				}

				if (declarations[0].Initializer is not { } initializer)
				{
					return false;
				}

				if (!ReferenceEquals(initializer.Revision, body.Revision))
				{
					return false;
				}

				if (initializer.Ordinal < 0 || initializer.Ordinal >= declarations[0].Id.Ordinal)
				{
					return false;
				}

				if (body.Operations[initializer.Ordinal] is not HirValue initialValue)
				{
					return false;
				}

				if (!initialValue.Type.Equals(alias.Type))
				{
					return false;
				}

				current = initialValue;
			}

			if (body.StorageShapes.GetValueOrDefault(current.Type) is HirReferenceShape reference)
			{
				if (current is not HirBorrow borrow)
				{
					return false;
				}

				if (body.GetOperation(borrow.Place) is not HirPlace place)
				{
					return false;
				}

				if (!reference.Referent.Equals(place.Type))
				{
					return false;
				}

				if (place is HirGlobalPlace global)
				{
					if (body.GlobalStorage.GetValueOrDefault(global.Global) is { IsForeign: false })
					{
						return true;
					}
				}

				while (place is HirFieldPlace field)
				{
					if (body.GetOperation(field.Receiver) is not HirPlace receiver)
					{
						return false;
					}

					if (body.StorageShapes.GetValueOrDefault(receiver.Type) is not HirStructShape { Destructor: null })
					{
						return false;
					}

					place = receiver;
				}

				if (place is not HirLocalPlace root)
				{
					return false;
				}

				if (!selected.Contains(root.Local))
				{
					return false;
				}

				dependencies.Add(root.Local);

				return true;
			}

			if (current is HirStructValue structure)
			{
				return structure.Fields.All(field => CollectOperand(field.Value, dependencies));
			}

			if (current is HirOptionValue optionValue)
			{
				if (optionValue.Payload is null)
				{
					return true;
				}

				return CollectOperand(optionValue.Payload.Value, dependencies);
			}

			if (current is HirFormDefault formation)
			{
				return body.StorageShapes.GetValueOrDefault(formation.Type) is HirOptionShape { IsNpo: true };
			}

			if (current is HirResultValue resultValue)
			{
				if (resultValue.Payload is null)
				{
					return true;
				}

				return CollectOperand(resultValue.Payload.Value, dependencies);
			}

			if (current is HirUnionValue unionValue)
			{
				if (unionValue.Payload is null)
				{
					return true;
				}

				return CollectOperand(unionValue.Payload.Value, dependencies);
			}

			if (current is HirConditional conditional)
			{
				return CollectConditional(conditional, dependencies);
			}

			return current is HirInteger or HirBoolean;
		}

		// <summary>
		// Checks that both conditional arms retain the same backing dependencies
		// and merges them into the enclosing dependency set.
		// </summary>
		bool CollectConditional(HirConditional conditional, HashSet<HirLocalId> dependencies)
		{
			var thenBackings = new HashSet<HirLocalId>();
			var elseBackings = new HashSet<HirLocalId>();
			if (!CollectOperand(conditional.Then, thenBackings))
			{
				return false;
			}

			if (!CollectOperand(conditional.Else, elseBackings))
			{
				return false;
			}

			if (!thenBackings.SetEquals(elseBackings))
			{
				return false;
			}

			dependencies.UnionWith(thenBackings);

			return true;
		}

		// <summary>
		// Resolves one operand as a value and collects its backing dependencies.
		// </summary>
		bool CollectOperand(HirOperationId operand, HashSet<HirLocalId> dependencies)
		{
			if (body.GetOperation(operand) is not HirValue child)
			{
				return false;
			}

			return Collect(child, dependencies);
		}
	}

	/// <summary>
	/// Nullable returns are restricted to direct formation or a local
	/// descriptor in ordinary definitions. Each return, including None, is independently
	/// checked against its exact backing set in the operation verifier.
	/// </summary>
	private static bool IsNullableBackingReturn(HirBody body)
	{
		if (body.Receiver is not null)
		{
			return false;
		}

		if (body.NativeExport is not null)
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is not HirOptionShape { IsNpo: true } option)
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(option.Payload) is not HirReferenceShape reference)
		{
			return false;
		}

		if (!IsReferenceResultReferent(body, reference.Referent))
		{
			return false;
		}

		var returnOperations = body.Operations.OfType<HirReturn>();
		if (!returnOperations.Any())
		{
			return false;
		}

		return returnOperations.All(returned => IsAdmittedNullableReturn(body, returned));
	}

	/// <summary>
	/// Checks that one nullable return embeds a direct formation or descriptor
	/// local operation from the same body revision.
	/// </summary>
	private static bool IsAdmittedNullableReturn(HirBody body, HirReturn returned)
	{
		if (returned.Value is not { } value)
		{
			return false;
		}

		if (!ReferenceEquals(value.Revision, body.Revision))
		{
			return false;
		}

		if (value.Ordinal < 0 || value.Ordinal >= body.Operations.Length)
		{
			return false;
		}

		return body.Operations[value.Ordinal] is HirOptionValue or HirFormDefault or HirLocalReference or HirConditional;
	}

	/// <summary>
	/// An ordinary union replacement roots its cleanup at the local slot.
	/// A constructor initializes the caller destination through its receiver
	/// pointer, where the previous variant is not owned by the constructor.
	/// </summary>
	private static bool IsVariantStoreRoot(HirBody body, HirUnionPayloadPlace replacement, HirValue newPayload)
	{
		if (body.GetOperation(replacement.Receiver) is HirLocalPlace variantRoot)
		{
			if (body.Locals[variantRoot.Local.Ordinal] is not { IsParameter: false })
			{
				return false;
			}

			if (newPayload is not HirOwnedMove payloadMove)
			{
				return true;
			}

			return GetOwnedRoot(body, (HirPlace)body.GetOperation(payloadMove.Place)) != variantRoot.Local;
		}

		if (!IsConstructorVariantDestination(body, replacement))
		{
			return false;
		}

		if (newPayload is not HirOwnedMove move)
		{
			return true;
		}

		return GetOwnedRoot(body, (HirPlace)body.GetOperation(move.Place)) != body.Receiver;
	}

	/// <summary>
	/// Checks whether a union payload replacement projects into the constructor
	/// receiver slot of the current owner.
	/// </summary>
	private static bool IsConstructorVariantDestination(HirBody body, HirUnionPayloadPlace replacement)
	{
		if (body.ConstructorOwner is not { } constructor)
		{
			return false;
		}

		if (!constructor.Equals(replacement.Owner))
		{
			return false;
		}

		if (body.Receiver is not { } receiver)
		{
			return false;
		}

		if (receiver != new HirLocalId(body.Revision, 0))
		{
			return false;
		}

		if (body.GetOperation(replacement.Receiver) is not HirDereferencePlace dereference)
		{
			return false;
		}

		if (body.GetOperation(dereference.Reference) is not HirLoad load)
		{
			return false;
		}

		if (body.GetOperation(load.Place) is not HirLocalPlace slot)
		{
			return false;
		}

		return slot.Local == receiver;
	}

	/// <summary>
	/// Checks the finite reference-return forms admitted for a value.
	/// </summary>
	private static bool MatchesReferenceReturn(HirBody body, HirValue value)
	{
		if (value is HirLocalReference reference)
		{
			if (body.Locals[reference.Local.Ordinal].IsParameter)
			{
				return true;
			}

			return body.StorageShapes.GetValueOrDefault(body.Locals[reference.Local.Ordinal].Type) is HirReferenceShape;
		}

		if (value is HirCall { Selection: { IsNative: false, IsDelegate: false } } call)
		{
			return call.Type.Equals(body.Signature.ReturnType);
		}

		if (value is not HirBorrow borrow)
		{
			return false;
		}

		if (body.GetOperation(borrow.Place) is not HirPlace place)
		{
			return false;
		}

		return IsReturnableReferencePlace(body, place);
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
			{
				return false;
			}

			place = parent;
		}

		if (place is HirRawDereferencePlace or HirRawIndexPlace or HirGlobalPlace)
		{
			return true;
		}

		if (place is HirLocalPlace local)
		{
			return body.Locals[local.Local.Ordinal].IsHeapAllocated;
		}

		if (place is not HirDereferencePlace dereference)
		{
			return false;
		}

		if (body.GetOperation(dereference.Reference) is not HirValue reference)
		{
			return false;
		}

		if (reference is HirLocalReference localReference)
		{
			return body.Locals[localReference.Local.Ordinal].IsParameter;
		}

		if (reference is HirLoad load)
		{
			if (body.GetOperation(load.Place) is not HirPlace slot)
			{
				return false;
			}

			if (slot is not HirLocalPlace localSlot)
			{
				return false;
			}

			if (body.Locals[localSlot.Local.Ordinal].IsParameter)
			{
				return true;
			}

			return body.StorageShapes.GetValueOrDefault(localSlot.Type) is HirReferenceShape;
		}

		return false;
	}

	/// <summary>
	/// Checks finite reference result storage without admitting resource
	/// referents or opaque formatter handles as returned values.
	/// </summary>
	private static bool IsReferenceReturnStorage(HirBody body, TypeIdentity type)
	{
		if (body.StorageShapes.GetValueOrDefault(type) is not HirReferenceShape reference)
		{
			return false;
		}

		return IsReferenceResultReferent(body, reference.Referent);
	}

	/// <summary>
	/// Admits finite non-owning results for provisional backing inference.
	/// The result may contain no reference at all; that still requires
	/// independent evidence that earlier operations did not retain a
	/// backing. Owning, raw and opaque shapes remain outside this path.
	/// </summary>
	internal static bool IsBackingInferenceStorage(HirBody body, TypeIdentity type)
	{
		var shape = body.StorageShapes.GetValueOrDefault(type);
		if (shape is not (HirReferenceShape or HirStructShape or HirOptionShape or HirResultShape or HirUnionShape))
		{
			return false;
		}

		return IsFiniteDescriptor(body, type);
	}

	/// <summary>
	/// Checks that a descriptor type recursively contains only scalar, string,
	/// reference-return, struct, enum, option, result, or union descriptor forms.
	/// </summary>
	private static bool IsFiniteDescriptor(HirBody body, TypeIdentity candidate)
	{
		if (IsScalar(candidate))
		{
			return true;
		}

		var shape = body.StorageShapes.GetValueOrDefault(candidate);
		if (shape is HirReferenceShape)
		{
			return IsReferenceReturnStorage(body, candidate);
		}

		if (shape is HirStructShape { Destructor: null } structure)
		{
			return structure.Fields.All(field => IsFiniteDescriptor(body, field.Type));
		}

		if (shape is HirEnumShape)
		{
			return true;
		}

		if (shape is HirOptionShape option)
		{
			return IsFiniteDescriptor(body, option.Payload);
		}

		if (shape is HirResultShape result)
		{
			if (!result.Ok.Payload.Equals(TypeSymbol.Void.Identity))
			{
				if (!IsFiniteDescriptor(body, result.Ok.Payload))
				{
					return false;
				}
			}

			return IsFiniteDescriptor(body, result.Err.Payload);
		}

		if (shape is HirUnionShape union)
		{
			return union.Variants.All(variant => variant.Type.Equals(TypeSymbol.Void.Identity)
				|| IsFiniteDescriptor(body, variant.Type));
		}

		return false;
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

		// <summary>
		// Validates one referent candidate recursively while breaking active
		// cycles and caching verified referent types.
		// </summary>
		bool Visit(TypeIdentity candidate)
		{
			if (IsScalar(candidate))
			{
				return true;
			}

			if (verified.Contains(candidate))
			{
				return true;
			}

			if (active.Contains(candidate))
			{
				return true;
			}

			active.Add(candidate);
			var shape = body.StorageShapes.GetValueOrDefault(candidate);
			bool valid;
			if (shape is HirEnumShape)
			{
				valid = true;
			}
			else if (shape is HirArrayShape array)
			{
				valid = Visit(array.Element);
			}
			else if (shape is HirStructShape { Destructor: null } structure)
			{
				valid = structure.Fields.All(field => Visit(field.Type));
			}
			else if (shape is HirReferenceShape targetReference)
			{
				valid = Visit(targetReference.Referent);
			}
			else if (shape is HirOptionShape { IsNpo: true } option)
			{
				if (body.StorageShapes.GetValueOrDefault(option.Payload) is not HirReferenceShape payloadReference)
				{
					valid = false;
				}
				else
				{
					valid = Visit(payloadReference.Referent);
				}
			}
			else
			{
				valid = false;
			}

			active.Remove(candidate);
			if (valid)
			{
				verified.Add(candidate);
			}

			return valid;
		}
	}

	/// <summary>
	/// Checks that an array type carries an ownership state plan when owned and
	/// otherwise carries no state plan.
	/// </summary>
	private static bool MatchesArrayState(HirBody body, TypeIdentity type, OwnershipArrayStatePlan? state)
	{
		if (body.StorageShapes.GetValueOrDefault(type) is HirArrayShape array && IsOwned(body, type))
		{
			return OwnershipArrayStatePlan.Matches(state, array);
		}

		return state is null;
	}

	/// <summary>
	/// Checks whether a type is admitted as the storage domain of a return value.
	/// </summary>
	private static bool IsReturnStorage(HirBody body, TypeIdentity type)
	{
		var shape = body.StorageShapes.GetValueOrDefault(type);
		if (shape is HirArrayShape)
		{
			return true;
		}

		if (shape is HirRawPointerShape)
		{
			return true;
		}

		if (shape is HirDelegateShape { NativeAbi: not null })
		{
			return true;
		}

		if (IsScalar(type))
		{
			return true;
		}

		if (type.Equals(TypeSymbol.Void.Identity))
		{
			return true;
		}

		if (type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return shape is HirOptionShape { IsNpo: false } or HirResultShape or HirUnionShape or HirRawUnionShape or HirEnumShape or HirStructShape;
	}

	/// <summary>
	/// A conditional value uses the same finite logical storage on both
	/// arms. Whole resources and selected direct array results transfer
	/// through the join; reference-slot joins require their own contracts.
	/// </summary>
	private static bool IsConditionalValue(HirBody body, TypeIdentity type)
	{
		if (IsOwned(body, type))
		{
			if (type.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			return body.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: not null } or HirArrayShape;
		}

		if (IsScalar(type))
		{
			return true;
		}

		if (type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return body.StorageShapes.GetValueOrDefault(type) is HirStructShape or HirEnumShape or HirArrayShape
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
			if (value is HirCall { Selection: { IsNative: false, IsDelegate: false, Intrinsic: null, Receiver: null } } result)
			{
				if (!result.Arguments.IsEmpty)
				{
					return false;
				}

				return OwnershipArrayStatePlan.Matches(result.Signature.ReturnArrayState, array);
			}

			if (value is HirOwnedMove move)
			{
				if (body.GetOperation(move.Place) is not HirLocalPlace local)
				{
					return false;
				}

				if (body.Locals[local.Local.Ordinal].IsParameter)
				{
					return false;
				}

				return OwnershipArrayStatePlan.Matches(move.ArrayState, array);
			}

			return false;
		}

		// <summary>
		// Checks that an operand is a scalar leaf literal or local reference
		// admitted inside a conditional owner form.
		// </summary>
		bool ScalarLeaf(HirOperationId id)
		{
			if (body.GetOperation(id) is not HirValue operand)
			{
				return false;
			}

			if (!IsScalar(operand.Type))
			{
				return false;
			}

			return operand is HirInteger or HirBoolean or HirFloating or HirCharacter or HirLocalReference or HirDefault;
		}

		if (value is HirCall { Selection: { IsNative: false, IsDelegate: false, Intrinsic: null, Receiver: null } } call)
		{
			return call.Arguments.All(ScalarLeaf);
		}

		if (value is HirStructValue structure)
		{
			return structure.Fields.All(field => ScalarLeaf(field.Value));
		}

		if (value is HirOwnedMove ownedMove)
		{
			if (body.GetOperation(ownedMove.Place) is not HirLocalPlace local)
			{
				return false;
			}

			return !body.Locals[local.Local.Ordinal].IsParameter;
		}

		return false;
	}

	/// <summary>
	/// The chain adds exactly one Option layer to the declared member type.
	/// Void is the sole result that is not lifted.
	/// </summary>
	private static bool IsValidOptionalResult(HirBody body, HirOptionalChain chain)
	{
		if (chain.MemberType.Equals(TypeSymbol.Void.Identity))
		{
			if (!chain.Type.Equals(TypeSymbol.Void.Identity))
			{
				return false;
			}

			return chain.Member is HirOptionalMethod or HirOptionalDelegate;
		}

		if (body.StorageShapes.GetValueOrDefault(chain.Type) is not HirOptionShape result)
		{
			return false;
		}

		return result.Payload.Equals(chain.MemberType);
	}

	/// <summary>
	/// Checks both fallback modes against the frozen Option shapes.
	/// A payload fallback in preserve mode is wrapped only on None.
	/// </summary>
	private static bool IsValidCoalesce(HirBody body, HirCoalesce operation, HirValue left, HirValue right)
	{
		if (body.StorageShapes.GetValueOrDefault(left.Type) is not HirOptionShape option)
		{
			return false;
		}

		if (option.IsNpo)
		{
			if (operation.Mode != CoalesceResultMode.PreserveOptionalOrFallback)
			{
				return false;
			}
		}

		if (IsOwned(body, left.Type))
		{
			if (option.IsNpo)
			{
				return false;
			}

			if (!IsWholeFallbackPayload(body, option.Payload))
			{
				return false;
			}

			if (!IsFreshFallbackCall(body, left))
			{
				return false;
			}

			if (!IsFreshFallbackCall(body, right))
			{
				return false;
			}
		}

		if (operation.RightConversion == CoalesceRightConversion.Payload)
		{
			if (!right.Type.Equals(option.Payload))
			{
				return false;
			}
		}
		else
		{
			if (operation.RightConversion != CoalesceRightConversion.Optional)
			{
				return false;
			}

			if (!right.Type.Equals(left.Type))
			{
				return false;
			}
		}

		if (operation.Mode == CoalesceResultMode.ExtractPayloadOrFallback)
		{
			if (operation.RightConversion != CoalesceRightConversion.Payload)
			{
				return false;
			}

			return operation.Type.Equals(option.Payload);
		}

		if (operation.Mode == CoalesceResultMode.PreserveOptionalOrFallback)
		{
			return operation.Type.Equals(left.Type);
		}

		return false;
	}

	/// <summary>
	/// The existing consuming tagged-result seam carries whole payloads,
	/// not partial child masks. A custom destructor requires whole ownership.
	/// </summary>
	private static bool IsWholeFallbackPayload(HirBody body, TypeIdentity type)
	{
		if (body.StorageShapes.GetValueOrDefault(type) is not HirStructShape { Destructor: not null } structure)
		{
			return false;
		}

		return structure.Fields.All(field => !IsOwned(body, field.Type));
	}

	/// <summary>
	/// A fresh internal call produces a temporary owner independently of
	/// the caller's local owners. Restrict the lazy fallback to simple
	/// scalar inputs until alternative argument consumption is analyzed.
	/// </summary>
	private static bool IsFreshFallbackCall(HirBody body, HirValue value)
	{
		if (value is not HirCall)
		{
			return false;
		}

		return IsConditionalOwner(body, value);
	}

	/// <summary>
	/// Recovery may form a fresh whole resource or transfer an owner whose
	/// lifetime belongs to the Err handler. Outer owners require a separate
	/// path-sensitive consumption contract and are not admitted here.
	/// </summary>
	private static bool IsCatchRecoveryOwner(HirBody body, HirCatchValue catcher, HirValue recovery)
	{
		if (recovery is HirCall or HirStructValue)
		{
			return IsConditionalOwner(body, recovery);
		}

		if (catcher.Handler is not { } handler)
		{
			return false;
		}

		if (recovery is not HirOwnedMove { RuntimeSelected: false } move)
		{
			return false;
		}

		if (body.GetOperation(move.Place) is not HirLocalPlace local)
		{
			return false;
		}

		if (!handler.OwnedCleanup.Contains(local.Local))
		{
			return false;
		}

		return IsConditionalOwner(body, recovery);
	}

	/// <summary>
	/// The checked error boundary admits whole resources and tagged errors
	/// with whole resource variants, not partially available aggregates.
	/// </summary>
	private static bool IsWholeErrorPayload(HirBody body, TypeIdentity type)
	{
		if (!IsOwned(body, type))
		{
			return true;
		}

		if (IsWholeFallbackPayload(body, type))
		{
			return true;
		}

		if (body.StorageShapes.GetValueOrDefault(type) is not HirUnionShape union)
		{
			return false;
		}

		// <summary>
		// Checks that one union variant is unowned or forms a whole fallback payload.
		// </summary>
		bool IsWholeVariant(TypeIdentity variantType)
		{
			if (!IsOwned(body, variantType))
			{
				return true;
			}

			return IsWholeFallbackPayload(body, variantType);
		}

		return union.Variants.All(variant => IsWholeVariant(variant.Type));
	}

	/// <summary>
	/// Checks a canonical default argument against the exact argument type.
	/// </summary>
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
		{
			return false;
		}

		if (IsScalar(argumentType))
		{
			return IsValidScalarDefault(nativeIntegerBits, argumentType, argumentValue);
		}

		if (argumentValue.Kind == BoundDefaultArgumentKind.String)
		{
			return argumentType.Equals(TypeSymbol.String.Identity);
		}

		if (argumentValue.Kind == BoundDefaultArgumentKind.EnumValue)
		{
			if (shapes.GetValueOrDefault(argumentType) is not HirEnumShape enumeration)
			{
				return false;
			}

			if (argumentValue.EnumBits is not { } text)
			{
				return false;
			}

			if (!ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var bits))
			{
				return false;
			}

			return enumeration.Values.Any(value => unchecked((ulong)value) == bits);
		}

		if (argumentValue.Kind != BoundDefaultArgumentKind.DefaultValue)
		{
			return false;
		}

		if (!HirDefaultRecipe.IsSupported(argumentType, shapes))
		{
			return false;
		}

		return HirDefaultRecipe.FormsWithoutActiveResources(argumentType, shapes);
	}

	/// <summary>
	/// Checks the canonical scalar payload for both HIR and normalized MIR.
	/// Native-width validation uses the binding target in either representation.
	/// </summary>
	internal static bool IsValidScalarDefault(int nativeIntegerBits, TypeIdentity argumentType, BoundDefaultArgument argumentValue)
	{
		if (!argumentValue.HasValidPayload())
		{
			return false;
		}

		if (TypeSymbol.FromName(argumentValue.TypeName) is not { } type)
		{
			return false;
		}

		if (!type.Identity.Equals(argumentType))
		{
			return false;
		}

		if (!IsScalar(argumentType))
		{
			return false;
		}

		if (argumentValue.Kind == BoundDefaultArgumentKind.DefaultValue)
		{
			return true;
		}

		if (argumentType.Primitive == PrimitiveKind.Bool)
		{
			return argumentValue.Kind == BoundDefaultArgumentKind.Boolean;
		}

		if (ScalarPrimitiveFacts.IsFloating(argumentType))
		{
			return argumentValue.Kind == BoundDefaultArgumentKind.Floating;
		}

		if (argumentType.Primitive == PrimitiveKind.Char)
		{
			if (argumentValue.Kind == BoundDefaultArgumentKind.Character)
			{
				return true;
			}
		}

		if (argumentValue.Kind != BoundDefaultArgumentKind.Integer)
		{
			return false;
		}

		if (!BigInteger.TryParse(argumentValue.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
		{
			return false;
		}

		var width = ScalarPrimitiveFacts.IntegerWidth(argumentType, nativeIntegerBits);
		var signed = ScalarPrimitiveFacts.IsSignedInteger(argumentType);
		var limit = BigInteger.One << (signed ? width - 1 : width);
		if (integer < (signed ? -limit : BigInteger.Zero))
		{
			return false;
		}

		return integer < limit;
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
			if (source.Kind != HirReceiverKind.ExplicitValue)
			{
				return false;
			}

			if (place is not HirFieldPlace projection)
			{
				return false;
			}

			if (!projection.Owner.Equals(field.Owner))
			{
				return false;
			}

			if (!projection.Type.Equals(field.Type))
			{
				return false;
			}

			if (projection.FieldOrdinal != field.Ordinal)
			{
				return false;
			}

			if (body.GetOperation(projection.Receiver) is not HirDereferencePlace owner)
			{
				return false;
			}

			if (body.GetOperation(owner.Reference) is not HirLoad ownerLoad)
			{
				return false;
			}

			if (body.GetOperation(ownerLoad.Place) is not HirLocalPlace ownerSlot)
			{
				return false;
			}

			if (body.Receiver != ownerSlot.Local)
			{
				return false;
			}

			if (owner.Origin != place.Origin)
			{
				return false;
			}

			if (ownerLoad.Origin != place.Origin)
			{
				return false;
			}

			return ownerSlot.Origin == place.Origin;
		}

		if (place is HirGlobalPlace global)
		{
			if (source.Kind != HirReceiverKind.ExplicitValue)
			{
				return false;
			}

			if (source.StoragePath is not { } globalPath)
			{
				return false;
			}

			if (!body.GlobalStorage.TryGetValue(global.Global, out var storage))
			{
				return false;
			}

			if (!global.Type.Equals(source.Type))
			{
				return false;
			}

			if (global.IsWritable != source.IsMutable)
			{
				return false;
			}

			return MatchesGlobalStoragePath(storage.QualifiedName, globalPath);
		}

		HirLocalPlace? local = place as HirLocalPlace;
		if (place is HirDereferencePlace dereference)
		{
			if (body.GetOperation(dereference.Reference) is HirLoad load)
			{
				if (body.GetOperation(load.Place) is HirLocalPlace reference)
				{
					if (reference.Origin == place.Origin)
					{
						if (load.Origin == place.Origin)
						{
							local = reference;
						}
					}
				}
			}
		}

		if (source.Kind == HirReceiverKind.DelegatingDestination)
		{
			if (local is null)
			{
				return false;
			}

			if (body.Receiver != local.Local)
			{
				return false;
			}

			if (place is not HirDereferencePlace)
			{
				return false;
			}

			if (!place.IsWritable)
			{
				return false;
			}

			if (!place.Type.Equals(source.Type))
			{
				return false;
			}

			return Equals(body.ConstructorOwner, place.Type);
		}

		if (local is null)
		{
			return false;
		}

		if (!local.Type.Equals(source.Type))
		{
			return false;
		}

		if (source.Kind == HirReceiverKind.ExplicitValue)
		{
			var isWritable = place is HirDereferencePlace ? place.IsWritable : local.IsWritable;
			if (isWritable == source.IsMutable)
			{
				return true;
			}

			if (source.IsMutable != true)
			{
				return false;
			}

			if (place is not HirLocalPlace)
			{
				return false;
			}

			return body.Locals[local.Local.Ordinal].AllowsProjectionWrite;
		}

		if (source.Kind == HirReceiverKind.ImplicitThis)
		{
			if (source.StoragePath != "this")
			{
				return false;
			}

			if (body.Receiver != local.Local)
			{
				return false;
			}

			if (place is not HirDereferencePlace)
			{
				return false;
			}

			return place.IsWritable == source.IsMutable;
		}

		return false;
	}

	/// <summary>
	/// Matches the written receiver path against the frozen global storage
	/// name, allowing a qualified spelling to be written by its short name.
	/// </summary>
	private static bool MatchesGlobalStoragePath(string qualifiedName, string writtenPath)
	{
		if (string.Equals(qualifiedName, writtenPath, StringComparison.Ordinal))
		{
			return true;
		}

		return qualifiedName.EndsWith("." + writtenPath, StringComparison.Ordinal);
	}

	/// <summary>
	/// A character view is distinct from an arbitrary array or slice and
	/// must retain the original place instead of a detached value copy.
	/// </summary>
	private static bool MatchesStringView(HirBody body, HirStringView view, TypeIdentity source)
	{
		var shape = body.StorageShapes.GetValueOrDefault(source);
		if (shape is HirArrayShape array)
		{
			if (view.Kind != CallArgumentConversionKind.ArrayToString)
			{
				return false;
			}

			return array.Element.Equals(TypeSymbol.Char.Identity);
		}

		if (shape is HirSliceShape slice)
		{
			if (view.Kind != CallArgumentConversionKind.SliceToString)
			{
				return false;
			}

			return slice.Element.Equals(TypeSymbol.Char.Identity);
		}

		return false;
	}

	/// <summary>
	/// Checks that a selected argument conversion matches the argument value
	/// form and its source type.
	/// </summary>
	private static bool MatchesCallConversion(HirBody body, HirValue argument, HirArgumentConversion selected)
	{
		if (!argument.Type.Equals(selected.Target))
		{
			return false;
		}

		switch (selected.Kind)
		{
			case CallArgumentConversionKind.Identity:
				if (!argument.Type.Equals(selected.Source))
				{
					return false;
				}

				return argument is not (HirIntegerConversion or HirFloatingConversion or HirReferenceQualification or HirSliceFromArray or HirStringView);
			case CallArgumentConversionKind.ArrayToString or CallArgumentConversionKind.SliceToString:
				if (argument is not HirStringView viewString)
				{
					return false;
				}

				if (viewString.Kind != selected.Kind)
				{
					return false;
				}

				if (body.GetOperation(viewString.Storage) is not HirPlace backing)
				{
					return false;
				}

				return backing.Type.Equals(selected.Source);
			case CallArgumentConversionKind.ContextualNull:
				if (argument is not HirRawNull)
				{
					return false;
				}

				return Equals(selected.Source, TypeSymbol.Null.Identity);
			case CallArgumentConversionKind.ArrayToSlice:
				if (argument is not HirSliceFromArray view)
				{
					return false;
				}

				if (body.GetOperation(view.Array) is not HirPlace array)
				{
					return false;
				}

				return array.Type.Equals(selected.Source);
			case CallArgumentConversionKind.ReferenceQualification:
				if (argument is not HirReferenceQualification qualification)
				{
					return false;
				}

				return qualification.SourceType.Equals(selected.Source);
			case CallArgumentConversionKind.Borrow:
				if (argument is not HirBorrow borrow)
				{
					return false;
				}

				if (body.GetOperation(borrow.Place) is not HirPlace place)
				{
					return false;
				}

				return place.Type.Equals(selected.Source);
			case CallArgumentConversionKind.Dereference:
				if (argument is HirLoad load)
				{
					if (body.GetOperation(load.Place) is HirDereferencePlace dereference)
					{
						if (body.GetOperation(dereference.Reference) is HirValue reference)
						{
							if (reference.Type.Equals(selected.Source))
							{
								return true;
							}
						}
					}
				}

				return MatchesForwardedBorrow(body, argument, selected);
			case CallArgumentConversionKind.IntegerWidth:
				if (argument is not HirIntegerConversion conversion)
				{
					return false;
				}

				return conversion.SourceType.Equals(selected.Source);
			case CallArgumentConversionKind.IntegerToFloating:
				if (argument is not HirFloatingConversion { Kind: BinaryNumericConversionKind.IntegerToFloating } toFloat)
				{
					return false;
				}

				return toFloat.SourceType.Equals(selected.Source);
			case CallArgumentConversionKind.FloatToDouble:
				if (argument is not HirFloatingConversion { Kind: BinaryNumericConversionKind.FloatToDouble } toDouble)
				{
					return false;
				}

				return toDouble.SourceType.Equals(selected.Source);
			case CallArgumentConversionKind.TargetTypedCallable:
				if (selected.Source is not null)
				{
					return false;
				}

				return argument is HirFunctionDelegate or HirBoundMethodDelegate or HirLambda or HirNativeFunctionAddress;
			default:
				return false;
		}
	}

	/// <summary>
	/// Checks the normalized borrow/dereference pair against the exact
	/// selected nested reference type and the original descriptor place.
	/// The ordinary borrow verifier still checks the referent capability.
	/// </summary>
	private static bool MatchesForwardedBorrow(HirBody body, HirValue argument, HirArgumentConversion selected)
	{
		if (argument is not HirBorrow borrow)
		{
			return false;
		}

		if (selected.Source is not { } source)
		{
			return false;
		}

		if (!source.MatchesReference(borrow.Type, borrow.IsMutable))
		{
			return false;
		}

		if (body.GetOperation(borrow.Place) is not HirDereferencePlace referent)
		{
			return false;
		}

		if (body.GetOperation(referent.Reference) is not HirLoad descriptor)
		{
			return false;
		}

		if (!descriptor.Type.Equals(borrow.Type))
		{
			return false;
		}

		if (body.GetOperation(descriptor.Place) is not HirPlace slot)
		{
			return false;
		}

		return slot.Type.Equals(borrow.Type);
	}

	/// <summary>
	/// Checks that a floating conversion is one of the admitted integer-to-floating
	/// or float-to-double forms with matching source and target types.
	/// </summary>
	private static bool IsValidFloatingConversion(HirFloatingConversion conversion)
	{
		if (conversion.Kind == BinaryNumericConversionKind.IntegerToFloating)
		{
			if (!ScalarPrimitiveFacts.IsInteger(conversion.SourceType))
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsFloating(conversion.Type);
		}

		if (conversion.Kind == BinaryNumericConversionKind.FloatToDouble)
		{
			if (!conversion.SourceType.Equals(TypeSymbol.Float.Identity))
			{
				return false;
			}

			return conversion.Type.Equals(TypeSymbol.Double.Identity);
		}

		return false;
	}

	/// <summary>
	/// Checks the selected raw representation conversion, not provenance.
	/// </summary>
	private static bool IsValidRawCast(HirBody body, HirRawCast cast)
	{
		// <summary>
		// Checks whether a type has string or raw pointer representation for
		// raw cast conversion matching.
		// </summary>
		bool PointerRepresentation(TypeIdentity type)
		{
			if (type.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			return body.StorageShapes.GetValueOrDefault(type) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
		}

		var sourcePointer = PointerRepresentation(cast.SourceType);
		var targetPointer = PointerRepresentation(cast.Type);
		if (cast.Kind == HirRawCastKind.Reinterpret)
		{
			if (!sourcePointer)
			{
				return false;
			}

			return targetPointer;
		}

		if (cast.Kind == HirRawCastKind.PointerToInteger)
		{
			if (!sourcePointer)
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(cast.Type);
		}

		if (cast.Kind == HirRawCastKind.IntegerToPointer)
		{
			if (!targetPointer)
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(cast.SourceType);
		}

		if (cast.Kind == HirRawCastKind.HandleToPointer)
		{
			if (!targetPointer)
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(cast.SourceType) is not HirStructShape { Fields.Length: > 0 } handle)
			{
				return false;
			}

			return body.StorageShapes.GetValueOrDefault(handle.Fields[0].Type) is HirReferenceShape or HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
		}

		return false;
	}

	/// <summary>
	/// Checks raw pointer binary operations, delegate equality, and pointer stepping contracts
	/// against the original operand types; null literals are only valid for equality.
	/// </summary>
	private static bool IsValidRawBinary(HirBody body, HirRawBinary binary, HirValue left, HirValue right)
	{
		if (binary.Builtin == BuiltinBinaryOperatorKind.NativeDelegateEquality)
		{
			if (!binary.Type.Equals(TypeSymbol.Bool.Identity))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(binary.PointerType) is not HirDelegateShape { NativeAbi: not null })
			{
				return false;
			}

			if (!left.Type.Equals(binary.PointerType))
			{
				return false;
			}

			if (!right.Type.Equals(binary.PointerType))
			{
				return false;
			}

			if (binary.Operator is not ("==" or "!="))
			{
				return false;
			}

			if (left is HirRawNull && right is HirRawNull)
			{
				return false;
			}

			return true;
		}

		if (body.StorageShapes.GetValueOrDefault(binary.PointerType) is not HirRawPointerShape pointer)
		{
			return false;
		}

		if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerComparison)
		{
			if (!binary.Type.Equals(TypeSymbol.Bool.Identity))
			{
				return false;
			}

			if (!left.Type.Equals(binary.PointerType))
			{
				return false;
			}

			if (body.StorageShapes.GetValueOrDefault(right.Type) is not HirRawPointerShape)
			{
				return false;
			}

			if (binary.Operator is not ("==" or "!=" or "<" or "<=" or ">" or ">="))
			{
				return false;
			}

			if (left is HirRawNull || right is HirRawNull)
			{
				if (binary.Operator is not ("==" or "!="))
				{
					return false;
				}
			}

			if (left is HirRawNull && right is HirRawNull)
			{
				return false;
			}

			return true;
		}

		if (!binary.Type.Equals(binary.PointerType))
		{
			return false;
		}

		if (pointer.Element.Equals(TypeSymbol.Void.Identity))
		{
			return false;
		}

		if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerAdd)
		{
			if (binary.Operator != "+")
			{
				return false;
			}

			if (!left.Type.Equals(binary.PointerType))
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(right.Type);
		}

		if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerSubtract)
		{
			if (binary.Operator != "-")
			{
				return false;
			}

			if (!left.Type.Equals(binary.PointerType))
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(right.Type);
		}

		if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerAddReversed)
		{
			if (binary.Operator != "+")
			{
				return false;
			}

			if (!right.Type.Equals(binary.PointerType))
			{
				return false;
			}

			return ScalarPrimitiveFacts.IsInteger(left.Type);
		}

		return false;
	}

	/// <summary>
	/// Checks built-in binary operations against enum or primitive typing and
	/// edge-check contracts.
	/// </summary>
	private static bool IsValidBuiltinBinary(HirBody body, HirBinary binary, HirValue left, HirValue right)
	{
		if (binary.Builtin is BuiltinBinaryOperatorKind.EnumComparison or BuiltinBinaryOperatorKind.FlagsBitwise)
		{
			if (body.StorageShapes.GetValueOrDefault(binary.OperationType) is not HirEnumShape enumeration)
			{
				return false;
			}

			if (binary.UseUnsignedIntegerSemantics)
			{
				return false;
			}

			if (binary.EdgeChecks != default)
			{
				return false;
			}

			if (binary.Builtin == BuiltinBinaryOperatorKind.EnumComparison)
			{
				if (!binary.Type.Equals(TypeSymbol.Bool.Identity))
				{
					return false;
				}

				return binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=";
			}

			if (!enumeration.IsFlags)
			{
				return false;
			}

			if (!binary.Type.Equals(binary.OperationType))
			{
				return false;
			}

			return binary.Operator is "&" or "|" or "^";
		}

		var leftType = left is HirIntegerConversion leftConversion ? leftConversion.SourceType : left.Type;
		var rightType = right is HirIntegerConversion rightConversion ? rightConversion.SourceType : right.Type;

		return IsValidPrimitiveBinary(
			body.NativeIntegerBits,
			binary.OperationType,
			binary.Type,
			binary.Operator,
			binary.Builtin,
			binary.EdgeChecks,
			binary.UseUnsignedIntegerSemantics,
			leftType,
			rightType);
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
		{
			return false;
		}

		var operation = compound.OperationType;
		switch (compound.LeftConversion)
		{
			case BinaryNumericConversionKind.None:
				if (!destination.Equals(operation))
				{
					return false;
				}

				break;
			case BinaryNumericConversionKind.IntegerWidth:
				if (destination.Equals(operation))
				{
					return false;
				}

				if (!ScalarPrimitiveFacts.IsInteger(destination))
				{
					return false;
				}

				if (!ScalarPrimitiveFacts.IsInteger(operation))
				{
					return false;
				}

				break;
			case BinaryNumericConversionKind.FloatToDouble:
				if (!destination.Equals(TypeSymbol.Float.Identity))
				{
					return false;
				}

				if (!operation.Equals(TypeSymbol.Double.Identity))
				{
					return false;
				}

				break;
			default:
				return false;
		}

		var rightType = right is HirIntegerConversion conversion ? conversion.SourceType : right.Type;

		return IsValidPrimitiveBinary(
			body.NativeIntegerBits,
			operation,
			operation,
			compound.Operator,
			compound.Builtin,
			compound.EdgeChecks,
			compound.UseUnsignedIntegerSemantics,
			destination,
			rightType);
	}

	/// <summary>
	/// Checks that a primitive binary operator spelling, result type, signedness
	/// semantics, and integer edge checks match the selected built-in operation.
	/// </summary>
	internal static bool IsValidPrimitiveBinary(int nativeIntegerBits, TypeIdentity operationType, TypeIdentity resultType, string spelling,
		BuiltinBinaryOperatorKind builtin, HirIntegerEdgeChecks edgeChecks, bool useUnsignedIntegerSemantics,
		TypeIdentity leftType, TypeIdentity rightType)
	{
		var integer = ScalarPrimitiveFacts.IsInteger(operationType);
		var floating = ScalarPrimitiveFacts.IsFloating(operationType);
		var unsigned = false;
		if (integer)
		{
			if (!ScalarPrimitiveFacts.IsSignedInteger(leftType))
			{
				unsigned = true;
			}
			else if (!ScalarPrimitiveFacts.IsSignedInteger(rightType))
			{
				unsigned = true;
			}
		}

		if (useUnsignedIntegerSemantics != unsigned)
		{
			return false;
		}

		var boolean = operationType.Equals(TypeSymbol.Bool.Identity);
		var sameResult = resultType.Equals(operationType);
		var boolResult = resultType.Equals(TypeSymbol.Bool.Identity);

		switch (builtin)
		{
			case BuiltinBinaryOperatorKind.IntegerArithmetic:
				if (!integer || !sameResult)
				{
					return false;
				}

				if (spelling is not ("+" or "-" or "*" or "/" or "%"))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.IntegerBitwise:
				if (!integer || !sameResult)
				{
					return false;
				}

				if (spelling is not ("&" or "|" or "^"))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.IntegerComparison:
				if (!integer || !boolResult)
				{
					return false;
				}

				if (spelling is not ("==" or "!=" or "<" or "<=" or ">" or ">="))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.ShiftLeft:
				if (!integer || !sameResult || spelling != "<<")
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.ShiftRightArithmetic:
				if (!integer || !sameResult || spelling != ">>")
				{
					return false;
				}

				if (!ScalarPrimitiveFacts.IsSignedInteger(leftType))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.ShiftRightLogical:
				if (!integer || !sameResult)
				{
					return false;
				}

				if (spelling == ">>>")
				{
					break;
				}

				if (spelling != ">>")
				{
					return false;
				}

				if (ScalarPrimitiveFacts.IsSignedInteger(leftType))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.FloatingArithmetic:
				if (!floating || !sameResult)
				{
					return false;
				}

				if (spelling is not ("+" or "-" or "*" or "/" or "%"))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.FloatingComparison:
				if (!floating || !boolResult)
				{
					return false;
				}

				if (spelling is not ("==" or "!=" or "<" or "<=" or ">" or ">="))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.BooleanComparison:
				if (!boolean || !boolResult)
				{
					return false;
				}

				if (spelling is not ("==" or "!="))
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.BooleanLogicalAnd:
				if (!boolean || !boolResult || spelling != "&&")
				{
					return false;
				}

				break;
			case BuiltinBinaryOperatorKind.BooleanLogicalOr:
				if (!boolean || !boolResult || spelling != "||")
				{
					return false;
				}

				break;
			default:
				return false;
		}

		var division = false;
		if (ScalarPrimitiveFacts.IsNumericInteger(operationType))
		{
			if (builtin == BuiltinBinaryOperatorKind.IntegerArithmetic)
			{
				if (spelling is "/" or "%")
				{
					division = true;
				}
			}
		}

		var shift = false;
		if (ScalarPrimitiveFacts.IsNumericInteger(operationType))
		{
			if (builtin is BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical)
			{
				shift = true;
			}
		}

		var signedOverflow = false;
		if (division)
		{
			if (!unsigned)
			{
				if (ScalarPrimitiveFacts.IsSignedInteger(operationType))
				{
					signedOverflow = true;
				}
			}
		}

		var edgeType = shift ? leftType : operationType;
		var width = 0;
		if (division || shift)
		{
			width = ScalarPrimitiveFacts.IntegerWidth(edgeType, nativeIntegerBits);
		}

		return edgeChecks == new HirIntegerEdgeChecks(division, signedOverflow, shift, width);
	}

	/// <summary>
	/// Postorder alone cannot prove lexical visibility or control ancestry.
	/// Walk the structured regions with live declaration and target sets;
	/// every nonparameter local must be introduced exactly once.
	/// </summary>
	private static bool VerifyLexicalScope(HirBody body)
	{
		var declared = body.Locals
			.Where(local => local.IsParameter)
			.Select(local => local.Id)
			.ToHashSet();
		var visible = new HashSet<HirLocalId>(declared);
		var targets = new Dictionary<HirRegionId, bool>();
		var unsafeDepth = body.AllowsUnsafe ? 1 : 0;
		var deferDepth = 0;
		if (!VisitRegion(body.Root))
		{
			return false;
		}

		return declared.Count == body.Locals.Length;

		// <summary>
		// Walks one lexical region in statement order, introduces declarations,
		// visits the region result operand, and restores visibility on exit.
		// </summary>
		bool VisitRegion(HirRegion region, bool? isLoopTarget = null, bool isTryBody = false, HirOperationId? result = null)
		{
			var introduced = new List<HirLocalId>();
			if (isLoopTarget is { } loop)
			{
				targets.Add(region.Id, loop);
			}

			foreach (var id in region.Statements)
			{
				var operation = body.GetOperation(id);
				if (operation is HirTryStep)
				{
					if (!isTryBody)
					{
						return false;
					}
				}

				if (!Visit(id))
				{
					return false;
				}

				var local = operation switch
				{
					HirDeclaration declaration => declaration.Local,
					HirHeapDeclaration allocation => allocation.Local,
					HirTryStep step => step.Local,
					_ => null
				};
				if (local is { } introducedLocal)
				{
					if (!declared.Add(introducedLocal))
					{
						return false;
					}

					if (!visible.Add(introducedLocal))
					{
						return false;
					}

					introduced.Add(introducedLocal);
				}
			}

			if (result is { } value)
			{
				if (!Visit(value))
				{
					return false;
				}
			}

			foreach (var local in introduced)
			{
				visible.Remove(local);
			}

			if (isLoopTarget is not null)
			{
				targets.Remove(region.Id);
			}

			return true;
		}

		// <summary>
		// Visits a for-loop initializer declaration, condition, body, and increment
		// while managing the initializer local scope.
		// </summary>
		bool VisitFor(HirFor loop)
		{
			var local = body.GetOperation(loop.Initializer) switch
			{
				HirDeclaration declaration => declaration.Local,
				HirHeapDeclaration allocation => allocation.Local,
				_ => throw new InvalidOperationException("Invalid verified for initializer.")
			};
			if (!Visit(loop.Initializer))
			{
				return false;
			}

			if (!declared.Add(local))
			{
				return false;
			}

			if (!visible.Add(local))
			{
				return false;
			}

			var valid = false;
			if (Visit(loop.Condition))
			{
				if (VisitRegion(loop.Body, true))
				{
					valid = Visit(loop.Increment);
				}
			}

			visible.Remove(local);

			return valid;
		}

		// <summary>
		// Visits an if-branch condition, pattern binding scope, then and else regions.
		// </summary>
		bool VisitIf(HirIf branch)
		{
			if (!Visit(branch.Condition))
			{
				return false;
			}

			if (branch.PatternBinding is { } binding)
			{
				if (!declared.Add(binding))
				{
					return false;
				}

				if (!visible.Add(binding))
				{
					return false;
				}
			}

			if (!VisitRegion(branch.Then))
			{
				return false;
			}

			if (branch.PatternBinding is { } introduced)
			{
				visible.Remove(introduced);
			}

			if (branch.Else is null)
			{
				return true;
			}

			return VisitRegion(branch.Else);
		}

		// <summary>
		// Visits a switch subject, registers its exit target, and scopes each arm
		// binding while visiting its region body.
		// </summary>
		bool VisitSwitch(HirSwitch dispatch)
		{
			if (!Visit(dispatch.Subject))
			{
				return false;
			}

			if (!targets.TryAdd(dispatch.Exit, false))
			{
				return false;
			}

			try
			{
				foreach (var arm in dispatch.Arms)
				{
					if (arm.Binding is { } binding)
					{
						if (!declared.Add(binding))
						{
							return false;
						}

						if (!visible.Add(binding))
						{
							return false;
						}
					}

					if (!VisitRegion(arm.Body))
					{
						return false;
					}

					if (arm.Binding is { } introduced)
					{
						visible.Remove(introduced);
					}
				}

				return true;
			}
			finally
			{
				targets.Remove(dispatch.Exit);
			}
		}

		// <summary>
		// Visits a foreach collection, scopes its iterator and item locals, and
		// visits the loop body region.
		// </summary>
		bool VisitForeach(HirForeach loop)
		{
			if (!Visit(loop.Collection))
			{
				return false;
			}

			if (loop.Iterator is { } iterator)
			{
				if (!declared.Add(iterator))
				{
					return false;
				}
			}

			if (!declared.Add(loop.Item))
			{
				return false;
			}

			if (!visible.Add(loop.Item))
			{
				return false;
			}

			var valid = VisitRegion(loop.Body, true);
			visible.Remove(loop.Item);

			return valid;
		}

		// <summary>
		// Visits a catch value operand and either its fallback or its scoped error
		// handler region.
		// </summary>
		bool VisitCatch(HirCatchValue catcher)
		{
			if (!Visit(catcher.Operand))
			{
				return false;
			}

			if (catcher.Handler is not { } handler)
			{
				return Visit(catcher.Fallback);
			}

			if (catcher.ErrorBinding is not { } binding)
			{
				return false;
			}

			if (!declared.Add(binding))
			{
				return false;
			}

			if (!visible.Add(binding))
			{
				return false;
			}

			var valid = VisitRegion(handler, result: catcher.Fallback);
			visible.Remove(binding);

			return valid;
		}

		// <summary>
		// Visits a discard catch operand and its optional scoped error binding
		// handler region.
		// </summary>
		bool VisitCatchDiscard(HirCatchDiscard catcher)
		{
			if (!Visit(catcher.Operand))
			{
				return false;
			}

			if (catcher.ErrorBinding is not { } binding)
			{
				return VisitRegion(catcher.Handler);
			}

			if (!declared.Add(binding))
			{
				return false;
			}

			if (!visible.Add(binding))
			{
				return false;
			}

			var valid = VisitRegion(catcher.Handler);
			visible.Remove(binding);

			return valid;
		}

		// <summary>
		// Visits a try body, each catch handler with a scoped binding, and the
		// optional finally region.
		// </summary>
		bool VisitTry(HirTry attempt)
		{
			if (!VisitRegion(attempt.Body, isTryBody: true))
			{
				return false;
			}

			foreach (var handler in attempt.Catches)
			{
				if (handler.Binding is { } binding)
				{
					if (!declared.Add(binding))
					{
						return false;
					}

					if (!visible.Add(binding))
					{
						return false;
					}
				}

				if (!VisitRegion(handler.Body))
				{
					return false;
				}

				if (handler.Binding is { } introduced)
				{
					visible.Remove(introduced);
				}
			}

			if (attempt.Finally is null)
			{
				return true;
			}

			return VisitRegion(attempt.Finally);
		}

		// <summary>
		// Visits a block body while tracking nested unsafe capability depth.
		// </summary>
		bool VisitBlock(HirBlock block)
		{
			if (block.IsUnsafe)
			{
				unsafeDepth++;
			}

			try
			{
				return VisitRegion(block.Body, block.IsBreakTarget ? false : null);
			}
			finally
			{
				if (block.IsUnsafe)
				{
					unsafeDepth--;
				}
			}
		}

		// <summary>
		// Visits a defer action with only its captured and owner-transported locals
		// visible, rejecting nested defer action bodies.
		// </summary>
		bool VisitDefer(HirDefer defer)
		{
			if (deferDepth != 0)
			{
				return false;
			}

			if (!defer.Captures.All(visible.Contains))
			{
				return false;
			}

			if (defer.IsTargeted)
			{
				if (!targets.ContainsKey(defer.Scope))
				{
					return false;
				}
			}

			var outer = visible.ToArray();
			visible.Clear();
			var ownerCaptureSources = defer.OwnerCaptures.Select(capture => capture.Source);
			visible.UnionWith(defer.Captures.Except(ownerCaptureSources));
			foreach (var capture in defer.OwnerCaptures)
			{
				if (!declared.Add(capture.Destination))
				{
					return false;
				}

				if (!visible.Add(capture.Destination))
				{
					return false;
				}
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

		// <summary>
		// Visits one operation operand within the current visibility and unsafe
		// capability state, recursing through compound operation structures.
		// </summary>
		bool Visit(HirOperationId id)
		{
			if (deferDepth > 0)
			{
				if (body.GetOperation(id) is HirReturn or HirJump or HirTry)
				{
					return false;
				}
			}

			switch (body.GetOperation(id))
			{
				case HirLocalReference reference:
					return visible.Contains(reference.Local);
				case HirLocalPlace place:
					return visible.Contains(place.Local);
				case HirGlobalPlace global:
					if (!body.GlobalStorage[global.Global].IsForeign)
					{
						return true;
					}

					return unsafeDepth > 0;
				case HirFieldPlace field:
					return Visit(field.Receiver);
				case HirUnionPayloadPlace payload:
					return Visit(payload.Receiver);
				case HirRawUnionFieldPlace rawField:
					if (unsafeDepth <= 0)
					{
						return false;
					}

					return Visit(rawField.Receiver);
				case HirIndexPlace index:
					if (!Visit(index.Receiver))
					{
						return false;
					}

					return Visit(index.Index);
				case HirSliceFromArray view:
					return Visit(view.Array);
				case HirSliceLength length:
					return Visit(length.Slice);
				case HirStringLength length:
					return Visit(length.Value);
				case HirStringClone clone:
					return Visit(clone.Value);
				case HirStringAsCString cString:
					return Visit(cString.Value);
				case HirStringAsUtf8Pointer utf8Pointer:
					return Visit(utf8Pointer.Value);
				case HirStringTryAsCString tryAsCString:
					return Visit(tryAsCString.Value);
				case HirStringByteView byteView:
					return Visit(byteView.Value);
				case HirStringScalarAt scalarAt:
					if (!Visit(scalarAt.Value))
					{
						return false;
					}

					return Visit(scalarAt.Index);
				case HirStringInterpolation interpolation:
					return interpolation.Segments
						.OfType<HirFormatterValue>()
						.All(segment => Visit(segment.Value));
				case HirSliceIndexPlace sliceIndex:
					if (!Visit(sliceIndex.Slice))
					{
						return false;
					}

					return Visit(sliceIndex.Index);
				case HirRawIndexPlace rawIndex:
					if (unsafeDepth <= 0)
					{
						return false;
					}

					if (!Visit(rawIndex.Pointer))
					{
						return false;
					}

					return Visit(rawIndex.Index);
				case HirRawAddress address:
					if (unsafeDepth <= 0)
					{
						return false;
					}

					return Visit(address.Place);
				case HirRawDereferencePlace rawDereference:
					if (unsafeDepth <= 0)
					{
						return false;
					}

					return Visit(rawDereference.Pointer);
				case HirRawNull nil:
					if (unsafeDepth > 0)
					{
						return true;
					}

					return body.StorageShapes.GetValueOrDefault(nil.Type) is HirDelegateShape { NativeAbi: not null };
				case HirRawCast cast:
					return Visit(cast.Operand);
				case HirRawBinary rawBinary:
					if (!Visit(rawBinary.Left))
					{
						return false;
					}

					return Visit(rawBinary.Right);
				case HirLoad load:
					return Visit(load.Place);
				case HirOwnedMove move:
					return Visit(move.Place);
				case HirIsLive query:
					if (!visible.Contains(query.Array))
					{
						return false;
					}

					return Visit(query.Index);
				case HirBorrow borrow:
					return Visit(borrow.Place);
				case HirReferenceQualification qualification:
					return Visit(qualification.Operand);
				case HirDereferencePlace dereference:
					return Visit(dereference.Reference);
				case HirStructValue aggregate:
					return aggregate.Fields.All(field => Visit(field.Value));
				case HirArrayValue array:
					return array.Elements.All(Visit);
				case HirArrayReplication replication:
					return Visit(replication.Element);
				case HirUnary unary:
					return Visit(unary.Operand);
				case HirMutation mutation:
					return Visit(mutation.Place);
				case HirIntegerConversion conversion:
					return Visit(conversion.Operand);
				case HirFloatingConversion conversion:
					return Visit(conversion.Operand);
				case HirBinary binary:
					if (!Visit(binary.Left))
					{
						return false;
					}

					return Visit(binary.Right);
				case HirStringComparison comparison:
					if (!Visit(comparison.Left))
					{
						return false;
					}

					return Visit(comparison.Right);
				case HirStringConcatenation concatenation:
					if (!Visit(concatenation.Left))
					{
						return false;
					}

					return Visit(concatenation.Right);
				case HirStringView view:
					return Visit(view.Storage);
				case HirUserBinary user:
					if (!Visit(user.Left))
					{
						return false;
					}

					return Visit(user.Right);
				case HirUserUnary userUnary:
					return Visit(userUnary.Operand);
				case HirEnumUnary enumUnary:
					if (enumUnary.Kind == EnumUnaryKind.UncheckedIntegerToEnum)
					{
						if (unsafeDepth <= 0)
						{
							return false;
						}
					}

					if (enumUnary.Kind == EnumUnaryKind.CheckedIntegerToEnum)
					{
						if (unsafeDepth != 0)
						{
							return false;
						}
					}

					return Visit(enumUnary.Operand);
				case HirConditional conditional:
					if (!Visit(conditional.Condition))
					{
						return false;
					}

					if (!Visit(conditional.Then))
					{
						return false;
					}

					return Visit(conditional.Else);
				case HirCoalesce coalesce:
					if (!Visit(coalesce.Left))
					{
						return false;
					}

					return Visit(coalesce.Right);
				case HirOptionalChain chain:
					if (!Visit(chain.Receiver))
					{
						return false;
					}

					return chain.Arguments.All(Visit);
				case HirOptionValue optionValue:
					if (optionValue.Payload is not { } optionPayload)
					{
						return true;
					}

					return Visit(optionPayload);
				case HirOptionPayload payload:
					return Visit(payload.Option);
				case HirResultValue resultValue:
					if (resultValue.Payload is not { } resultPayload)
					{
						return true;
					}

					return Visit(resultPayload);
				case HirUnionValue unionValue:
					if (unionValue.Payload is not { } unionPayload)
					{
						return true;
					}

					return Visit(unionPayload);
				case HirRawUnionValue rawValue:
					return Visit(rawValue.Value);
				case HirVariantTest test:
					return Visit(test.Operand);
				case HirCatchValue catcher:
					return VisitCatch(catcher);
				case HirCatchDiscard catcher:
					return VisitCatchDiscard(catcher);
				case HirBoundMethodDelegate method:
					return Visit(method.ReceiverBorrow);
				case HirLambda lambda:
					return lambda.Captures.All(Visit);
				case HirNativeFunctionAddress:
					return unsafeDepth > 0;
				case HirInlineAsm assembly:
					if (unsafeDepth <= 0)
					{
						return false;
					}

					return assembly.Operands.All(VisitAsmOperand);
				case HirCall call:
					{
						var isCallAccessAdmitted = !call.Selection.IsNative;
						if (!isCallAccessAdmitted)
						{
							isCallAccessAdmitted = call.Selection.IsSafeExportCall;
						}

						if (!isCallAccessAdmitted)
						{
							isCallAccessAdmitted = call.Selection.IsSafeNativeImport;
						}

						if (!isCallAccessAdmitted)
						{
							isCallAccessAdmitted = call.Selection.IsSafeStandaloneExtern;
						}

						if (!isCallAccessAdmitted)
						{
							isCallAccessAdmitted = unsafeDepth > 0;
						}

						if (!isCallAccessAdmitted)
						{
							return false;
						}

						if (call.ReceiverPlace is not null)
						{
							if (!Visit(call.ReceiverPlace.Value))
							{
								return false;
							}
						}

						if (call.DelegateValue is not null)
						{
							if (!Visit(call.DelegateValue.Value))
							{
								return false;
							}
						}

						return call.Arguments.All(Visit);
					}
				case HirAssignment assignment:
					if (!Visit(assignment.Value))
					{
						return false;
					}

					return Visit(assignment.Place);
				case HirOwnedReplace replacement:
					if (!Visit(replacement.Place))
					{
						return false;
					}

					return Visit(replacement.Value);
				case HirOwnedExternalStore externalStore:
					if (!Visit(externalStore.Place))
					{
						return false;
					}

					return Visit(externalStore.Value);
				case HirUnionStore store:
					if (!Visit(store.Value))
					{
						return false;
					}

					return Visit(store.Place);
				case HirCompoundAssignment compound:
					if (!Visit(compound.Place))
					{
						return false;
					}

					return Visit(compound.Right);
				case HirTryStep step:
					if (!Visit(step.Call))
					{
						return false;
					}

					if (step.Place is null)
					{
						return true;
					}

					return Visit(step.Place.Value);
				case HirTry attempt:
					return VisitTry(attempt);
				case HirHeapDeclaration allocation:
					return Visit(allocation.Operand);
				case HirDeclaration declaration:
					if (body.StorageShapes.GetValueOrDefault(body.Locals[declaration.Local.Ordinal].Type) is HirRawPointerShape)
					{
						if (unsafeDepth <= 0)
						{
							return false;
						}
					}

					if (declaration.Initializer is null)
					{
						return true;
					}

					return Visit(declaration.Initializer.Value);
				case HirReturn returned:
					if (returned.Value is not { } returnedValue)
					{
						return true;
					}

					if (!returned.TransferredBackings.All(visible.Contains))
					{
						return false;
					}

					return Visit(returnedValue);
				case HirExpressionStatement statement:
					return Visit(statement.Value);
				case HirDiscard discard:
					return Visit(discard.Value);
				case HirConsoleFormat formatting:
					return Visit(formatting.Value);
				case HirFormatterWrite write:
					if (!visible.Contains(write.Receiver))
					{
						return false;
					}

					return write.Segments
						.OfType<HirFormatterValue>()
						.All(segment => Visit(segment.Value));
				case HirBlock block:
					return VisitBlock(block);
				case HirDefer defer:
					return VisitDefer(defer);
				case HirIf branch:
					return VisitIf(branch);
				case HirSwitch dispatch:
					return VisitSwitch(dispatch);
				case HirWhile loop:
					if (!Visit(loop.Condition))
					{
						return false;
					}

					return VisitRegion(loop.Body, true);
				case HirFor loop:
					return VisitFor(loop);
				case HirForeach loop:
					return VisitForeach(loop);
				case HirJump jump:
					if (!targets.TryGetValue(jump.Target, out var isLoop))
					{
						return false;
					}

					if (!jump.IsContinue)
					{
						return true;
					}

					return isLoop;
				default:
					return true;
			}
		}

		// <summary>
		// Checks that an inline assembly operand input is visible or that its
		// output local is visible when no input operand exists.
		// </summary>
		bool VisitAsmOperand(HirAsmOperand operand)
		{
			if (operand.Input is { } input)
			{
				return Visit(input);
			}

			if (operand.Output is not { } output)
			{
				return false;
			}

			return visible.Contains(output);
		}
	}
}
