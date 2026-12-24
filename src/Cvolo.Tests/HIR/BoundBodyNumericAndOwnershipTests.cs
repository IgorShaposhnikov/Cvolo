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

public sealed class BoundBodyNumericAndOwnershipTests : BoundBodyTestBase
{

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
	public void DeferTargetsPreserveNativeCleanup(string optimization)
	{
		const string file = "Defer/BoundDeferTargets.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundDeferTargets", "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n3\n4\n5\n105", output.Trim().Replace("\r\n", "\n"));
	}

}

