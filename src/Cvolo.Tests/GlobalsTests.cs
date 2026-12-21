using Cvolo.Analysis.Constants;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class GlobalsTests : CompilerTestBase
{
	[Theory]
	[InlineData("GlobalCounter", "Count: 3")]
	[InlineData("GlobalStruct", "X=100, Y=200")]
	[InlineData("GlobalZeroInit", "Unset: 0")]
	public void Execution(string caseName, string expected)
	{
		var fileName = $"Globals/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Globals");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("GlobalNonConstFail", "must be initialized with a compile-time constant")]
	[InlineData("GlobalConstWriteFail", "Cannot assign to immutable variable 'ReadOnly'")]
	public void Safety_Rejections(string caseName, string expectedError)
	{
		var fileName = $"Globals/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

	[Theory]
	[InlineData("QualifiedAccess", "Bare: 42\nQualified: 42")]
	[InlineData("MathQualifiedGlobals", "IntMax: 2147483647\nUIntMax: 4294967295\nLongMin: -9223372036854775808")]
	public void FullyQualified_Execution(string caseName, string expected)
	{
		var fileName = $"Globals/FQ/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Globals/FQ");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("SameNameDifferentNamespaces", "Alpha: 1\nBeta: 2")]
	[InlineData("SameNameAcrossPackageBoundary", "Root: 10\nQualified: 20")]
	public void SameShortName_QualifiedAccess(string caseName, string expected)
	{
		var folder = $"Globals/FQ/{caseName}";
		var (exitCode, stdout, stderr) = RunCompiler(folder);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);

		var (runCode, runStdout) = ExecuteBinary(caseName, folder);
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Fact]
	public void AmbiguousUnqualifiedReference_Rejected()
	{
		const string folder = "Globals/FQ/AmbiguousUnqualifiedReference";
		var (exitCode, stdout, stderr) = RunCompiler(folder);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1077", stderr);
		Assert.Contains("Reference to 'Value' is ambiguous between 'Alpha.Value' and 'Beta.Value'.", stderr);
	}

	[Theory]
	[InlineData("Folding/RejectsIntegerDivZero", "Division by zero in constant initializer", "CVL2404")]
	[InlineData("GlobalNonConstFail", "must be initialized with a compile-time constant", "CVL2405")]
	public void ConstantInitializer_Rejections(string casePath, string message, string id)
	{
		var (exitCode, stdout, stderr) = RunCompiler($"Globals/{casePath}.cvl");

		Assert.Equal(1, exitCode);
		Assert.Contains(message, stderr);
		Assert.Contains(id, stderr);
	}

	/// <summary>
	/// Declaration compatibility diagnostics report the type projected from the
	/// shared typed constant result rather than a syntax-local approximation.
	/// </summary>
	[Theory]
	[InlineData("NumericConversions/CastNativeIntegerGlobalReject.cvl", "Cannot initialize variable of type 'float' with value of type 'nint'")]
	[InlineData("NumericConversions/NativeArithmeticGlobalReject.cvl", "Cannot initialize variable of type 'double' with value of type 'nint'")]
	[InlineData("NumericConversions/OverflowWrapInexactFloatReject.cvl", "Cannot initialize variable of type 'float' with value of type 'int'")]
	public void ConstantInitializerCompatibilityUsesTypedResultType(string casePath, string expectedMessage)
	{
		var (exitCode, _, stderr) = RunCompiler(casePath);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedMessage, stderr);
	}

	/// <summary>
	/// Accepted global initializers project their selected typed result for
	/// declaration compatibility and static storage formation at both
	/// optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TypedGlobalDeclarationCompatibilityExecutes(string optimization)
	{
		const string caseName = "TypedGlobalCompatibility";
		var fileName = $"Globals/Folding/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

		var (runCode, _) = ExecuteBinary(caseName, "Globals/Folding");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void BindingContext_TracksSameShortNameAcrossNamespaces()
	{
		var (ast, context) = AnalyzeProject("Globals/FQ/SameNameDifferentNamespaces");
		Assert.NotNull(ast);
		var mainUnit = Assert.Single(ast!, unit =>
			unit.Context.FilePath.EndsWith(Path.Combine("SameNameDifferentNamespaces", "Main.cvl"), StringComparison.OrdinalIgnoreCase));

		Assert.True(context.GlobalsByQualifiedName.ContainsKey("Alpha.Value"));
		Assert.True(context.GlobalsByQualifiedName.ContainsKey("Beta.Value"));

		using var resolution = context.EnterResolutionEnvironment(mainUnit);
		var bare = context.ResolveGlobalReference("Value", out var ambiguousCandidates);
		Assert.Null(bare);
		Assert.NotNull(ambiguousCandidates);
		Assert.Contains("Alpha.Value", ambiguousCandidates);
		Assert.Contains("Beta.Value", ambiguousCandidates);
	}
	/// <summary>
	/// Static HIR and the legacy emitter share the same selected destination
	/// plan; no second constant evaluation occurs at the consumer boundary.
	/// </summary>
	[Fact]
	public void StaticHirRetainsExactDeclarationAndPlan()
	{
		var (_, context) = AnalyzeProject("Globals/Folding/TypedStaticPlan.cvl");
		Assert.False(context.Diagnostics.HasErrors);
		var entries = context.GlobalVariables.Where(entry => entry.Symbol.QualifiedGlobalName is "Widened" or "Quotient" or "PairValue").ToArray();
		Assert.Equal(3, entries.Length);
		foreach (var (declaration, symbol) in entries)
		{
			var initializer = Assert.IsType<HirGlobalInitializer>(context.GetHirGlobalInitializer(declaration));
			Assert.Equal(context.GetHirGlobalStorage(symbol), initializer.Storage);
			Assert.Equal(declaration.Initializer!.Span, initializer.Origin.Span);
			Assert.Equal(HirGlobalInitializerKind.ExplicitValue, initializer.Kind);
			Assert.Equal(symbol.StaticInitializer, (StaticInitializerPlan?)initializer.Plan);
			Assert.True(initializer.MatchesStorage(symbol.Type, context.Target.PointerBytes * 8));
			Assert.False((initializer with { Storage = initializer.Storage with { Type = TypeSymbol.Bool.Identity } })
				.MatchesStorage(symbol.Type, context.Target.PointerBytes * 8));
		}
	}

	[Fact]
	public void StaticDelegateHirRetainsSelectedOverload()
	{
		var (_, context) = AnalyzeProject("Delegates/StaticDelegateRelocation.cvl");
		Assert.False(context.Diagnostics.HasErrors);
		var selected = Assert.Single(context.DeclaredFunctionSymbols, entry => entry.Key.Name == "Add"
			&& entry.Value.ReturnType.Equals(TypeSymbol.Int) && entry.Value.Parameters.Count == 1
			&& entry.Value.Parameters[0].Type.Equals(TypeSymbol.Int)).Value;
		var entries = context.GlobalVariables.Where(entry => entry.Symbol.QualifiedGlobalName is "First" or "Second").ToArray();
		Assert.Equal(2, entries.Length);
		foreach (var (declaration, symbol) in entries)
		{
			var initializer = Assert.IsType<HirGlobalInitializer>(context.GetHirGlobalInitializer(declaration));
			Assert.Equal(context.GetSelectedCallableIdentity(selected), initializer.Callable);
			Assert.IsType<StaticFunctionInitializer>(initializer.Plan.Value);
			Assert.True(initializer.MatchesStorage(symbol.Type, context.Target.PointerBytes * 8));
			Assert.False((initializer with { Callable = null }).MatchesStorage(symbol.Type, context.Target.PointerBytes * 8));
		}
	}

	[Fact]
	public void StaticDelegateCallsRetainSelectedGlobalStorage()
	{
		var (_, context) = AnalyzeProject("Delegates/StaticDelegateRelocation.cvl");
		Assert.False(context.Diagnostics.HasErrors);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var calls = body.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		for (var index = 0; index < calls.Length; index++)
		{
			var call = calls[index];
			var global = Assert.IsType<HirGlobalStorage>(call.Selection.DelegateGlobal);
			Assert.Equal(index == 0 ? "First" : "Second", global.QualifiedName);
			Assert.Equal(context.GetHirGlobalStorage(context.GlobalsByQualifiedName[global.QualifiedName]), global);
			var load = Assert.IsType<HirLoad>(body.GetOperation(call.DelegateValue!.Value));
			var place = Assert.IsType<HirGlobalPlace>(body.GetOperation(load.Place));
			Assert.Equal(global.Identity, place.Global);
			Assert.True(load.Id.Ordinal < call.Arguments[0].Ordinal);

			var wrongGlobal = calls[1 - index].Selection.DelegateGlobal;
			var invalid = call with { Selection = call.Selection with { DelegateGlobal = wrongGlobal } };
			Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(call.Id.Ordinal, invalid) }));
		}
	}

	[Fact]
	public void StaticDefaultHirRetainsNestedRecipe()
	{
		var (_, context) = AnalyzeProject("ContextualDefault/GlobalTaggedDefaults.cvl");
		Assert.False(context.Diagnostics.HasErrors);
		var (declaration, symbol) = Assert.Single(context.GlobalVariables, entry => entry.Symbol.QualifiedGlobalName == "Slots");
		var initializer = Assert.IsType<HirGlobalInitializer>(context.GetHirGlobalInitializer(declaration));
		Assert.Equal(HirGlobalInitializerKind.ExplicitDefault, initializer.Kind);
		var array = Assert.IsType<StaticArrayInitializer>(initializer.Plan.Value);
		var aggregate = Assert.IsType<StaticAggregateInitializer>(array.Element.Value);
		var tagged = Assert.IsType<StaticTaggedInitializer>(aggregate.Fields["Maybe"].Value);
		Assert.Equal("None", tagged.Variant);
		Assert.True(initializer.MatchesStorage(symbol.Type, context.Target.PointerBytes * 8));
	}

	/// <summary>
	/// The static plan is already formed in analysis, before LLVM can
	/// consume any initializer. Arithmetic and destination conversion
	/// have independent expected bit patterns.
	/// </summary>
	[Fact]
	public void GlobalInitializerPlanContainsDestinationBits()
	{
		var (_, context) = AnalyzeProject("Globals/Folding/TypedStaticPlan.cvl");
		Assert.False(context.Diagnostics.HasErrors);

		var widened = context.GlobalsByQualifiedName["Widened"];
		Assert.Equal(unchecked((ulong)-2147483648L), Assert.IsType<StaticIntegerInitializer>(widened.StaticInitializer!.Value.Value).Bits);

		var quotient = context.GlobalsByQualifiedName["Quotient"];
		Assert.Equal(9223372036854775807UL, Assert.IsType<StaticIntegerInitializer>(quotient.StaticInitializer!.Value.Value).Bits);

		var pair = context.GlobalsByQualifiedName["PairValue"];
		var aggregate = Assert.IsType<StaticAggregateInitializer>(pair.StaticInitializer!.Value.Value);
		Assert.Equal(0UL, Assert.IsType<StaticIntegerInitializer>(aggregate.Fields["Rounded"].Value).Bits);
		Assert.Equal(127UL, Assert.IsType<StaticIntegerInitializer>(aggregate.Fields["Narrowed"].Value).Bits);
	}

	/// <summary>
	/// Checks the encoded scalar and aggregate results independently at
	/// both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TypedStaticInitializerPlanExecutes(string optimization)
	{
		const string fileName = "Globals/Folding/TypedStaticPlan.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary("TypedStaticPlan", "Globals/Folding");
		Assert.Equal(0, runCode);
	}

}
