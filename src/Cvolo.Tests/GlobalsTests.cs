using System.Collections.Immutable;
using System.Reflection;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Emitter.LLVM.Codegen;
using Cvolo.Emitter.LLVM.Codegen.Emitters;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;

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
	/// The registrar admission gate reports the same concrete or rejected outcome
	/// as the shared evaluator for scalar, enum, layout, aggregate and runtime
	/// initializer forms.
	/// </summary>
	[Fact]
	public void LegacyShapeGateMatchesCommonEvaluatorDiagnostics()
	{
		const string nonConstantFile = "Globals/GlobalNonConstFail.cvl";
		var (nonConstantExit, _, nonConstantStderr) = RunCompiler(nonConstantFile);
		Assert.Equal(1, nonConstantExit);
		Assert.Contains("CVL2405", nonConstantStderr);
		Assert.Contains("must be initialized with a compile-time constant", nonConstantStderr);
		var (nonConstantAst, nonConstantContext) = AnalyzeProject(nonConstantFile);
		var nonConstantInitializer = Assert.Single(
			nonConstantAst!.SelectMany(unit => unit.Members).OfType<GlobalVariableDeclarationSyntax>(),
			declaration => declaration.Name == "Bad").Initializer!;
		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.Evaluate(nonConstantInitializer, nonConstantContext, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken).Value);

		const string divisionFile = "Globals/Folding/RejectsIntegerDivZero.cvl";
		var (divisionExit, _, divisionStderr) = RunCompiler(divisionFile);
		Assert.Equal(1, divisionExit);
		Assert.Contains("CVL2404", divisionStderr);
		var (divisionAst, divisionContext) = AnalyzeProject(divisionFile);
		var divisionInitializer = Assert.Single(
			divisionAst!.SelectMany(unit => unit.Members).OfType<GlobalVariableDeclarationSyntax>(),
			declaration => declaration.Name == "x").Initializer!;
		var invalidDivision = Assert.IsType<ConstantInvalid>(
			ConstantExpressionEvaluator.Evaluate(divisionInitializer, divisionContext, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken).Value);
		Assert.Equal(DiagnosticIds.DivisionByZeroConstant, invalidDivision.DiagnosticId);

		const string aggregateFile = "Globals/Folding/InvalidAggregateMemberFail.cvl";
		var (aggregateExit, _, aggregateStderr) = RunCompiler(aggregateFile);
		Assert.Equal(1, aggregateExit);
		Assert.Contains("CVL2405", aggregateStderr);
		var (aggregateAst, aggregateContext) = AnalyzeProject(aggregateFile);
		var aggregateInitializer = Assert.IsType<StructInitializationExpressionSyntax>(Assert.Single(
			aggregateAst!.SelectMany(unit => unit.Members).OfType<GlobalVariableDeclarationSyntax>(),
			declaration => declaration.Name == "Value").Initializer);
		var runtimeMember = Assert.Single(aggregateInitializer.Initializers, member => member.MemberName == "Y").Expression;
		Assert.IsType<ConstantUnsupported>(
			ConstantExpressionEvaluator.Evaluate(runtimeMember, aggregateContext, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken).Value);

		const string compatibilityFile = "Globals/Folding/TypedGlobalCompatibility.cvl";
		var (compatibilityAst, compatibilityContext) = AnalyzeProject(compatibilityFile);
		Assert.False(compatibilityContext.Diagnostics.HasErrors);
		var acceptedDeclarations = compatibilityAst!.SelectMany(unit => unit.Members)
			.OfType<GlobalVariableDeclarationSyntax>()
			.Where(declaration => declaration.Name is "Character" or "Compared" or "Size" or "Cast" or "NativeSum")
			.ToArray();
		Assert.Equal(5, acceptedDeclarations.Length);
		foreach (var declaration in acceptedDeclarations)
		{
			var result = ConstantExpressionEvaluator.Evaluate(declaration.Initializer!, compatibilityContext, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken).Value;
			Assert.True(
				result is IntegerConstant or FloatingConstant or BooleanConstant or EnumConstant,
				$"{declaration.Name} evaluated to {result.GetType().Name}.");
		}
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

	[Fact]
	public void StaticPlan_CoversScalarFloatingEnumAggregateArrayTaggedAndFunctionRelocation()
	{
		const string fileName = "Globals/Folding/StaticFormationMatrix.cvl";
		var (_, context) = AnalyzeProject(fileName);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		Assert.Equal(42UL, Assert.IsType<StaticIntegerInitializer>(context.GlobalsByQualifiedName["Scalar"].StaticInitializer!.Value.Value).Bits);
		Assert.Equal(65UL, Assert.IsType<StaticIntegerInitializer>(context.GlobalsByQualifiedName["Character"].StaticInitializer!.Value.Value).Bits);
		Assert.Equal(200UL, Assert.IsType<StaticIntegerInitializer>(context.GlobalsByQualifiedName["Chosen"].StaticInitializer!.Value.Value).Bits);

		var aggregate = Assert.IsType<StaticAggregateInitializer>(context.GlobalsByQualifiedName["Value"].StaticInitializer!.Value.Value);
		Assert.Equal(3UL, Assert.IsType<StaticIntegerInitializer>(aggregate.Fields["Count"].Value).Bits);
		Assert.True(Assert.IsType<StaticFloatingInitializer>(aggregate.Fields["Weight"].Value).IsSingle);
		Assert.False(Assert.IsType<StaticFloatingInitializer>(aggregate.Fields["Precision"].Value).IsSingle);
		Assert.Equal(200UL, Assert.IsType<StaticIntegerInitializer>(aggregate.Fields["Selected"].Value).Bits);
		var nested = Assert.IsType<StaticAggregateInitializer>(aggregate.Fields["Item"].Value);
		Assert.Equal("None", Assert.IsType<StaticTaggedInitializer>(nested.Fields["Maybe"].Value).Variant);

		var array = Assert.IsType<StaticArrayInitializer>(context.GlobalsByQualifiedName["Slots"].StaticInitializer!.Value.Value);
		var element = Assert.IsType<StaticAggregateInitializer>(array.Element.Value);
		Assert.Equal("None", Assert.IsType<StaticTaggedInitializer>(element.Fields["Maybe"].Value).Variant);

		var relocation = Assert.IsType<StaticFunctionInitializer>(context.GlobalsByQualifiedName["Handler"].StaticInitializer!.Value.Value);
		Assert.StartsWith("Add", relocation.FunctionName, StringComparison.Ordinal);
	}

	/// <summary>
	/// Named static-global scenarios preserve typed scalar values, target layout
	/// facts, omitted aggregate defaults, arrays, tags and relocations at O0/O3.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StaticPlanNamedScenarios(string optimization)
	{
		const string matrixFile = "Globals/Folding/StaticFormationMatrix.cvl";
		var (matrixExit, matrixStdout, matrixStderr) = RunCompiler(matrixFile, optimization);
		AssertCompilationSucceeded(matrixExit, matrixStdout, matrixStderr, matrixFile);
		var (matrixRun, _) = ExecuteBinary("StaticFormationMatrix", "Globals/Folding");
		Assert.Equal(0, matrixRun);

		var omittedFile = "Globals/Folding/OmittedFieldDefault.cvl";
		var (omittedExit, omittedStdout, omittedStderr) = RunCompiler(omittedFile, optimization);
		AssertCompilationSucceeded(omittedExit, omittedStdout, omittedStderr, omittedFile);
		var (omittedRun, _) = ExecuteBinary("OmittedFieldDefault", "Globals/Folding");
		Assert.Equal(0, omittedRun);

		var (_, context) = AnalyzeProject(matrixFile);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var holder = context.ResolveType("Holder");
		Assert.Equal(0, context.LayoutService.TryGetFieldOffset(holder, ["Count"]));
		Assert.Equal(4, context.LayoutService.TryGetFieldOffset(holder, ["Weight"]));
		Assert.Equal(8, context.LayoutService.TryGetFieldOffset(holder, ["Precision"]));
		Assert.Equal(16, context.LayoutService.TryGetFieldOffset(holder, ["Selected"]));
		Assert.Equal(42UL, Assert.IsType<StaticIntegerInitializer>(context.GlobalsByQualifiedName["Scalar"].StaticInitializer!.Value.Value).Bits);
		Assert.Equal(0x80000000UL, Assert.IsType<StaticFloatingInitializer>(context.GlobalsByQualifiedName["NegativeZeroSingle"].StaticInitializer!.Value.Value).Bits);
		Assert.Equal(0x8000000000000000UL, Assert.IsType<StaticFloatingInitializer>(context.GlobalsByQualifiedName["NegativeZeroWide"].StaticInitializer!.Value.Value).Bits);
		Assert.Equal(200UL, Assert.IsType<StaticIntegerInitializer>(context.GlobalsByQualifiedName["Chosen"].StaticInitializer!.Value.Value).Bits);

		var aggregate = Assert.IsType<StaticAggregateInitializer>(context.GlobalsByQualifiedName["Value"].StaticInitializer!.Value.Value);
		Assert.Equal(3UL, Assert.IsType<StaticIntegerInitializer>(aggregate.Fields["Count"].Value).Bits);
		Assert.Equal(0x3FC00000UL, Assert.IsType<StaticFloatingInitializer>(aggregate.Fields["Weight"].Value).Bits);
		Assert.Equal(0x4004000000000000UL, Assert.IsType<StaticFloatingInitializer>(aggregate.Fields["Precision"].Value).Bits);
		var nested = Assert.IsType<StaticAggregateInitializer>(aggregate.Fields["Item"].Value);
		Assert.Equal(4UL, Assert.IsType<StaticIntegerInitializer>(nested.Fields["Id"].Value).Bits);
		Assert.Equal("None", Assert.IsType<StaticTaggedInitializer>(nested.Fields["Maybe"].Value).Variant);

		var array = Assert.IsType<StaticArrayInitializer>(context.GlobalsByQualifiedName["Slots"].StaticInitializer!.Value.Value);
		Assert.Equal("None", Assert.IsType<StaticTaggedInitializer>(Assert.IsType<StaticAggregateInitializer>(array.Element.Value).Fields["Maybe"].Value).Variant);
		Assert.StartsWith("Add", Assert.IsType<StaticFunctionInitializer>(context.GlobalsByQualifiedName["Handler"].StaticInitializer!.Value.Value).FunctionName, StringComparison.Ordinal);

		var (_, omittedContext) = AnalyzeProject(omittedFile);
		Assert.False(omittedContext.Diagnostics.HasErrors);
		var omittedAggregate = Assert.IsType<StaticAggregateInitializer>(omittedContext.GlobalsByQualifiedName["Value"].StaticInitializer!.Value.Value);
		Assert.Equal(9UL, Assert.IsType<StaticIntegerInitializer>(omittedAggregate.Fields["Count"].Value).Bits);
		Assert.Equal("None", Assert.IsType<StaticTaggedInitializer>(omittedAggregate.Fields["Maybe"].Value).Variant);
	}

	[Fact]
	public void StaticPlan_ZeroRecipeIsOnlyStorageNotSemanticDefault()
	{
		var (_, implicitContext) = AnalyzeProject("Globals/GlobalZeroInit.cvl");
		Assert.False(implicitContext.Diagnostics.HasErrors);
		var (implicitDeclaration, implicitSymbol) = Assert.Single(implicitContext.GlobalVariables, entry => entry.Symbol.QualifiedGlobalName == "Unset");
		var implicitInitializer = Assert.IsType<HirGlobalInitializer>(implicitContext.GetHirGlobalInitializer(implicitDeclaration));
		Assert.Equal(HirGlobalInitializerKind.ImplicitStorage, implicitInitializer.Kind);
		Assert.IsType<StaticZeroInitializer>(implicitInitializer.Plan.Value);
		Assert.True(implicitInitializer.MatchesStorage(implicitSymbol.Type, implicitContext.Target.PointerBytes * 8));

		var (_, explicitContext) = AnalyzeProject("ContextualDefault/GlobalDefaultStruct.cvl");
		Assert.False(explicitContext.Diagnostics.HasErrors);
		var (explicitDeclaration, explicitSymbol) = Assert.Single(explicitContext.GlobalVariables, entry => entry.Symbol.QualifiedGlobalName == "origin");
		var explicitInitializer = Assert.IsType<HirGlobalInitializer>(explicitContext.GetHirGlobalInitializer(explicitDeclaration));
		Assert.Equal(HirGlobalInitializerKind.ExplicitDefault, explicitInitializer.Kind);
		Assert.IsType<StaticZeroInitializer>(explicitInitializer.Plan.Value);
		Assert.True(explicitInitializer.MatchesStorage(explicitSymbol.Type, explicitContext.Target.PointerBytes * 8));
	}

	[Fact]
	public void StaticPlan_RejectsMissingOrMismatchedPlanAtEmitter()
	{
		AssertEmitterRejectsInvalidPlans();
	}

	[Fact]
	public void GlobalFloatNegativeZeroPlanPreservesBits()
	{
		const string fileName = "Globals/Folding/StaticFormationMatrix.cvl";
		var (_, context) = AnalyzeProject(fileName);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var single = Assert.IsType<StaticFloatingInitializer>(context.GlobalsByQualifiedName["NegativeZeroSingle"].StaticInitializer!.Value.Value);
		Assert.True(single.IsSingle);
		Assert.Equal(0x80000000UL, single.Bits);
		Assert.Equal(-0.0f, BitConverter.Int32BitsToSingle(unchecked((int)single.Bits)));

		var wide = Assert.IsType<StaticFloatingInitializer>(context.GlobalsByQualifiedName["NegativeZeroWide"].StaticInitializer!.Value.Value);
		Assert.False(wide.IsSingle);
		Assert.Equal(0x8000000000000000UL, wide.Bits);
		Assert.Equal(-0.0d, BitConverter.Int64BitsToDouble(unchecked((long)wide.Bits)));
	}

	[Fact]
	public void GlobalEnumPlanPreservesExplicitUnderlyingValue()
	{
		const string fileName = "Globals/Folding/StaticFormationMatrix.cvl";
		var (_, context) = AnalyzeProject(fileName);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var selected = context.GlobalsByQualifiedName["Chosen"];
		var plan = Assert.IsType<StaticIntegerInitializer>(selected.StaticInitializer!.Value.Value);
		Assert.Equal(200UL, plan.Bits);
		var chosenEntry = Assert.Single(context.GlobalVariables, candidate => candidate.Symbol.QualifiedGlobalName == "Chosen");
		var initializer = Assert.IsType<HirGlobalInitializer>(context.GetHirGlobalInitializer(chosenEntry.Node));
		Assert.True(initializer.MatchesStorage(selected.Type, context.Target.PointerBytes * 8));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GlobalArrayTaggedFunctionPlansMatchEmission(string optimization)
	{
		const string fileName = "Globals/Folding/StaticFormationMatrix.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

		var (runCode, _) = ExecuteBinary("StaticFormationMatrix", "Globals/Folding");
		Assert.Equal(0, runCode);

		var (_, context) = AnalyzeProject(fileName);
		Assert.False(context.Diagnostics.HasErrors);
		Assert.IsType<StaticArrayInitializer>(context.GlobalsByQualifiedName["Slots"].StaticInitializer!.Value.Value);
		Assert.IsType<StaticFunctionInitializer>(context.GlobalsByQualifiedName["Handler"].StaticInitializer!.Value.Value);
		Assert.IsType<StaticAggregateInitializer>(context.GlobalsByQualifiedName["Value"].StaticInitializer!.Value.Value);

		var (irExitCode, ir, irStderr) = RunCompiler(fileName, "-O0", "--llvm", "--emit-ir");
		AssertCompilationSucceeded(irExitCode, ir, irStderr, $"{fileName} (IR oracle)");
		Assert.Contains("@Value", ir);
		Assert.Contains("@Slots", ir);
		Assert.Contains("@Handler", ir);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GlobalAggregateOmittedFieldUsesValidatedDefault(string optimization)
	{
		const string fileName = "Globals/Folding/OmittedFieldDefault.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

		var (runCode, _) = ExecuteBinary("OmittedFieldDefault", "Globals/Folding");
		Assert.Equal(0, runCode);

		var (_, context) = AnalyzeProject(fileName);
		Assert.False(context.Diagnostics.HasErrors);
		var aggregate = Assert.IsType<StaticAggregateInitializer>(context.GlobalsByQualifiedName["Value"].StaticInitializer!.Value.Value);
		Assert.Equal(9UL, Assert.IsType<StaticIntegerInitializer>(aggregate.Fields["Count"].Value).Bits);
		Assert.Equal("None", Assert.IsType<StaticTaggedInitializer>(aggregate.Fields["Maybe"].Value).Variant);
	}

	[Theory]
	[InlineData("DuplicateFieldFail", "CVL4050", "Duplicate initializer for field 'X'")]
	[InlineData("UnknownFieldFail", "CVL4093", "Struct 'Pair' does not contain field 'Z'")]
	public void GlobalAggregateDuplicateAndUnknownMembersRejected(string caseName, string diagnosticId, string message)
	{
		var fileName = $"Globals/Folding/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.Equal(1, exitCode);
		Assert.Contains(diagnosticId, stderr);
		Assert.Contains(message, stderr);

		var (_, context) = AnalyzeProject(fileName);
		Assert.DoesNotContain(context.GlobalVariables, entry => entry.Symbol.QualifiedGlobalName == "Value" && entry.Symbol.StaticInitializer is not null);
	}

	[Fact]
	public void GlobalNonConstantDependentInvalidMemberProducesDiagnosticWithoutPlan()
	{
		const string fileName = "Globals/Folding/InvalidAggregateMemberFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.Equal(1, exitCode);
		Assert.Contains("CVL2405", stderr);

		var (_, context) = AnalyzeProject(fileName);
		Assert.True(context.Diagnostics.HasErrors);
		Assert.DoesNotContain(context.GlobalVariables, entry => entry.Symbol.QualifiedGlobalName == "Value" && entry.Symbol.StaticInitializer is not null);
	}

	[Theory]
	[InlineData("GlobalDelegateDefaultFail", "CVL4196")]
	[InlineData("GlobalDelegateNullFail", "CVL1326")]
	public void GlobalSafeDelegateDefaultAndNullRejected(string caseName, string diagnosticId)
	{
		var fileName = $"Globals/Folding/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.Equal(1, exitCode);
		Assert.Contains(diagnosticId, stderr);

		var (_, context) = AnalyzeProject(fileName);
		Assert.DoesNotContain(context.GlobalVariables, entry => entry.Symbol.QualifiedGlobalName == "Handler" && entry.Symbol.StaticInitializer is not null);
	}

	[Fact]
	public void StaticInitializerPlanner_RejectsUnvalidatedSafeDelegateZero()
	{
		var context = new BindingContext();
		var safe = new DelegateTypeSymbol("Handler", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: false, callingConvention: null);
		var planner = new StaticInitializerPlanner(context);

		Assert.Null(planner.Build(safe, null));
		Assert.Null(planner.Build(safe, new DefaultExpressionSyntax(default, "Handler")));
		Assert.Null(planner.Build(safe, new DefaultExpressionSyntax(default, null)));

		var analyzer = new DefaultabilityAnalyzer();
		var plan = analyzer.GetDefaultPlan(safe, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(plan.IsEligible);
		Assert.Contains("non-null", plan.Reason!, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void GlobalEmitter_RejectsMissingFieldAndMismatchedPlan()
	{
		AssertEmitterRejectsInvalidPlans();
	}

	private void AssertEmitterRejectsInvalidPlans()
	{
		const string fileName = "Globals/Folding/StaticFormationMatrix.cvl";
		var (_, context) = AnalyzeProject(fileName);
		Assert.False(context.Diagnostics.HasErrors);
		var holder = Assert.IsType<StructTypeSymbol>(context.GlobalsByQualifiedName["Value"].Type);

		var llvm = LLVMContextRef.Global;
		var module = llvm.CreateModuleWithName("global_plan_rejection");
		var builder = llvm.CreateBuilder();
		try
		{
			module.DataLayout = "e-p:64:64";
			var codegen = new CodegenContext(llvm, module, builder, new TargetLayout())
			{
				BindingContext = context
			};
			codegen.LlvmStructTypes[holder.Identity] = llvm.CreateNamedStruct(holder.Name);
			var emitter = new GlobalEmitter(codegen, null);
			var encode = typeof(GlobalEmitter).GetMethod("EncodeInitializer", BindingFlags.Instance | BindingFlags.NonPublic)!;

			var missingPlan = new StaticInitializerPlan(new StaticAggregateInitializer(holder.Identity, ImmutableDictionary<string, StaticInitializerPlan>.Empty));
			var missing = Assert.Throws<TargetInvocationException>(() => encode.Invoke(emitter, [holder, missingPlan, codegen.LlvmStructTypes[holder.Identity], null]));
			Assert.Contains("Missing static field plan", missing.InnerException!.Message);

			var extraBuilder = ImmutableDictionary.CreateBuilder<string, StaticInitializerPlan>(StringComparer.Ordinal);
			foreach (var field in holder.StorageFields)
				extraBuilder.Add(field.Name, new StaticZeroInitializer());

			extraBuilder.Add("Unknown", new StaticZeroInitializer());
			var extraPlan = new StaticInitializerPlan(new StaticAggregateInitializer(holder.Identity, extraBuilder.ToImmutable()));
			var extra = Assert.Throws<TargetInvocationException>(() => encode.Invoke(emitter, [holder, extraPlan, codegen.LlvmStructTypes[holder.Identity], null]));
			Assert.Contains("Unexpected static field plan", extra.InnerException!.Message);

			var mismatched = Assert.Throws<TargetInvocationException>(() => encode.Invoke(emitter, [TypeSymbol.Double, new StaticInitializerPlan(new StaticIntegerInitializer(1)), LLVMTypeRef.Double, null]));
			Assert.Contains("does not match", mismatched.InnerException!.Message);
		}
		finally
		{
			builder.Dispose();
			module.Dispose();
		}
	}
}
