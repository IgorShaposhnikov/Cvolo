using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Measures actual body publication on existing executable regression cases.
/// Syntax-kind coverage alone cannot establish that a complete body exists.
/// Unrepresented bodies remain explicit migration gaps, not passing HIR coverage.
/// </summary>
public sealed class HirCoverageAuditTests(ITestOutputHelper output) : CompilerTestBase
{
	[Theory]
	[InlineData("DefaultFunctionParameters/ScalarBoundBody.cvl", false)]
	[InlineData("Typeof/BoundTypeof.cvl", false)]
	[InlineData("Objects/BoundExtensionBodies.cvl", false)]
	[InlineData("Objects/BoundConstructorCalls.cvl", false)]
	[InlineData("Objects/BoundResourceConstructor.cvl", false)]
	[InlineData("Generics/GenericConstructor.cvl", true)]
	[InlineData("Generics/BoundGeneratedDestructor.cvl", false)]
	[InlineData("Provenance/BoundNestedReferenceReturn.cvl", false)]
	[InlineData("DefiniteAssignment/BoundReferenceAssignments.cvl", false)]
	[InlineData("Objects/BoundGlobalPlaces.cvl", false)]
	[InlineData("Provenance/ReassignedRefParamReturn.cvl", false)]
	[InlineData("Provenance/GlobalOriginReturn.cvl", false)]
	[InlineData("Provenance/ParamOriginReturn.cvl", false)]
	[InlineData("Lifecycle/BoundDestructorBody.cvl", false)]
	[InlineData("BinaryBinding/Operators/BoundOperatorBody.cvl", false)]
	[InlineData("Generics/BoundGenericBodies.cvl", false)]
	[InlineData("Generics/BoundGenericOwnership.cvl", false)]
	[InlineData("Generics/BoundConstraintWitness.cvl", false)]
	[InlineData("Delegates/BoundDelegateCalls.cvl", false)]
	[InlineData("Delegates/BoundMethodHir.cvl", false)]
	[InlineData("Delegates/BoundLambdaBodies.cvl", false)]
	[InlineData("Delegates/BoundNativeDelegate.cvl", false)]
	[InlineData("TryCatch/BoundTryRegions.cvl", false)]
	[InlineData("TryCatch/BoundCatchExpression.cvl", false)]
	[InlineData("OptionalChaining/BoundChain/BoundChain.cvl", false)]
	[InlineData("Coalesce/BoundFallback/BoundFallback.cvl", false)]
	[InlineData("OwnershipMovePaths/BoundOwnedTransfer.cvl", false)]
	[InlineData("OwnershipMovePaths/BoundDynamicOwnedArray.cvl", false)]
	[InlineData("OwnershipMovePaths/BoundOwnedTagged.cvl", false)]
	[InlineData("ForEach/BoundForeachBody.cvl", false)]
	[InlineData("ForEach/BoundStructuralForeach.cvl", false)]
	[InlineData("ForEach/BoundOwnedEnumerator.cvl", false)]
	[InlineData("ForEach/BoundProjectedForeach.cvl", false)]
	[InlineData("ForEach/SliceParam.cvl", false)]
	[InlineData("ForEach/ValRefCurrent.cvl", false)]
	[InlineData("ForEach/VarRefCurrent.cvl", false)]
	[InlineData("ForEach/RefVarEnumerator.cvl", false)]
	[InlineData("FormattingContracts/BoundConsoleInterpolation.cvl", true)]
	[InlineData("FormattingContracts/FormatterNoPrintf.cvl", true)]
	[InlineData("Strings/StringInterpolation.cvl", true)]
	[InlineData("ExposeExtern/ExposeLinkage.cvl", false)]
	[InlineData("UnsafeCAbi/BoundNativeCalls.cvl", false)]
	[InlineData("Asm/BoundInlineAsm.cvl", false)]
	[InlineData("Memory/BoundHeapBody.cvl", false)]
	[InlineData("Collections/ArrayReplication.cvl", true)]
	[InlineData("Collections/BoundSlicePlaces.cvl", true)]
	[InlineData("Collections/ArrayInit.cvl", true)]
	[InlineData("ContextualDefault/BoundAggregateArray.cvl", true)]
	[InlineData("ContextualDefault/BoundDefaultFormation.cvl", true)]
	[InlineData("Defer/BoundCountedTargetedDefer.cvl", true)]
	[InlineData("Defer/BoundDeferRegistration.cvl", true)]
	[InlineData("Defer/BoundDeferTargets.cvl", true)]
	[InlineData("Defer/BoundLocalForDefer.cvl", true)]
	[InlineData("Defer/BoundMirTargetedCleanup.cvl", true)]
	[InlineData("Defer/BoundScalarDeferSnapshots.cvl", true)]
	[InlineData("Defer/BoundStackedTargetedDefer.cvl", true)]
	[InlineData("Defer/BoundTargetedDeferArrays.cvl", true)]
	[InlineData("Finally/BoundMirCleanupReturn.cvl", true)]
	[InlineData("Finally/BoundResultCleanupOnExit.cvl", true)]
	[InlineData("Finally/BoundResultErrorDefers.cvl", true)]
	[InlineData("Finally/BoundResultTargetedDefers.cvl", true)]
	[InlineData("Flow/BoundConditionalValues.cvl", true)]
	[InlineData("Flow/TernaryString.cvl", true)]
	[InlineData("LabeledLoops/LabeledBreak.cvl", true)]
	[InlineData("LabeledLoops/LabeledContinue.cvl", true)]
	[InlineData("LabeledLoops/DeferSplice.cvl", true)]
	[InlineData("NPO/BoundNullablePatterns.cvl", true)]
	[InlineData("NPO/NpoIsPattern.cvl", true)]
	[InlineData("Optionals/OptionalInterior.cvl", true)]
	[InlineData("Optionals/OptionalIsPattern.cvl", true)]
	[InlineData("Optionals/OptionalRefNpo.cvl", true)]
	[InlineData("Unions/BoundReferenceSwitch.cvl", true)]
	[InlineData("Unions/BoundUnionDispatch.cvl", true)]
	[InlineData("Unions/BoundUnionPayload.cvl", true)]
	[InlineData("Enums/BoundUnaryAndCompound.cvl", true)]
	[InlineData("Overloading/OverloadPrimitives.cvl", true)]
	[InlineData("Overloading/OverloadReferences.cvl", true)]
	[InlineData("Strings/BoundStringBody.cvl", true)]
	[InlineData("IncrementDecrement/BoundProjectedMutation.cvl", true)]
	[InlineData("NumericConversions/BoundMirNumericDomains.cvl", true)]
	[InlineData("NumericConversions/BoundNumericBoundaries.cvl", true)]
	[InlineData("UnsafeCAbi/BoundForeignRawPointer.cvl", true)]
	[InlineData("UnsafeCAbi/BoundVariadicCalls.cvl", true)]
	public void ExistingExecutableCasesExposeBodyCoverage(string file, bool prepareExecution)
	{
		var (units, context) = AnalyzeProject(file, prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var unit = Assert.Single(units!, candidate => Path.GetFileName(candidate.Context.FilePath) == Path.GetFileName(file));
		var declarations = SourceBodies(unit).Concat(context.MonomorphizedFunctionDecls.Cast<SyntaxNode>()
			.Concat(context.MonomorphizedExtensionDecls)
			.Where(declaration => ReferenceEquals(context.GetGeneratedFunctionSymbol(declaration).DeclaringUnit, unit)))
			.Distinct<SyntaxNode>(ReferenceEqualityComparer.Instance).ToArray();
		Assert.NotEmpty(declarations);

		var concrete = 0;
		var dependent = 0;
		var gaps = new List<string>();
		foreach (var declaration in declarations)
		{
			var result = context.GetHirBodyResult(declaration);
			var name = Describe(declaration);
			switch (result)
			{
				case HirConcreteBody bound:
					Assert.Same(bound.Body, context.GetHirBody(declaration));
					Assert.True(HirVerifier.IsValid(bound.Body), name);
					concrete++;
					break;

				case HirUnavailableBody { Kind: HirUnavailableBodyKind.Dependent } unavailable:
					Assert.Empty(unavailable.Diagnostics);
					Assert.Null(context.GetHirBody(declaration));
					dependent++;
					break;

				case HirUnavailableBody { Kind: HirUnavailableBodyKind.Unrepresented } unavailable:
					Assert.Empty(unavailable.Diagnostics);
					Assert.Null(context.GetHirBody(declaration));
					gaps.Add(name);
					break;

				default:
					Assert.Fail($"Unexpected HIR result for {file}: {name}: {result?.GetType().Name ?? "missing"}.");
					break;
			}
		}

		output.WriteLine($"HIR coverage: {file}: concrete={concrete}, dependent={dependent}, unrepresented={gaps.Count}");
		foreach (var gap in gaps)
		{
			output.WriteLine($"HIR gap: {file}: {gap}");
		}

		Assert.True(gaps.Count == 0, $"Unrepresented executable HIR in {file}:{Environment.NewLine}{string.Join(Environment.NewLine, gaps)}");
	}

	/// <summary>
	/// Enumerates source callable roots, not auxiliary declaration containers
	/// or imported standard-library declarations.
	/// </summary>
	private static IEnumerable<SyntaxNode> SourceBodies(CompilationUnitSyntax unit)
	{
		foreach (var member in unit.NamespaceDeclaration?.Members ?? unit.Members)
		{
			switch (member)
			{
				case FunctionDeclarationSyntax { HasBody: true, IsBuiltin: false } function:
					yield return function;
					break;

				case ExposeExternBlockSyntax exports:
					foreach (var exported in exports.Functions.Where(function => function.HasBody && !function.IsBuiltin))
					{
						yield return exported;
					}
					break;

				case ExtensionDeclarationSyntax extension:
					foreach (var method in extension.Methods.Where(function => function.HasBody && !function.IsBuiltin))
					{
						yield return method;
					}
					foreach (var op in extension.Operators.Where(declaration => declaration.HasBody))
					{
						yield return op;
					}
					foreach (var constructor in extension.Constructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
					{
						yield return constructor;
					}
					foreach (var destructor in extension.Destructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
					{
						yield return destructor;
					}
					break;
			}
		}
	}

	private static string Describe(SyntaxNode declaration)
	{
		var name = declaration switch
		{
			FunctionDeclarationSyntax function => function.Name,
			OperatorDeclarationSyntax op => op.DisplayName,
			ConstructorDeclarationSyntax constructor => constructor.StructName,
			DestructorDeclarationSyntax destructor => $"~{destructor.StructName}",
			_ => declaration.Kind.ToString()
		};
		return $"{declaration.Kind} {name} [{declaration.Span.Start}..{declaration.Span.End}]";
	}
}
