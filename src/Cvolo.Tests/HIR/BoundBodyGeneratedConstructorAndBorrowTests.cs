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

public sealed class BoundBodyGeneratedConstructorAndBorrowTests : BoundBodyTestBase
{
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
	public void NumericBoundariesPreserveNativeExecution(string optimization)
	{
		const string file = "NumericConversions/BoundNumericBoundaries.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNumericBoundaries", "NumericConversions");
		Assert.Equal(0, runCode);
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
	public void NpoBodyPreservesNativeExecution(string optimization)
	{
		const string file = "NPO/BoundNullablePatterns.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundNullablePatterns", "NPO");
		Assert.Equal(0, runCode);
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
	public void OwnedAggregateReplacementPreservesNativeCleanup(string optimization)
	{
		const string file = "OwnershipMovePaths/BoundOwnedReplacement.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundOwnedReplacement", "OwnershipMovePaths");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n3\n4", output.Trim().Replace("\r\n", "\n"));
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

}

