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
	/// <summary>
	/// Every fixture recorded by the source-kind and generated-body coverage
	/// manifests, plus the established baseline executable HIR fixtures.
	/// </summary>
	public static IEnumerable<object[]> SupportedFixtures()
	{
		var fixtures = new Dictionary<string, bool>(StringComparer.Ordinal);
		foreach (var (file, prepareExecution) in BaselineFixtures)
			fixtures[file] = prepareExecution;
		foreach (var entry in HirSyntaxCoverageManifest.SyntaxKinds)
			fixtures.TryAdd(entry.PositiveFixture, true);
		foreach (var entry in HirGeneratedBodyLedger.Entries)
			fixtures.TryAdd(entry.PositiveFixture, true);

		return fixtures
			.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => new object[] { pair.Key, pair.Value });
	}

	private static readonly (string File, bool PrepareExecution)[] BaselineFixtures =
	[
		("DefaultFunctionParameters/ScalarBoundBody.cvl", false),
		("Typeof/BoundTypeof.cvl", false),
		("Objects/BoundExtensionBodies.cvl", false),
		("Objects/BoundConstructorCalls.cvl", false),
		("Objects/BoundResourceConstructor.cvl", false),
		("Generics/GenericConstructor.cvl", true),
		("Generics/BoundGeneratedDestructor.cvl", false),
		("Provenance/BoundNestedReferenceReturn.cvl", false),
		("DefiniteAssignment/BoundReferenceAssignments.cvl", false),
		("Objects/BoundGlobalPlaces.cvl", false),
		("Provenance/ReassignedRefParamReturn.cvl", false),
		("Provenance/GlobalOriginReturn.cvl", false),
		("Provenance/ParamOriginReturn.cvl", false),
		("Lifecycle/BoundDestructorBody.cvl", false),
		("BinaryBinding/Operators/BoundOperatorBody.cvl", false),
		("Generics/BoundGenericBodies.cvl", false),
		("Generics/BoundGenericOwnership.cvl", false),
		("Generics/BoundConstraintWitness.cvl", false),
		("Delegates/BoundDelegateCalls.cvl", false),
		("Delegates/BoundMethodHir.cvl", false),
		("Delegates/BoundLambdaBodies.cvl", false),
		("Delegates/BoundNativeDelegate.cvl", false),
		("TryCatch/BoundTryRegions.cvl", false),
		("TryCatch/BoundCatchExpression.cvl", false),
		("OptionalChaining/BoundChain/BoundChain.cvl", false),
		("Coalesce/BoundFallback/BoundFallback.cvl", false),
		("OwnershipMovePaths/BoundOwnedTransfer.cvl", false),
		("OwnershipMovePaths/BoundDynamicOwnedArray.cvl", false),
		("OwnershipMovePaths/BoundOwnedTagged.cvl", false),
		("ForEach/BoundForeachBody.cvl", false),
		("ForEach/BoundStructuralForeach.cvl", false),
		("ForEach/BoundOwnedEnumerator.cvl", false),
		("ForEach/BoundProjectedForeach.cvl", false),
		("ForEach/SliceParam.cvl", false),
		("ForEach/ValRefCurrent.cvl", false),
		("ForEach/VarRefCurrent.cvl", false),
		("ForEach/RefVarEnumerator.cvl", false),
		("FormattingContracts/BoundConsoleInterpolation.cvl", true),
		("FormattingContracts/FormatterNoPrintf.cvl", true),
		("Strings/StringInterpolation.cvl", true),
		("ExposeExtern/ExposeLinkage.cvl", false),
		("UnsafeCAbi/BoundNativeCalls.cvl", false),
		("Asm/BoundInlineAsm.cvl", false),
		("Memory/BoundHeapBody.cvl", false),
		("Collections/ArrayReplication.cvl", true),
		("Collections/BoundSlicePlaces.cvl", true),
		("Collections/ArrayInit.cvl", true),
		("ContextualDefault/BoundAggregateArray.cvl", true),
		("ContextualDefault/BoundDefaultFormation.cvl", true),
		("Defer/BoundCountedTargetedDefer.cvl", true),
		("Defer/BoundDeferRegistration.cvl", true),
		("Defer/BoundDeferTargets.cvl", true),
		("Defer/BoundLocalForDefer.cvl", true),
		("Defer/BoundMirTargetedCleanup.cvl", true),
		("Defer/BoundScalarDeferSnapshots.cvl", true),
		("Defer/BoundStackedTargetedDefer.cvl", true),
		("Defer/BoundTargetedDeferArrays.cvl", true),
		("Finally/BoundMirCleanupReturn.cvl", true),
		("Finally/BoundResultCleanupOnExit.cvl", true),
		("Finally/BoundResultErrorDefers.cvl", true),
		("Finally/BoundResultTargetedDefers.cvl", true),
		("Flow/BoundConditionalValues.cvl", true),
		("Flow/TernaryString.cvl", true),
		("LabeledLoops/LabeledBreak.cvl", true),
		("LabeledLoops/LabeledContinue.cvl", true),
		("LabeledLoops/DeferSplice.cvl", true),
		("NPO/BoundNullablePatterns.cvl", true),
		("NPO/NpoIsPattern.cvl", true),
		("Optionals/OptionalInterior.cvl", true),
		("Optionals/OptionalIsPattern.cvl", true),
		("Optionals/OptionalRefNpo.cvl", true),
		("Unions/BoundReferenceSwitch.cvl", true),
		("Unions/BoundUnionDispatch.cvl", true),
		("Unions/BoundUnionPayload.cvl", true),
		("Enums/BoundUnaryAndCompound.cvl", true),
		("Overloading/OverloadPrimitives.cvl", true),
		("Overloading/OverloadReferences.cvl", true),
		("Strings/BoundStringBody.cvl", true),
		("IncrementDecrement/BoundProjectedMutation.cvl", true),
		("NumericConversions/BoundMirNumericDomains.cvl", true),
		("NumericConversions/BoundNumericBoundaries.cvl", true),
		("UnsafeCAbi/BoundForeignRawPointer.cvl", true),
		("UnsafeCAbi/BoundVariadicCalls.cvl", true)
	];

	[Theory]
	[MemberData(nameof(SupportedFixtures))]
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
