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

public sealed class BoundBodyReferenceAndAssociatedCallTests : BoundBodyTestBase
{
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
	public void ScalarUnaryBodyPreservesNativeExecution(string optimization)
	{
		const string file = "DefiniteAssignment/ScalarUnaryBoundBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("ScalarUnaryBoundBody", "DefiniteAssignment");
		Assert.Equal(0, runCode);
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
	public void SafeDelegateCallsPreserveNativeExecution(string optimization)
	{
		const string file = "Delegates/BoundDelegateCalls.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundDelegateCalls", "Delegates");
		Assert.Equal(0, runCode);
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
	public void ReferenceSwitchBodyPreservesNativeExecution(string optimization)
	{
		const string file = "Unions/BoundReferenceSwitch.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundReferenceSwitch", "Unions");
		Assert.Equal(0, runCode);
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

