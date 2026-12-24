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

public sealed class BoundBodyScalarAndLiftedCallTests : BoundBodyTestBase
{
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
	public void AggregateBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/AggregateBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("AggregateBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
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

}

