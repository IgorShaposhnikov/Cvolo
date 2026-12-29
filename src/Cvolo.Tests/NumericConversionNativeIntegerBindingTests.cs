using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionNativeIntegerBindingTests : NumericConversionTestBase
{
	/// <summary>
	/// Native integer casts must wrap at the binding target width before explicit
	/// floating conversion, without changing implicit conversion eligibility.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, "nint", 4294967295UL, -1L)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nint", 4294967295UL, 4294967295L)]
	[InlineData("i686-pc-linux-gnu", 4, "nuint", 4294967296UL, 0L)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nuint", 4294967296UL, 4294967296L)]
	public void NativeIntegerConstantCastsFollowBindingTarget(string triple, int pointerBytes, string typeName, ulong magnitude, long expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));

		var literal = new IntegerLiteralExpressionSyntax(default, magnitude, "ulong");
		var cast = new UnaryExpressionSyntax(default, $"({typeName})", literal);
		var nativeType = typeName == "nint" ? TypeSymbol.NInt : TypeSymbol.NUInt;

		Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(cast, context, out var integer, out var typedSource));
		Assert.Equal(new BigInteger(expected), integer);
		Assert.Equal(nativeType, typedSource);
		Assert.False(NumericConversionSemantics.IsImplicitConversionAllowed(TypeSymbol.Double, nativeType, cast, context));

		var floatingCast = new UnaryExpressionSyntax(default, "(double)", cast);
		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(floatingCast, TypeSymbol.Double, context, out var floating));
		Assert.Equal((double)expected, floating);
	}

	/// <summary>
	/// Native shift edge classification reads the target width rather than a
	/// context-free 64-bit assumption.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, IntegerEdgeConstantFailure.InvalidShiftCount)]
	[InlineData("x86_64-pc-linux-gnu", 8, IntegerEdgeConstantFailure.None)]
	public void NativeIntegerShiftEdgeClassificationFollowsBindingTarget(string triple, int pointerBytes, IntegerEdgeConstantFailure expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		var nativeValue = new UnaryExpressionSyntax(default,
			"(nint)",
			new IntegerLiteralExpressionSyntax(default, 1UL, "int"));
		var shift = new BinaryExpressionSyntax(default, nativeValue, "<<", new IntegerLiteralExpressionSyntax(default, 32UL));
		var binding = BinaryExpressionBinder.Bind(context, shift, TypeSymbol.NInt, TypeSymbol.Int);

		Assert.True(binding.IsSuccess);
		Assert.Equal(pointerBytes * 8, binding.GetIntegerEdgeValueBitWidth(context.Target));
		Assert.Equal(expected, IntegerEdgeSemantics.ClassifyConstantEdge(binding, context));
	}

	/// <summary>
	/// Declaration probes do not publish provisional operations. Final
	/// storage evaluation consumes the operation supplied by validation.
	/// </summary>
	[Fact]
	public void FinalStaticEvaluationRequiresPublishedBinaryBinding()
	{
		var context = new BindingContext();
		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);
		var expression = new UnaryExpressionSyntax(default, "+", sum);

		var preliminary = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(preliminary.Value).Value);
		Assert.Empty(context.Facts.BinaryExpressions);

		var missing = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantUnsupported>(missing.Value);
		Assert.Empty(context.Facts.BinaryExpressions);

		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		Assert.True(binding.IsSuccess);
		context.FactsWriter.BinaryExpressions.Add(sum, binding);

		var final = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(final.Value).Value);
		Assert.Same(binding, Assert.Single(context.Facts.BinaryExpressions).Value);
	}

	/// <summary>
	/// Binding selects every compound operation before execution. The
	/// evaluator can then reuse the bound tree without rebinding source.
	/// </summary>
	[Fact]
	public void ConstantBindingAndExecutionAreSeparate()
	{
		var context = new BindingContext();
		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);
		var cast = new UnaryExpressionSyntax(default, "(long)", sum);

		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		context.FactsWriter.BinaryExpressions.Add(sum, binding);

		var bound = ConstantExpressionEvaluator.BindConstant(cast, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(TypeSymbol.Long, bound.ResultType);
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		var result = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(bound, context, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(TypeSymbol.Long, result.Type);
		Assert.Equal(new BigInteger(int.MinValue), result.Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		// The tree owns the selected operations; removing the publication
		// cannot force execution to resolve the original source expression.
		context.FactsWriter.BinaryExpressions.Clear();
		var repeated = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(bound, context, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(result, repeated);
		Assert.Empty(context.Facts.BinaryExpressions);
	}

	/// <summary>
	/// Fixed binary32 bit oracles straddle the midpoint at large integer
	/// magnitudes, including the signed path and ties to even.
	/// </summary>
	[Theory]
	[InlineData(9223372586610589695UL, false, 0x5f000000UL)]
	[InlineData(9223372586610589696UL, false, 0x5f000000UL)]
	[InlineData(9223372586610589697UL, false, 0x5f000001UL)]
	[InlineData(4611686293305294847UL, true, 0xde800000UL)]
	[InlineData(4611686293305294848UL, true, 0xde800000UL)]
	[InlineData(4611686293305294849UL, true, 0xde800001UL)]
	public void IntegerToBinary32RoundsAtExactMidpoints(ulong magnitude, bool negative, ulong expectedBits)
	{
		var value = new BigInteger(magnitude);
		if (negative)
			value = -value;

		Assert.Equal(expectedBits, FloatingConstant.FromInteger(value, TypeSymbol.Float).Bits);
	}

	/// <summary>
	/// Explicit floating arguments must widen from their rounded source value,
	/// exactly like declaration-bound defaults, before LLVM call formation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FloatingCallArgumentsMatchCanonicalDefaults(string optimization)
	{
		const string caseName = "FloatingCallArguments";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Independently constructed targets with the same effective layout and policy
	/// compare and hash by value, while any effective difference stays distinct.
	/// </summary>
	[Fact]
	public void TargetContextUsesEffectiveValueEquality()
	{
		var first = TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-m:e-p:64:64");
		var second = TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-m:e-p:64:64");
		Assert.Equal(first, second);
		Assert.Equal(first.GetHashCode(), second.GetHashCode());
		Assert.NotEqual(first, TargetContext.Create("x86_64-pc-windows-msvc", 8, "e-m:e-p:64:64"));
		Assert.NotEqual(first, TargetContext.Create("i686-pc-linux-gnu", 4, "e-m:e-p:32:32"));
		Assert.NotEqual(first, TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-m:e-p:64:64", allowNativeAggregates: false));
	}

	/// <summary>
	/// Nested constant evaluation records the definition, target, storage, and enum
	/// queries it reads so reuse validation observes every contributing family.
	/// </summary>
	[Fact]
	public void ConstantDependencies_RecordDefinitionTargetAndConstantReferences()
	{
		var context = new BindingContext();
		var structure = new StructTypeSymbol("DependencyLayout", [new StructFieldSymbol("Value", TypeSymbol.Long)]);
		context.StructTypes[structure.Name] = structure;
		using var reads = context.SemanticQueries.BeginReadCapture();
		var size = ConstantExpressionEvaluator.EvaluateLayout(
			new SizeofExpressionSyntax(default, "DependencyLayout"), context, structure, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(8), Assert.IsType<IntegerConstant>(size.Value).Value);
		var layoutDependencies = reads.Complete();
		Assert.Contains(layoutDependencies, dependency => dependency.Key is QueryRequest { Name: "constant.storage" });
		Assert.Contains(layoutDependencies, dependency => dependency.Key is QueryRequest { Name: "layout.concrete" });

		var enumeration = new EnumTypeSymbol("DependencyEnum",
			[new EnumVariantSymbol("Value", 3)], TypeSymbol.Int);
		context.EnumTypes[enumeration.Name] = enumeration;
		using var enumReads = context.SemanticQueries.BeginReadCapture();
		var metadata = ConstantExpressionEvaluator.EvaluateEnumMetadata(
			enumeration, "Max", context, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(3), Assert.IsType<IntegerConstant>(metadata.Value).Value);
		var enumDependencies = enumReads.Complete();
		Assert.Contains(enumDependencies, dependency => dependency.Key is QueryRequest { Name: "constant.enum.metadata" });
		Assert.All(enumDependencies.OfType<QueryDependency>().Where(dependency => dependency.Key is QueryRequest),
			dependency => Assert.True(((QueryRequest)dependency.Key).Reusable));

		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var cast = new UnaryExpressionSyntax(default, "(long)", literal);
		using var operationReads = context.SemanticQueries.BeginReadCapture();
		Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(cast, context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);
		var operationDependencies = operationReads.Complete();
		Assert.DoesNotContain(operationDependencies, dependency => dependency.Key is QueryRequest { Name: "constant.operation.unary", Reusable: true });
	}

	/// <summary>
	/// Mixed signed and unsigned constant operations agree with runtime execution
	/// at every optimization level for literals, variables, and globals.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void MixedSignedUnsignedConstantOperationsMatchRuntime(string optimization)
	{
		const string caseName = "MixedSignedUnsignedParity";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Dynamic integer edge failures compile and trap at runtime rather than
	/// producing compile-time constant diagnostics.
	/// </summary>
	[Theory]
	[InlineData("RuntimeDivisionByZero", "-O0")]
	[InlineData("RuntimeDivisionByZero", "-O3")]
	[InlineData("RuntimeRemainderByZero", "-O0")]
	[InlineData("RuntimeRemainderByZero", "-O3")]
	[InlineData("RuntimeDivisionSignedMinOverflow", "-O0")]
	[InlineData("RuntimeDivisionSignedMinOverflow", "-O3")]
	[InlineData("RuntimeRemainderSignedMinOverflow", "-O0")]
	[InlineData("RuntimeRemainderSignedMinOverflow", "-O3")]
	[InlineData("RuntimeShiftCountTooLarge", "-O0")]
	[InlineData("RuntimeShiftCountTooLarge", "-O3")]
	[InlineData("RuntimeShiftCountNegative", "-O0")]
	[InlineData("RuntimeShiftCountNegative", "-O3")]
	public void NamedScenario_RuntimeIntegerEdgeTraps(string caseName, string optimization)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");
		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.NotEqual(0, runCode);
	}

}

