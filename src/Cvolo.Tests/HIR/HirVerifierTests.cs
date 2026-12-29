using Cvolo.Analysis;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Negative invariant injection for every executable HIR family and selected
/// seam. Verifier failures remain diagnostics at the frozen-body boundary and
/// never produce executable cascades or backend input.
/// </summary>
public sealed class HirVerifierTests : CompilerTestBase
{
	/// <summary>
	/// Every registered operation declares an exact MIR construction rule,
	/// structural verifier and required analysis obligation. Missing or
	/// mismatched registration metadata is rejected by the closed catalog.
	/// </summary>
	[Fact]
	public void CatalogRegistersMirVerifierAndAnalysisRulesForEveryOperation()
	{
		var descriptors = HirOperationCatalog.All();
		Assert.NotEmpty(descriptors);
		Assert.Equal(descriptors.Length, descriptors.Select(descriptor => descriptor.OperationType).Distinct().Count());
		foreach (var descriptor in descriptors)
		{
			var name = descriptor.OperationType.Name;
			Assert.True(HirOperationCatalog.IsWellFormed(descriptor), name);
			Assert.Equal($"mir.construct.{name}", descriptor.MirConstructionRule);
			Assert.Equal($"analysis.hir.{name}", descriptor.RequiredAnalysisObligation);
			Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { MirConstructionRule = "" }), name);
			Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { MirConstructionRule = "mir.construct.Unknown" }), name);
			Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { RequiredAnalysisObligation = " " }), name);
			Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { RequiredAnalysisObligation = "analysis.hir.Unknown" }), name);
			Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { LoweringHandler = "mir.lower.Unknown" }), name);
			Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { StructuralVerifier = "hir.verify.Unknown" }), name);
		}

		Assert.False(HirOperationCatalog.TryGetDescriptor(typeof(string), out _));
	}

	/// <summary>
	/// A stale or missing overload-query revision fails with a deterministic
	/// compiler-invariant diagnostic naming the operation, body and origin.
	/// </summary>
	[Fact]
	public void VerifierReportsDeterministicInvariantDiagnosticForStaleQueryRevision()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var body = GetBody(context, "Calculate");
		Assert.True(HirVerifier.TryValidate(body, inferBackingTransfers: false, out var baseline));
		Assert.Null(baseline);

		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var staleSelection = call.Selection with { QueryRevision = null };
		var staleBody = ReplaceOperation(body, call with { Selection = staleSelection });
		Assert.False(HirVerifier.TryValidate(staleBody, inferBackingTransfers: false, out var staleFailure));
		AssertFailure(staleFailure, typeof(HirCall).Name, call.Id, call.Origin, staleBody);
		Assert.False(HirVerifier.TryValidate(staleBody, inferBackingTransfers: false, out var repeatedFailure));
		Assert.Equal(staleFailure!.ToString(), repeatedFailure!.ToString());

		var foreignSelection = call.Selection with { QueryRevision = new HirSnapshotRevision(new object()) };
		var foreignBody = ReplaceOperation(body, call with { Selection = foreignSelection });
		Assert.False(HirVerifier.TryValidate(foreignBody, inferBackingTransfers: false, out var foreignFailure));
		AssertFailure(foreignFailure, typeof(HirCall).Name, call.Id, call.Origin, foreignBody);
	}

	/// <summary>
	/// Try-result steps and optional delegate chains share the same query
	/// revision boundary as direct calls.
	/// </summary>
	[Fact]
	public void VerifierRejectsStaleQueryRevisionAtTryAndOptionalDelegateSeams()
	{
		var (_, tryContext) = AnalyzeProject("TryCatch/BoundResultSelection.cvl");
		var tryBody = GetBody(tryContext, "main");
		var step = tryBody.Operations.OfType<HirTryStep>().First(candidate =>
		{
			var selection = candidate.Selection.Selection;
			return selection.QueryRevision is not null;
		});
		var staleStepSelection = step.Selection with
		{
			Selection = step.Selection.Selection with { QueryRevision = null }
		};
		var staleStepBody = ReplaceOperation(tryBody, step with { Selection = staleStepSelection });
		Assert.False(HirVerifier.TryValidate(staleStepBody, inferBackingTransfers: false, out var tryFailure));
		AssertFailure(tryFailure, typeof(HirTryStep).Name, step.Id, step.Origin, staleStepBody);

		var (_, chainContext) = AnalyzeProject("OptionalChaining/BoundDelegateChain/BoundDelegateChain.cvl");
		var chainBody = GetBody(chainContext, "ReadOptionalHandler");
		var chain = Assert.Single(chainBody.Operations.OfType<HirOptionalChain>(), operation => operation.Member is HirOptionalDelegate);
		var delegateMember = Assert.IsType<HirOptionalDelegate>(chain.Member);
		var staleDelegate = delegateMember with { Selection = delegateMember.Selection with { QueryRevision = null } };
		var staleChainBody = ReplaceOperation(chainBody, chain with { Member = staleDelegate });
		Assert.False(HirVerifier.TryValidate(staleChainBody, inferBackingTransfers: false, out var chainFailure));
		AssertFailure(chainFailure, typeof(HirOptionalChain).Name, chain.Id, chain.Origin, staleChainBody);
	}

	/// <summary>
	/// Missing child operands, incomplete statement regions and broken call
	/// schedules are rejected before any operation can be lowered.
	/// </summary>
	[Fact]
	public void VerifierRejectsMissingChildOperandsAndBrokenSchedules()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var body = GetBody(context, "Calculate");
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var missingArgumentCall = call with { Arguments = call.Arguments.RemoveAt(call.Arguments.Length - 1) };
		var missingArgumentBody = ReplaceOperation(body, missingArgumentCall);
		Assert.False(HirVerifier.TryValidate(missingArgumentBody, inferBackingTransfers: false, out var argumentFailure));
		AssertFailure(argumentFailure, typeof(HirCall).Name, call.Id, call.Origin, missingArgumentBody);

		var returned = Assert.Single(body.Operations.OfType<HirReturn>(), operation => operation.Value is not null);
		var missingValue = returned with { Value = new HirOperationId(body.Revision, body.Operations.Length + 5) };
		var missingValueBody = ReplaceOperation(body, missingValue);
		Assert.False(HirVerifier.TryValidate(missingValueBody, inferBackingTransfers: false, out var returnFailure));
		AssertFailure(returnFailure, typeof(HirReturn).Name, returned.Id, returned.Origin, missingValueBody);

		Assert.True(body.Root.Statements.Length > 1);
		var truncatedSchedule = body with
		{
			Root = body.Root with { Statements = body.Root.Statements.RemoveAt(body.Root.Statements.Length - 1) }
		};
		Assert.False(HirVerifier.TryValidate(truncatedSchedule, inferBackingTransfers: false, out var scheduleFailure));
		Assert.NotNull(scheduleFailure);
		Assert.Contains(body.Signature.Callable.ToString()!, scheduleFailure!.ToString(), StringComparison.Ordinal);
	}

	/// <summary>
	/// Result construction and dispatch reject wrong Ok/Err variants, missing
	/// payloads and overlapping physical/logical ordinals at every seam.
	/// </summary>
	[Fact]
	public void VerifierRejectsWrongResultVariantOrderAndPayloadAtTrysteps()
	{
		var (_, context) = AnalyzeProject("TryCatch/BoundResultBody.cvl");
		var producer = GetBody(context, "ProduceBoundResult");
		var shape = Assert.Single(producer.StorageShapes.Values.OfType<HirResultShape>());
		var err = Assert.Single(producer.Operations.OfType<HirResultValue>(), value => value.VariantOrdinal == shape.Err.Ordinal);
		var ok = Assert.Single(producer.Operations.OfType<HirResultValue>(), value => value.VariantOrdinal == shape.Ok.Ordinal);

		var swappedVariant = ReplaceOperation(producer, err with { VariantOrdinal = shape.Ok.Ordinal });
		Assert.False(HirVerifier.TryValidate(swappedVariant, inferBackingTransfers: false, out var variantFailure));
		AssertFailure(variantFailure, typeof(HirResultValue).Name, err.Id, err.Origin, swappedVariant);

		var unknownVariant = ReplaceOperation(producer, err with { VariantOrdinal = 99 });
		Assert.False(HirVerifier.TryValidate(unknownVariant, inferBackingTransfers: false, out _));

		var missingPayload = ReplaceOperation(producer, err with { Payload = null });
		Assert.False(HirVerifier.TryValidate(missingPayload, inferBackingTransfers: false, out _));

		var overlappingShape = shape with
		{
			Ok = shape.Ok with { Ordinal = shape.Err.Ordinal },
			Err = shape.Err
		};
		var invalidStorage = producer with
		{
			StorageShapes = producer.StorageShapes.SetItem(shape.Type, overlappingShape)
		};
		Assert.False(HirVerifier.TryValidate(invalidStorage, inferBackingTransfers: false, out _));
		Assert.True(HirVerifier.TryValidate(producer, inferBackingTransfers: false, out _));
	}

	/// <summary>
	/// Lambda wrappers verify nominal delegate context, capture action and
	/// owner scope, including rejection of foreign capture identities.
	/// </summary>
	[Fact]
	public void VerifierRejectsWrongClosureDelegateCaptureActionAndOwnerScope()
	{
		var (_, context) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		var (_, foreignContext) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		var body = GetBody(context, "Borrowed");
		var foreignBody = GetBody(foreignContext, "Borrowed");
		var lambda = Assert.Single(body.Operations.OfType<HirLambda>());
		Assert.True(HirVerifier.IsValid(lambda.Implementation));

		var wrongDelegate = ReplaceOperation(body, lambda with { Type = lambda.Implementation.Signature.ReturnType });
		Assert.False(HirVerifier.TryValidate(wrongDelegate, inferBackingTransfers: false, out var delegateFailure));
		AssertFailure(delegateFailure, typeof(HirLambda).Name, lambda.Id, lambda.Origin, wrongDelegate);

		var slot = lambda.Implementation.CaptureSlots[0];
		var wrongSlotMode = lambda.Implementation with
		{
			CaptureSlots = lambda.Implementation.CaptureSlots.SetItem(0, slot with { Mode = LambdaCaptureMode.Move })
		};
		var wrongModeBody = ReplaceOperation(body, lambda with { Implementation = wrongSlotMode });
		Assert.False(HirVerifier.TryValidate(wrongModeBody, inferBackingTransfers: false, out var modeFailure));
		AssertFailure(modeFailure, typeof(HirLambda).Name, lambda.Id, lambda.Origin, wrongModeBody);

		var foreignCapture = lambda with { Captures = lambda.Captures.SetItem(0, new HirOperationId(foreignBody.Revision, 0)) };
		var foreignCaptureBody = ReplaceOperation(body, foreignCapture);
		Assert.False(HirVerifier.TryValidate(foreignCaptureBody, inferBackingTransfers: false, out var foreignFailure));
		AssertFailure(foreignFailure, typeof(HirLambda).Name, lambda.Id, lambda.Origin, foreignCaptureBody);

		var foreignSlot = slot with { Local = new HirLocalId(foreignBody.Revision, 0) };
		var foreignSlotBody = ReplaceOperation(body, lambda with
		{
			Implementation = lambda.Implementation with
			{
				CaptureSlots = lambda.Implementation.CaptureSlots.SetItem(0, foreignSlot)
			}
		});
		Assert.False(HirVerifier.TryValidate(foreignSlotBody, inferBackingTransfers: false, out _));
	}

	/// <summary>
	/// Console formatting and intrinsic calls reject unknown selections,
	/// wrong conformance kind, invalid formatter storage and mismatched
	/// selected declarations.
	/// </summary>
	[Fact]
	public void VerifierRejectsWrongFormatterAndIntrinsicSelections()
	{
		var (_, formatContext) = AnalyzeProject("FormattingContracts/BoundMemberFormatting.cvl");
		var formatBody = GetBody(formatContext, "main");
		var formats = formatBody.Operations.OfType<HirConsoleFormat>().ToArray();
		Assert.Equal(2, formats.Length);
		var conversionPlan = Assert.IsType<HirMemberFormatting>(formats[0].Selection);
		var formattingPlan = Assert.IsType<HirMemberFormatting>(formats[1].Selection);

		var unknownKind = ReplaceOperation(formatBody, formats[0] with
		{
			Selection = conversionPlan with { Kind = (FormattingOperationKind)999 }
		});
		Assert.False(HirVerifier.TryValidate(unknownKind, inferBackingTransfers: false, out var kindFailure));
		AssertFailure(kindFailure, typeof(HirConsoleFormat).Name, formats[0].Id, formats[0].Origin, unknownKind);

		var wrongFormatter = ReplaceOperation(formatBody, formats[1] with
		{
			Selection = formattingPlan with { Formatter = TypeSymbol.Int.Identity }
		});
		Assert.False(HirVerifier.TryValidate(wrongFormatter, inferBackingTransfers: false, out _));

		var (_, intrinsicContext) = AnalyzeProject("CompileTimeOps/BoundIntrinsicCalls.cvl");
		var intrinsicBody = GetBody(intrinsicContext, "Calculate");
		var intrinsicCall = intrinsicBody.Operations.OfType<HirCall>().First(call => call.Selection.Intrinsic is not null);
		var intrinsic = Assert.IsType<HirIntrinsicSelection>(intrinsicCall.Selection.Intrinsic);

		var unknownOperation = ReplaceOperation(intrinsicBody, intrinsicCall with
		{
			Selection = intrinsicCall.Selection with { Intrinsic = intrinsic with { Operation = "unknown" } }
		});
		Assert.False(HirVerifier.TryValidate(unknownOperation, inferBackingTransfers: false, out var operationFailure));
		AssertFailure(operationFailure, typeof(HirCall).Name, intrinsicCall.Id, intrinsicCall.Origin, unknownOperation);

		var wrongDeclaration = ReplaceOperation(intrinsicBody, intrinsicCall with
		{
			Selection = intrinsicCall.Selection with { Intrinsic = intrinsic with { Callable = TypeSymbol.Bool.Identity } }
		});
		Assert.False(HirVerifier.TryValidate(wrongDeclaration, inferBackingTransfers: false, out _));
	}

	/// <summary>
	/// Safety category metadata, forwarding wrappers and native export
	/// boundaries share frozen verification; missing or mismatched metadata
	/// never reaches lowering.
	/// </summary>
	[Fact]
	public void VerifierRejectsMissingSafetyMetadataAndUnsupportedWrappers()
	{
		var (_, scalarContext) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var scalarBody = GetBody(scalarContext, "Calculate");
		var call = Assert.Single(scalarBody.Operations.OfType<HirCall>());
		var missingSafety = ReplaceOperation(scalarBody, call with { SafetyContext = HirSafetyContext.Unset });
		Assert.False(HirVerifier.TryValidate(missingSafety, inferBackingTransfers: false, out var safetyFailure));
		AssertFailure(safetyFailure, typeof(HirCall).Name, call.Id, call.Origin, missingSafety);

		var (_, delegateContext) = AnalyzeProject("Delegates/BoundDelegateCalls.cvl");
		var delegateBody = GetBody(delegateContext, "Calculate");
		var creation = Assert.Single(delegateBody.Operations.OfType<HirFunctionDelegate>());
		Assert.True(HirVerifier.IsValid(creation.Thunk));
		var invalidThunk = creation.Thunk with { SourceMap = [] };
		var invalidWrapper = ReplaceOperation(delegateBody, creation with { Thunk = invalidThunk });
		Assert.False(HirVerifier.TryValidate(invalidWrapper, inferBackingTransfers: false, out var wrapperFailure));
		AssertFailure(wrapperFailure, typeof(HirFunctionDelegate).Name, creation.Id, creation.Origin, invalidWrapper);

		var (_, exportContext) = AnalyzeProject("ExposeExtern/ExposeLinkage.cvl");
		var exportBody = GetBody(exportContext, "RenderTick");
		var export = Assert.IsType<HirNativeExport>(exportBody.NativeExport);
		var invalidExport = exportBody with { NativeExport = export with { LinkageName = "" } };
		Assert.False(HirVerifier.TryValidate(invalidExport, inferBackingTransfers: false, out var exportFailure));
		Assert.NotNull(exportFailure);
		Assert.Contains(exportBody.Signature.Callable.ToString()!, exportFailure!.ToString(), StringComparison.Ordinal);
	}

	private static HirBody GetBody(BindingContext context, string function)
	{
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body), function);
		return body;
	}

	private static HirBody ReplaceOperation(HirBody body, HirOperation operation)
	{
		return body with { Operations = body.Operations.SetItem(operation.Id.Ordinal, operation) };
	}

	private static void AssertFailure(HirVerifier.HirVerifierFailure? failure, string operationType, HirOperationId id,
		HirOrigin origin, HirBody body)
	{
		Assert.NotNull(failure);
		var diagnostic = failure!.ToString();
		Assert.Contains("HIR verification failed", diagnostic, StringComparison.Ordinal);
		Assert.Contains($"operation='{operationType}'", diagnostic, StringComparison.Ordinal);
		Assert.Contains($"id='{id}'", diagnostic, StringComparison.Ordinal);
		Assert.Contains($"origin='{origin}'", diagnostic, StringComparison.Ordinal);
		Assert.Contains($"body='{body.Signature.Callable}'", diagnostic, StringComparison.Ordinal);
	}
}
