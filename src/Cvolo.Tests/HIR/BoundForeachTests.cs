using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class BoundForeachTests : CompilerTestBase
{
	/// <summary>
	/// Fixed-array loops retain the original storage, detached item locals
	/// and exact lexical control targets, including an outer continue.
	/// </summary>
	[Fact]
	public void FixedArrayForeachRetainsItemAndControlIdentities()
	{
		var (_, context) = AnalyzeProject("ForEach/BoundForeachBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "SumBoundForeach");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var loops = body.Operations.OfType<HirForeach>().ToArray();
		Assert.Equal(2, loops.Length);
		var inner = loops[0];
		var outer = loops[1];
		Assert.Equal(ForEachVariableKind.Val, inner.Selection.BindingKind);
		Assert.Equal(ForEachVariableKind.Var, outer.Selection.BindingKind);
		Assert.Equal(3, outer.Selection.Extent);
		Assert.Equal(TypeSymbol.Int.Identity, outer.Selection.Element);
		Assert.True(body.Locals[outer.Item.Ordinal].IsMutable);
		Assert.False(body.Locals[inner.Item.Ordinal].IsMutable);
		Assert.NotEqual(inner.Item, outer.Item);
		var outerPlace = Assert.IsType<HirLocalPlace>(body.GetOperation(outer.Collection));
		var innerPlace = Assert.IsType<HirLocalPlace>(body.GetOperation(inner.Collection));
		Assert.Equal(outerPlace.Local, innerPlace.Local);
		Assert.Contains(body.Operations.OfType<HirJump>(), jump => jump.IsContinue && jump.Target == outer.Body.Id);
		Assert.Contains(body.Operations.OfType<HirJump>(), jump => !jump.IsContinue && jump.Target == inner.Body.Id);

		var wrongExtent = outer with { Selection = outer.Selection with { Extent = 4 } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(outer.Id.Ordinal, wrongExtent) }));
		var wrongItem = outer with { Item = inner.Item };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(outer.Id.Ordinal, wrongItem) }));
	}

	/// <summary>
	/// The structural plan captures the selected methods and the distinction
	/// between a readonly reference, a detached copy and a mutable reference.
	/// </summary>
	[Theory]
	[InlineData("UserDefinedBasic", ForEachVariableKind.Val, false, false)]
	[InlineData("ValRefCurrent", ForEachVariableKind.Val, true, true)]
	[InlineData("VarRefCurrent", ForEachVariableKind.Var, true, false)]
	[InlineData("RefVarEnumerator", ForEachVariableKind.RefVar, true, true)]
	public void StructuralForeachRetainsSelectedMembers(string name, ForEachVariableKind kind, bool returnsReference, bool referenceBinding)
	{
		var (units, context) = AnalyzeProject($"ForEach/{name}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var plan = Assert.Single(context.ResolvedForeachPlans.Values, candidate => Path.GetFileName(candidate.Origin.FilePath) == $"{name}.cvl");
		var selection = Assert.IsType<HirEnumeratorSelection>(plan.Enumerator);
		Assert.Equal(kind, plan.BindingKind);
		Assert.Equal(returnsReference, plan.CurrentReturnsReference);
		Assert.Equal(referenceBinding, plan.IsReferenceBinding);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Element);
		Assert.Null(plan.Extent);
		Assert.Equal(TypeSymbol.Bool.Identity, selection.MoveNext.ReturnType);
		Assert.Equal(!referenceBinding, plan.Binding.Equals(plan.Element));
		var unit = Assert.Single(units!, candidate => Path.GetFileName(candidate.Context.FilePath) == $"{name}.cvl");
		var getter = Assert.Single(unit.Members.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>()
			.SelectMany(extension => extension.Methods), method => method.Name == "GetEnumerator");
		var getterBody = Assert.IsType<HirBody>(context.GetHirBody(getter));
		Assert.True(HirVerifier.IsValid(getterBody));
		Assert.Equal(selection.GetEnumerator.Callable, getterBody.Signature.Callable);
		var iterator = Assert.IsType<HirStructShape>(getterBody.StorageShapes[selection.GetEnumerator.ReturnType]);
		if (returnsReference)
		{
			Assert.Contains(iterator.Fields, field => getterBody.StorageShapes.GetValueOrDefault(field.Type) is HirRawPointerShape);
			var current = Assert.Single(unit.Members.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>()
				.SelectMany(extension => extension.Methods), method => method.Name == "Current");
			var currentBody = Assert.IsType<HirBody>(context.GetHirBody(current));
			Assert.True(HirVerifier.IsValid(currentBody));
			Assert.Equal(selection.Current.Callable, currentBody.Signature.Callable);
			Assert.Equal(selection.Current.ReturnType, currentBody.Signature.ReturnType);
			var result = Assert.Single(currentBody.Operations.OfType<HirReturn>());
			var borrow = Assert.IsType<HirBorrow>(currentBody.GetOperation(result.Value!.Value));
			Assert.Equal(kind == ForEachVariableKind.RefVar, borrow.IsMutable);
			Assert.IsType<HirRawDereferencePlace>(currentBody.GetOperation(borrow.Place));
			Assert.False(HirVerifier.IsValid(currentBody with { AllowsUnsafe = false }));
			var invalid = borrow with { IsMutable = !borrow.IsMutable };
			Assert.False(HirVerifier.IsValid(currentBody with { Operations = currentBody.Operations.SetItem(borrow.Id.Ordinal, invalid) }));
		}

		foreach (var signature in new[] { selection.GetEnumerator, selection.MoveNext, selection.Current })
		{
			var methods = context.OverloadedFunctions.Values.SelectMany(candidates => candidates).Distinct();
			var method = Assert.Single(methods, candidate => context.GetSelectedCallableIdentity(candidate).Equals(signature.Callable));
			Assert.Equal(method.ReturnType.Identity, signature.ReturnType);
			Assert.Equal(method.Parameters.Select(parameter => parameter.Type.Identity), signature.Parameters.Select(parameter => parameter.Type));
		}
	}

	/// <summary>
	/// Structural iteration is part of a concrete body, not only a side
	/// descriptor. The verifier rejects inconsistent iterator signatures.
	/// </summary>
	[Fact]
	public void StructuralForeachPublishesVerifiedBody()
	{
		var (_, context) = AnalyzeProject("ForEach/BoundStructuralForeach.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "SumBoundStructuralForeach");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var loop = Assert.Single(body.Operations.OfType<HirForeach>());
		var selection = Assert.IsType<HirEnumeratorSelection>(loop.Selection.Enumerator);
		Assert.IsType<HirStructShape>(body.StorageShapes[selection.GetEnumerator.ReturnType]);
		Assert.NotNull(loop.Iterator);
		Assert.Equal(selection.GetEnumerator.ReturnType, body.Locals[loop.Iterator!.Value.Ordinal].Type);
		Assert.False(loop.RequiresIteratorCleanup);
		Assert.Equal(TypeSymbol.Bool.Identity, selection.MoveNext.ReturnType);
		Assert.Equal(TypeSymbol.Int.Identity, selection.Current.ReturnType);
		Assert.Contains(body.Operations.OfType<HirJump>(), jump => jump.IsContinue && jump.Target == loop.Body.Id);
		Assert.Contains(body.Operations.OfType<HirJump>(), jump => !jump.IsContinue && jump.Target == loop.Body.Id);

		var wrongMove = selection with { MoveNext = selection.MoveNext with { ReturnType = TypeSymbol.Int.Identity } };
		var wrongReceiver = selection with { Current = selection.Current with { Parameters = selection.GetEnumerator.Parameters } };
		foreach (var invalid in new[] { wrongMove, wrongReceiver })
		{
			var changed = loop with { Selection = loop.Selection with { Enumerator = invalid } };
			Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(loop.Id.Ordinal, changed) }));
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StructuralForeachPreservesNativeExecution(string optimization)
	{
		const string file = "ForEach/BoundStructuralForeach.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundStructuralForeach", "ForEach");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A resource iterator has one hidden owner for the complete loop.
	/// It must not be registered as a per-iteration or outer-scope cleanup.
	/// </summary>
	[Fact]
	public void OwnedEnumeratorRetainsLoopLifetimeCleanup()
	{
		var (units, context) = AnalyzeProject("ForEach/BoundOwnedEnumerator.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "SumOwnedEnumerator");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var loop = Assert.Single(body.Operations.OfType<HirForeach>());
		Assert.NotNull(loop.Iterator);
		var iterator = loop.Iterator!.Value;
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[body.Locals[iterator.Ordinal].Type]);
		Assert.NotNull(shape.Destructor);
		Assert.Equal(context.GetSelectedCallableIdentity(context.Destructors[shape.Type]), shape.Destructor);
		Assert.True(loop.RequiresIteratorCleanup);
		var unit = Assert.Single(units!, candidate => Path.GetFileName(candidate.Context.FilePath) == "BoundOwnedEnumerator.cvl");
		var methods = unit.Members.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>()
			.SelectMany(extension => extension.Methods).ToArray();
		var selection = Assert.IsType<HirEnumeratorSelection>(loop.Selection.Enumerator);
		foreach (var signature in new[] { selection.GetEnumerator, selection.MoveNext, selection.Current })
		{
			var method = Assert.Single(methods, candidate => context.FindDeclaredExtensionSymbol(candidate) is { } symbol
				&& context.GetSelectedCallableIdentity(symbol).Equals(signature.Callable));
			var methodBody = Assert.IsType<HirBody>(context.GetHirBody(method));
			Assert.True(HirVerifier.IsValid(methodBody));
			Assert.Equal(signature.Callable, methodBody.Signature.Callable);
			Assert.Equal(signature.ReturnType, methodBody.Signature.ReturnType);
			Assert.Empty(methodBody.Root.OwnedCleanup);
		}

		Assert.DoesNotContain(iterator, loop.Body.OwnedCleanup);
		Assert.DoesNotContain(iterator, body.Root.OwnedCleanup);
		Assert.Contains(body.Operations.OfType<HirJump>(), jump => jump.IsContinue && jump.Target == loop.Body.Id);
		Assert.Contains(body.Operations.OfType<HirJump>(), jump => !jump.IsContinue && jump.Target == loop.Body.Id);

		foreach (var invalid in new[] { loop with { RequiresIteratorCleanup = false }, loop with { Iterator = null }, loop with { Iterator = loop.Item } })
		{
			Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(loop.Id.Ordinal, invalid) }));
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwnedEnumeratorPreservesNativeCleanup(string optimization)
	{
		const string file = "ForEach/BoundOwnedEnumerator.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundOwnedEnumerator", "ForEach");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A structural collection may be a selected field rather than a local.
	/// The loop retains the original place and never copies the collection.
	/// </summary>
	[Fact]
	public void ProjectedForeachRetainsSelectedCollectionPlace()
	{
		var (_, context) = AnalyzeProject("ForEach/BoundProjectedForeach.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "SumProjectedForeach");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var loop = Assert.Single(body.Operations.OfType<HirForeach>());
		var field = Assert.IsType<HirFieldPlace>(body.GetOperation(loop.Collection));
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[field.Owner]);
		Assert.Equal("Range", shape.Fields[field.FieldOrdinal].Name);
		Assert.Equal(loop.Selection.Collection, field.Type);
		Assert.IsType<HirLocalPlace>(body.GetOperation(field.Receiver));
		Assert.NotNull(loop.Selection.Enumerator);

		var invalid = loop with { Collection = field.Receiver };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(loop.Id.Ordinal, invalid) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ProjectedForeachPreservesNativeExecution(string optimization)
	{
		const string file = "ForEach/BoundProjectedForeach.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundProjectedForeach", "ForEach");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void SliceForeachDoesNotInventFixedExtent()
	{
		var (_, context) = AnalyzeProject("ForEach/SliceParam.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var plan = Assert.Single(context.ResolvedForeachPlans.Values, candidate => Path.GetFileName(candidate.Origin.FilePath) == "SliceParam.cvl");
		Assert.Null(plan.Extent);
		Assert.Null(plan.Enumerator);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Element);
		Assert.False(plan.IsReferenceBinding);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FixedArrayForeachPreservesNativeExecution(string optimization)
	{
		const string file = "ForEach/BoundForeachBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundForeachBody", "ForEach");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// The array iteration's mutable reference is the selected element
	/// loan, not a detached mutable value or an independent local slot.
	/// </summary>
	[Fact]
	public void FixedArrayForeachRetainsReferenceBinding()
	{
		var (_, context) = AnalyzeProject("ForEach/RefVarArray.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var loop = Assert.Single(body.Operations.OfType<HirForeach>(), candidate => candidate.Selection.IsReferenceBinding);
		Assert.Equal(ForEachVariableKind.RefVar, loop.Selection.BindingKind);
		Assert.Equal(5, loop.Selection.Extent);
		Assert.Equal(TypeSymbol.Int.Identity, loop.Selection.Element);
		var binding = Assert.IsType<HirReferenceShape>(body.StorageShapes[loop.Selection.Binding]);
		Assert.True(binding.IsMutable);
		Assert.Equal(loop.Selection.Element, binding.Referent);
		Assert.Equal(binding.Type, body.Locals[loop.Item.Ordinal].Type);
		Assert.Contains(body.Operations.OfType<HirAssignment>(), assignment => body.GetOperation(assignment.Place) is HirDereferencePlace { IsWritable: true });

		var copied = loop with { Selection = loop.Selection with { IsReferenceBinding = false } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(loop.Id.Ordinal, copied) }));
		var wrongCapability = binding with { IsMutable = false };
		Assert.False(HirVerifier.IsValid(body with { StorageShapes = body.StorageShapes.SetItem(binding.Type, wrongCapability) }));
	}
}
