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

public sealed class BoundBodyReferenceAndControlFlowTests : BoundBodyTestBase
{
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
	public void ForBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/ForBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("ForBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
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
	public void NumericBodyPreservesNativeExecution(string optimization)
	{
		const string file = "BinaryBinding/Builtins/BoundNumericBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNumericBody", "BinaryBinding/Builtins");
		Assert.Equal(0, runCode);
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
	public void RawPointerBodyPreservesNativeExecution(string optimization)
	{
		const string file = "BinaryBinding/Builtins/BoundRawPointerBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundRawPointerBody", "BinaryBinding/Builtins");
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

}

