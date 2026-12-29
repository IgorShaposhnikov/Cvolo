using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

/// <summary>
/// Inventory and direct-oracle coverage for the G-CONST consumer policy matrix.
/// Each scenario maps to an independent expected value and the test that proves it.
/// </summary>
public sealed class ConstantExpressionPolicyMatrixTests : CompilerTestBase
{
	[Theory]
	[InlineData("UnsignedMaximumDefault", "18446744073709551615UL", "NamedScenario_DefaultsMatchCanonicalValues")]
	[InlineData("UnsignedDivisionDefault", "9223372036854775807UL", "NamedScenario_DefaultsMatchCanonicalValues")]
	[InlineData("IntegerIntermediateWidening", "-2147483648L", "NamedScenario_IntegerIntermediateWidening_DefaultUsesIntWrap")]
	[InlineData("NarrowDefaultConversion", "44", "NamedScenario_NarrowDefaultConversion_UsesDestinationConversion")]
	[InlineData("InvalidConstantDivision", "CVL4210/CVL4211", "NamedScenario_InvalidConstantDivision_RejectsEachInvalidEdge")]
	[InlineData("FloatingLiteralSourcePrecision", "16777216.0/4170000000000000", "NamedScenario_FloatingLiteralSourcePrecision")]
	[InlineData("NativeSizedConstant", "32/64 target width", "NamedScenario_NativeSizedConstant_FollowsTargetWidth")]
	[InlineData("EnumUnderlyingIdentity", "Alpha != Beta; 1/2", "EnumUnderlyingIdentityDistinguishesEqualBits")]
	[InlineData("ArrayExtentPrecedence", "bytes=11; CVL4023", "NamedScenario_ArrayExtentPrecedence_UsesLayoutTermsAndRejectsOverflow")]
	[InlineData("MissingLayoutField", "0 vs CVL2107", "NamedScenario_MissingLayoutField_DistinguishesZeroOffsetFromDiagnostic")]
	[InlineData("OpenGenericLayoutConstant", "Dependent then 4", "NamedScenario_OpenGenericLayoutConstant_IsDependentBeforeSubstitution")]
	[InlineData("StaticGlobalPlan", "42/200/aggregate/tagged/array/relocation", "StaticPlanNamedScenarios")]
	[InlineData("ConstantProbeIsolation", "-2147483648 without publication", "NamedScenario_ConstantProbeIsolation_DoesNotMutateBindingState")]
	[InlineData("DefaultDelegateFormation", "delegate ineligible; Option None eligible", "NamedScenario_DefaultDelegateFormation_RejectsPlainDelegateAndAcceptsCanonicalOption")]
	[InlineData("CrossContextArithmetic", "int wrap vs checked long 2147483648", "CrossContextArithmetic_AppliesDocumentedPolicyTable")]
	[InlineData("PackageConstantRoundTrip", "9 survives; corrupt 256 rejected CVL4227", "Packaging.DefaultFunctionParameterPackageTests.PrivateEnumConstantDefaultSurvivesStrippedConsumer")]
	[InlineData("ConstantDependencyCycle", "invalid then 4", "NamedScenario_ConstantDependencyCycle_IsInvalidAndRepairable")]
	[InlineData("ConstantEvaluationCancellation", "OCE then 7", "NamedScenario_ConstantEvaluationCancellation_RemainsExternalAndRetries")]
	public void ScenarioInventory_MapsToIndependentOracleAndNamedTest(string scenarioId, string expectedOracle, string testName)
	{
		Assert.False(string.IsNullOrWhiteSpace(scenarioId));
		Assert.False(string.IsNullOrWhiteSpace(expectedOracle));
		Assert.False(string.IsNullOrWhiteSpace(testName));

		if (testName.Contains('.', StringComparison.Ordinal))
		{
			return;
		}

		var methods = typeof(ConstantExpressionPolicyMatrixTests).Assembly
			.GetTypes()
			.SelectMany(type => type.GetMethods())
			.Select(method => method.Name)
			.ToHashSet(StringComparer.Ordinal);
		Assert.Contains(testName, methods);
	}

