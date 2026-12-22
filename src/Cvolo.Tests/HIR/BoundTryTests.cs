using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class BoundTryTests : CompilerTestBase
{
	/// <summary>
	/// Binding the original source preserves the complete invocation type,
	/// but success locals and assignments consume the selected Ok payload.
	/// Raw-only Err types are absent from the catch coverage obligation.
	/// </summary>
	[Fact]
	public void TryPlanUsesSelectedOverloadAndOnlyCheckedErrorAlternatives()
	{
		var (_, context) = AnalyzeProject("TryCatch/BoundResultSelection.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		var plan = Assert.IsType<HirTryPlan>(context.GetTryPlan(syntax));

		var selected = Assert.Single(context.DeclaredFunctionSymbols.Values, function =>
			function.Parameters.Count == 2 && function.Parameters[0].Type.Equals(TypeSymbol.Int)
			&& function.Parameters[1].DefaultArgument?.Value == "5" && function.Name.StartsWith("Read", StringComparison.Ordinal));
		var error = context.EnumTypes["SelectedError"];
		var rawError = context.EnumTypes["RawError"];
		Assert.Equal(error.Identity, Assert.Single(plan.ErrorAlternatives));
		Assert.True(plan.HasFinally);
		Assert.Equal(error.Identity, Assert.Single(plan.Catches).Error);
		Assert.Equal(0, plan.Catches[0].VariantOrdinal);
		Assert.Equal(5, plan.Steps.Length);

		Assert.Equal(new[]
		{
			HirResultDisposition.Raw,
			HirResultDisposition.CheckedValue,
			HirResultDisposition.CheckedValue,
			HirResultDisposition.Raw,
			HirResultDisposition.CheckedDiscard
		}, plan.Steps.Select(step => step.Disposition));
		Assert.Equal(Enumerable.Range(0, 5), plan.Steps.Select(step => step.StatementOrdinal));
		foreach (var step in plan.Steps)
		{
			var occurrence = Assert.Single(context.ResolvedCalls.Keys, call => ReferenceEquals(context.GetCallSelection(call), step.Selection));
			Assert.Equal(step.Signature.ReturnType, context.ResolvedCalls[occurrence].ReturnType.Identity);
			Assert.True(step.Selection.IsValid());
		}

		foreach (var step in plan.Steps.Where(step => step.Disposition == HirResultDisposition.Raw))
		{
			Assert.Equal(rawError.Identity, step.Shape.Err.Payload);
			Assert.Equal(step.Shape.Type, step.Destination);
			Assert.Equal(step.Signature.ReturnType, step.Shape.Type);
		}

		foreach (var step in plan.Steps.Skip(1).Take(2))
		{
			Assert.Equal(context.GetSelectedCallableIdentity(selected), step.Signature.Callable);
			Assert.Equal(TypeSymbol.Int.Identity, step.Shape.Ok.Payload);
			Assert.Equal(TypeSymbol.Int.Identity, step.Destination);
			Assert.Equal("5", Assert.Single(step.Defaults).Value);
			Assert.Equal(1, step.WrittenArgumentCount);
			Assert.Equal(selected.ReturnType.Identity, step.Shape.Type);
		}

		var inferred = Assert.Single(context.VariableSymbols, pair => pair.Key.Name == "inferred");
		Assert.Equal(TypeSymbol.Int.Identity, inferred.Value.Type.Identity);
		var next = plan.Steps[4];
		Assert.Equal(TypeSymbol.Bool.Identity, next.Shape.Ok.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.Single(next.Signature.Parameters).Type);
		Assert.Null(next.Destination);

		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		var attempt = Assert.Single(body.Operations.OfType<HirTry>());
		Assert.NotNull(attempt.Finally);
		Assert.Equal(plan.ErrorAlternatives.ToArray(), attempt.ErrorAlternatives.ToArray());
		Assert.Equal(plan.Catches[0], Assert.Single(attempt.Catches).Pattern);
		var steps = attempt.Body.Statements.Select(id => Assert.IsType<HirTryStep>(body.GetOperation(id))).ToArray();
		Assert.Equal(plan.Steps.ToArray(), steps.Select(step => step.Selection).ToArray());
		Assert.NotNull(steps[0].Local);
		Assert.NotNull(steps[1].Local);
		Assert.NotNull(steps[2].Place);
		Assert.NotNull(steps[3].Place);
		Assert.Null(steps[4].Local);
		Assert.Null(steps[4].Place);
		foreach (var step in steps)
		{
			var invocation = Assert.IsType<HirCall>(body.GetOperation(step.Call));
			Assert.Same(step.Selection.Selection, invocation.Selection);
			Assert.Equal(step.Selection.Shape.Type, invocation.Type);
		}

		var invalid = attempt with { ErrorAlternatives = [rawError.Identity] };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(attempt.Id.Ordinal, invalid) }));
		var invalidStep = steps[1] with { Selection = steps[1].Selection with { Disposition = HirResultDisposition.Raw } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalidStep.Id.Ordinal, invalidStep) }));
	}

	[Fact]
	public void NestedTryRegionsKeepCatchBindingsAndFinallySeparate()
	{
		var (_, context) = AnalyzeProject("TryCatch/BoundTryRegions.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "EvaluateTryRegions");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var attempts = body.Operations.OfType<HirTry>().ToArray();
		Assert.Equal(2, attempts.Length);
		var inner = attempts[0];
		var outer = attempts[1];
		Assert.Contains(inner.Id, outer.Body.Statements);
		Assert.NotNull(inner.Finally);
		Assert.NotNull(outer.Finally);
		var innerBinding = Assert.Single(inner.Catches).Binding!.Value;
		var outerBinding = Assert.Single(outer.Catches).Binding!.Value;
		Assert.NotEqual(innerBinding, outerBinding);
		var reference = Assert.Single(body.Operations.OfType<HirLocalReference>(), value => value.Local == innerBinding);
		var invalid = reference with { Local = outerBinding };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(reference.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedTryRegionsPreserveNativeExecution(string optimization)
	{
		const string file = "TryCatch/BoundTryRegions.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundTryRegions", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Existing type coverage and ambiguity diagnostics reject semantic plans
	/// rather than publishing a guessed error type.
	/// </summary>
	[Theory]
	[InlineData("UncoveredErrorType", "CVL1057")]
	[InlineData("BoundResultAmbiguityFail", "CVL1303")]
	public void InvalidTryDoesNotPublishPlan(string name, string diagnostic)
	{
		var (_, context) = AnalyzeProject($"TryCatch/{name}.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, finding => finding.Id == diagnostic);
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		Assert.Null(context.GetTryPlan(syntax));
	}
	[Fact]
	public void RawResultAndCatchBodiesRetainFullOperandAndLazyRecovery()
	{
		const string file = "TryCatch/BoundResultBody.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var producer = GetBody("ProduceBoundResult");
		var shape = Assert.Single(producer.StorageShapes.Values.OfType<HirResultShape>());
		var variants = producer.Operations.OfType<HirResultValue>().ToArray();
		Assert.Equal(2, variants.Length);
		var err = Assert.Single(variants, value => value.VariantOrdinal == shape.Err.Ordinal);
		var error = Assert.IsType<HirEnumValue>(producer.GetOperation(err.Payload!.Value));
		var errorShape = Assert.IsType<HirEnumShape>(producer.StorageShapes[error.Type]);
		Assert.Equal(3L, errorShape.Values[error.VariantOrdinal]);
		var ok = Assert.Single(variants, value => value.VariantOrdinal == shape.Ok.Ordinal);
		Assert.Equal(TypeSymbol.Int.Identity, producer.GetOperation(ok.Payload!.Value) is HirValue payload ? payload.Type : null);

		var raw = GetBody("ForwardBoundResult");
		var rawCall = Assert.Single(raw.Operations.OfType<HirCall>());
		Assert.Equal(shape.Type, rawCall.Type);
		Assert.Empty(raw.Operations.OfType<HirCatchValue>());

		var checkedBody = GetBody("RecoverBoundResult");
		var catcher = Assert.Single(checkedBody.Operations.OfType<HirCatchValue>());
		var selected = Assert.IsType<HirCall>(checkedBody.GetOperation(catcher.Operand));
		Assert.Equal(shape.Type, selected.Type);
		Assert.Equal(TypeSymbol.Int.Identity, catcher.Type);
		Assert.Equal("5", Assert.IsType<HirDefault>(checkedBody.GetOperation(selected.Arguments[1])).Value.Value);
		Assert.IsType<HirCall>(checkedBody.GetOperation(catcher.Fallback));

		var wrong = catcher with { Type = shape.Type };
		Assert.False(HirVerifier.IsValid(checkedBody with { Operations = checkedBody.Operations.SetItem(wrong.Id.Ordinal, wrong) }));
		var wrongVariant = err with { VariantOrdinal = shape.Ok.Ordinal };
		Assert.False(HirVerifier.IsValid(producer with { Operations = producer.Operations.SetItem(wrongVariant.Id.Ordinal, wrongVariant) }));

		HirBody GetBody(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void RawResultAndCatchPreserveNativeExecution(string optimization)
	{
		const string file = "TryCatch/BoundResultBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultBody", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A catch expression binds the original operand once, retaining the
	/// selected overload, its omitted default and its actual Result identity.
	/// </summary>
	[Fact]
	public void CatchExpressionPublishesSelectedOperandShape()
	{
		var (_, context) = AnalyzeProject("TryCatch/BoundCatchExpression.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var declaration = Assert.Single(main.Body!.Statements.OfType<VariableDeclarationSyntax>(), local => local.Name == "value");
		var catcher = Assert.IsType<CatchExpressionSyntax>(declaration.Initializer);
		var call = Assert.IsType<CallExpressionSyntax>(catcher.Operand);
		var plan = Assert.IsType<HirCatchExpressionPlan>(context.GetCatchExpressionPlan(catcher));
		Assert.Same(context.GetCallSelection(call), plan.Selection);
		Assert.Equal(context.EnumTypes["Failure"].Identity, plan.Shape.Err.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Shape.Ok.Payload);
		Assert.Equal(HirCatchSeam.Declaration, plan.Seam);
		Assert.Equal("5", Assert.Single(plan.Selection!.Arguments.Where(argument => argument.Default is not null)).Default!.Value);
		Assert.Single(call.Arguments);
		Assert.Equal(2, context.GetEffectiveCallArguments(call).Count);

		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		var catches = body.Operations.OfType<HirCatchValue>().ToArray();
		Assert.Equal(2, catches.Length);
		Assert.All(catches, value =>
		{
			Assert.Equal(TypeSymbol.Int.Identity, value.Type);
			Assert.IsType<HirCall>(body.GetOperation(value.Operand));
			Assert.IsType<HirCall>(body.GetOperation(value.Fallback));
		});
		Assert.Contains(body.Operations.OfType<HirDeclaration>(), local => local.Initializer == catches[0].Id);
		Assert.Contains(body.Operations.OfType<HirAssignment>(), store => store.Value == catches[1].Id);
		var discarded = Assert.Single(body.Operations.OfType<HirCatchDiscard>());
		Assert.Null(discarded.ErrorBinding);
		Assert.IsType<HirCall>(body.GetOperation(discarded.Operand));
		var handler = Assert.IsType<HirExpressionStatement>(body.GetOperation(Assert.Single(discarded.Handler.Statements)));
		Assert.IsType<HirCall>(body.GetOperation(handler.Value));
	}

	[Fact]
	public void TryPlanPrefersBetterConversionOverFewerDefaults()
	{
		var (_, context) = AnalyzeProject("TryCatch/TryCatchPrefersBetterConversionOverFewerDefaults.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		var plan = Assert.IsType<HirTryPlan>(context.GetTryPlan(syntax));
		var step = Assert.Single(plan.Steps);
		Assert.Equal(context.EnumTypes["FirstError"].Identity, Assert.Single(plan.ErrorAlternatives));
		Assert.Equal(context.EnumTypes["FirstError"].Identity, step.Shape.Err.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, step.Shape.Ok.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, step.Destination);
		Assert.Equal(1, step.WrittenArgumentCount);
		Assert.Equal("5", Assert.Single(step.Defaults).Value);

		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		var attempt = Assert.Single(body.Operations.OfType<HirTry>());
		Assert.Equal(plan.ErrorAlternatives, attempt.ErrorAlternatives);
		var selectedStep = Assert.Single(body.Operations.OfType<HirTryStep>());
		Assert.Same(step.Selection, selectedStep.Selection.Selection);
		var dump = HirDump.Write(context.GetHirBodyResult(main));
		Assert.Equal(dump, HirDump.Write(context.GetHirBodyResult(main)));
		Assert.Contains("HirTry", dump, StringComparison.Ordinal);
	}

	[Fact]
	public void GenericAndExtensionErrorPlansUseActualResolvedTypes()
	{
		var (_, context) = AnalyzeProject("TryCatch/TryCatchUsesResolvedGenericErrorType.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var tries = main.Body!.Statements.OfType<TryStatementSyntax>().ToArray();
		Assert.Equal(3, tries.Length);
		var plans = tries.Select(attempt => Assert.IsType<HirTryPlan>(context.GetTryPlan(attempt))).ToArray();
		Assert.Equal(context.EnumTypes["GenericFailure"].Identity, Assert.Single(plans[0].ErrorAlternatives));
		Assert.Equal(context.EnumTypes["OtherFailure"].Identity, Assert.Single(plans[1].ErrorAlternatives));
		Assert.Equal(context.EnumTypes["GenericFailure"].Identity, Assert.Single(plans[2].ErrorAlternatives));
		Assert.All(plans, plan =>
		{
			var step = Assert.Single(plan.Steps);
			Assert.Equal(step.Selection.Signature.ReturnType, step.Shape.Type);
			Assert.Equal(step.Shape.Err.Payload, Assert.Single(plan.ErrorAlternatives));
		});

		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(3, body.Operations.OfType<HirTry>().Count());
		Assert.Equal(3, body.Operations.OfType<HirTryStep>().Count());
		var dump = HirDump.Write(context.GetHirBodyResult(main));
		Assert.Equal(dump, HirDump.Write(context.GetHirBodyResult(main)));
		Assert.Contains("HirTry", dump, StringComparison.Ordinal);
	}

	[Fact]
	public void SequentialGenericStepConsumesActualEarlierSuccessType()
	{
		var (_, context) = AnalyzeProject("TryCatch/TryCatchSequentialGenericStep.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		var plan = Assert.IsType<HirTryPlan>(context.GetTryPlan(syntax));
		Assert.Equal(2, plan.Steps.Length);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Steps[0].Shape.Ok.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Steps[0].Destination);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Steps[1].Shape.Ok.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Steps[1].Destination);
		Assert.Equal(plan.Steps[0].Shape.Ok.Payload, Assert.Single(plan.Steps[1].Selection.Arguments).ParameterType);
		var first = Assert.Single(context.VariableSymbols, pair => pair.Key.Name == "first");
		Assert.Equal(plan.Steps[0].Shape.Ok.Payload, first.Value.Type.Identity);
		var value = Assert.Single(context.VariableSymbols, pair => pair.Key.Name == "value");
		Assert.Equal(plan.Steps[1].Shape.Ok.Payload, value.Value.Type.Identity);

		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Single(body.Operations.OfType<HirTry>());
		Assert.Equal(2, body.Operations.OfType<HirTryStep>().Count());
		Assert.Contains("Step", HirDump.Write(context.GetHirBodyResult(main)), StringComparison.Ordinal);
	}

	[Fact]
	public void RawErrRetainedAndCheckedErrDispatchedFromSameCallable()
	{
		var (_, context) = AnalyzeProject("TryCatch/TryCatchRawAndCheckedSameCallable.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		var plan = Assert.IsType<HirTryPlan>(context.GetTryPlan(syntax));
		var step = Assert.Single(plan.Steps);
		Assert.Equal(HirResultDisposition.CheckedValue, step.Disposition);
		Assert.Equal(context.EnumTypes["PairError"].Identity, step.Shape.Err.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, step.Shape.Ok.Payload);
		Assert.Equal(TypeSymbol.Int.Identity, step.Destination);
		Assert.Equal(step.Signature.ReturnType, step.Shape.Type);

		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Single(body.Operations.OfType<HirTry>());
		Assert.Single(body.Operations.OfType<HirTryStep>());
		var dump = HirDump.Write(context.GetHirBodyResult(main));
		Assert.Equal(dump, HirDump.Write(context.GetHirBodyResult(main)));
		Assert.Contains("HirTry", dump, StringComparison.Ordinal);
	}
}
