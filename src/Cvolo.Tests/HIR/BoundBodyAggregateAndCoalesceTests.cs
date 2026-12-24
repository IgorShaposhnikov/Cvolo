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

public sealed class BoundBodyAggregateAndCoalesceTests : BoundBodyTestBase
{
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
	public void DefaultFormationPreservesNativeExecution(string optimization)
	{
		const string file = "ContextualDefault/BoundDefaultFormation.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundDefaultFormation", "ContextualDefault");
		Assert.Equal(0, runCode);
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
	public void UnionPayloadBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Unions/BoundUnionPayload.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundUnionPayload", "Unions");
		Assert.Equal(0, runCode);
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

}