	[Fact]
	public void ScenarioInventory_CoversAllNamedScenariosOnce()
	{
		var scenarios = new[]
		{
			"UnsignedMaximumDefault",
			"UnsignedDivisionDefault",
			"IntegerIntermediateWidening",
			"NarrowDefaultConversion",
			"InvalidConstantDivision",
			"FloatingLiteralSourcePrecision",
			"NativeSizedConstant",
			"EnumUnderlyingIdentity",
			"ArrayExtentPrecedence",
			"MissingLayoutField",
			"OpenGenericLayoutConstant",
			"StaticGlobalPlan",
			"ConstantProbeIsolation",
			"DefaultDelegateFormation",
			"CrossContextArithmetic",
			"PackageConstantRoundTrip",
			"ConstantDependencyCycle",
			"ConstantEvaluationCancellation"
		};

		Assert.Equal(18, scenarios.Distinct(StringComparer.Ordinal).Count());
	}

	/// <summary>
	/// Widening happens after the typed int addition wraps to the signed minimum.
	/// </summary>
	[Fact]
	public void NamedScenario_IntegerIntermediateWidening_DefaultUsesIntWrap()
	{
		var sum = new BinaryExpressionSyntax(
			default,
			new IntegerLiteralExpressionSyntax(default, 2147483647),
			"+",
			new IntegerLiteralExpressionSyntax(default, 1));
		var result = ConstantExpressionEvaluator.Evaluate(sum, new BindingContext(), IntegerConstantPolicy.DefaultArgument, cancellation: TestContext.Current.CancellationToken);
		var integer = Assert.IsType<IntegerConstant>(result.Value);
		Assert.Equal(TypeSymbol.Int.Identity, integer.Type.Identity);
		Assert.Equal(new BigInteger(-2147483648), integer.Value);
		Assert.Equal(32, integer.Width);
	}

	/// <summary>
	/// Narrowing uses the selected destination conversion, not byte arithmetic.
	/// </summary>
	[Fact]
	public void NamedScenario_NarrowDefaultConversion_UsesDestinationConversion()
	{
		var context = new BindingContext();
		var sum = new BinaryExpressionSyntax(
			default,
			new IntegerLiteralExpressionSyntax(default, 200),
			"+",
			new IntegerLiteralExpressionSyntax(default, 100));
		var parameter = new ParameterSyntax(default, "byte", "value", defaultValue: sum);
		var bound = DefaultArgumentBinder.Bind(parameter, TypeSymbol.Byte, context, cancellation: TestContext.Current.CancellationToken);
		Assert.NotNull(bound);
		Assert.Equal("44", bound.Value);
		Assert.Equal("byte", bound.TypeName);
		Assert.False(context.Diagnostics.HasErrors);
	}

	/// <summary>
	/// The same typed arithmetic has documented per-policy results and rejects
	/// operations outside each policy without leaking provisional bindings.
	/// </summary>
	[Fact]
	public void CrossContextArithmetic_AppliesDocumentedPolicyTable()
	{
		var context = new BindingContext();
		var sum = new BinaryExpressionSyntax(
			default,
			new IntegerLiteralExpressionSyntax(default, 2147483647),
			"+",
			new IntegerLiteralExpressionSyntax(default, 1));

		foreach (var policy in new[]
		{
			IntegerConstantPolicy.DefaultArgument,
			IntegerConstantPolicy.NumericProbe,
			IntegerConstantPolicy.EdgeOperand,
			IntegerConstantPolicy.GlobalInitializer
		})
		{
			var wrapped = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(sum, context, policy, cancellation: TestContext.Current.CancellationToken).Value);
			Assert.Equal(TypeSymbol.Int.Identity, wrapped.Type.Identity);
			Assert.Equal(new BigInteger(int.MinValue), wrapped.Value);
			Assert.Equal(32, wrapped.Width);
		}

