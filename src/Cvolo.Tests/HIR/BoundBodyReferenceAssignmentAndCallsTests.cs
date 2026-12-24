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

public sealed class BoundBodyReferenceAssignmentAndCallsTests : BoundBodyTestBase
{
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
	public void BoundMethodDelegatesPreserveNativeExecution(string optimization)
	{
		const string file = "Delegates/BoundMethodHir.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundMethodHir", "Delegates");
		Assert.Equal(0, runCode);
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
	public void ConditionalOwnedArrayPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundConditionalOwnedArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundConditionalOwnedArray", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n3\n2\n3\n2", output.Trim().Replace("\r\n", "\n"));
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

}

