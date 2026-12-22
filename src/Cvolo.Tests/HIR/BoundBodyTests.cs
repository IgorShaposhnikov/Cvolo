using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class BoundBodyTests : CompilerTestBase
{
	private const string File = "DefaultFunctionParameters/ScalarBoundBody.cvl";

	private static bool ContainsGeneratedOrigin(HirOrigin? origin, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return origin switch
		{
			HirGeneratedOrigin generated => generated.Purpose == purpose && generated.Role == role
				|| ContainsGeneratedOrigin(generated.TriggerOrigin, purpose, role),
			HirInstantiatedOrigin instantiated => ContainsGeneratedOrigin(instantiated.Definition, purpose, role)
				|| ContainsGeneratedOrigin(instantiated.DemandOrigin, purpose, role),
			_ => false
		};
	}

	/// <summary>
	/// A returned aggregate reference retains the exact parameter identity
	/// on each branch rather than copying the selected aggregate.
	/// </summary>
	[Fact]
	public void AggregateReferenceReturnRetainsParameterProvenance()
	{
		var (_, context) = AnalyzeProject("Provenance/ReassignedRefParamReturn.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "ChooseMax");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var reference = Assert.IsType<HirReferenceShape>(body.StorageShapes[body.Signature.ReturnType]);
		Assert.False(reference.IsMutable);
		var referent = Assert.IsType<HirStructShape>(body.StorageShapes[reference.Referent]);
		Assert.Equal(new[] { "X", "Y" }, referent.Fields.Select(field => field.Name));
		var returns = body.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(2, returns.Length);

		var selected = returns.Select(ret => Assert.IsType<HirLocalReference>(body.GetOperation(ret.Value!.Value))).ToArray();
		Assert.Equal(new[] { body.Locals[0].Id, body.Locals[1].Id }, selected.Select(value => value.Local));
		Assert.All(selected, value => Assert.Equal(reference.Type, value.Type));

		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(caller));
		var call = Assert.Single(caller.Operations.OfType<HirCall>());
		Assert.Equal(body.Signature.Callable, call.Signature.Callable);
		Assert.Equal(body.Signature.ReturnType, call.Type);
		Assert.Equal(2, call.Arguments.Length);
		Assert.All(call.Arguments, argument => Assert.IsType<HirBorrow>(caller.GetOperation(argument)));
		var discard = Assert.Single(caller.Operations.OfType<HirExpressionStatement>());
		Assert.Equal(call.Id, discard.Value);

		var changed = call with { Type = reference.Referent };
		Assert.False(HirVerifier.IsValid(caller with { Operations = caller.Operations.SetItem(call.Id.Ordinal, changed) }));
	}

	/// <summary>
	/// Nested non-owning aggregates retain their complete referent shape
	/// across a reference-returning call without materializing a copy.
	/// </summary>
	[Fact]
	public void NestedAggregateReferenceReturnPreservesReferent()
	{
		var (_, context) = AnalyzeProject("Provenance/BoundNestedReferenceReturn.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "SelectNested");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var reference = Assert.IsType<HirReferenceShape>(body.StorageShapes[body.Signature.ReturnType]);
		var outer = Assert.IsType<HirStructShape>(body.StorageShapes[reference.Referent]);
		var inner = Assert.IsType<HirStructShape>(body.StorageShapes[Assert.Single(outer.Fields).Type]);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.Single(inner.Fields).Type);
		var returned = Assert.Single(body.Operations.OfType<HirReturn>());
		Assert.Equal(body.Locals[0].Id, Assert.IsType<HirLocalReference>(body.GetOperation(returned.Value!.Value)).Local);

		var callerDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "DiscardNested");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(callerDeclaration));
		Assert.True(HirVerifier.IsValid(caller));
		var call = Assert.Single(caller.Operations.OfType<HirCall>());
		Assert.Equal(reference.Type, call.Type);
		Assert.Equal(call.Id, Assert.Single(caller.Operations.OfType<HirExpressionStatement>()).Value);
	}

	/// <summary>
	/// Reference-valued initializers retain the selected call or existing
	/// reference slot instead of constructing an unrelated borrow.
	/// </summary>
	[Fact]
	public void ReferenceLocalInitializersRetainSelectedValues()
	{
		var (_, context) = AnalyzeProject("Provenance/BoundNestedReferenceReturn.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "ReadNested");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var locals = body.Operations.OfType<HirDeclaration>().ToArray();
		Assert.Equal(2, locals.Length);
		var call = Assert.IsType<HirCall>(body.GetOperation(locals[0].Initializer!.Value));
		var alias = Assert.IsType<HirLocalReference>(body.GetOperation(locals[1].Initializer!.Value));
		Assert.Equal(locals[0].Local, alias.Local);
		Assert.Equal(call.Type, alias.Type);
		Assert.IsType<HirReferenceShape>(body.StorageShapes[alias.Type]);
	}

	/// <summary>
	/// A reference-slot update and a referent store must remain distinct
	/// even when both source operations use assignment syntax.
	/// </summary>
	[Fact]
	public void ReferenceAssignmentsDistinguishRebindAndReferentStore()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundReferenceAssignments.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "UpdateReference");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var assignments = body.Operations.OfType<HirAssignment>().ToArray();
		Assert.Equal(2, assignments.Length);

		var rebind = Assert.Single(assignments, assignment => assignment.RebindsReference);
		var slot = Assert.IsType<HirLocalPlace>(body.GetOperation(rebind.Place));
		Assert.IsType<HirReferenceShape>(body.StorageShapes[slot.Type]);
		Assert.IsType<HirBorrow>(body.GetOperation(rebind.Value));

		var store = Assert.Single(assignments, assignment => !assignment.RebindsReference);
		var destination = Assert.IsType<HirDereferencePlace>(body.GetOperation(store.Place));
		Assert.IsType<HirStructShape>(body.StorageShapes[destination.Type]);

		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(rebind.Id.Ordinal, rebind with { RebindsReference = false }) }));
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(store.Id.Ordinal, store with { RebindsReference = true }) }));
	}

	/// <summary>
	/// A generated constructor retains its concrete owner and selected
	/// destination capability rather than the open template's type.
	/// </summary>
	[Fact]
	public void GeneratedConstructorRetainsConcreteOwner()
	{
		var (_, context) = AnalyzeProject("Generics/GenericConstructor.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.MonomorphizedExtensionDecls.OfType<ConstructorDeclarationSyntax>());
		var symbol = context.GetGeneratedFunctionSymbol(declaration);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.True(ContainsGeneratedOrigin(body.Root.Origin,
			HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody));
		Assert.Equal(declaration.Span, body.SourceExtent!.Span);
		Assert.Equal(context.GetSelectedCallableIdentity(symbol), body.Signature.Callable);
		Assert.Equal(symbol.ReturnType.Identity, body.ConstructorOwner);
		var owner = Assert.IsType<HirStructShape>(body.StorageShapes[body.ConstructorOwner!]);
		Assert.All(owner.Fields, field => Assert.Equal(TypeSymbol.Int.Identity, field.Type));
		Assert.Equal(TypeSymbol.Void.Identity, body.Signature.ReturnType);
		Assert.Equal(2, body.Operations.OfType<HirAssignment>().Count());
	}

	/// <summary>
	/// A generated destructor uses the registered lifecycle identity and
	/// its concrete resource receiver, not an ordinary method contract.
	/// </summary>
	[Fact]
	public void GeneratedDestructorRetainsLifecycleOwner()
	{
		var (_, context) = AnalyzeProject("Generics/BoundGeneratedDestructor.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var generated = Assert.Single(context.MonomorphizedExtensionDecls.OfType<FunctionDeclarationSyntax>(), declaration =>
			context.Destructors.Values.Any(symbol => ReferenceEquals(symbol, context.GetGeneratedFunctionSymbol(declaration))));
		var callable = context.GetGeneratedFunctionSymbol(generated);
		var body = Assert.IsType<HirBody>(context.GetHirBody(generated));
		Assert.True(HirVerifier.IsValid(body));
		Assert.True(ContainsGeneratedOrigin(body.Root.Origin,
			HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody));
		Assert.Equal(context.GetSelectedCallableIdentity(callable), body.Signature.Callable);
		Assert.NotNull(body.DestructorOwner);
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[body.DestructorOwner!]);
		Assert.Equal(body.Signature.Callable, shape.Destructor);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.Single(shape.Fields).Type);
		Assert.False(HirVerifier.IsValid(body with { DestructorOwner = TypeSymbol.Int.Identity }));
	}

	[Fact]
	public void ScalarBodyPublishesSelectedOperationsAndDefaultOrigins()
	{
		var (_, context) = AnalyzeProject(File);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var target = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Read").Value;
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.Equal(context.GetSelectedCallableIdentity(target), call.Signature.Callable);
		Assert.Equal(1, call.WrittenArgumentCount);
		Assert.Equal(2, call.Arguments.Length);
		var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
		Assert.Equal("5", omitted.Value.Value);
		Assert.Equal(1, omitted.Origin.DefaultParameter);
		var omittedOrigin = Assert.IsType<HirDefaultedOrigin>(omitted.Origin);
		Assert.IsType<HirWrittenOrigin>(omittedOrigin.ParameterOrigin);
		Assert.IsType<HirWrittenOrigin>(omittedOrigin.CallOrigin);
		Assert.NotEqual(omittedOrigin.ParameterOrigin.Span, omittedOrigin.CallOrigin.Span);
		Assert.Equal(call.Selection.Arguments[1].Origin, omitted.Origin);
		Assert.Equal(TypeSymbol.Int.Identity, call.Type);
		Assert.Equal(2, body.Locals.Length);
		Assert.True(body.Locals[0].IsParameter);
		Assert.False(body.Locals[1].IsParameter);

		var binary = Assert.Single(body.Operations.OfType<HirBinary>());
		Assert.Equal(BuiltinBinaryOperatorKind.IntegerArithmetic, binary.Builtin);
		Assert.Equal(body.Locals[1].Id, Assert.IsType<HirLocalReference>(body.GetOperation(binary.Left)).Local);
		var syntax = Assert.Single(context.ResolvedCalls.Keys, syntax => ReferenceEquals(context.GetHirCall(syntax), call));
		Assert.Single(syntax.Arguments);
		Assert.Single(syntax.GetChildren());
		Assert.Equal(2, context.GetEffectiveCallArguments(syntax).Count);
		Assert.Equal(omitted.Value, Assert.Single(context.GetSelectedCallDefaults(syntax)));
		Assert.Same(context.GetCallSelection(syntax), call.Selection);
		Assert.Equal(CallArgumentConversionKind.Identity, call.Selection.Arguments[0].Conversion!.Kind);
		Assert.Equal(TypeSymbol.Int.Identity, call.Selection.Arguments[0].Conversion!.Source);
		Assert.Equal(CallArgumentConversionKind.DefaultMaterialization, call.Selection.Arguments[1].Conversion!.Kind);
		Assert.Null(call.Selection.Arguments[1].Conversion!.Source);
		Assert.Equal(0, call.Selection.ReceiverParameterCount);
		Assert.Equal(1, call.Selection.Arguments[1].ParameterOrdinal);
		Assert.Equal(omitted.Origin, call.Selection.Arguments[1].Origin);
	}

	[Fact]
	public void VerifierRejectsForeignOperandAndIncorrectDefaultOrigin()
	{
		var (_, context) = AnalyzeProject(File);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var foreign = new HirOperationId(new HirBodyRevision(), call.Arguments[0].Ordinal);
		var wrongCall = call with { Arguments = call.Arguments.SetItem(0, foreign) };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, wrongCall) }));

		var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
		var defaultOrigin = Assert.IsType<HirDefaultedOrigin>(omitted.Origin);
		var wrongDefault = omitted with
		{
			Origin = HirOrigin.Defaulted(defaultOrigin.ParameterOrigin, defaultOrigin.CallOrigin, defaultOrigin.ParameterOrdinal + 1)
		};
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(omitted.Id.Ordinal, wrongDefault) }));
		var wrongSelection = call.Selection with
		{
			Arguments = call.Selection.Arguments.SetItem(1, call.Selection.Arguments[1] with { ParameterOrdinal = 2 })
		};
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, call with { Selection = wrongSelection }) }));
		var wrongConversion = call.Selection.Arguments[0].Conversion! with { Target = TypeSymbol.Bool.Identity };
		var invalidArgument = call.Selection.Arguments[0] with { Conversion = wrongConversion };
		var invalidSelection = call.Selection with { Arguments = call.Selection.Arguments.SetItem(0, invalidArgument) };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, call with { Selection = invalidSelection }) }));
		Assert.True(HirVerifier.IsValid(body));
	}

	/// <summary>
	/// An operation outside the closed vocabulary must not reach lowering,
	/// even when its revision, ordinal and source origin are otherwise valid.
	/// </summary>
	[Fact]
	public void VerifierRejectsUnknownExecutableOperation()
	{
		var (_, context) = AnalyzeProject(File);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var returned = Assert.Single(body.Operations.OfType<HirReturn>());
		var unknown = new UnknownOperation(returned.Id, returned.Origin);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(returned.Id.Ordinal, unknown) }));
	}

	private sealed record UnknownOperation(HirOperationId Id, HirOrigin Origin) : HirOperation(Id, Origin);

	/// <summary>
	/// Type descriptors keep the selected nominal subject and historical name/hash payload.
	/// </summary>
	[Fact]
	public void TypeofRetainsSelectedSubjectAndDescriptor()
	{
		var (_, context) = AnalyzeProject("Typeof/BoundTypeof.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "ReadBoundTypeDescriptor");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var descriptors = body.Operations.OfType<HirTypeDescriptor>().ToArray();
		Assert.Equal(2, descriptors.Length);
		Assert.Equal("Point", descriptors[0].Name);
		Assert.Equal(3936939825U, descriptors[0].NameId);
		Assert.True(descriptors[0].Subject.IsNominalDeclaration);
		Assert.Equal("int", descriptors[1].Name);
		Assert.Equal(2515107422U, descriptors[1].NameId);
		Assert.Equal(TypeSymbol.Int.Identity, descriptors[1].Subject);
		Assert.Equal(descriptors[0].Type, descriptors[1].Type);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(descriptors[0].Id.Ordinal, descriptors[0] with { NameId = 0 }) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TypeofRetainsNativeExecution(string optimization)
	{
		const string file = "Typeof/BoundTypeof.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundTypeof", "Typeof");
		Assert.Equal(0, runCode);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarBodyPreservesNativeExecution(string optimization)
	{
		var (exitCode, stdout, stderr) = RunCompiler(File, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, File);
		var (runCode, _) = ExecuteBinary("ScalarBoundBody", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}
	/// <summary>
	/// The value receiver carries its selected storage capability, whereas an
	/// associated call through the same nominal owner has no receiver slot.
	/// </summary>
	[Fact]
	public void SelectionDistinguishesValueAndAssociatedReceivers()
	{
		var (_, context) = AnalyzeProject("Objects/AssociatedOverloadSeparation.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var valueCall = Assert.Single(context.ResolvedCalls.Keys, call => call.FunctionName == "block.Scaled");
		var typeCall = Assert.Single(context.ResolvedCalls.Keys, call => call.FunctionName == "MemBlock.Scaled");
		var valueSelection = Assert.IsType<HirCallSelection>(context.GetCallSelection(valueCall));
		var typeSelection = Assert.IsType<HirCallSelection>(context.GetCallSelection(typeCall));
		var receiver = Assert.IsType<HirReceiver>(valueSelection.Receiver);
		Assert.Equal(HirReceiverKind.ExplicitValue, receiver.Source.Kind);
		Assert.Equal("block", receiver.Source.StoragePath);
		Assert.False(receiver.Source.IsMutable);
		Assert.Equal(HirPassingMode.ReadOnlyReference, receiver.PassingMode);
		Assert.Equal(context.ResolvedCalls[valueCall].Parameters[0].Type.Identity, receiver.ParameterType);
		Assert.True(valueSelection.IsValid());
		Assert.Equal(0, typeSelection.ReceiverParameterCount);
		Assert.Null(typeSelection.Receiver);
		Assert.True(typeSelection.IsValid());
	}

	/// <summary>
	/// Ordinary validation publishes a structured body, not a flattened list
	/// that would evaluate a branch or loop condition at the wrong time.
	/// </summary>
	[Fact]
	public void StructuredBodyPreservesPlacesAndControlTargets()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/StructuredBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var loop = Assert.Single(body.Operations.OfType<HirWhile>());
		var branch = Assert.Single(body.Operations.OfType<HirIf>(), operation => operation.Else is not null);
		var jump = Assert.Single(body.Operations.OfType<HirJump>(), operation => operation.IsContinue);
		Assert.Equal(loop.Body.Id, jump.Target);
		var exit = Assert.Single(body.Operations.OfType<HirJump>(), operation => !operation.IsContinue);
		Assert.Equal(loop.Body.Id, exit.Target);
		Assert.NotEqual(branch.Then.Id, branch.Else!.Id);
		var assignment = body.Operations.OfType<HirAssignment>().First();
		var place = Assert.IsType<HirLocalPlace>(body.GetOperation(assignment.Place));
		Assert.True(body.Locals[place.Local.Ordinal].IsMutable);
		var invalidJump = jump with { Target = branch.Then.Id };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(jump.Id.Ordinal, invalidJump) }));
		var foreignJump = jump with { Target = new HirRegionId(new HirBodyRevision(), loop.Body.Id.Ordinal) };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(jump.Id.Ordinal, foreignJump) }));
		var returned = Assert.Single(body.Operations.OfType<HirReturn>());
		var reference = Assert.IsType<HirLocalReference>(body.GetOperation(returned.Value!.Value));
		var hidden = Assert.Single(body.Locals, local => local.Origin.Span.Start > body.Locals[1].Origin.Span.Start && !local.IsMutable);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(reference.Id.Ordinal, reference with { Local = hidden.Id }) }));
	}

	[Fact]
	public void ScalarBodyRetainsConversionsLazyBranchesAndIntegerGuards()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarNumericBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var converted = Assert.IsType<HirIntegerConversion>(body.GetOperation(call.Arguments[0]));
		Assert.Equal(TypeSymbol.Int.Identity, converted.SourceType);
		Assert.Equal(TypeSymbol.Long.Identity, converted.Type);
		Assert.Equal(CallArgumentConversionKind.IntegerWidth, call.Selection.Arguments[0].Conversion!.Kind);
		Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));

		var conditional = Assert.Single(body.Operations.OfType<HirConditional>());
		var division = Assert.IsType<HirBinary>(body.GetOperation(conditional.Then));
		Assert.Equal("/", division.Operator);
		Assert.Equal(new HirIntegerEdgeChecks(true, true, false, 64), division.EdgeChecks);
		Assert.IsType<HirIntegerConversion>(body.GetOperation(division.Right));
		var shift = Assert.Single(body.Operations.OfType<HirBinary>(), operation => operation.Builtin == BuiltinBinaryOperatorKind.ShiftLeft);
		Assert.Equal(new HirIntegerEdgeChecks(false, false, true, 64), shift.EdgeChecks);

		var missingGuard = division with { EdgeChecks = default };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(division.Id.Ordinal, missingGuard) }));
		var wrongWidth = shift with { EdgeChecks = shift.EdgeChecks with { ValueBitWidth = 32 } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(shift.Id.Ordinal, wrongWidth) }));
		var wrongSource = converted with { SourceType = TypeSymbol.Bool.Identity };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(converted.Id.Ordinal, wrongSource) }));
		var wrongBranch = conditional with { Else = conditional.Then };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(conditional.Id.Ordinal, wrongBranch) }));

		var shiftDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Shift");
		var shiftBody = Assert.IsType<HirBody>(context.GetHirBody(shiftDeclaration));
		var promotedShift = Assert.Single(shiftBody.Operations.OfType<HirBinary>());
		Assert.Equal(TypeSymbol.Long.Identity, promotedShift.OperationType);
		Assert.Equal(new HirIntegerEdgeChecks(false, false, true, 32), promotedShift.EdgeChecks);
		Assert.IsType<HirIntegerConversion>(shiftBody.GetOperation(promotedShift.Left));
		Assert.True(HirVerifier.IsValid(shiftBody));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarNumericBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefaultFunctionParameters/ScalarNumericBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("ScalarNumericBoundBody", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Borrow formation, reference loading and referent projection retain
	/// separate types and capabilities. The verifier rejects invented access.
	/// </summary>
	[Fact]
	public void BorrowBodyRetainsReferentAndAccessCapability()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BorrowBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "CalculateBorrow");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var borrow = Assert.Single(body.Operations.OfType<HirBorrow>());
		var shape = Assert.IsType<HirReferenceShape>(body.StorageShapes[borrow.Type]);
		Assert.True(shape.IsMutable);
		Assert.True(borrow.IsMutable);
		Assert.Equal(shape.Referent, Assert.IsAssignableFrom<HirPlace>(body.GetOperation(borrow.Place)).Type);
		var dereferences = body.Operations.OfType<HirDereferencePlace>().ToArray();
		Assert.Equal(3, dereferences.Length);
		Assert.All(dereferences, place =>
		{
			Assert.True(place.IsWritable);
			Assert.Equal(shape.Referent, place.Type);
			Assert.Equal(borrow.Type, Assert.IsAssignableFrom<HirValue>(body.GetOperation(place.Reference)).Type);
		});

		var invalidBorrow = borrow with { IsMutable = false };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(borrow.Id.Ordinal, invalidBorrow) }));
		var invalidPlace = dereferences[0] with { IsWritable = false };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalidPlace.Id.Ordinal, invalidPlace) }));

		var readDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "CalculateReadOnlyBorrow");
		var readBody = Assert.IsType<HirBody>(context.GetHirBody(readDeclaration));
		Assert.True(HirVerifier.IsValid(readBody));
		var readBorrow = Assert.Single(readBody.Operations.OfType<HirBorrow>());
		Assert.False(readBorrow.IsMutable);
		var readPlace = Assert.Single(readBody.Operations.OfType<HirDereferencePlace>());
		Assert.False(readPlace.IsWritable);
		var forgedPlace = readPlace with { IsWritable = true };
		Assert.False(HirVerifier.IsValid(readBody with { Operations = readBody.Operations.SetItem(readPlace.Id.Ordinal, forgedPlace) }));

		var scalarDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "CalculateScalarBorrow");
		var scalarBody = Assert.IsType<HirBody>(context.GetHirBody(scalarDeclaration));
		Assert.True(HirVerifier.IsValid(scalarBody));
		var addition = Assert.Single(scalarBody.Operations.OfType<HirBinary>());
		var loaded = Assert.IsType<HirLoad>(scalarBody.GetOperation(addition.Left));
		var scalarPlace = Assert.IsType<HirDereferencePlace>(scalarBody.GetOperation(loaded.Place));
		Assert.Equal(TypeSymbol.Int.Identity, scalarPlace.Type);
		Assert.False(scalarPlace.IsWritable);
	}

	[Fact]
	public void ReferenceCallsRetainParameterCapabilitiesAndExplicitBorrowOperands()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BorrowBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var updateDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "UpdatePair");
		var update = Assert.IsType<HirBody>(context.GetHirBody(updateDeclaration));
		Assert.True(HirVerifier.IsValid(update));
		var parameter = Assert.Single(update.Signature.Parameters);
		Assert.Equal(HirPassingMode.MutableReference, parameter.PassingMode);
		Assert.False(update.Locals[0].IsMutable);
		Assert.All(update.Operations.OfType<HirDereferencePlace>(), place => Assert.True(place.IsWritable));

		var invalidParameter = parameter with { PassingMode = HirPassingMode.ReadOnlyReference };
		Assert.False(HirVerifier.IsValid(update with { Signature = update.Signature with { Parameters = [invalidParameter] } }));

		var readDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "ReadPair");
		var read = Assert.IsType<HirBody>(context.GetHirBody(readDeclaration));
		Assert.True(HirVerifier.IsValid(read));
		Assert.Equal(HirPassingMode.ReadOnlyReference, Assert.Single(read.Signature.Parameters).PassingMode);
		Assert.False(Assert.Single(read.Operations.OfType<HirDereferencePlace>()).IsWritable);

		var callerDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "CalculateReferenceCalls");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(callerDeclaration));
		Assert.True(HirVerifier.IsValid(caller));
		var calls = caller.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(3, calls.Length);
		Assert.Equal(update.Signature.Callable, calls[0].Signature.Callable);
		Assert.True(Assert.IsType<HirBorrow>(caller.GetOperation(Assert.Single(calls[0].Arguments))).IsMutable);
		Assert.Equal(read.Signature.Callable, calls[1].Signature.Callable);
		Assert.False(Assert.IsType<HirBorrow>(caller.GetOperation(Assert.Single(calls[1].Arguments))).IsMutable);
		Assert.IsType<HirLocalReference>(caller.GetOperation(Assert.Single(calls[2].Arguments)));

		var invalidCall = calls[0] with
		{
			Selection = calls[0].Selection with
			{
				Signature = calls[0].Signature with { Parameters = [invalidParameter] },
				Arguments = [calls[0].Selection.Arguments[0] with { PassingMode = HirPassingMode.ReadOnlyReference }]
			}
		};
		Assert.False(HirVerifier.IsValid(caller with { Operations = caller.Operations.SetItem(invalidCall.Id.Ordinal, invalidCall) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BorrowBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/BorrowBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BorrowBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void AggregateBodyRetainsLogicalFieldsAndCheckedPlaces()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/AggregateBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var structure = Assert.Single(body.StorageShapes.Values.OfType<HirStructShape>());
		Assert.Equal(new[] { "X", "Y" }, structure.Fields.Select(field => field.Name));
		var initializer = Assert.Single(body.Operations.OfType<HirStructValue>());
		Assert.Equal(new[] { 1, 0 }, initializer.Fields.Select(field => field.FieldOrdinal));
		var array = Assert.Single(body.Operations.OfType<HirArrayValue>());
		Assert.Equal(3, array.Elements.Length);
		var replication = Assert.Single(body.Operations.OfType<HirArrayReplication>());
		Assert.Equal(2, replication.Extent);

		var projections = body.Operations.OfType<HirIndexPlace>().ToArray();
		Assert.Contains(projections, projection => projection.Extent == 3 && projection.IsWritable);
		Assert.Contains(projections, projection => projection.Extent == 2 && !projection.IsWritable);
		var readonlyProjection = Assert.Single(projections, projection => projection.Extent == 2);
		var readonlyReceiver = Assert.IsType<HirLocalPlace>(body.GetOperation(readonlyProjection.Receiver));
		Assert.False(readonlyReceiver.IsWritable);
		Assert.False(body.Locals[readonlyReceiver.Local.Ordinal].AllowsProjectionWrite);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(readonlyProjection.Id.Ordinal, readonlyProjection with { IsWritable = true })
		}));
		Assert.Contains(body.Operations.OfType<HirLoad>(), load => body.GetOperation(load.Place) is HirFieldPlace);
		var fieldWrite = Assert.Single(body.Operations.OfType<HirAssignment>(), assignment => body.GetOperation(assignment.Place) is HirFieldPlace);
		var field = Assert.IsType<HirFieldPlace>(body.GetOperation(fieldWrite.Place));
		Assert.Equal(structure.Type, field.Owner);
		Assert.Equal(0, field.FieldOrdinal);

		var invalidField = field with { FieldOrdinal = structure.Fields.Length };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(field.Id.Ordinal, invalidField) }));
		var projection = projections[0];
		var invalidIndex = projection with { Extent = projection.Extent + 1 };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(projection.Id.Ordinal, invalidIndex) }));
		var invalidInitializer = initializer with { Fields = initializer.Fields.SetItem(0, initializer.Fields[0] with { FieldOrdinal = 0 }) };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(initializer.Id.Ordinal, invalidInitializer) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void AggregateBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/AggregateBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("AggregateBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void ScalarUnaryBodyRetainsSelectedOperationsAndMutationPlaces()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarUnaryBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var cast = Assert.Single(body.Operations.OfType<HirUnary>(), operation => operation.Selection.Kind == ScalarUnaryKind.IntegerCast);
		Assert.Equal(TypeSymbol.Int.Identity, cast.Selection.OperandType);
		Assert.Equal(TypeSymbol.Long.Identity, cast.Type);
		Assert.Contains(body.Operations.OfType<HirUnary>(), operation => operation.Selection.Kind == ScalarUnaryKind.BitwiseNot);
		Assert.Contains(body.Operations.OfType<HirUnary>(), operation => operation.Selection.Kind == ScalarUnaryKind.Negate);
		Assert.Contains(body.Operations.OfType<HirUnary>(), operation => operation.Selection.Kind == ScalarUnaryKind.LogicalNot);
		var mutations = body.Operations.OfType<HirMutation>().ToArray();
		Assert.Equal(4, mutations.Length);
		Assert.Contains(mutations, mutation => mutation.Selection.Kind == ScalarUnaryKind.PrefixIncrement);
		Assert.Contains(mutations, mutation => mutation.Selection.Kind == ScalarUnaryKind.PostfixDecrement);
		foreach (var mutation in mutations)
		{
			var place = Assert.IsType<HirLocalPlace>(body.GetOperation(mutation.Place));
			Assert.True(body.Locals[place.Local.Ordinal].IsMutable);
		}

		var loop = Assert.Single(body.Operations.OfType<HirFor>());
		var step = Assert.IsType<HirExpressionStatement>(body.GetOperation(loop.Increment));
		Assert.Equal(ScalarUnaryKind.PostfixIncrement, Assert.IsType<HirMutation>(body.GetOperation(step.Value)).Selection.Kind);

		var invalid = mutations[0] with { Selection = mutations[0].Selection with { Kind = ScalarUnaryKind.Negate } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid) }));
		var wrongCast = cast with { Selection = cast.Selection with { OperandType = TypeSymbol.Bool.Identity } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(cast.Id.Ordinal, wrongCast) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarUnaryBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/ScalarUnaryBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("ScalarUnaryBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void OptionalChainRetainsSelectedMemberAndOneAdditionalLayer()
	{
		const string file = "OptionalChaining/BoundChain/BoundChain.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var fieldBody = GetBody("ReadChainField");
		var field = Assert.Single(fieldBody.Operations.OfType<HirOptionalChain>());
		Assert.Equal(0, Assert.IsType<HirOptionalField>(field.Member).Ordinal);
		Assert.Empty(field.Arguments);
		Assert.Equal(TypeSymbol.Int.Identity, field.MemberType);
		var badField = field with { Member = new HirOptionalField(1) };
		Assert.False(HirVerifier.IsValid(fieldBody with { Operations = fieldBody.Operations.SetItem(field.Id.Ordinal, badField) }));

		var methodBody = GetBody("ReadChainMethod");
		var method = Assert.Single(methodBody.Operations.OfType<HirOptionalChain>());
		var selected = Assert.Single(context.ResolvedOptionalChains.Values, operation => operation.Syntax.MemberName == "MaybeBound" && operation.Syntax.Span.Equals(method.Origin.Span));
		var member = Assert.IsType<HirOptionalMethod>(method.Member);
		Assert.Equal(context.GetSelectedCallableIdentity(selected.Method!), member.Signature.Callable);
		Assert.Equal(HirPassingMode.ReadOnlyReference, member.Signature.Parameters[0].PassingMode);
		Assert.IsType<HirCall>(methodBody.GetOperation(Assert.Single(method.Arguments)));
		var outer = Assert.IsType<HirOptionShape>(methodBody.StorageShapes[method.Type]);
		var inner = Assert.IsType<HirOptionShape>(methodBody.StorageShapes[outer.Payload]);
		Assert.Equal(TypeSymbol.Int.Identity, inner.Payload);
		Assert.Equal(inner.Type, method.MemberType);
		var flattened = method with { Type = inner.Type };
		Assert.False(HirVerifier.IsValid(methodBody with { Operations = methodBody.Operations.SetItem(method.Id.Ordinal, flattened) }));

		var voidBody = GetBody("RunChainVoid");
		var noValue = Assert.Single(voidBody.Operations.OfType<HirOptionalChain>());
		Assert.Equal(TypeSymbol.Void.Identity, noValue.Type);
		Assert.IsType<HirOptionalMethod>(noValue.Member);
		Assert.IsType<HirCall>(voidBody.GetOperation(Assert.Single(noValue.Arguments)));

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
	public void OptionalChainPreservesConditionalArgumentsAndNestedPresence(string optimization)
	{
		const string file = "OptionalChaining/BoundChain/BoundChain.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundChain", "OptionalChaining/BoundChain");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void CoalesceBodyRetainsSelectedFallbackModesAndVariantIdentity()
	{
		const string file = "Coalesce/BoundFallback/BoundFallback.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var extract = GetBody("ExtractBound");
		var extractOperation = Assert.Single(extract.Operations.OfType<HirCoalesce>());
		var shape = Assert.Single(extract.StorageShapes.Values.OfType<HirOptionShape>());
		Assert.Equal(TypeSymbol.Int.Identity, shape.Payload);
		Assert.NotEqual(shape.SomeOrdinal, shape.NoneOrdinal);
		Assert.Equal(CoalesceResultMode.ExtractPayloadOrFallback, extractOperation.Mode);
		Assert.Equal(CoalesceRightConversion.Payload, extractOperation.RightConversion);
		Assert.IsType<HirCall>(extract.GetOperation(extractOperation.Right));

		var preserve = GetBody("PreserveBound");
		var preserveOperation = Assert.Single(preserve.Operations.OfType<HirCoalesce>());
		Assert.Equal(CoalesceResultMode.PreserveOptionalOrFallback, preserveOperation.Mode);
		Assert.Equal(CoalesceRightConversion.Optional, preserveOperation.RightConversion);
		Assert.Equal(shape.Type, preserveOperation.Type);

		var wrap = GetBody("WrapBound");
		var wrapOperation = Assert.Single(wrap.Operations.OfType<HirCoalesce>());
		Assert.Equal(CoalesceResultMode.PreserveOptionalOrFallback, wrapOperation.Mode);
		Assert.Equal(CoalesceRightConversion.Payload, wrapOperation.RightConversion);
		Assert.Equal(shape.Type, wrapOperation.Type);

		var invalidMode = extractOperation with { Mode = CoalesceResultMode.PreserveOptionalOrFallback };
		Assert.False(HirVerifier.IsValid(extract with { Operations = extract.Operations.SetItem(invalidMode.Id.Ordinal, invalidMode) }));
		var invalidConversion = preserveOperation with { RightConversion = CoalesceRightConversion.Payload };
		Assert.False(HirVerifier.IsValid(preserve with { Operations = preserve.Operations.SetItem(invalidConversion.Id.Ordinal, invalidConversion) }));
		var invalidShape = shape with { NoneOrdinal = shape.SomeOrdinal };
		Assert.False(HirVerifier.IsValid(extract with { StorageShapes = extract.StorageShapes.SetItem(shape.Type, invalidShape) }));

		var caller = GetBody("CombineBound");
		Assert.Equal(3, caller.Operations.OfType<HirCall>().Count());
		Assert.Single(caller.Operations.OfType<HirCoalesce>());

		var main = GetBody("main");
		var variants = main.Operations.OfType<HirOptionValue>().ToArray();
		Assert.Equal(2, variants.Length);
		Assert.Equal(shape.SomeOrdinal, variants[0].VariantOrdinal);
		Assert.Equal(5UL, Assert.IsType<HirInteger>(main.GetOperation(variants[0].Payload!.Value)).Value);
		Assert.Equal(shape.NoneOrdinal, variants[1].VariantOrdinal);
		Assert.Null(variants[1].Payload);
		var invalidVariant = variants[0] with { VariantOrdinal = shape.NoneOrdinal };
		Assert.False(HirVerifier.IsValid(main with { Operations = main.Operations.SetItem(invalidVariant.Id.Ordinal, invalidVariant) }));

		var none = GetBody("NoneBound");
		var absent = Assert.Single(none.Operations.OfType<HirOptionValue>());
		Assert.Equal(shape.NoneOrdinal, absent.VariantOrdinal);
		Assert.Null(absent.Payload);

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
	public void CoalesceBodyPreservesLazyNativeExecution(string optimization)
	{
		const string file = "Coalesce/BoundFallback/BoundFallback.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundFallback", "Coalesce/BoundFallback");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void ForBodyPreservesUninitializedStorageAndLoopScope()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ForBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var storage = Assert.Single(body.Operations.OfType<HirDeclaration>(), operation => operation.Initializer is null);
		Assert.True(body.Locals[storage.Local.Ordinal].IsMutable);
		var loop = Assert.Single(body.Operations.OfType<HirFor>());
		var initializer = Assert.IsType<HirDeclaration>(body.GetOperation(loop.Initializer));
		Assert.NotNull(initializer.Initializer);
		var increment = Assert.IsType<HirAssignment>(body.GetOperation(loop.Increment));
		var place = Assert.IsType<HirLocalPlace>(body.GetOperation(increment.Place));
		Assert.Equal(initializer.Local, place.Local);

		var block = Assert.Single(body.Operations.OfType<HirBlock>(), operation => operation.IsBreakTarget);
		var jumps = body.Operations.OfType<HirJump>().ToArray();
		Assert.Single(jumps, jump => jump.Target == block.Body.Id && !jump.IsContinue);
		var next = Assert.Single(jumps, jump => jump.IsContinue);
		Assert.Equal(loop.Body.Id, next.Target);
		Assert.Single(jumps, jump => jump.Target == loop.Body.Id && !jump.IsContinue);

		var returned = Assert.Single(body.Operations.OfType<HirReturn>());
		var reference = Assert.IsType<HirLocalReference>(body.GetOperation(returned.Value!.Value));
		Assert.Equal(storage.Local, reference.Local);
		var hidden = reference with { Local = initializer.Local };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(reference.Id.Ordinal, hidden) }));

		var condition = Assert.IsType<HirBinary>(body.GetOperation(loop.Condition));
		var wrongKind = condition with { Builtin = BuiltinBinaryOperatorKind.BooleanComparison };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(condition.Id.Ordinal, wrongKind) }));
		var wrongOperator = condition with { Operator = "+" };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(condition.Id.Ordinal, wrongOperator) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ForBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/ForBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("ForBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StructuredBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/StructuredBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("StructuredBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Discarding a scalar result retains the selected call and its effective
	/// arguments without treating the expression as a void-returning call.
	/// </summary>
	[Fact]
	public void DiscardedScalarCallRetainsSelectedReturnType()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/DiscardedBoundCall.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var statement = Assert.Single(body.Operations.OfType<HirExpressionStatement>());
		var call = Assert.IsType<HirCall>(body.GetOperation(statement.Value));
		Assert.Equal(TypeSymbol.Int.Identity, call.Type);
		Assert.Equal(TypeSymbol.Int.Identity, call.Signature.ReturnType);
		Assert.IsType<HirDefault>(body.GetOperation(Assert.Single(call.Arguments)));

		var invalid = call with { Type = TypeSymbol.Void.Identity };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DiscardedScalarCallPreservesNativeExecution(string optimization)
	{
		const string file = "DefaultFunctionParameters/DiscardedBoundCall.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("DiscardedBoundCall", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("7", output.Trim());
	}

	/// <summary>
	/// Associated calls retain the concrete selected declaration and declared
	/// arguments without inventing an instance receiver for the owner type.
	/// </summary>
	[Fact]
	public void AssociatedCallsPublishReceiverlessBoundOperations()
	{
		var (_, context) = AnalyzeProject("Objects/BoundAssociatedCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			Assert.Equal(CallableKind.Associated, call.Selection.Kind);
			Assert.Equal(0, call.Selection.ReceiverParameterCount);
			Assert.Null(call.Selection.Receiver);
			Assert.Equal(TypeSymbol.Int.Identity, call.Type);
			var syntax = Assert.Single(context.ResolvedCalls.Keys, candidate => ReferenceEquals(context.GetHirCall(candidate), call));
			Assert.Equal(context.GetSelectedCallableIdentity(context.ResolvedCalls[syntax]), call.Signature.Callable);
			Assert.All(call.Signature.Parameters, parameter => Assert.Equal(TypeSymbol.Int.Identity, parameter.Type));
		}

		Assert.Equal(2, calls[0].Arguments.Length);
		Assert.IsType<HirDefault>(body.GetOperation(calls[0].Arguments[1]));
		Assert.Single(calls[1].Arguments);
		var invalid = calls[0] with { Selection = calls[0].Selection with { ReceiverParameterCount = 1 } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void AssociatedCallsPreserveNativeExecution(string optimization)
	{
		const string file = "Objects/BoundAssociatedCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundAssociatedCalls", "Objects");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A direct local receiver is an addressable place evaluated before the
	/// declared operands. Omitted arguments retain receiver-adjusted ordinals.
	/// </summary>
	[Fact]
	public void InstanceCallsRetainLocalReceiverAndDefaultOrigin()
	{
		var (_, context) = AnalyzeProject("Objects/BoundInstanceCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			Assert.Equal(CallableKind.InstanceExtension, call.Selection.Kind);
			var receiver = Assert.IsType<HirReceiver>(call.Selection.Receiver);
			Assert.Equal(HirPassingMode.ReadOnlyReference, receiver.PassingMode);
			var place = Assert.IsType<HirLocalPlace>(body.GetOperation(call.ReceiverPlace!.Value));
			Assert.Equal(place.Type, receiver.Source.Type);
			Assert.True(place.Id.Ordinal < Assert.Single(call.Arguments).Ordinal);
		}

		var first = calls[0];
		var omitted = Assert.IsType<HirDefault>(body.GetOperation(Assert.Single(first.Arguments)));
		Assert.Equal(1, omitted.Origin.DefaultParameter);
		var invalid = first with { ReceiverPlace = null };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(first.Id.Ordinal, invalid) }));
		var receiverPlace = Assert.IsType<HirLocalPlace>(body.GetOperation(first.ReceiverPlace!.Value));
		var forged = receiverPlace with { IsWritable = !receiverPlace.IsWritable };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(forged.Id.Ordinal, forged) }));
	}

	/// <summary>
	/// Reference receivers load the reference slot, then use its referent
	/// place. A writable referent does not make the parameter slot writable.
	/// </summary>
	[Theory]
	[InlineData("ReadThrough", false)]
	[InlineData("ReadThroughMutable", true)]
	public void InstanceCallsRetainBorrowedReceiverPlace(string name, bool isMutable)
	{
		var (_, context) = AnalyzeProject("Objects/BoundInstanceCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var receiver = Assert.IsType<HirReceiver>(call.Selection.Receiver);
		var place = Assert.IsType<HirDereferencePlace>(body.GetOperation(call.ReceiverPlace!.Value));
		var load = Assert.IsType<HirLoad>(body.GetOperation(place.Reference));
		var local = Assert.IsType<HirLocalPlace>(body.GetOperation(load.Place));
		Assert.Equal(body.Locals[0].Id, local.Local);
		Assert.False(local.IsWritable);
		Assert.Equal(isMutable, place.IsWritable);
		Assert.Equal(local.Type, receiver.Source.Type);
		Assert.Equal(HirPassingMode.ReadOnlyReference, receiver.PassingMode);
		Assert.True(place.Id.Ordinal < Assert.Single(call.Arguments).Ordinal);

		var invalid = call with { ReceiverPlace = local.Id };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InstanceCallsPreserveNativeExecution(string optimization)
	{
		const string file = "Objects/BoundInstanceCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundInstanceCalls", "Objects");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Concrete extension bodies use the registered callable and the exact
	/// enclosing receiver parameter, preserving its distinct access mode.
	/// </summary>
	[Theory]
	[InlineData("ReadViaSibling", false)]
	[InlineData("UpdateViaSibling", true)]
	public void ExtensionBodiesRetainImplicitThis(string name, bool isMutable)
	{
		var (units, context) = AnalyzeProject("Objects/BoundExtensionBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Counter");
		var declaration = Assert.Single(extension.Methods, method => method.Name == name);
		var symbol = Assert.IsType<FunctionSymbol>(context.FindDeclaredExtensionSymbol(declaration));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(context.GetSelectedCallableIdentity(symbol), body.Signature.Callable);
		Assert.Equal(body.Locals[0].Id, body.Receiver);
		Assert.False(body.Locals[0].IsMutable);

		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var receiver = Assert.IsType<HirReceiver>(call.Selection.Receiver);
		Assert.Equal(HirReceiverKind.ImplicitThis, receiver.Source.Kind);
		Assert.Equal(isMutable, receiver.Source.IsMutable);
		var place = Assert.IsType<HirDereferencePlace>(body.GetOperation(call.ReceiverPlace!.Value));
		Assert.Equal(isMutable, place.IsWritable);
		var reference = Assert.IsType<HirLoad>(body.GetOperation(place.Reference));
		var local = Assert.IsType<HirLocalPlace>(body.GetOperation(reference.Place));
		Assert.Equal(body.Receiver, local.Local);
		Assert.False(HirVerifier.IsValid(body with { Receiver = null }));
	}

	[Fact]
	public void AssociatedBodyRetainsItsRegisteredCallableWithoutReceiver()
	{
		var (units, context) = AnalyzeProject("Objects/BoundExtensionBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Counter");
		var declaration = Assert.Single(extension.Methods, method => method.Name == "Twice");
		var symbol = Assert.IsType<FunctionSymbol>(context.FindDeclaredExtensionSymbol(declaration));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Null(body.Receiver);
		Assert.Equal(context.GetSelectedCallableIdentity(symbol), body.Signature.Callable);
		Assert.Single(body.Signature.Parameters);
		Assert.Single(body.Operations.OfType<HirBinary>());
	}

	/// <summary>
	/// Lifted and explicitly qualified receiver fields denote the same logical
	/// slot, with the access mode of the enclosing receiver reference.
	/// </summary>
	[Theory]
	[InlineData("Read", false)]
	[InlineData("ReadExplicit", false)]
	[InlineData("Update", true)]
	[InlineData("UpdateExplicit", true)]
	public void ExtensionFieldsRetainSelectedReceiverSlot(string name, bool isWrite)
	{
		var (units, context) = AnalyzeProject("Objects/BoundExtensionBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Counter");
		var declaration = Assert.Single(extension.Methods, method => method.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var field = Assert.Single(body.Operations.OfType<HirFieldPlace>());
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[field.Owner]);
		Assert.Equal("Value", shape.Fields[field.FieldOrdinal].Name);
		Assert.Equal(TypeSymbol.Int.Identity, field.Type);
		Assert.Equal(isWrite, field.IsWritable);
		var receiver = Assert.IsType<HirDereferencePlace>(body.GetOperation(field.Receiver));
		var reference = Assert.IsType<HirLoad>(body.GetOperation(receiver.Reference));
		var slot = Assert.IsType<HirLocalPlace>(body.GetOperation(reference.Place));
		Assert.Equal(body.Receiver, slot.Local);
		if (isWrite)
		{
			Assert.Equal(field.Id, Assert.Single(body.Operations.OfType<HirAssignment>()).Place);
		}
		else
		{
			Assert.Contains(body.Operations.OfType<HirLoad>(), load => load.Place == field.Id);
		}

		var invalid = field with { FieldOrdinal = shape.Fields.Length };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(field.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// Nested field projections preserve each declaration slot and the
	/// enclosing receiver's access capability.
	/// </summary>
	[Theory]
	[InlineData("ReadNested", false)]
	[InlineData("UpdateNested", true)]
	public void NestedExtensionFieldsRetainProjectionChain(string name, bool isMutable)
	{
		var (units, context) = AnalyzeProject("Objects/BoundExtensionBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Holder");
		var declaration = Assert.Single(extension.Methods, method => method.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var fields = body.Operations.OfType<HirFieldPlace>().ToArray();
		Assert.Equal(2, fields.Length);
		Assert.Equal(fields[0].Id, fields[1].Receiver);
		Assert.Equal("Item", Assert.IsType<HirStructShape>(body.StorageShapes[fields[0].Owner]).Fields[fields[0].FieldOrdinal].Name);
		Assert.Equal("Value", Assert.IsType<HirStructShape>(body.StorageShapes[fields[1].Owner]).Fields[fields[1].FieldOrdinal].Name);
		Assert.All(fields, field => Assert.Equal(isMutable, field.IsWritable));
	}

	[Theory]
	[InlineData("ReadItem", false)]
	[InlineData("UpdateItem", true)]
	public void LiftedFieldCallsRetainSelectedReceiverProjection(string name, bool isMutable)
	{
		var (units, context) = AnalyzeProject("Objects/BoundExtensionBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Holder");
		var declaration = Assert.Single(extension.Methods, method => method.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var source = Assert.IsType<HirReceiver>(call.Selection.Receiver).Source;
		Assert.NotNull(source.ReceiverField);
		var projection = Assert.IsType<HirFieldPlace>(body.GetOperation(call.ReceiverPlace!.Value));
		Assert.Equal(source.ReceiverField!.Value.Ordinal, projection.FieldOrdinal);
		Assert.Equal(isMutable, projection.IsWritable);
		Assert.Equal("Item", Assert.IsType<HirStructShape>(body.StorageShapes[projection.Owner]).Fields[projection.FieldOrdinal].Name);

		var invalid = call with { Selection = call.Selection with { Receiver = call.Selection.Receiver! with { Source = source with { ReceiverField = null } } } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ExtensionBodiesPreserveNativeExecution(string optimization)
	{
		const string file = "Objects/BoundExtensionBodies.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundExtensionBodies", "Objects");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Closed specializations publish the exact registered callable and
	/// concrete body, independently of the open template's syntax.
	/// </summary>
	[Fact]
	public void ReadyGenericBodiesRetainConcreteIdentity()
	{
		var (_, context) = AnalyzeProject("Generics/BoundGenericBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var calls = caller.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		Assert.NotEqual(calls[0].Signature.Callable, calls[1].Signature.Callable);

		var bodies = new List<HirBody>();
		foreach (var call in calls)
		{
			var generated = Assert.Single(context.MonomorphizedFunctionDecls, function =>
				context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(function)).Equals(call.Signature.Callable));
			var symbol = context.GetGeneratedFunctionSymbol(generated);
			var body = Assert.IsType<HirBody>(context.GetHirBody(generated));
			Assert.True(HirVerifier.IsValid(body));
			Assert.Equal(call.Signature.Callable, body.Signature.Callable);
			Assert.Equal(call.Type, body.Signature.ReturnType);
			Assert.Equal(call.Type, Assert.Single(body.Signature.Parameters).Type);
			Assert.NotNull(body.Specialization);
			Assert.False(body.Specialization!.IsDependent);
			bodies.Add(body);
		}

		Assert.NotEqual(bodies[0].Specialization, bodies[1].Specialization);
	}

	/// <summary>
	/// A ready generated body may require ownership facts that become
	/// available only after specialization validation has completed.
	/// </summary>
	[Fact]
	public void ReadyGenericBodiesRetainOwnershipAndCleanup()
	{
		var (_, context) = AnalyzeProject("Generics/BoundGenericOwnership.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var calls = caller.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		var bodies = new List<HirBody>();
		foreach (var call in calls)
		{
			var generated = Assert.Single(context.MonomorphizedFunctionDecls, function =>
				context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(function)).Equals(call.Signature.Callable));
			var body = Assert.IsType<HirBody>(context.GetHirBody(generated));
			Assert.True(HirVerifier.IsValid(body));
			Assert.Equal(call.Signature.Callable, body.Signature.Callable);
			Assert.NotNull(body.Specialization);
			var shape = Assert.Single(body.StorageShapes.Values.OfType<HirStructShape>());
			Assert.NotNull(shape.Destructor);
			var locals = body.Operations.OfType<HirDeclaration>().ToArray();
			Assert.Equal(2, locals.Length);
			Assert.IsType<HirOwnedMove>(body.GetOperation(locals[1].Initializer!.Value));
			Assert.Equal(new[] { locals[1].Local, locals[0].Local }, body.Root.OwnedCleanup.ToArray());
			bodies.Add(body);
		}

		Assert.NotEqual(bodies[0].Specialization, bodies[1].Specialization);
		Assert.NotSame(bodies[0].Revision, bodies[1].Revision);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GeneratedOwnershipPreservesNativeExecution(string optimization)
	{
		const string file = "Generics/BoundGenericOwnership.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundGenericOwnership", "Generics");
		Assert.Equal(0, runCode);
		Assert.Equal("7\n7", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Contextual and nested struct literals retain selected declaration
	/// slots independently of written order and initializer syntax.
	/// </summary>
	[Fact]
	public void ContextualStructInitializersRetainSelectedSlots()
	{
		var (_, context) = AnalyzeProject("NamedFieldSeparators/BoundContextualInitializers.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var values = body.Operations.OfType<HirStructValue>().ToArray();
		Assert.Equal(4, values.Length);
		Assert.Equal(new[] { 1, 0 }, values[0].Fields.Select(field => field.FieldOrdinal).ToArray());
		Assert.Equal(new[] { 0 }, values[1].Fields.Select(field => field.FieldOrdinal).ToArray());
		Assert.Equal(new[] { 1, 0 }, values[2].Fields.Select(field => field.FieldOrdinal).ToArray());
		Assert.Equal(new[] { 0, 1 }, values[3].Fields.Select(field => field.FieldOrdinal).ToArray());
		var invalid = values[0] with { Fields = [values[0].Fields[0], values[0].Fields[1] with { FieldOrdinal = 1 }] };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ContextualInitializersPreserveNativeExecution(string optimization)
	{
		const string file = "NamedFieldSeparators/BoundContextualInitializers.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundContextualInitializers", "NamedFieldSeparators");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Written defaults are not omitted call arguments and preserve the
	/// formation context and concrete aggregate storage recipe.
	/// </summary>
	[Fact]
	public void DefaultExpressionsRetainFormation()
	{
		var (_, context) = AnalyzeProject("ContextualDefault/BoundDefaultFormation.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var formations = body.Operations.OfType<HirFormDefault>().ToArray();
		Assert.Equal(4, formations.Length);
		Assert.Equal(FormationContextKind.General, formations[0].Formation);
		Assert.Equal(TypeSymbol.Int.Identity, formations[0].Type);
		Assert.Equal(FormationContextKind.Embedded, formations[1].Formation);
		Assert.Equal(FormationContextKind.General, formations[2].Formation);
		Assert.Equal(FormationContextKind.General, formations[3].Formation);
		Assert.IsType<HirStructShape>(body.StorageShapes[formations[2].Type]);
		Assert.IsType<HirArrayShape>(body.StorageShapes[formations[3].Type]);
		Assert.Empty(body.Operations.OfType<HirDefault>());
		var invalid = formations[0] with { Formation = FormationContextKind.Embedded };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DefaultFormationPreservesNativeExecution(string optimization)
	{
		const string file = "ContextualDefault/BoundDefaultFormation.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundDefaultFormation", "ContextualDefault");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Projected mutations use one writable place and explicit discard
	/// retains the evaluated call and its original result type.
	/// </summary>
	[Fact]
	public void ProjectedMutationsAndDiscardsRetainSelectedOperations()
	{
		var (_, context) = AnalyzeProject("IncrementDecrement/BoundProjectedMutation.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var mutations = body.Operations.OfType<HirMutation>().ToArray();
		Assert.Equal(2, mutations.Length);
		Assert.Equal(ScalarUnaryKind.PostfixIncrement, mutations[0].Selection.Kind);
		Assert.IsType<HirFieldPlace>(body.GetOperation(mutations[0].Place));
		Assert.Equal(ScalarUnaryKind.PrefixIncrement, mutations[1].Selection.Kind);
		var index = Assert.IsType<HirIndexPlace>(body.GetOperation(mutations[1].Place));
		var array = Assert.IsType<HirLocalPlace>(body.GetOperation(index.Receiver));
		Assert.False(array.IsWritable);
		Assert.True(index.IsWritable);
		var arrayLocal = body.Locals[array.Local.Ordinal];
		Assert.True(arrayLocal.AllowsProjectionWrite);
		Assert.False(HirVerifier.IsValid(body with { Locals = body.Locals.SetItem(array.Local.Ordinal, arrayLocal with { AllowsProjectionWrite = false }) }));
		Assert.IsType<HirCall>(body.GetOperation(index.Index));
		var discard = Assert.Single(body.Operations.OfType<HirDiscard>());
		var discarded = Assert.IsType<HirCall>(body.GetOperation(discard.Value));
		Assert.Equal(TypeSymbol.Int.Identity, discarded.Type);
		Assert.Equal(2, body.Operations.OfType<HirCall>().Count());

		var invalid = mutations[1] with { Place = index.Index };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ProjectedMutationPreservesNativeExecution(string optimization)
	{
		const string file = "IncrementDecrement/BoundProjectedMutation.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundProjectedMutation", "IncrementDecrement");
		Assert.Equal(0, runCode);
		Assert.Equal("index\ndiscard", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Checked numeric boundary conversions retain the original value type
	/// and the concrete destination type without rerunning applicability.
	/// </summary>
	[Fact]
	public void NumericBoundariesRetainSelectedConversions()
	{
		var (_, context) = AnalyzeProject("NumericConversions/BoundNumericBoundaries.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var width = Assert.Single(body.Operations.OfType<HirIntegerConversion>());
		Assert.Equal(TypeSymbol.Int.Identity, width.SourceType);
		Assert.Equal(TypeSymbol.Short.Identity, width.Type);
		var floating = body.Operations.OfType<HirFloatingConversion>().ToArray();
		Assert.Equal(2, floating.Length);
		Assert.Equal(BinaryNumericConversionKind.IntegerToFloating, floating[0].Kind);
		Assert.Equal(TypeSymbol.Short.Identity, floating[0].SourceType);
		Assert.Equal(TypeSymbol.Float.Identity, floating[0].Type);
		var store = Assert.Single(body.Operations.OfType<HirAssignment>());
		Assert.Equal(floating[0].Id, store.Value);
		Assert.Equal(BinaryNumericConversionKind.FloatToDouble, floating[1].Kind);
		var returned = Assert.Single(body.Operations.OfType<HirReturn>());
		Assert.Equal(floating[1].Id, returned.Value);
		var invalid = floating[0] with { SourceType = TypeSymbol.Bool.Identity };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid) }));

		var initialize = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Initialize");
		var initializerBody = Assert.IsType<HirBody>(context.GetHirBody(initialize));
		Assert.True(HirVerifier.IsValid(initializerBody));
		var initialization = Assert.Single(initializerBody.Operations.OfType<HirFloatingConversion>());
		Assert.Equal(BinaryNumericConversionKind.FloatToDouble, initialization.Kind);
		Assert.Equal(TypeSymbol.Float.Identity, initialization.SourceType);
		Assert.Equal(TypeSymbol.Double.Identity, initialization.Type);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NumericBoundariesPreserveNativeExecution(string optimization)
	{
		const string file = "NumericConversions/BoundNumericBoundaries.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNumericBoundaries", "NumericConversions");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void GeneratedAssociatedBodyRetainsSelectedIdentity()
	{
		var (_, context) = AnalyzeProject("Objects/BoundAssociatedCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var call = caller.Operations.OfType<HirCall>().Last();
		var generated = Assert.Single(context.MonomorphizedExtensionDecls.OfType<FunctionDeclarationSyntax>(), method =>
			context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(method)).Equals(call.Signature.Callable));
		var body = Assert.IsType<HirBody>(context.GetHirBody(generated));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(call.Signature.Callable, body.Signature.Callable);
		Assert.Null(body.Receiver);
		Assert.Equal(TypeSymbol.Int.Identity, body.Signature.ReturnType);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericBodiesPreserveNativeExecution(string optimization)
	{
		const string file = "Generics/BoundGenericBodies.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundGenericBodies", "Generics");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// The constrained body retains the exact selected requirement and
	/// callable, including the default declaration when dispatch uses one.
	/// </summary>
	[Theory]
	[InlineData("Read", false)]
	[InlineData("Fallback", true)]
	public void GenericReceiverCallsRetainConstraintWitness(string memberName, bool usesDefault)
	{
		var (_, context) = AnalyzeProject("Generics/BoundConstraintWitness.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.MonomorphizedFunctionDecls, function =>
			context.GetGeneratedFunctionSymbol(function).Parameters.Any(parameter => parameter.ProtocolProofs.Count != 0));
		var symbol = context.GetGeneratedFunctionSymbol(declaration);
		var parameter = Assert.Single(symbol.Parameters);
		var proof = Assert.Single(parameter.ProtocolProofs);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		var selected = Assert.Single(parameter.ProtocolWitnesses, witness => witness.Member == memberName);
		var call = Assert.Single(calls, candidate => candidate.Signature.Callable.Equals(context.GetSelectedCallableIdentity(selected.Implementation)));
		var receiver = Assert.IsType<HirReceiver>(call.Selection.Receiver);
		Assert.True(receiver.Source.UsesConstraintWitness);
		var evidence = Assert.Single(receiver.Source.ConstraintWitnesses);
		Assert.Equal(proof.Subject, evidence.Subject);
		Assert.Equal(proof.Requirement, evidence.Protocol);
		Assert.Equal(call.Signature.Callable, evidence.Implementation);
		Assert.Equal(usesDefault, evidence.DefaultDeclaration is not null);

		var missing = call with { Selection = call.Selection with { Receiver = receiver with { Source = receiver.Source with { ConstraintWitnesses = [] } } } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, missing) }));
		var wrong = call with
		{
			Selection = call.Selection with
			{
				Receiver = receiver with
				{
					Source = receiver.Source with
					{ ConstraintWitnesses = [evidence with { Implementation = body.Signature.Callable }] }
				}
			}
		};
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, wrong) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConstraintWitnessPreservesNativeExecution(string optimization)
	{
		const string file = "Generics/BoundConstraintWitness.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundConstraintWitness", "Generics");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A constructor owns a fresh destination and retains its selected
	/// default operands, rather than reading uninitialized receiver storage.
	/// </summary>
	[Fact]
	public void ConstructorCallsRetainFreshDestination()
	{
		var (_, context) = AnalyzeProject("Objects/BoundConstructorCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var calls = body.Operations.OfType<HirCall>().Where(call => call.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination).ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			var receiver = Assert.IsType<HirReceiver>(call.Selection.Receiver);
			var destination = Assert.IsType<HirConstructionPlace>(body.GetOperation(call.ReceiverPlace!.Value));
			Assert.Equal(call.Type, destination.Type);
			Assert.Equal(HirPassingMode.MutableReference, receiver.PassingMode);
			Assert.All(call.Arguments, argument => Assert.True(destination.Id.Ordinal < argument.Ordinal));
			Assert.Contains(body.Operations.OfType<HirDeclaration>(), local => local.Initializer == call.Id);
			var invalid = call with { ReceiverPlace = null };
			Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, invalid) }));
		}

		var omitted = Assert.IsType<HirDefault>(body.GetOperation(calls[0].Arguments[1]));
		Assert.Equal(2, omitted.Origin.DefaultParameter);
		Assert.IsType<HirStructShape>(body.StorageShapes[calls[0].Type]);
		Assert.IsType<HirOptionShape>(body.StorageShapes[calls[1].Type]);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConstructorCallsPreserveNativeExecution(string optimization)
	{
		const string file = "Objects/BoundConstructorCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundConstructorCalls", "Objects");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Resource construction initializes a fresh destination, then transfers
	/// the resulting value into the local that owns its cleanup.
	/// </summary>
	[Fact]
	public void ResourceConstructionRetainsDestinationAndCleanup()
	{
		var (units, context) = AnalyzeProject("Objects/BoundResourceConstructor.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Resource");
		var constructor = Assert.Single(extension.Constructors);
		var constructorBody = Assert.IsType<HirBody>(context.GetHirBody(constructor));
		Assert.True(HirVerifier.IsValid(constructorBody));
		Assert.NotNull(constructorBody.ConstructorOwner);
		var shape = Assert.IsType<HirStructShape>(constructorBody.StorageShapes[constructorBody.ConstructorOwner!]);
		Assert.NotNull(shape.Destructor);
		Assert.Empty(constructorBody.Root.OwnedCleanup);

		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.Equal(constructorBody.Signature.Callable, call.Signature.Callable);
		var destination = Assert.IsType<HirConstructionPlace>(body.GetOperation(call.ReceiverPlace!.Value));
		Assert.Equal(constructorBody.ConstructorOwner, destination.Type);
		var local = Assert.Single(body.Operations.OfType<HirDeclaration>());
		Assert.Equal(call.Id, local.Initializer);
		Assert.Equal(local.Local, Assert.Single(body.Root.OwnedCleanup));
	}

	/// <summary>
	/// A constructor body retains its source declaration, writes the caller's
	/// destination and runs the selected delegation before ordinary statements.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ConstructorBodiesRetainDestinationAndDelegation(bool delegates)
	{
		var (units, context) = AnalyzeProject("Objects/BoundConstructorCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Counter");
		var declaration = Assert.Single(extension.Constructors, candidate => candidate.HasConstructorInitializer == delegates);
		var symbol = Assert.IsType<FunctionSymbol>(context.FindConstructorSymbol(declaration));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(context.GetSelectedCallableIdentity(symbol), body.Signature.Callable);
		Assert.Equal(TypeSymbol.Void.Identity, body.Signature.ReturnType);
		Assert.Equal(symbol.ReturnType.Identity, body.ConstructorOwner);
		Assert.Equal(body.Locals[0].Id, body.Receiver);
		Assert.Empty(body.Operations.OfType<HirConstructionPlace>());

		if (delegates)
		{
			Assert.Equal(body.Root.Statements[0], body.Delegation);
			var statement = Assert.IsType<HirExpressionStatement>(body.GetOperation(body.Delegation!.Value));
			var call = Assert.IsType<HirCall>(body.GetOperation(statement.Value));
			Assert.Equal(HirReceiverKind.DelegatingDestination, call.Selection.Receiver!.Source.Kind);
			Assert.Equal(TypeSymbol.Void.Identity, call.Type);
			Assert.Equal(body.ConstructorOwner, call.Signature.ReturnType);
			var place = Assert.IsType<HirDereferencePlace>(body.GetOperation(call.ReceiverPlace!.Value));
			var load = Assert.IsType<HirLoad>(body.GetOperation(place.Reference));
			Assert.Equal(body.Receiver, Assert.IsType<HirLocalPlace>(body.GetOperation(load.Place)).Local);
			Assert.Equal(2, Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1])).Origin.DefaultParameter);
			Assert.False(HirVerifier.IsValid(body with { Delegation = null }));
		}
		else
		{
			Assert.Null(body.Delegation);
			Assert.Empty(body.Operations.OfType<HirCall>());
		}

		Assert.Single(body.Operations.OfType<HirAssignment>());
	}

	[Fact]
	public void CyclicConstructorDelegationDoesNotPublishBodies()
	{
		var (units, context) = AnalyzeProject("Generics/ConstructorChainingCycleFail.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		var constructors = units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>()
			.SelectMany(extension => extension.Constructors).Where(constructor => constructor.HasConstructorInitializer).ToArray();
		Assert.NotEmpty(constructors);
		Assert.All(constructors, constructor => Assert.Null(context.GetHirBody(constructor)));
	}

	/// <summary>
	/// The destructor body uses the registered lifecycle identity and an
	/// existing resource receiver, without admitting copies of that owner.
	/// </summary>
	[Fact]
	public void DestructorBodyRetainsRegisteredResourceReceiver()
	{
		var (units, context) = AnalyzeProject("Lifecycle/BoundDestructorBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(), candidate => candidate.ExtendedTypeName == "Resource");
		var declaration = Assert.Single(extension.Destructors);
		var symbol = Assert.IsType<FunctionSymbol>(context.FindDeclaredDestructor(declaration));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(context.GetSelectedCallableIdentity(symbol), body.Signature.Callable);
		Assert.Equal(TypeSymbol.Void.Identity, body.Signature.ReturnType);
		Assert.NotNull(body.DestructorOwner);
		Assert.Same(symbol, context.Destructors[body.DestructorOwner!]);
		Assert.Null(body.ConstructorOwner);
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[body.DestructorOwner!]);
		Assert.Equal(body.Signature.Callable, shape.Destructor);
		var field = Assert.Single(body.Operations.OfType<HirFieldPlace>());
		Assert.Equal("Handle", shape.Fields[field.FieldOrdinal].Name);
		var receiver = Assert.IsType<HirDereferencePlace>(body.GetOperation(field.Receiver));
		var reference = Assert.IsType<HirLoad>(body.GetOperation(receiver.Reference));
		Assert.Equal(body.Receiver, Assert.IsType<HirLocalPlace>(body.GetOperation(reference.Place)).Local);
		Assert.Empty(body.Operations.OfType<HirConstructionPlace>());
		Assert.False(HirVerifier.IsValid(body with { DestructorOwner = null }));
		Assert.False(HirVerifier.IsValid(body with { StorageShapes = body.StorageShapes.SetItem(shape.Type, shape with { Destructor = null }) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorBodyPreservesNativeCleanup(string optimization)
	{
		const string file = "Lifecycle/BoundDestructorBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundDestructorBody", "Lifecycle");
		Assert.Equal(0, runCode);
		Assert.Equal("7", output.Trim());
	}

	/// <summary>
	/// Safe delegate construction retains the selected function and nominal
	/// invocation consumes the local callable before the written arguments.
	/// </summary>
	[Fact]
	public void SafeDelegateCallsRetainNominalCallableOperand()
	{
		var (_, context) = AnalyzeProject("Delegates/BoundDelegateCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var creation = Assert.Single(body.Operations.OfType<HirFunctionDelegate>());
		var target = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Increment").Value;
		Assert.Equal(context.GetSelectedCallableIdentity(target), creation.Target.Callable);
		Assert.True(HirVerifier.IsValid(creation.Thunk));
		Assert.True(HirOrigin.IsGeneratedFrom(creation.Thunk.Root.Origin, creation.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));
		Assert.Contains(creation.Thunk.Operations, operation =>
			operation.Origin is HirGeneratedOrigin { Purpose: HirGeneratedPurpose.ForwardingThunk, Role: HirGeneratedRole.ForwardingAdapter });
		Assert.NotSame(body.Revision, creation.Thunk.Revision);
		Assert.NotEqual(creation.Target.Callable, creation.Thunk.Signature.Callable);
		Assert.Null(creation.Thunk.ForwardingThunk!.ContextReceiver);
		var forward = Assert.Single(creation.Thunk.Operations.OfType<HirCall>());
		Assert.Equal(creation.Target.Callable, forward.Signature.Callable);
		Assert.Equal(creation.Thunk.Locals[0].Id, Assert.IsType<HirLocalReference>(creation.Thunk.GetOperation(Assert.Single(forward.Arguments))).Local);
		var malformed = creation.Thunk with { ForwardingThunk = creation.Thunk.ForwardingThunk with { Target = creation.Target with { ReturnType = TypeSymbol.Bool.Identity } } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(creation.Id.Ordinal, creation with { Thunk = malformed }) }));
		var call = Assert.Single(body.Operations.OfType<HirCall>(), candidate => candidate.Selection.IsDelegate);
		Assert.Equal(creation.Type, call.Signature.Callable);
		Assert.NotEqual(creation.Target.Callable, call.Signature.Callable);
		var operand = Assert.IsType<HirLocalReference>(body.GetOperation(call.DelegateValue!.Value));
		Assert.Equal(creation.Type, operand.Type);
		Assert.All(call.Arguments, argument => Assert.True(operand.Id.Ordinal < argument.Ordinal));
		Assert.Null(call.ReceiverPlace);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, call with { DelegateValue = null }) }));

		var apply = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Apply");
		var parameterBody = Assert.IsType<HirBody>(context.GetHirBody(apply));
		Assert.True(HirVerifier.IsValid(parameterBody));
		var indirect = Assert.Single(parameterBody.Operations.OfType<HirCall>());
		Assert.True(indirect.Selection.IsDelegate);
		Assert.Equal(parameterBody.Locals[0].Id, Assert.IsType<HirLocalReference>(parameterBody.GetOperation(indirect.DelegateValue!.Value)).Local);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SafeDelegateCallsPreserveNativeExecution(string optimization)
	{
		const string file = "Delegates/BoundDelegateCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundDelegateCalls", "Delegates");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A bound method retains the selected read-only receiver borrow, even
	/// when the receiver is already reached through a reference parameter.
	/// </summary>
	[Theory]
	[InlineData("FromLocal", false)]
	[InlineData("FromReference", true)]
	public void BoundMethodDelegatesRetainReceiverBorrow(string name, bool throughReference)
	{
		var (_, context) = AnalyzeProject("Delegates/BoundMethodHir.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var formation = Assert.Single(body.Operations.OfType<HirBoundMethodDelegate>());
		var selected = Assert.Single(context.ResolvedFunctionConversions.Values.Distinct());
		Assert.Equal(context.GetSelectedCallableIdentity(selected), formation.Target.Callable);
		var borrow = Assert.IsType<HirBorrow>(body.GetOperation(formation.ReceiverBorrow));
		Assert.False(borrow.IsMutable);
		Assert.Equal(formation.Target.Parameters[0].Type, borrow.Type);
		Assert.Equal(HirPassingMode.ReadOnlyReference, formation.Target.Parameters[0].PassingMode);
		Assert.True(HirVerifier.IsValid(formation.Thunk));
		Assert.True(HirOrigin.IsGeneratedFrom(formation.Thunk.Root.Origin, formation.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));
		Assert.NotSame(body.Revision, formation.Thunk.Revision);
		var contextReceiver = formation.Thunk.ForwardingThunk!.ContextReceiver;
		Assert.NotNull(contextReceiver);
		Assert.Equal(formation.Target.Parameters.Length - 1, formation.Thunk.Signature.Parameters.Length);
		var forwarded = Assert.Single(formation.Thunk.Operations.OfType<HirCall>());
		Assert.Equal(formation.Target.Callable, forwarded.Signature.Callable);
		var forwardedPlace = Assert.IsType<HirDereferencePlace>(formation.Thunk.GetOperation(forwarded.ReceiverPlace!.Value));
		var contextLoad = Assert.IsType<HirLoad>(formation.Thunk.GetOperation(forwardedPlace.Reference));
		Assert.Equal(contextReceiver, Assert.IsType<HirLocalPlace>(formation.Thunk.GetOperation(contextLoad.Place)).Local);
		var missingContext = formation.Thunk with { ForwardingThunk = formation.Thunk.ForwardingThunk with { ContextReceiver = null } };
		Assert.False(HirVerifier.IsValid(missingContext));
		if (throughReference)
		{
			var referent = Assert.IsType<HirDereferencePlace>(body.GetOperation(borrow.Place));
			var reference = Assert.IsType<HirLoad>(body.GetOperation(referent.Reference));
			var slot = Assert.IsType<HirLocalPlace>(body.GetOperation(reference.Place));
			Assert.Equal(body.Locals[0].Id, slot.Local);
		}
		else
		{
			Assert.IsType<HirLocalPlace>(body.GetOperation(borrow.Place));
		}

		var call = Assert.Single(body.Operations.OfType<HirCall>(), candidate => candidate.Selection.IsDelegate);
		Assert.Equal(formation.Type, call.Signature.Callable);
		var invalid = formation with { ReceiverBorrow = call.Id };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(formation.Id.Ordinal, invalid) }));
		var mutable = borrow with { IsMutable = true };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(borrow.Id.Ordinal, mutable) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BoundMethodDelegatesPreserveNativeExecution(string optimization)
	{
		const string file = "Delegates/BoundMethodHir.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundMethodHir", "Delegates");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Capture slots are not source parameters. Each environment operand
	/// retains the selected source and the independently verified body.
	/// </summary>
	[Theory]
	[InlineData("NoCapture", LambdaCaptureMode.Default, 0)]
	[InlineData("Snapshot", LambdaCaptureMode.Default, 1)]
	[InlineData("MovedScalar", LambdaCaptureMode.Move, 1)]
	[InlineData("Borrowed", LambdaCaptureMode.Ref, 1)]
	[InlineData("BlockBody", LambdaCaptureMode.Default, 1)]
	[InlineData("ContextualArgument", LambdaCaptureMode.Default, 1)]
	public void LambdaFormationRetainsBoundEnvironment(string name, LambdaCaptureMode mode, int count)
	{
		var (_, context) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var lambda = Assert.Single(body.Operations.OfType<HirLambda>());
		var implementation = lambda.Implementation;
		Assert.NotSame(body.Revision, implementation.Revision);
		Assert.True(HirVerifier.IsValid(implementation));
		Assert.True(HirOrigin.IsGeneratedFrom(implementation.LambdaOrigin, lambda.Origin,
			HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody));
		Assert.Single(implementation.Signature.Parameters);
		Assert.Equal(count, implementation.CaptureSlots.Length);
		Assert.Equal(count, lambda.Captures.Length);
		Assert.All(implementation.CaptureSlots, slot => Assert.Equal(mode, slot.Mode));
		var syntax = Assert.Single(context.ResolvedLambdas.Keys, candidate => context.GetLambdaIdentity(candidate).Equals(implementation.Signature.Callable));
		Assert.Same(implementation, context.GetHirBody(syntax));

		if (count != 0)
		{
			var operand = body.GetOperation(Assert.Single(lambda.Captures));
			if (mode == LambdaCaptureMode.Ref)
				Assert.False(Assert.IsType<HirBorrow>(operand).IsMutable);
			else
				Assert.IsType<HirLocalReference>(operand);

			var missing = lambda with { Captures = [] };
			Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(lambda.Id.Ordinal, missing) }));
		}
	}

	[Fact]
	public void NativeDelegateRetainsTransportAndUnsafeRegion()
	{
		var (_, context) = AnalyzeProject("Delegates/BoundNativeDelegate.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var address = Assert.Single(body.Operations.OfType<HirNativeFunctionAddress>());
		var shape = Assert.IsType<HirDelegateShape>(body.StorageShapes[address.Type]);
		Assert.Equal(shape.NativeAbi, address.Abi);
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.True(call.Selection.IsNative);
		Assert.Equal(shape.Type, call.Signature.Callable);
		Assert.Equal(shape.NativeAbi, call.NativeAbi);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, call with { NativeAbi = null }) }));
		Assert.NotNull(call.DelegateValue);
		var region = Assert.Single(body.Operations.OfType<HirBlock>(), block => block.IsUnsafe);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(region.Id.Ordinal, region with { IsUnsafe = false }) }));
	}

	/// <summary>
	/// Imported native delegates retain the exact storage slot and ABI for
	/// indirect invocation, including the original unsafe access authority.
	/// </summary>
	[Fact]
	public void ForeignNativeDelegateRetainsStorageAndTransport()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeCallbackForeignGlobalFixture.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "InvokeStoredCallback");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var global = Assert.Single(body.GlobalStorage.Values);
		Assert.True(global.IsForeign);
		Assert.True(global.IsMutable);
		Assert.Equal("CallbackSlot", global.QualifiedName);
		Assert.Equal("native_callback", global.ForeignLinkage!.Symbol);
		var shape = Assert.IsType<HirDelegateShape>(body.StorageShapes[global.Type]);
		Assert.NotNull(shape.NativeAbi);
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.True(call.Selection.IsNative);
		Assert.Equal(global, call.Selection.DelegateGlobal);
		Assert.Equal(shape.NativeAbi, call.NativeAbi);
		var load = Assert.IsType<HirLoad>(body.GetOperation(call.DelegateValue!.Value));
		var place = Assert.IsType<HirGlobalPlace>(body.GetOperation(load.Place));
		Assert.Equal(global.Identity, place.Global);
		Assert.True(load.Id.Ordinal < call.Arguments[0].Ordinal);
		Assert.Equal(2, body.Operations.OfType<HirGlobalPlace>().Count());

		var region = Assert.Single(body.Operations.OfType<HirBlock>(), block => block.IsUnsafe);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(region.Id.Ordinal, region with { IsUnsafe = false }) }));
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, call with { NativeAbi = null }) }));
	}

	/// <summary>
	/// Native call results retain their pointer or callable representation
	/// without recovering their type from the receiving local declaration.
	/// </summary>
	[Fact]
	public void NativeCallRetainsPointerAndDelegateResults()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeCallbackForeignGlobalFixture.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "InvokeReturnedCallback");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(3, calls.Length);
		Assert.All(calls, call =>
		{
			Assert.True(call.Selection.IsNative);
			Assert.NotNull(call.NativeAbi);
		});
		var callback = Assert.IsType<HirDelegateShape>(body.StorageShapes[calls[0].Type]);
		var pointer = Assert.IsType<HirRawPointerShape>(body.StorageShapes[calls[1].Type]);
		Assert.Equal(TypeSymbol.Int.Identity, pointer.Element);
		Assert.Equal(callback.Type, calls[2].Signature.Callable);
		Assert.Equal(callback.NativeAbi, calls[2].NativeAbi);
		Assert.NotNull(calls[2].DelegateValue);
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(calls[0].Id.Ordinal, calls[0] with { NativeAbi = calls[1].NativeAbi }) }));
	}

	[Fact]
	public void ForeignAggregatePlacesRetainNativeObjectShape()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeCallbackForeignGlobalFixture.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "ReadNativeObjects");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var pair = Assert.Single(body.GlobalStorage.Values, storage => storage.QualifiedName == "PairSlot");
		var values = Assert.Single(body.GlobalStorage.Values, storage => storage.QualifiedName == "ValuesSlot");
		var state = Assert.Single(body.GlobalStorage.Values, storage => storage.QualifiedName == "StateSlot");
		Assert.All(body.GlobalStorage.Values, storage => Assert.True(storage.IsForeign));
		var structure = Assert.IsType<HirStructShape>(body.StorageShapes[pair.Type]);
		var array = Assert.IsType<HirArrayShape>(body.StorageShapes[values.Type]);
		var enumeration = Assert.IsType<HirEnumShape>(body.StorageShapes[state.Type]);
		Assert.True(structure.IsSequentialLayout);
		Assert.Equal(new[] { "A", "B" }, structure.Fields.Select(field => field.Name));
		Assert.Equal(2, array.Extent);
		Assert.True(enumeration.HasExplicitStorageType);
		Assert.Equal(TypeSymbol.Int.Identity, enumeration.Storage);
		Assert.Equal(2, body.Operations.OfType<HirFieldPlace>().Count());
		Assert.False(Assert.Single(body.Operations.OfType<HirIndexPlace>()).IsWritable);
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		Assert.False(HirVerifier.IsValid(body with { StorageShapes = body.StorageShapes.SetItem(pair.Type, structure with { IsSequentialLayout = false }) }));
		Assert.False(HirVerifier.IsValid(body with { StorageShapes = body.StorageShapes.SetItem(state.Type, enumeration with { HasExplicitStorageType = false }) }));
	}

	/// <summary>
	/// Native overlapping storage retains nested object shapes, not tagged variants.
	/// </summary>
	[Fact]
	public void NativeRawUnionRetainsMixedFieldShapes()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeCallbackForeignGlobalFixture.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "ReadMixedNativeObject");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var storage = Assert.Single(body.GlobalStorage.Values);
		var shape = Assert.IsType<HirRawUnionShape>(body.StorageShapes[storage.Type]);
		Assert.Equal(new[] { "PayloadValue", "Pointer", "Proc", "Values", "State", "Number" }, shape.Fields.Select(field => field.Name));
		var payload = Assert.IsType<HirStructShape>(body.StorageShapes[shape.Fields[0].Type]);
		Assert.True(payload.IsSequentialLayout);
		Assert.Equal(payload.Fields[1].Type, shape.Fields[1].Type);
		Assert.IsType<HirRawPointerShape>(body.StorageShapes[shape.Fields[1].Type]);
		Assert.NotNull(Assert.IsType<HirDelegateShape>(body.StorageShapes[shape.Fields[2].Type]).NativeAbi);
		Assert.Equal(2, Assert.IsType<HirArrayShape>(body.StorageShapes[shape.Fields[3].Type]).Extent);
		Assert.True(Assert.IsType<HirEnumShape>(body.StorageShapes[shape.Fields[4].Type]).HasExplicitStorageType);
		Assert.IsType<HirRawUnionShape>(body.StorageShapes[shape.Fields[5].Type]);
		Assert.Equal(2, body.Operations.OfType<HirRawUnionFieldPlace>().Count());
		Assert.Equal(2, body.Operations.OfType<HirFieldPlace>().Count());
		Assert.Single(body.Operations.OfType<HirRawDereferencePlace>());
		Assert.False(HirVerifier.IsValid(body with { StorageShapes = body.StorageShapes.SetItem(payload.Type, payload with { IsSequentialLayout = false }) }));
	}

	[Fact]
	public void NativeRawUnionRetainsOverlappingFieldsAndTransport()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeCallbackForeignGlobalFixture.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "ReadNativeUnion");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var shape = Assert.Single(body.StorageShapes.Values.OfType<HirRawUnionShape>());
		Assert.Equal(new[] { "I", "D" }, shape.Fields.Select(field => field.Name));
		var initializer = Assert.Single(body.Operations.OfType<HirRawUnionValue>());
		Assert.Equal(0, initializer.FieldOrdinal);
		var storage = Assert.Single(body.GlobalStorage.Values);
		Assert.True(storage.IsForeign);
		Assert.Equal(shape.Type, storage.Type);
		var fields = body.Operations.OfType<HirRawUnionFieldPlace>().ToArray();
		Assert.Equal(3, fields.Length);
		Assert.All(fields, field => Assert.Equal(0, field.FieldOrdinal));
		Assert.Single(body.Operations.OfType<HirAssignment>());
		Assert.Empty(body.Operations.OfType<HirUnionStore>());
		Assert.Empty(body.Operations.OfType<HirUnionPayloadPlace>());
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.Equal(shape.Type, call.Type);
		Assert.NotNull(call.NativeAbi);
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(initializer.Id.Ordinal, initializer with { FieldOrdinal = 1 }) }));
	}

	/// <summary>
	/// Direct native calls retain their selected transport independently of
	/// delegate formation and require an authorized unsafe region.
	/// </summary>
	[Fact]
	public void DirectNativeCallsRetainTransport()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/BoundNativeCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		Assert.All(calls, call =>
		{
			Assert.True(call.Selection.IsNative);
			Assert.Null(call.DelegateValue);
			Assert.NotNull(call.NativeAbi);
			Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, call with { NativeAbi = null }) }));
		});

		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(calls[0].Id.Ordinal, calls[0] with { NativeAbi = calls[1].NativeAbi }) }));
		var region = Assert.Single(body.Operations.OfType<HirBlock>(), block => block.IsUnsafe);
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(region.Id.Ordinal, region with { IsUnsafe = false }) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DirectNativeCallsPreserveExecution(string optimization)
	{
		const string file = "UnsafeCAbi/BoundNativeCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNativeCalls", "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Variadic operands retain their source types and separate ABI conversions
	/// without inventing declared parameter slots.
	/// </summary>
	[Fact]
	public void NativeVariadicCallsRetainScalarConversions()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/BoundVariadicCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "PrintValues");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		var call = calls[0];
		Assert.True(call.Selection.IsVariadic);
		Assert.NotNull(call.NativeAbi);
		Assert.Single(call.Signature.Parameters);
		Assert.Equal(4, call.Arguments.Length);
		Assert.Equal(new[] { AbiScalarConversion.ZeroExtendToInt32, AbiScalarConversion.ZeroExtendToInt32, AbiScalarConversion.None }, call.VariadicConversions.ToArray());
		Assert.All(call.Selection.Arguments.Skip(1), argument => Assert.Null(argument.ParameterOrdinal));
		Assert.Empty(calls[1].VariadicConversions);
		var wrong = call with { VariadicConversions = call.VariadicConversions.SetItem(0, AbiScalarConversion.None) };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, wrong) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NativeVariadicCallsPreserveExecution(string optimization)
	{
		const string file = "UnsafeCAbi/BoundVariadicCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundVariadicCalls", "UnsafeCAbi");
		Assert.Equal(0, runCode);
		Assert.Equal("1 A 7!", output.Trim());
	}

	/// <summary>
	/// Inline assembly retains a register result, evaluated inputs and
	/// machine-state constraints without introducing an implicit store.
	/// </summary>
	[Fact]
	public void InlineAssemblyRetainsOperandsAndUnsafeAuthority()
	{
		var (_, context) = AnalyzeProject("Asm/BoundInlineAsm.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var assembly = Assert.Single(body.Operations.OfType<HirInlineAsm>());
		Assert.Equal(TypeSymbol.Int.Identity, assembly.Type);
		Assert.Equal("mov $1, $0", assembly.Template);
		Assert.Equal(AsmOptions.Volatile, assembly.Options);
		Assert.Equal(new[] { "memory" }, assembly.Clobbers.ToArray());
		Assert.Equal(2, assembly.Operands.Length);
		var output = assembly.Operands[0];
		Assert.Equal("=r", output.Constraint);
		Assert.NotNull(output.Output);
		Assert.Null(output.Input);
		var input = assembly.Operands[1];
		Assert.Equal("r", input.Constraint);
		Assert.Null(input.Output);
		Assert.NotNull(input.Input);
		Assert.IsType<HirLocalReference>(body.GetOperation(input.Input!.Value));
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		var invalid = assembly with { Operands = [output, input with { Constraint = "=r" }] };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(assembly.Id.Ordinal, invalid) }));
		var badClobber = assembly with { Clobbers = ["not_a_register"] };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(assembly.Id.Ordinal, badClobber) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InlineAssemblyPreservesExecution(string optimization)
	{
		const string file = "Asm/BoundInlineAsm.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundInlineAsm", "Asm");
		Assert.Equal(0, runCode);
	}

	[Theory]
	[InlineData("BoundLambdaBodies", "-O0")]
	[InlineData("BoundLambdaBodies", "-O3")]
	[InlineData("BoundNativeDelegate", "-O0")]
	[InlineData("BoundNativeDelegate", "-O3")]
	public void CallableFormationPreservesNativeExecution(string name, string optimization)
	{
		var file = $"Delegates/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary(name, "Delegates");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Selected numeric semantics preserve the original width and sign before
	/// promotion, exact floating payloads, and the target's layout constants.
	/// </summary>
	[Fact]
	public void NumericBodyRetainsPrimitiveOperationsAndConversions()
	{
		var (_, context) = AnalyzeProject("BinaryBinding/Builtins/BoundNumericBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var shift = Assert.Single(body.Operations.OfType<HirBinary>(), operation => operation.Builtin == BuiltinBinaryOperatorKind.ShiftRightLogical);
		Assert.True(shift.UseUnsignedIntegerSemantics);
		Assert.Equal(new HirIntegerEdgeChecks(false, false, true, 8), shift.EdgeChecks);
		var division = Assert.Single(body.Operations.OfType<HirBinary>(), operation => operation.Operator == "/");
		Assert.Equal(TypeSymbol.UInt.Identity, division.OperationType);
		Assert.Equal(new HirIntegerEdgeChecks(true, false, false, 32), division.EdgeChecks);
		Assert.Contains(body.Operations.OfType<HirFloating>(), value => value.Type.Equals(TypeSymbol.Float.Identity) && value.Bits == 0x3fc00000UL);
		Assert.Contains(body.Operations.OfType<HirFloatingConversion>(), conversion => conversion.Kind == BinaryNumericConversionKind.FloatToDouble);
		Assert.Contains(body.Operations.OfType<HirFloatingConversion>(), conversion => conversion.Kind == BinaryNumericConversionKind.IntegerToFloating);
		Assert.Contains(body.Operations.OfType<HirUnary>(), unary => unary.Selection.Kind == ScalarUnaryKind.NumericCast);
		Assert.Contains(body.Operations.OfType<HirCharacter>(), character => character.Value == 'A');
		var layout = Assert.Single(body.Operations.OfType<HirLayoutConstant>());
		Assert.Equal(TypeSymbol.NUInt.Identity, layout.Type);
		Assert.Equal((ulong)context.Target.PointerBytes, layout.Value);
		Assert.Equal(context.Target.PointerBytes * 8, body.NativeIntegerBits);
		var omitted = Assert.Single(body.Operations.OfType<HirDefault>());
		Assert.Equal(TypeSymbol.Float.Identity, omitted.Type);
		Assert.Equal(BoundDefaultArgumentKind.Floating, omitted.Value.Kind);

		var wrong = shift with { EdgeChecks = shift.EdgeChecks with { ValueBitWidth = 32 } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(shift.Id.Ordinal, wrong) }));
		var signed = division with { UseUnsignedIntegerSemantics = false };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(division.Id.Ordinal, signed) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NumericBodyPreservesNativeExecution(string optimization)
	{
		const string file = "BinaryBinding/Builtins/BoundNumericBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNumericBody", "BinaryBinding/Builtins");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Ordinary bodies preserve global declaration identity and logical
	/// projection slots without requiring the finite replay plan.
	/// </summary>
	[Fact]
	public void GlobalAndAggregatePlacesRetainSelectedStorage()
	{
		var (_, context) = AnalyzeProject("Objects/BoundGlobalPlaces.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var global = Assert.Single(body.GlobalStorage.Values);
		Assert.Equal("Total", global.QualifiedName);
		Assert.True(global.IsMutable);
		Assert.All(body.Operations.OfType<HirGlobalPlace>(), place => Assert.Equal(global.Identity, place.Global));
		var projection = Assert.Single(body.Operations.OfType<HirFieldPlace>());
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[projection.Owner]);
		Assert.Equal("Value", shape.Fields[projection.FieldOrdinal].Name);
		var index = Assert.Single(body.Operations.OfType<HirIndexPlace>());
		Assert.Equal(3, index.Extent);
		Assert.Equal(TypeSymbol.Int.Identity, index.Type);

		var invalid = body.Operations.OfType<HirGlobalPlace>().First();
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(invalid.Id.Ordinal, invalid with { IsWritable = false }) }));
		Assert.False(HirVerifier.IsValid(body with { GlobalStorage = body.GlobalStorage.Clear() }));
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(index.Id.Ordinal, index with { Extent = 4 }) }));
	}

	/// <summary>
	/// Foreign scalar storage preserves the selected import and requires the
	/// original unsafe authority for both reads and writes.
	/// </summary>
	[Fact]
	public void ForeignScalarPlacesRetainLinkageAndUnsafeAuthority()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/ForeignGlobalStandalone.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "ReadWrite");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.True(body.AllowsUnsafe);
		var version = Assert.Single(body.GlobalStorage.Values, storage => storage.QualifiedName == "Version");
		var error = Assert.Single(body.GlobalStorage.Values, storage => storage.QualifiedName == "Error");
		Assert.True(version.IsForeign);
		Assert.False(version.IsMutable);
		Assert.True(error.IsMutable);
		var linkage = Assert.IsType<HirForeignGlobalLinkage>(version.ForeignLinkage);
		Assert.Equal("native", linkage.Library);
		Assert.Equal("native_version", linkage.Symbol);
		Assert.Equal("C", linkage.CallingConvention);
		Assert.False(linkage.IsByteBoolean);
		Assert.Equal("native_error", error.ForeignLinkage!.Symbol);
		Assert.Equal(3, body.Operations.OfType<HirGlobalPlace>().Count());

		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		Assert.False(HirVerifier.IsValid(body with
		{
			GlobalStorage = body.GlobalStorage.SetItem(version.Identity, version with { ForeignLinkage = null })
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			GlobalStorage = body.GlobalStorage.SetItem(version.Identity, version with
			{
				ForeignLinkage = linkage with { IsByteBoolean = true }
			})
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GlobalAndAggregatePlacesPreserveNativeExecution(string optimization)
	{
		const string file = "Objects/BoundGlobalPlaces.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundGlobalPlaces", "Objects");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A user operator preserves the exact associated declaration, ordered
	/// arguments and selected numeric promotion without a second lookup.
	/// </summary>
	[Fact]
	public void UserBinaryBodyRetainsSelectedCallableAndConversion()
	{
		var (units, context) = AnalyzeProject("BinaryBinding/Operators/BoundOperatorBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var addition = Assert.Single(body.Operations.OfType<HirUserBinary>(), operation => operation.Operator == "+");
		var multiplication = Assert.Single(body.Operations.OfType<HirUserBinary>(), operation => operation.Operator == "*");
		var selected = Assert.Single(context.ResolvedBinaryExpressions.Values, operation => operation.IsUserDefined && operation.Operator == "*");
		Assert.Equal(context.GetSelectedCallableIdentity(selected.OperatorOverload!), multiplication.Signature.Callable);
		Assert.NotEqual(addition.Signature.Callable, multiplication.Signature.Callable);
		var unit = Assert.Single(units!, candidate => Path.GetFileName(candidate.Context.FilePath) == "BoundOperatorBody.cvl");
		var extension = Assert.Single(unit.Members.OfType<ExtensionDeclarationSyntax>());
		foreach (var invocation in new[] { addition, multiplication })
		{
			var source = Assert.Single(extension.Operators, candidate => candidate.Operator == invocation.Operator);
			var operatorBody = Assert.IsType<HirBody>(context.GetHirBody(source));
			Assert.True(HirVerifier.IsValid(operatorBody));
			Assert.True(ContainsGeneratedOrigin(operatorBody.Root.Origin,
				HirGeneratedPurpose.OperatorBody, HirGeneratedRole.OperatorBody));
			Assert.Equal(invocation.Signature.Callable, operatorBody.Signature.Callable);
			Assert.Equal(invocation.Signature.ReturnType, operatorBody.Signature.ReturnType);
		}

		Assert.Equal(addition.Type, multiplication.Type);
		Assert.Equal(TypeSymbol.Float.Identity, multiplication.Signature.Parameters[1].Type);
		var conversion = Assert.IsType<HirFloatingConversion>(body.GetOperation(multiplication.Right));
		Assert.Equal(BinaryNumericConversionKind.IntegerToFloating, conversion.Kind);
		Assert.Equal(TypeSymbol.Int.Identity, conversion.SourceType);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(multiplication.Id.Ordinal, multiplication with { Right = multiplication.Left })
		}));
	}

	/// <summary>
	/// Enum operations retain the nominal declaration and the capability
	/// that authorizes flags bitwise operations, not just the storage width.
	/// </summary>
	[Fact]
	public void EnumBodyRetainsNominalOperationsAndFlagsCapability()
	{
		var (_, context) = AnalyzeProject("BinaryBinding/Operators/BoundOperatorBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "CheckEnums");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var flags = Assert.Single(body.Operations.OfType<HirBinary>(), operation => operation.Builtin == BuiltinBinaryOperatorKind.FlagsBitwise);
		var shape = Assert.IsType<HirEnumShape>(body.StorageShapes[flags.OperationType]);
		Assert.True(shape.IsFlags);
		Assert.Equal(TypeSymbol.Byte.Identity, shape.Storage);
		Assert.Equal(shape.Type, flags.Type);
		Assert.Equal(2, body.Operations.OfType<HirBinary>().Count(operation => operation.Builtin == BuiltinBinaryOperatorKind.EnumComparison));

		var discard = Assert.Single(body.Operations.OfType<HirDiscard>());
		var discardedCall = Assert.IsType<HirCall>(body.GetOperation(discard.Value));
		var statement = Assert.Single(body.Operations.OfType<HirExpressionStatement>());
		var statementCall = Assert.IsType<HirCall>(body.GetOperation(statement.Value));
		Assert.IsType<HirEnumShape>(body.StorageShapes[discardedCall.Type]);
		Assert.Equal(discardedCall.Type, statementCall.Type);
		Assert.Equal(discardedCall.Signature.Callable, statementCall.Signature.Callable);
		Assert.NotEqual(discardedCall.Id, statementCall.Id);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(flags.Id.Ordinal, flags with { Operator = "+" })
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			StorageShapes = body.StorageShapes.SetItem(shape.Type, shape with { IsFlags = false })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OperatorBodyPreservesNativeExecution(string optimization)
	{
		const string file = "BinaryBinding/Operators/BoundOperatorBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundOperatorBody", "BinaryBinding/Operators");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Slice views retain their backing place, dynamic extent, original
	/// index width and selected detached foreach binding.
	/// </summary>
	[Fact]
	public void SliceBodyRetainsViewBoundsAndIteration()
	{
		var (_, context) = AnalyzeProject("Collections/BoundSlicePlaces.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "SumSlice");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var slice = Assert.IsType<HirSliceShape>(body.StorageShapes[body.Signature.Parameters[0].Type]);
		Assert.Equal(TypeSymbol.Int.Identity, slice.Element);
		var length = Assert.Single(body.Operations.OfType<HirSliceLength>());
		Assert.Equal(TypeSymbol.Int.Identity, length.Type);
		var index = Assert.Single(body.Operations.OfType<HirSliceIndexPlace>());
		Assert.Equal(TypeSymbol.Long.Identity, index.IndexType);
		Assert.Equal(TypeSymbol.Int.Identity, index.Type);
		var loop = Assert.Single(body.Operations.OfType<HirForeach>());
		Assert.Null(loop.Selection.Extent);
		Assert.Equal(slice.Type, loop.Selection.Collection);

		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(index.Id.Ordinal, index with { IndexType = TypeSymbol.Int.Identity })
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(loop.Id.Ordinal, loop with { Selection = loop.Selection with { Extent = 3 } })
		}));

		var caller = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "RunSlice");
		var callerBody = Assert.IsType<HirBody>(context.GetHirBody(caller));
		var view = Assert.Single(callerBody.Operations.OfType<HirSliceFromArray>());
		Assert.Equal(3, view.Extent);
		Assert.IsType<HirLocalPlace>(callerBody.GetOperation(view.Array));
		var invocation = Assert.Single(callerBody.Operations.OfType<HirCall>());
		Assert.Equal(CallArgumentConversionKind.ArrayToSlice, invocation.Selection.Arguments[0].Conversion!.Kind);
		Assert.Equal(view.Id, invocation.Arguments[0]);
		Assert.False(HirVerifier.IsValid(callerBody with
		{
			Operations = callerBody.Operations.SetItem(view.Id.Ordinal, view with { Extent = 4 })
		}));
	}

	/// <summary>
	/// Raw indexing preserves the actual integer width and requires unsafe
	/// capability for both reading and writing, without a slice bounds plan.
	/// </summary>
	[Fact]
	public void RawIndexBodyRetainsUncheckedPlaceAndUnsafeCapability()
	{
		var (_, context) = AnalyzeProject("Collections/BoundSlicePlaces.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "ReadRaw");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(body.AllowsUnsafe);
		Assert.True(HirVerifier.IsValid(body));

		var pointer = Assert.IsType<HirRawPointerShape>(body.StorageShapes[body.Signature.Parameters[0].Type]);
		Assert.Equal(TypeSymbol.Int.Identity, pointer.Element);
		Assert.Equal(HirPassingMode.RawPointer, body.Signature.Parameters[0].PassingMode);
		var projections = body.Operations.OfType<HirRawIndexPlace>().ToArray();
		Assert.Equal(2, projections.Length);
		Assert.All(projections, projection =>
		{
			Assert.True(projection.IsWritable);
			Assert.Equal(TypeSymbol.Long.Identity, projection.IndexType);
			Assert.Equal(pointer.Element, projection.Type);
		});
		Assert.Single(body.Operations.OfType<HirAssignment>());
		Assert.Single(body.Operations.OfType<HirLoad>());
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		var index = projections[0];
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(index.Id.Ordinal, index with { IndexType = TypeSymbol.Int.Identity })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SliceAndRawIndexBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Collections/BoundSlicePlaces.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundSlicePlaces", "Collections");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Data addresses, raw stepping, reinterpretation and dereference retain
	/// distinct typed operations and the original unsafe region.
	/// </summary>
	[Fact]
	public void RawPointerBodyRetainsAddressCastAndStepping()
	{
		var (_, context) = AnalyzeProject("BinaryBinding/Builtins/BoundRawPointerBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(body.AllowsUnsafe);
		Assert.True(HirVerifier.IsValid(body));

		var address = Assert.Single(body.Operations.OfType<HirRawAddress>());
		var backing = Assert.IsType<HirLocalPlace>(body.GetOperation(address.Place));
		var array = Assert.IsType<HirArrayShape>(body.StorageShapes[backing.Type]);
		Assert.Equal(3, array.Extent);
		var casts = body.Operations.OfType<HirRawCast>().ToArray();
		Assert.Contains(casts, cast => cast.Kind == HirRawCastKind.Reinterpret);
		Assert.Contains(casts, cast => cast.Kind == HirRawCastKind.PointerToInteger);
		Assert.Contains(casts, cast => cast.Kind == HirRawCastKind.IntegerToPointer);
		var reversed = Assert.Single(body.Operations.OfType<HirRawBinary>(), operation => operation.Builtin == BuiltinBinaryOperatorKind.RawPointerAddReversed);
		Assert.Equal(TypeSymbol.Long.Identity, Assert.IsAssignableFrom<HirValue>(body.GetOperation(reversed.Left)).Type);
		Assert.Contains(body.Operations.OfType<HirRawBinary>(), operation => operation.Builtin == BuiltinBinaryOperatorKind.RawPointerAdd);
		Assert.Contains(body.Operations.OfType<HirRawBinary>(), operation => operation.Builtin == BuiltinBinaryOperatorKind.RawPointerSubtract);
		Assert.Single(body.Operations.OfType<HirRawNull>());
		Assert.Contains(body.Operations.OfType<HirRawDereferencePlace>(), place => place.IsWritable);
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(reversed.Id.Ordinal, reversed with { Builtin = BuiltinBinaryOperatorKind.RawPointerAdd })
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(address.Id.Ordinal, address with { Type = TypeSymbol.Int.Identity })
		}));
	}

	/// <summary>
	/// Raw pointer globals use the selected storage identity before indexing
	/// or dereferencing, independently of the origin of the pointer value.
	/// </summary>
	[Fact]
	public void RawPointerGlobalRetainsStorageAndPointee()
	{
		var (_, context) = AnalyzeProject("BinaryBinding/Builtins/BoundRawPointerBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "CalculateGlobal");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var storage = Assert.Single(body.GlobalStorage.Values, global => global.QualifiedName == "GlobalPointer");
		var shape = Assert.IsType<HirRawPointerShape>(body.StorageShapes[storage.Type]);
		Assert.Equal(TypeSymbol.Int.Identity, shape.Element);
		Assert.True(storage.IsMutable);
		var index = Assert.Single(body.Operations.OfType<HirRawIndexPlace>());
		var dereference = Assert.Single(body.Operations.OfType<HirRawDereferencePlace>());
		foreach (var operand in new[] { index.Pointer, dereference.Pointer })
		{
			var load = Assert.IsType<HirLoad>(body.GetOperation(operand));
			var place = Assert.IsType<HirGlobalPlace>(body.GetOperation(load.Place));
			Assert.Equal(storage.Identity, place.Global);
		}

		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
	}

	[Fact]
	public void ForeignRawPointerGlobalRetainsLinkageAndUnsafeAuthority()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/BoundForeignRawPointer.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Read");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var storage = Assert.Single(body.GlobalStorage.Values);
		Assert.True(storage.IsForeign);
		Assert.Equal("native_pointer", storage.ForeignLinkage!.Symbol);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.IsType<HirRawPointerShape>(body.StorageShapes[storage.Type]).Element);
		var dereference = Assert.Single(body.Operations.OfType<HirRawDereferencePlace>());
		var load = Assert.IsType<HirLoad>(body.GetOperation(dereference.Pointer));
		Assert.Equal(storage.Identity, Assert.IsType<HirGlobalPlace>(body.GetOperation(load.Place)).Global);
		Assert.False(HirVerifier.IsValid(body with { AllowsUnsafe = false }));
		Assert.False(HirVerifier.IsValid(body with { GlobalStorage = body.GlobalStorage.SetItem(storage.Identity, storage with { ForeignLinkage = null }) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void RawPointerBodyPreservesNativeExecution(string optimization)
	{
		const string file = "BinaryBinding/Builtins/BoundRawPointerBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundRawPointerBody", "BinaryBinding/Builtins");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Unary overloads, enum conversions and complement preserve the selected
	/// declaration and the exact storage and checked-cast contracts.
	/// </summary>
	[Fact]
	public void UnaryBodyRetainsOverloadAndEnumModes()
	{
		var (_, context) = AnalyzeProject("Enums/BoundUnaryAndCompound.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		HirBody Body(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}

		var user = Assert.Single(Body("Negate").Operations.OfType<HirUserUnary>());
		var selected = Assert.Single(context.ResolvedUserUnaryExpressions.Values);
		Assert.Equal(context.GetSelectedCallableIdentity(selected.Target), user.Signature.Callable);
		Assert.Equal("-", user.Operator);

		var checkedBody = Body("Checked");
		var checkedCast = Assert.Single(checkedBody.Operations.OfType<HirEnumUnary>());
		Assert.Equal(EnumUnaryKind.CheckedIntegerToEnum, checkedCast.Kind);
		var option = Assert.IsType<HirOptionShape>(checkedBody.StorageShapes[checkedCast.Type]);
		Assert.Equal(checkedCast.Enum, option.Payload);
		Assert.Equal(TypeSymbol.Byte.Identity, Assert.IsType<HirEnumShape>(checkedBody.StorageShapes[checkedCast.Enum]).Storage);

		var rawBody = Body("Unchecked");
		var raw = Assert.Single(rawBody.Operations.OfType<HirEnumUnary>());
		Assert.Equal(EnumUnaryKind.UncheckedIntegerToEnum, raw.Kind);
		Assert.False(HirVerifier.IsValid(rawBody with { AllowsUnsafe = false }));

		var flagsBody = Body("Invert");
		var complement = Assert.Single(flagsBody.Operations.OfType<HirEnumUnary>());
		Assert.Equal(EnumUnaryKind.FlagsComplement, complement.Kind);
		Assert.Equal(unchecked((long)0x8000000000000001UL), complement.Mask);
		Assert.False(HirVerifier.IsValid(flagsBody with
		{
			Operations = flagsBody.Operations.SetItem(complement.Id.Ordinal, complement with { Mask = 1 })
		}));
	}

	/// <summary>
	/// The compound destination is evaluated once before the right operand,
	/// and the operation retains the original integer edge obligations.
	/// </summary>
	[Fact]
	public void CompoundBodyRetainsSingleEvaluationAndGuards()
	{
		var (_, context) = AnalyzeProject("Enums/BoundUnaryAndCompound.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Compound");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var compound = Assert.Single(body.Operations.OfType<HirCompoundAssignment>());
		var destination = Assert.IsType<HirIndexPlace>(body.GetOperation(compound.Place));
		Assert.IsType<HirCall>(body.GetOperation(destination.Index));
		Assert.Single(body.Operations.OfType<HirCall>());
		Assert.Equal(BuiltinBinaryOperatorKind.ShiftLeft, compound.Builtin);
		Assert.Equal(new HirIntegerEdgeChecks(false, false, true, 32), compound.EdgeChecks);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(compound.Id.Ordinal, compound with { EdgeChecks = default })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void UnaryAndCompoundBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Enums/BoundUnaryAndCompound.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundUnaryAndCompound", "Enums");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// String HIR preserves static materialization, selected comparison and
	/// character-storage argument views without inventing dynamic concatenation.
	/// </summary>
	[Fact]
	public void StringBodyRetainsConstantAndComparisonContracts()
	{
		var (_, context) = AnalyzeProject("Strings/BoundStringBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		HirBody Body(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}

		var text = Assert.Single(Body("Label").Operations.OfType<HirString>());
		Assert.Equal("cvolo", text.Value);
		var named = Assert.Single(Body("Name").Operations.OfType<HirString>());
		Assert.Equal("value", named.Value);

		var comparisonBody = Body("Different");
		var comparison = Assert.Single(comparisonBody.Operations.OfType<HirStringComparison>());
		Assert.Equal("!=", comparison.Operator);
		Assert.False(HirVerifier.IsValid(comparisonBody with
		{
			Operations = comparisonBody.Operations.SetItem(comparison.Id.Ordinal, comparison with { Operator = "+" })
		}));

		var viewBody = Body("ArrayView");
		var view = Assert.Single(viewBody.Operations.OfType<HirStringView>());
		Assert.Equal(CallArgumentConversionKind.ArrayToString, view.Kind);
		Assert.IsType<HirLocalPlace>(viewBody.GetOperation(view.Storage));
		Assert.False(HirVerifier.IsValid(viewBody with
		{
			Operations = viewBody.Operations.SetItem(view.Id.Ordinal, view with { Kind = CallArgumentConversionKind.SliceToString })
		}));

		var sliceView = Assert.Single(Body("SliceView").Operations.OfType<HirStringView>());
		Assert.Equal(CallArgumentConversionKind.SliceToString, sliceView.Kind);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StringBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Strings/BoundStringBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundStringBody", "Strings");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Tagged formation and ordered dispatch retain nominal variant slots,
	/// arm-local payloads and a distinct switch exit.
	/// </summary>
	[Fact]
	public void UnionBodyRetainsVariantIdentityAndSwitchScope()
	{
		var (_, context) = AnalyzeProject("Unions/BoundUnionDispatch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		HirBody Body(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}

		var construct = Body("Make");
		var value = Assert.Single(construct.Operations.OfType<HirUnionValue>());
		var shape = Assert.IsType<HirUnionShape>(construct.StorageShapes[value.Type]);
		Assert.Equal(0, value.VariantOrdinal);
		Assert.Equal(TypeSymbol.Int.Identity, shape.Variants[0].Type);
		Assert.Equal(TypeSymbol.Void.Identity, shape.Variants[1].Type);

		var testBody = Body("HasNumber");
		var test = Assert.Single(testBody.Operations.OfType<HirVariantTest>());
		Assert.Equal(0, test.VariantOrdinal);
		Assert.False(HirVerifier.IsValid(testBody with
		{
			Operations = testBody.Operations.SetItem(test.Id.Ordinal, test with { VariantOrdinal = 3 })
		}));

		var dispatchBody = Body("Read");
		var dispatch = Assert.Single(dispatchBody.Operations.OfType<HirSwitch>());
		Assert.Equal(2, dispatch.Arms.Length);
		Assert.False(dispatch.TrapUnmatched);
		var binding = Assert.IsType<HirLocalId>(dispatch.Arms[0].Binding);
		Assert.Equal(TypeSymbol.Int.Identity, dispatchBody.Locals[binding.Ordinal].Type);
		Assert.Equal(dispatch.Exit, Assert.Single(dispatchBody.Operations.OfType<HirJump>()).Target);
		Assert.False(HirVerifier.IsValid(dispatchBody with
		{
			Operations = dispatchBody.Operations.SetItem(dispatch.Id.Ordinal, dispatch with
			{
				Arms = dispatch.Arms.SetItem(1, dispatch.Arms[1] with { Binding = binding })
			})
		}));

		var enumBody = Body("ReadState");
		var enumDispatch = Assert.Single(enumBody.Operations.OfType<HirSwitch>());
		Assert.True(enumDispatch.TrapUnmatched);
		Assert.False(HirVerifier.IsValid(enumBody with
		{
			Operations = enumBody.Operations.SetItem(enumDispatch.Id.Ordinal, enumDispatch with { TrapUnmatched = false })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void UnionDispatchBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Unions/BoundUnionDispatch.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundUnionDispatch", "Unions");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// A direct payload replacement is not a read of the active variant.
	/// Reads and compound modification retain the logical payload place.
	/// </summary>
	[Fact]
	public void UnionPayloadBodyDistinguishesReplacementFromAccess()
	{
		var (_, context) = AnalyzeProject("Unions/BoundUnionPayload.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var stores = body.Operations.OfType<HirUnionStore>().ToArray();
		Assert.Equal(2, stores.Length);
		var textPlace = Assert.IsType<HirUnionPayloadPlace>(body.GetOperation(stores[0].Place));
		Assert.Equal(1, textPlace.VariantOrdinal);
		Assert.Equal(TypeSymbol.String.Identity, textPlace.Type);
		var numberPlace = Assert.IsType<HirUnionPayloadPlace>(body.GetOperation(stores[1].Place));
		Assert.Equal(0, numberPlace.VariantOrdinal);

		var update = Assert.Single(body.Operations.OfType<HirCompoundAssignment>());
		Assert.IsType<HirUnionPayloadPlace>(body.GetOperation(update.Place));
		Assert.Contains(body.Operations.OfType<HirLoad>(), load => body.GetOperation(load.Place) is HirUnionPayloadPlace);

		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(stores[0].Id.Ordinal,
				new HirAssignment(stores[0].Id, stores[0].Origin, stores[0].Place, stores[0].Value))
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(textPlace.Id.Ordinal, textPlace with { VariantOrdinal = 0 })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void UnionPayloadBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Unions/BoundUnionPayload.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundUnionPayload", "Unions");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Reference dispatch retains the original union loan and its payload capability.
	/// </summary>
	[Fact]
	public void ReferenceSwitchBodyRetainsPayloadLoan()
	{
		var (_, context) = AnalyzeProject("Unions/BoundReferenceSwitch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		HirBody Body(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}

		var mutable = Body("Update");
		var dispatch = Assert.Single(mutable.Operations.OfType<HirSwitch>());
		Assert.True(Assert.IsType<HirBorrow>(mutable.GetOperation(dispatch.Subject)).IsMutable);
		var binding = Assert.IsType<HirLocalId>(dispatch.Arms[0].Binding);
		var shape = Assert.IsType<HirReferenceShape>(mutable.StorageShapes[mutable.Locals[binding.Ordinal].Type]);
		Assert.True(shape.IsMutable);
		Assert.Equal(TypeSymbol.Int.Identity, shape.Referent);
		var store = Assert.Single(mutable.Operations.OfType<HirAssignment>());
		Assert.IsType<HirDereferencePlace>(mutable.GetOperation(store.Place));
		Assert.False(HirVerifier.IsValid(mutable with
		{
			Locals = mutable.Locals.SetItem(binding.Ordinal, mutable.Locals[binding.Ordinal] with { Type = TypeSymbol.Int.Identity })
		}));

		var read = Body("ReadPayload");
		var readDispatch = Assert.Single(read.Operations.OfType<HirSwitch>());
		Assert.False(Assert.IsType<HirBorrow>(read.GetOperation(readDispatch.Subject)).IsMutable);
		var readBinding = Assert.IsType<HirLocalId>(readDispatch.Arms[0].Binding);
		Assert.False(Assert.IsType<HirReferenceShape>(read.StorageShapes[read.Locals[readBinding.Ordinal].Type]).IsMutable);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ReferenceSwitchBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Unions/BoundReferenceSwitch.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundReferenceSwitch", "Unions");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Nullable reference Options keep their nominal shape and extract the
	/// existing loan, including when the container itself is borrowed.
	/// </summary>
	[Fact]
	public void NpoBodyRetainsInnerReferenceAndMatchedEdge()
	{
		var (_, context) = AnalyzeProject("NPO/BoundNullablePatterns.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		HirBody Body(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}

		var matched = Body("Match");
		var option = Assert.Single(matched.StorageShapes.Values.OfType<HirOptionShape>());
		Assert.True(option.IsNpo);
		var payload = Assert.IsType<HirReferenceShape>(matched.StorageShapes[option.Payload]);
		Assert.Equal(TypeSymbol.Int.Identity, payload.Referent);
		var some = Assert.Single(matched.Operations.OfType<HirOptionValue>());
		Assert.IsType<HirBorrow>(matched.GetOperation(some.Payload!.Value));
		var branch = Assert.Single(matched.Operations.OfType<HirIf>());
		var binding = Assert.IsType<HirLocalId>(branch.PatternBinding);
		Assert.Equal(option.Payload, matched.Locals[binding.Ordinal].Type);
		Assert.False(HirVerifier.IsValid(matched with
		{
			StorageShapes = matched.StorageShapes.SetItem(option.Type, option with { IsNpo = false })
		}));

		var switched = Body("Dispatch");
		var dispatch = Assert.Single(switched.Operations.OfType<HirSwitch>());
		var inner = Assert.IsType<HirLocalId>(dispatch.Arms[0].Binding);
		var shape = Assert.IsType<HirOptionShape>(switched.StorageShapes[dispatch.SubjectType]);
		Assert.Equal(shape.Payload, switched.Locals[inner.Ordinal].Type);
		Assert.IsType<HirBorrow>(switched.GetOperation(dispatch.Subject));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NpoBodyPreservesNativeExecution(string optimization)
	{
		const string file = "NPO/BoundNullablePatterns.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNullablePatterns", "NPO");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A resource declaration retains the destructor and its lexical exit
	/// obligation; replacement consumes the existing ownership decision.
	/// </summary>
	[Fact]
	public void OwnedLocalBodyRetainsReplacementAndReverseCleanup()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundOwnedLocals.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var shape = Assert.Single(body.StorageShapes.Values.OfType<HirStructShape>());
		Assert.NotNull(shape.Destructor);
		var replacement = Assert.Single(body.Operations.OfType<HirOwnedReplace>());
		Assert.Equal(shape.Destructor, replacement.Destructor);
		Assert.Equal(Cvolo.Analysis.Ownership.DestinationCleanupPlan.WholeLive, replacement.Cleanup);
		var declarations = body.Operations.OfType<HirDeclaration>().ToArray();
		Assert.Equal(2, declarations.Length);
		Assert.Equal(new[] { declarations[1].Local, declarations[0].Local }, body.Root.OwnedCleanup);
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { OwnedCleanup = [] } }));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(replacement.Id.Ordinal, replacement with
			{
				Cleanup = Cvolo.Analysis.Ownership.DestinationCleanupPlan.None
			})
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwnedLocalBodyPreservesNativeExecution(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundOwnedLocals.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundOwnedLocals", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n3\n2", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Whole resource transfer is distinct from loading a copy. Parameters
	/// are registered for cleanup, and returned owners leave the callee.
	/// </summary>
	[Fact]
	public void OwnedTransferRetainsMovesAndParameterCleanup()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundOwnedTransfer.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		HirBody Body(string name)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			return body;
		}

		var consume = Body("ConsumeOwner");
		Assert.Equal(Assert.Single(consume.Locals).Id, Assert.Single(consume.Root.OwnedCleanup));

		var make = Body("MakeOwner");
		var returned = Assert.Single(make.Operations.OfType<HirReturn>());
		Assert.IsType<HirOwnedMove>(make.GetOperation(returned.Value!.Value));

		var calculate = Body("Calculate");
		var moves = calculate.Operations.OfType<HirOwnedMove>().ToArray();
		Assert.Equal(3, moves.Length);
		var replacement = Assert.Single(calculate.Operations.OfType<HirOwnedReplace>());
		Assert.IsType<HirOwnedMove>(calculate.GetOperation(replacement.Value));
		var consumeTarget = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "ConsumeOwner").Value;
		var consumeIdentity = context.GetSelectedCallableIdentity(consumeTarget);
		var call = Assert.Single(calculate.Operations.OfType<HirCall>(), call => call.Signature.Callable.Equals(consumeIdentity));
		Assert.IsType<HirOwnedMove>(calculate.GetOperation(Assert.Single(call.Arguments)));

		var move = moves[0];
		var source = Assert.IsType<HirLocalPlace>(calculate.GetOperation(move.Place));
		Assert.False(HirVerifier.IsValid(calculate with
		{
			Operations = calculate.Operations.SetItem(move.Id.Ordinal, new HirLoad(move.Id, move.Origin, move.Type, source.Id))
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwnedTransferPreservesNativeExecution(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundOwnedTransfer.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundOwnedTransfer", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// A field move from a destructor-free owning aggregate retains its
	/// logical field place; the moved owner remains registered for cleanup.
	/// </summary>
	[Fact]
	public void PartialOwnedFieldBodyRetainsSelectedMovePath()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundPartialOwner.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var pair = Assert.Single(body.Locals, local => body.StorageShapes.GetValueOrDefault(local.Type) is HirStructShape { Destructor: null });
		var moves = body.Operations.OfType<HirOwnedMove>().ToArray();
		var extracted = Assert.Single(moves);
		var field = Assert.IsType<HirFieldPlace>(body.GetOperation(extracted.Place));
		Assert.Equal(0, field.FieldOrdinal);
		Assert.Equal(pair.Id, Assert.IsType<HirLocalPlace>(body.GetOperation(field.Receiver)).Local);
		Assert.Equal(new[] { body.Locals[1].Id, pair.Id }, body.Root.OwnedCleanup);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(extracted.Id.Ordinal,
				new HirLoad(extracted.Id, extracted.Origin, extracted.Type, extracted.Place))
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(field.Id.Ordinal, field with { Owner = extracted.Type })
		}));

		var called = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "MoveIntoCall");
		var callBody = Assert.IsType<HirBody>(context.GetHirBody(called));
		Assert.True(HirVerifier.IsValid(callBody));
		var consumer = Assert.Single(callBody.Operations.OfType<HirCall>());
		var consumed = Assert.IsType<HirOwnedMove>(callBody.GetOperation(Assert.Single(consumer.Arguments)));
		Assert.IsType<HirFieldPlace>(callBody.GetOperation(consumed.Place));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void PartialOwnedFieldPreservesNativeExecution(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundPartialOwner.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundPartialOwner", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n3\n4", output.Trim().Replace("\r\n", "\n"));
	}


	/// <summary>
	/// Fixed resource-array extraction retains its selected index place,
	/// while the owning array remains registered for lexical cleanup.
	/// </summary>
	[Fact]
	public void FixedOwnedArrayBodyRetainsSelectedMoves()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundFixedOwnedArray.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var owner = Assert.Single(body.Locals, local => body.StorageShapes.GetValueOrDefault(local.Type) is HirArrayShape);
		var formation = Assert.Single(body.Operations.OfType<HirArrayValue>());
		Assert.Equal(2, formation.Elements.Length);
		var moves = body.Operations.OfType<HirOwnedMove>().ToArray();
		Assert.Equal(2, moves.Length);
		for (var ordinal = 0; ordinal < moves.Length; ordinal++)
		{
			var place = Assert.IsType<HirIndexPlace>(body.GetOperation(moves[ordinal].Place));
			Assert.Equal(owner.Id, Assert.IsType<HirLocalPlace>(body.GetOperation(place.Receiver)).Local);
			Assert.Equal((ulong)ordinal, Assert.IsType<HirInteger>(body.GetOperation(place.Index)).Value);
		}

		Assert.Equal(new[] { body.Locals[1].Id, owner.Id }, body.Root.OwnedCleanup);
		var first = moves[0];
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(first.Id.Ordinal,
				new HirLoad(first.Id, first.Origin, first.Type, first.Place))
		}));

		var indexed = Assert.IsType<HirIndexPlace>(body.GetOperation(first.Place));
		var subscript = Assert.IsType<HirInteger>(body.GetOperation(indexed.Index));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(subscript.Id.Ordinal, subscript with { Value = 2 })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FixedOwnedArrayPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundFixedOwnedArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundFixedOwnedArray", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Fixed array initialization and replacement retain the runtime liveness
	/// obligation instead of treating a preceding branch as unconditional.
	/// </summary>
	[Fact]
	public void ConditionalOwnedArrayBodyRetainsCleanupObligation()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundConditionalOwnedArray.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var owner = Assert.Single(body.Operations.OfType<HirDeclaration>());
		Assert.Null(owner.Initializer);
		Assert.Equal(owner.Local, Assert.Single(body.Root.OwnedCleanup));

		var replacements = body.Operations.OfType<HirOwnedReplace>().ToArray();
		Assert.Equal(3, replacements.Length);
		foreach (var replacement in replacements)
		{
			var place = Assert.IsType<HirIndexPlace>(body.GetOperation(replacement.Place));
			Assert.Equal(owner.Local, Assert.IsType<HirLocalPlace>(body.GetOperation(place.Receiver)).Local);
			Assert.True(replacement.Place.Ordinal < replacement.Value.Ordinal);
			Assert.Equal(Cvolo.Analysis.Ownership.DestinationOwnershipState.Conditional, replacement.PreviousState);
			Assert.Equal(Cvolo.Analysis.Ownership.DestinationCleanupPlan.ConditionalProjectionAware, replacement.Cleanup);
		}

		var selected = replacements[1];
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(selected.Id.Ordinal, selected with
			{
				PreviousState = Cvolo.Analysis.Ownership.DestinationOwnershipState.Unavailable,
				Cleanup = Cvolo.Analysis.Ownership.DestinationCleanupPlan.None
			})
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalOwnedArrayPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundConditionalOwnedArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundConditionalOwnedArray", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n3\n2\n3\n2", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// The compiler-owned query, dynamic destination and consuming read
	/// refer to the same lexical array and preserve the selected index.
	/// </summary>
	[Fact]
	public void DynamicOwnedArrayBodyRetainsRuntimeSelections()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundDynamicOwnedArray.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var owner = Assert.Single(body.Locals, local => body.StorageShapes.GetValueOrDefault(local.Type) is HirArrayShape);
		var replacements = body.Operations.OfType<HirOwnedReplace>().ToArray();
		Assert.Equal(2, replacements.Length);
		foreach (var replacement in replacements)
		{
			Assert.True(replacement.RuntimeSelected);
			Assert.Equal(Cvolo.Analysis.Ownership.DestinationCleanupPlan.ConditionalProjectionAware, replacement.Cleanup);
			var place = Assert.IsType<HirIndexPlace>(body.GetOperation(replacement.Place));
			Assert.Equal(owner.Id, Assert.IsType<HirLocalPlace>(body.GetOperation(place.Receiver)).Local);
			Assert.IsType<HirLocalReference>(body.GetOperation(place.Index));
		}

		var queries = body.Operations.OfType<HirIsLive>().ToArray();
		Assert.Equal(3, queries.Length);
		Assert.All(queries, candidate =>
		{
			Assert.Equal(owner.Id, candidate.Array);
			Assert.Equal(2, candidate.Extent);
		});

		var move = Assert.Single(body.Operations.OfType<HirOwnedMove>(), candidate => candidate.RuntimeSelected);
		var indexed = Assert.IsType<HirIndexPlace>(body.GetOperation(move.Place));
		Assert.Equal(owner.Id, Assert.IsType<HirLocalPlace>(body.GetOperation(indexed.Receiver)).Local);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(move.Id.Ordinal, move with { RuntimeSelected = false })
		}));

		var query = queries[0];
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(query.Id.Ordinal, query with { Extent = 3 })
		}));

		var replacementToCorrupt = replacements[0];
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(replacementToCorrupt.Id.Ordinal, replacementToCorrupt with { RuntimeSelected = false })
		}));

		var orderDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "CalculateOrder");
		var orderBody = Assert.IsType<HirBody>(context.GetHirBody(orderDeclaration));
		Assert.True(HirVerifier.IsValid(orderBody));
		var orderedReplacement = Assert.Single(orderBody.Operations.OfType<HirOwnedReplace>());
		var destination = Assert.IsType<HirIndexPlace>(orderBody.GetOperation(orderedReplacement.Place));
		var formation = Assert.IsType<HirStructValue>(orderBody.GetOperation(orderedReplacement.Value));
		var indexCall = Assert.IsType<HirCall>(orderBody.GetOperation(destination.Index));
		var sourceCall = Assert.IsType<HirCall>(orderBody.GetOperation(Assert.Single(formation.Fields).Value));
		Assert.Equal(2, orderBody.Operations.OfType<HirCall>().Count());
		Assert.True(indexCall.Id.Ordinal < sourceCall.Id.Ordinal);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DynamicOwnedArrayPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundDynamicOwnedArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundDynamicOwnedArray", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n10\n20\n3", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Return and replacement retain both selected field slots rather than
	/// converting a nested consuming read into an ordinary aggregate load.
	/// </summary>
	[Theory]
	[InlineData("ReturnNested")]
	[InlineData("ReplaceFromNested")]
	public void NestedOwnedBodyRetainsSelectedFieldPath(string name)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundNestedOwnedFields.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var move = Assert.Single(body.Operations.OfType<HirOwnedMove>());
		var field = Assert.IsType<HirFieldPlace>(body.GetOperation(move.Place));
		var parent = Assert.IsType<HirFieldPlace>(body.GetOperation(field.Receiver));
		var owner = Assert.IsType<HirLocalPlace>(body.GetOperation(parent.Receiver));
		Assert.Equal(0, field.FieldOrdinal);
		Assert.Equal(0, parent.FieldOrdinal);
		Assert.Contains(owner.Local, body.Root.OwnedCleanup);

		if (name == "ReturnNested")
		{
			Assert.Equal(move.Id, Assert.Single(body.Operations.OfType<HirReturn>()).Value);
		}
		else
		{
			var replacement = Assert.Single(body.Operations.OfType<HirOwnedReplace>());
			Assert.Equal(move.Id, replacement.Value);
			Assert.True(replacement.Place.Ordinal < move.Id.Ordinal);
		}

		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(move.Id.Ordinal, new HirLoad(move.Id, move.Origin, move.Type, move.Place))
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedOwnedFieldsPreserveNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundNestedOwnedFields.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundNestedOwnedFields", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("2\n3\n7\n4\n5\n6\n1", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// A sibling transfer is disjoint; replacing its partially moved owner
	/// retains recursive cleanup instead of inventing a whole-user destructor.
	/// </summary>
	[Fact]
	public void OwnedAggregateReplacementRetainsProjectionCleanup()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundOwnedReplacement.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var replacements = body.Operations.OfType<HirOwnedReplace>().ToArray();
		Assert.Equal(2, replacements.Length);
		var field = Assert.IsType<HirFieldPlace>(body.GetOperation(replacements[0].Place));
		var move = Assert.IsType<HirOwnedMove>(body.GetOperation(replacements[0].Value));
		var source = Assert.IsType<HirFieldPlace>(body.GetOperation(move.Place));
		Assert.Equal(0, field.FieldOrdinal);
		Assert.Equal(1, source.FieldOrdinal);
		Assert.NotNull(replacements[0].Destructor);

		var whole = replacements[1];
		Assert.IsType<HirLocalPlace>(body.GetOperation(whole.Place));
		Assert.Null(whole.Destructor);
		Assert.Equal(Cvolo.Analysis.Ownership.DestinationCleanupPlan.ProjectionAware, whole.Cleanup);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(source.Id.Ordinal, source with { FieldOrdinal = field.FieldOrdinal })
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(whole.Id.Ordinal, whole with { Destructor = replacements[0].Destructor })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwnedAggregateReplacementPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundOwnedReplacement.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundOwnedReplacement", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n3\n4", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Resource-bearing tagged shapes retain their selected payload and
	/// cleanup contract even when the replacement has no owned payload.
	/// </summary>
	[Theory]
	[InlineData("CalculateUnion")]
	[InlineData("CalculateOption")]
	[InlineData("CalculateResult")]
	public void OwnedTaggedBodyRetainsTagAwareReplacement(string name)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundOwnedTagged.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var replacement = Assert.Single(body.Operations.OfType<HirOwnedReplace>());
		Assert.Equal(Cvolo.Analysis.Ownership.DestinationCleanupPlan.TagAwareUnionCleanup, replacement.Cleanup);
		Assert.Null(replacement.Destructor);
		Assert.True(replacement.Place.Ordinal < replacement.Value.Ordinal);
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(replacement.Id.Ordinal, replacement with
			{
				Cleanup = Cvolo.Analysis.Ownership.DestinationCleanupPlan.WholeLive
			})
		}));

		if (name == "CalculateUnion")
		{
			Assert.Equal(2, body.Operations.OfType<HirUnionValue>().Count());
			var stores = body.Operations.OfType<HirUnionStore>().ToArray();
			Assert.Equal(3, stores.Length);
			Assert.All(stores, store =>
			{
				Assert.True(store.TagAwareCleanup);
				Assert.True(store.Place.Ordinal < store.Value.Ordinal);
			});

			var store = stores[0];
			Assert.False(HirVerifier.IsValid(body with
			{
				Operations = body.Operations.SetItem(store.Id.Ordinal, store with { TagAwareCleanup = false })
			}));
		}
		else if (name == "CalculateOption")
		{
			Assert.Equal(2, body.Operations.OfType<HirOptionValue>().Count());
		}
		else
		{
			Assert.Equal(2, body.Operations.OfType<HirResultValue>().Count());
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwnedTaggedReplacementPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundOwnedTagged.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundOwnedTagged", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n2\n5\n3\n4", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Legacy exit copies do not become eager HIR calls. Each registration
	/// owns one action and captures the snapshot from its own region.
	/// </summary>
	[Fact]
	public void DeferBodyRetainsRegistrationAndSnapshots()
	{
		var (_, context) = AnalyzeProject("Defer/BoundDeferRegistration.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var outer = Assert.Single(body.Root.Statements.Select(body.GetOperation).OfType<HirDefer>());
		var branch = Assert.Single(body.Operations.OfType<HirIf>());
		var inner = Assert.Single(branch.Then.Statements.Select(body.GetOperation).OfType<HirDefer>());
		Assert.Equal(body.Root.Id, outer.Scope);
		Assert.Equal(branch.Then.Id, inner.Scope);
		Assert.NotEqual(Assert.Single(outer.Captures), Assert.Single(inner.Captures));
		Assert.Equal(2, body.Operations.OfType<HirDefer>().Count());
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(outer.Id.Ordinal, outer with { Scope = inner.Scope })
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(inner.Id.Ordinal, inner with { Captures = outer.Captures })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DeferRegistrationPreservesNativeExitOrder(string optimization)
	{
		const string file = "Defer/BoundDeferRegistration.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundDeferRegistration", "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("2\n9\n1\n3\n4", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// The selected outer target is independent of the executing inner
	/// block. A resource snapshot is an actual consuming local declaration.
	/// </summary>
	[Theory]
	[InlineData("Targeted", true)]
	[InlineData("Captured", false)]
	public void DeferRetainsTargetAndOwnedSnapshot(string name, bool targeted)
	{
		var (_, context) = AnalyzeProject("Defer/BoundDeferTargets.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var registration = Assert.Single(body.Operations.OfType<HirDefer>());
		Assert.Equal(targeted, registration.IsTargeted);

		if (targeted)
		{
			var outer = Assert.Single(body.Operations.OfType<HirBlock>(), block => block.IsBreakTarget);
			Assert.Equal(outer.Body.Id, registration.Scope);
			Assert.Empty(registration.Captures);
			Assert.False(HirVerifier.IsValid(body with
			{
				Operations = body.Operations.SetItem(registration.Id.Ordinal, registration with { Scope = body.Root.Id })
			}));
		}
		else
		{
			var capture = Assert.Single(registration.Captures);
			var snapshot = Assert.Single(body.Operations.OfType<HirDeclaration>(), local => local.Local == capture);
			Assert.IsType<HirOwnedMove>(body.GetOperation(snapshot.Initializer!.Value));
			Assert.Contains(capture, body.Root.OwnedCleanup);
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DeferTargetsPreserveNativeCleanup(string optimization)
	{
		const string file = "Defer/BoundDeferTargets.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundDeferTargets", "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n3\n4\n5\n105", output.Trim().Replace("\r\n", "\n"));
	}

	/// <summary>
	/// Checked Err exits refer to registrations in LIFO order; raw Result
	/// calls do not leave the success region or activate its actions.
	/// </summary>
	[Fact]
	public void CheckedResultRetainsRegisteredDeferActions()
	{
		var (_, context) = AnalyzeProject("Finally/BoundResultErrorDefers.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Run");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var attempt = Assert.Single(body.Operations.OfType<HirTry>());
		Assert.NotNull(attempt.Finally);
		var registrations = attempt.Body.Statements.Select(body.GetOperation).OfType<HirDefer>().ToArray();
		var steps = attempt.Body.Statements.Select(body.GetOperation).OfType<HirTryStep>().ToArray();
		Assert.Equal(3, registrations.Length);
		Assert.Equal(3, steps.Length);
		Assert.Equal(registrations[0].Id, Assert.Single(steps[0].ErrorDefers));
		Assert.Empty(steps[1].ErrorDefers);
		Assert.Equal(new[] { registrations[1].Id, registrations[0].Id }, steps[2].ErrorDefers.ToArray());

		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(steps[2].Id.Ordinal, steps[2] with
			{
				ErrorDefers = [.. steps[2].ErrorDefers.Reverse()]
			})
		}));
		Assert.False(HirVerifier.IsValid(body with
		{
			Operations = body.Operations.SetItem(steps[1].Id.Ordinal, steps[1] with { ErrorDefers = steps[0].ErrorDefers })
		}));
	}

	/// <summary>
	/// Heap backing owners register cleanup in reverse lexical order,
	/// independent of the stored scalar-field object's destructor shape.
	/// </summary>
	[Fact]
	public void HeapBodyRetainsAllocationAndBackingOwners()
	{
		var (_, context) = AnalyzeProject("Memory/BoundHeapBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var allocations = body.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, allocations.Length);
		var instance = allocations[0];
		var array = allocations[1];
		Assert.Equal(HirHeapKind.Object, instance.Kind);
		Assert.IsType<HirStructValue>(body.GetOperation(instance.Operand));
		Assert.Equal(HirHeapKind.Array, array.Kind);
		Assert.Equal(TypeSymbol.Int.Identity, array.AllocatedType);
		Assert.IsType<HirCall>(body.GetOperation(array.Operand));
		Assert.All(allocations, allocation => Assert.True(body.Locals[allocation.Local.Ordinal].IsHeapAllocated));
		Assert.Equal(new[] { array.Local, instance.Local }, body.Root.OwnedCleanup.ToArray());

		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { OwnedCleanup = [instance.Local, array.Local] } }));
		var wrong = array with { AllocatedType = TypeSymbol.Long.Identity };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(array.Id.Ordinal, wrong) }));
		Assert.False(HirVerifier.IsValid(body with
		{
			Locals = body.Locals.SetItem(array.Local.Ordinal, body.Locals[array.Local.Ordinal] with { IsHeapAllocated = false })
		}));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Memory/BoundHeapBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundHeapBody", "Memory");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Intrinsic selection retains the declaration identity and rejects an
	/// incompatible compiler operation without treating ordinary calls as intrinsics.
	/// </summary>
	[Fact]
	public void ScalarIntrinsicsRetainSelectedDeclarationAndSignature()
	{
		var (_, context) = AnalyzeProject("CompileTimeOps/BoundIntrinsicCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(4, calls.Length);
		Assert.Equal("abs", calls[0].Selection.Intrinsic?.Operation);
		Assert.Equal("rotl", calls[1].Selection.Intrinsic?.Operation);
		Assert.Null(calls[2].Selection.Intrinsic);
		Assert.Equal("sqrt", calls[3].Selection.Intrinsic?.Operation);
		Assert.All(calls.Where(call => call.Selection.Intrinsic is not null), call =>
		{
			Assert.Equal(call.Signature.Callable, call.Selection.Intrinsic!.Callable);
			Assert.True(call.Selection.Intrinsic.Matches(call.Selection));
		});

		var rotate = calls[1];
		Assert.Equal(TypeSymbol.UInt.Identity, rotate.Signature.Parameters[1].Type);
		var incorrect = rotate.Selection with { Intrinsic = rotate.Selection.Intrinsic! with { Operation = "sqrt" } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(rotate.Id.Ordinal, rotate with { Selection = incorrect }) }));
		var wrongTarget = rotate.Selection with { Intrinsic = rotate.Selection.Intrinsic! with { Callable = calls[0].Signature.Callable } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(rotate.Id.Ordinal, rotate with { Selection = wrongTarget }) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarIntrinsicsPreserveNativeExecution(string optimization)
	{
		const string file = "CompileTimeOps/BoundIntrinsicCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundIntrinsicCalls", "CompileTimeOps");
		Assert.Equal(0, runCode);
	}
}