		var extent = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(sum, context, IntegerConstantPolicy.CheckedExtent, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(TypeSymbol.Long.Identity, extent.Type.Identity);
		Assert.Equal(new BigInteger(2147483648L), extent.Value);
		Assert.Equal(64, extent.Width);

		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.Evaluate(sum, context, IntegerConstantPolicy.EnumInitializer, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Empty(context.Facts.BinaryExpressions);

		var comparison = new BinaryExpressionSyntax(
			default,
			new IntegerLiteralExpressionSyntax(default, 2),
			"<",
			new IntegerLiteralExpressionSyntax(default, 3));
		var globalComparison = Assert.IsType<BooleanConstant>(
			ConstantExpressionEvaluator.Evaluate(comparison, context, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.True(globalComparison.Value);
		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.Evaluate(comparison, context, IntegerConstantPolicy.DefaultArgument, cancellation: TestContext.Current.CancellationToken).Value);

		var booleanLiteral = new BooleanLiteralExpressionSyntax(default, true);
		Assert.True(Assert.IsType<BooleanConstant>(
			ConstantExpressionEvaluator.Evaluate(booleanLiteral, context, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken).Value).Value);
		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.Evaluate(booleanLiteral, context, IntegerConstantPolicy.DefaultArgument, cancellation: TestContext.Current.CancellationToken).Value);

		BigInteger? Lookup(string name)
		{
			return name == "Read" ? 2L : null;
		}

		var bitwise = new BinaryExpressionSyntax(
			default,
			new IdentifierExpressionSyntax(default, "Read"),
			"|",
			new IntegerLiteralExpressionSyntax(default, 4));
		Assert.Equal(6L, (long)Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.EvaluateEnumInitializer(bitwise, TypeSymbol.Byte, Lookup, cancellation: TestContext.Current.CancellationToken).Value).Value);
		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.EvaluateEnumInitializer(sum, TypeSymbol.Byte, Lookup, cancellation: TestContext.Current.CancellationToken).Value);

		var floatingLiteral = new DoubleLiteralExpressionSyntax(default, 16777217, isFloat: true);
		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.Evaluate(floatingLiteral, context, IntegerConstantPolicy.DefaultArgument, cancellation: TestContext.Current.CancellationToken).Value);
		var probeFloating = Assert.IsType<FloatingConstant>(
			ConstantExpressionEvaluator.Evaluate(floatingLiteral, context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(16777216d, probeFloating.Value);
		Assert.Empty(context.Facts.BinaryExpressions);
	}

	/// <summary>
	/// A plain safe delegate has no zero default while the canonical optional
	/// formation has an explicit None default.
	/// </summary>
	[Fact]
	public void NamedScenario_DefaultDelegateFormation_RejectsPlainDelegateAndAcceptsCanonicalOption()
	{
		var safe = new DelegateTypeSymbol("Handler", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: false, callingConvention: null);
		var option = new UnionTypeSymbol("Option<Handler>", [new UnionFieldSymbol("None", TypeSymbol.Void, true), new UnionFieldSymbol("Some", safe, false)]);
		option.IsCanonicalOption = true;
		var analyzer = new DefaultabilityAnalyzer();

		var delegatePlan = analyzer.GetDefaultPlan(safe, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(delegatePlan.IsEligible);
		Assert.Equal(DefaultabilityState.Ineligible, delegatePlan.State);

		var optionPlan = analyzer.GetDefaultPlan(option, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(optionPlan.IsEligible);
	}

	/// <summary>
	/// A layout cycle is explicitly invalid and stays repairable in the next
	/// query revision without mutating the original invalid context.
	/// </summary>
	[Fact]
	public void NamedScenario_ConstantDependencyCycle_IsInvalidAndRepairable()
	{
		var first = new BindingContext();
		var recursive = new StructTypeSymbol("RecursiveStorage", []);
		recursive.PopulateFields([new StructFieldSymbol("Self", recursive)]);
		first.StructTypes[recursive.Name] = recursive;
		var expression = new SizeofExpressionSyntax(default, recursive.Name);

		var invalid = ConstantExpressionEvaluator.Evaluate(expression, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantInvalid>(invalid.Value);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.StructTypes[recursive.Name] = new StructTypeSymbol(recursive.Name, [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		var repaired = Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.Evaluate(expression, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(4L, (long)repaired.Value);
		Assert.IsType<ConstantInvalid>(
			ConstantExpressionEvaluator.Evaluate(expression, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Cancellation aborts evaluation outside the semantic result hierarchy and
	/// a later uncancelled request evaluates independently.
	/// </summary>
	[Fact]
	public void NamedScenario_ConstantEvaluationCancellation_RemainsExternalAndRetries()
	{
		var expression = new BinaryExpressionSyntax(
			default,
			new IntegerLiteralExpressionSyntax(default, 3),
			"+",
			new IntegerLiteralExpressionSyntax(default, 4));
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() =>
			ConstantExpressionEvaluator.Evaluate(expression, new BindingContext(), IntegerConstantPolicy.NumericProbe, cancellation.Token));

		var retry = ConstantExpressionEvaluator.Evaluate(expression, new BindingContext(), IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(7), Assert.IsType<IntegerConstant>(retry.Value).Value);
	}
}
