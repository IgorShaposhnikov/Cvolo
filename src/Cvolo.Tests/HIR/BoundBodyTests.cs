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

public sealed class BoundBodyTests : BoundBodyTestBase
{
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
	public void FixedOwnedArrayPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundFixedOwnedArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundFixedOwnedArray", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1", output.Trim().Replace("\r\n", "\n"));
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

}

