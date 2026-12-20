using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class AttributesTests : CompilerTestBase
{
	[Theory]
	[InlineData("UnsafeBodyOnFunction", "Answer: 42")]
	[InlineData("UnsafeBodyOnConstructor", "Level: 9")]
	[InlineData("UnsafeBodyOnDestructor", "Closing session 7")]
	[InlineData("UnsafeBodyOnHeapAlloc", "First: 42")]
	public void Execution(string caseName, string expected)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Fact]
	public void UnsafeBody_NoEffect_Should_Warn_But_Still_Compile_And_Run()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.Contains("Analysis Warning CVL1001", stderr);
		Assert.Contains("'[UnsafeBody]' attribute has no effect because function contains no unsafe operations.", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnsafeBodyNoEffectWarn", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 42", runStdout);
	}

	[Fact]
	public void Nowarn_Flag_Suppresses_Warning()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--nowarn", "CVL1001");

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("has no effect", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnsafeBodyNoEffectWarn", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 42", runStdout);
	}

	[Fact]
	public void Nowarn_List_With_Unknown_Ids_Still_Suppresses_Match()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName, "--nowarn", "CVL9999,cvl1001");

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("has no effect", stderr);
	}

	[Fact]
	public void Nowarn_Wrong_Id_Keeps_Warning()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName, "--nowarn", "CVL9999");

		Assert.Equal(0, exitCode);
		Assert.Contains("'[UnsafeBody]' attribute has no effect because function contains no unsafe operations.", stderr);
	}

	[Fact]
	public void Unknown_Attribute_Warns_But_Still_Compiles_And_Runs()
	{
		var fileName = "Attributes/UnknownAttrWarn.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.Contains("Analysis Warning CVL1002", stderr);
		Assert.Contains("Unknown attribute 'Bogus'; it will be ignored.", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnknownAttrWarn", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 5", runStdout);
	}

	[Fact]
	public void Unknown_Attribute_Suppressed_Per_Declaration_Regardless_Of_Order()
	{
		var fileName = "Attributes/UnknownAttrSuppressed.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("Unknown attribute", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnknownAttrSuppressed", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 5", runStdout);
	}

	[Theory]
	[InlineData("InlineOnFunction", "Answer: 42")]
	[InlineData("NeverInlineOnFunction", "Answer: 12")]
	[InlineData("InlineOnMethod", "Answer: 42")]
	public void InlineAttributes_Compile_And_Run(string caseName, string expected)
	{
		var fileName = $"Attributes/Inlines/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Attributes/Inlines");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Fact]
	public void Inline_Emits_AlwaysInline_Attribute_In_IR()
	{
		var fileName = "Attributes/Inlines/InlineOnFunction.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("""{ "alwaysinline" }""", stdout.Replace("\r\n", "\n"));
	}

	[Fact]
	public void NeverInline_Emits_NoInline_Attribute_In_IR()
	{
		var fileName = "Attributes/Inlines/NeverInlineOnFunction.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("""{ "noinline" }""", stdout.Replace("\r\n", "\n"));
	}

	[Fact]
	public void Inline_On_Recursive_Function_Warns_But_Still_Runs()
	{
		var fileName = "Attributes/Inlines/InlineOnRecursiveWarn.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.Contains("Analysis Warning CVL1401", stderr);
		Assert.Contains("Function 'Fib' is recursive; LLVM may ignore the '[Inline]' hint.", stderr);

		var (runCode, runStdout) = ExecuteBinary("InlineOnRecursiveWarn", "Attributes/Inlines");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 5", runStdout);
	}

	[Fact]
	public void Inline_And_NeverInline_Conflict_Fails()
	{
		var fileName = "Attributes/Inlines/InlineConflictFail.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("Attribute '[Inline]' cannot be combined with the other inlining attribute on the same declaration.", stderr);
	}

	[Fact]
	public void Tbaa_Scalar_Field_Access_Emits_Tags_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaScalarField.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("!tbaa", stdout.Replace("\r\n", "\n"));

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaScalarField", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 9", runStdout);
	}

	/// <summary>
	/// Before 0.0.21, alias metadata could recover field offsets from LLVM independently.
	/// The semantic layout plan now determines physical slots and offsets, and declaration
	/// emission verifies that LLVM agrees before TBAA consumes those facts.
	/// A reordered struct must describe its scalar fields in physical, not declaration, order.
	/// </summary>
	[Fact]
	public void Tbaa_Reordered_Struct_Uses_Semantic_Field_Offsets()
	{
		const string fileName = "Attributes/Tbaa/TbaaReorderedFields.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);

		Assert.Matches("""!\{!"ReorderedPoint", !\d+, i64 0, !\d+, i64 4, !\d+, i64 5\}""", ir);
		Assert.Matches("""%ReorderedPoint = type \{ i32, i8, i8 \}""", ir);
		var (runExitCode, stdout, runStderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(runExitCode, stdout, runStderr, fileName);

		var (runCode, runStdout) = ExecuteBinary("TbaaReorderedFields", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Layout: 8/4/0/4/5", runStdout);
		Assert.Contains("Answer: 42", runStdout);
	}

	[Fact]
	public void Tbaa_Refvar_Access_Is_Tagged_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaRefvarTagged.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("!tbaa", stdout.Replace("\r\n", "\n"));

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaRefvarTagged", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 43", runStdout);
	}

	[Fact]
	public void Tbaa_UnsafeBody_Is_Suppressed_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaUnsafeSuppressed.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		AssertNoTbaaInFunction(stdout, "Poke");

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaUnsafeSuppressed", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 1", runStdout);
	}

	[Fact]
	public void Tbaa_Struct_With_Ref_Field_Is_Suppressed_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaRefFieldSuppressed.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		AssertNoTbaaInFunction(stdout, "ReadId");

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaRefFieldSuppressed", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 3", runStdout);
	}

	/// <summary>
	/// Asserts that no emitted LLVM function whose mangled symbol begins with
	/// <paramref name="symbolPrefix"/> carries '!tbaa' metadata. The module always
	/// contains standard-library code (for example the scalar 'Layout' constructor
	/// and allocator helpers), which legitimately tags its own scalar fields, so the
	/// suppression rules must be checked against the fixture's own functions rather
	/// than the whole module.
	/// </summary>
	private static void AssertNoTbaaInFunction(string ir, string symbolPrefix)
	{
		var prefix = "@" + symbolPrefix;
		string? current = null;
		var sawFunction = false;

		foreach (var line in ir.Replace("\r\n", "\n").Split('\n'))
		{
			if (line.TrimStart().StartsWith("define", StringComparison.Ordinal))
			{
				var at = line.IndexOf('@', StringComparison.Ordinal);
				current = at >= 0 ? line[at..] : null;
			}

			if (current is null || !current.StartsWith(prefix, StringComparison.Ordinal))
				continue;

			sawFunction = true;
			Assert.DoesNotContain("!tbaa", line);
		}

		Assert.True(sawFunction, $"Expected the emitted IR to define a function beginning with '{prefix}'.");
	}

	[Fact]
	public void Tbaa_NoTbaa_Flag_Suppresses_Tags_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaScalarField.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0", "--no-tbaa");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.DoesNotContain("!tbaa", stdout.Replace("\r\n", "\n"));
	}

	/// <summary>
	/// INC A / A7: declarations with explicit noalias in unbound/unsafe tiers
	/// must retain the attribute in emitted LLVM IR.
	/// This does NOT test the noalias precondition at the call site.
	/// </summary>
	[Theory]
	[InlineData("NoAliasParameterUnbound")]
	[InlineData("NoAliasParameterUnsafe")]
	[InlineData("NoAliasParameterUnsafeBody")]
	[InlineData("NoAliasFunctionUnsafeBody")]
	public void NoAlias_Parameter_Tier_Is_Accepted_And_Emits_LLVM_Attribute(string caseName)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);

		// Inspect the declared function, rather than checking compilation alone.
		var functionName = caseName switch
		{
			"NoAliasParameterUnbound" => "Set",
			"NoAliasParameterUnsafe" => "SetUnsafe",
			_ => "SetUnsafeBody"
		};

		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains($"@{functionName}", StringComparison.Ordinal));
		Assert.Contains(" noalias ", definition);
		Assert.DoesNotContain("\"noalias\"", definition);
	}

	/// <summary>
	/// INC A / A7: the unbound [NoAlias] declaration must also compile and
	/// execute as an ordinary function call with the correct refvar qualifier.
	/// </summary>
	[Fact]
	public void NoAlias_Unbound_Parameter_Accepts_And_Runs()
	{
		const string fileName = "Attributes/NoAliasParameterUnbound.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary("NoAliasParameterUnbound", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("42", runStdout);
	}

	/// <summary>
	/// An explicit [NoAlias] parameter or function contract cannot be assumed by a
	/// safe call. Even a single pointer could alias storage reachable elsewhere.
	/// </summary>
	[Theory]
	[InlineData("NoAliasSafeSingleCallFail")]
	[InlineData("NoAliasSafeOverlappingArgsFail")]
	[InlineData("NoAliasSafeUnsafeBodyCallFail")]
	public void NoAlias_Safe_Call_Requires_Explicit_Unsafe(string caseName)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1014", stderr);
		Assert.Contains("requires an unsafe context", stderr);
	}

	/// <summary>
	/// A safe delegate cannot store a function with an implicit noalias promise;
	/// otherwise future delegate invocations could bypass the call-site gate.
	/// </summary>
	[Theory]
	[InlineData("NoAliasSafeDelegateConversionFail")]
	[InlineData("NoAliasUnsafeDelegateConversionFail")]
	public void NoAlias_Safe_Delegate_Conversion_Is_Rejected(string caseName)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1015", stderr);
	}

	/// <summary>
	/// Valid disjoint local references are a deliberate unsafe assertion. Compare
	/// output at different optimization levels so LLVM's noalias promise cannot
	/// silently change observable writes.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_Unsafe_Disjoint_Pointers_Run_At_All_Optimization_Levels(string optimization)
	{
		const string fileName = "Attributes/NoAliasUnsafeDisjointArgs.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary("NoAliasUnsafeDisjointArgs", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("42", runStdout);
	}

	/// <summary>
	/// A proven violation is diagnosed, but the explicit unsafe assertion remains in the IR.
	/// Never execute the undefined call.
	/// </summary>
	[Theory]
	[InlineData("NoAliasProvenViolation", true)]
	[InlineData("NoAliasUnusedOverlap", false)]
	public void NoAlias_WarnsOnlyForProvenCompetingAccesses(string caseName, bool warns)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		Assert.Equal(warns, stderr.Contains("CVL1016", StringComparison.Ordinal));
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValues", StringComparison.Ordinal));
		Assert.Contains(" noalias ", definition);
	}

	/// <summary>
	/// A single proven write path grants a definition attribute without imposing an unsafe
	/// obligation on ordinary safe callers. A body with competing accesses grants no such proof.
	/// </summary>
	[Fact]
	public void NoAlias_InferredAttributeIsScopedToProvenDefinition()
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValue", StringComparison.Ordinal));
		Assert.Contains(" noalias ", definition);
		var competing = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@CompetingWrites", StringComparison.Ordinal));
		Assert.DoesNotContain("noalias", competing);
	}

	/// <summary>
	/// The inferred definition promise preserves the exact defined result at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_InferredSingleWriteExecutes(string optimization)
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("NoAliasInferredSingleWrite", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("42", runStdout);
	}

	/// <summary>
	/// The MIR proof covers branches and actual reads, not merely the
	/// source-level mutable reference capability or number of writes.
	/// Imported declarations retain only their explicit assertions.
	/// </summary>
	[Fact]
	public void NoAlias_MirProofRequiresExclusiveAccessPath()
	{
		var (_, context) = AnalyzeProject("Attributes/NoAliasMirAccessPaths.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var selected = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "SetConditional").Value;
		var competing = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "ReadCompeting").Value;
		var opaque = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "CallOpaque").Value;
		var known = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "CallKnown").Value;
		var relayCompeting = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "RelayCompeting").Value;
		Assert.False(selected.RequiresNoAliasPrecondition);
		Assert.Equal(1, Assert.Single(context.AbiPlans.GetDefinitionNoAlias(selected, null)).Index);
		Assert.Empty(context.AbiPlans.GetDefinitionNoAlias(selected, null, isDefinition: false));
		Assert.Empty(context.AbiPlans.GetDefinitionNoAlias(competing, null));
		Assert.Empty(context.AbiPlans.GetDefinitionNoAlias(opaque, null));
		Assert.Equal(2, Assert.Single(context.AbiPlans.GetDefinitionNoAlias(known, null)).Index);
		Assert.False(known.RequiresNoAliasPrecondition);
		Assert.Empty(context.AbiPlans.GetDefinitionNoAlias(relayCompeting, null));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_MirAccessPathsExecute(string optimization)
	{
		const string name = "NoAliasMirAccessPaths";
		var fileName = $"Attributes/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, _) = ExecuteBinary(name, "Attributes");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Explicit noalias attributes must land on each logical parameter at both
	/// optimization levels, not merely somewhere on the declaration line.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_ExplicitParameterAttributePlacement_IsExact(string optimization)
	{
		const string fileName = "Attributes/NoAliasUnsafeDisjointArgs.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", optimization);
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetBoth", StringComparison.Ordinal));
		var parameters = SplitAbiFunctionParameters(definition);
		Assert.Equal(2, parameters.Count);
		Assert.StartsWith("ptr noalias ", parameters[0]);
		Assert.StartsWith("ptr noalias ", parameters[1]);
	}

	/// <summary>
	/// Extracts top-level LLVM function parameters while preserving attribute
	/// argument commas inside nested parentheses.
	/// </summary>
	private static IReadOnlyList<string> SplitAbiFunctionParameters(string definition)
	{
		var parameters = new List<string>();
		var open = definition.IndexOf('(');
		if (open < 0)
			throw new InvalidOperationException("Function definition has no parameter list: " + definition);

		var depth = 1;
		var start = open + 1;
		for (var index = open + 1; index < definition.Length; index++)
		{
			var character = definition[index];
			if (character == '(')
			{
				depth++;
			}
			else if (character == ')')
			{
				depth--;
				if (depth == 0)
				{
					parameters.Add(definition.Substring(start, index - start).Trim());
					return parameters;
				}
			}
			else if (character == ',' && depth == 1)
			{
				parameters.Add(definition.Substring(start, index - start).Trim());
				start = index + 1;
			}
		}

		throw new InvalidOperationException("Function definition has an unterminated parameter list: " + definition);
	}

	/// <summary>
	/// The inferred definition attribute is attached to the proven parameter and
	/// remains absent from a body with competing writes at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_InferredParameterAttributePlacement_IsExact(string optimization)
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", optimization);
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValue", StringComparison.Ordinal));
		Assert.Matches(@"@SetValue[^\s(]*\(ptr noalias [^)]+\)", definition);
		var competing = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@CompetingWrites", StringComparison.Ordinal));
		Assert.DoesNotContain("noalias", competing);
	}

	/// <summary>
	/// Unknown or insufficient bodies, opaque relays, and global-rooted calls
	/// must not produce a proven-violation warning; the explicit contract remains.
	/// </summary>
	[Theory]
	[InlineData("Attributes/NoAliasUnknownEvidence.cvl", "@UnknownBody")]
	[InlineData("Attributes/NoAliasMirAccessPaths.cvl", "@SetConditional")]
	public void NoAlias_UnprovenBoundaries_DoNotWarn(string fileName, string functionName)
	{
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		Assert.DoesNotContain("CVL1016", stderr.Replace("\r\n", "\n"));
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains(functionName, StringComparison.Ordinal));
		Assert.Contains("noalias", definition);
	}

	/// <summary>
	/// Warning configuration can silence the proven-violation diagnostic without
	/// rejecting the legal unsafe call or removing the explicit attribute.
	/// </summary>
	[Fact]
	public void NoAlias_WarningSuppression_PreservesExplicitContract()
	{
		const string flagFixture = "Attributes/NoAliasProvenViolation.cvl";
		var (flagExit, flagIr, flagStderr) = RunCompiler(flagFixture, "--llvm", "--emit-ir", "-O0", "--nowarn", "CVL1016");
		AssertCompilationSucceeded(flagExit, flagIr, flagStderr, flagFixture);
		Assert.DoesNotContain("CVL1016", flagStderr.Replace("\r\n", "\n"));
		var flagDefinition = Assert.Single(flagIr.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValues", StringComparison.Ordinal));
		Assert.Contains("noalias", flagDefinition);

		const string suppressedFixture = "Attributes/NoAliasSuppressedWarning.cvl";
		var (suppressedExit, suppressedIr, suppressedStderr) = RunCompiler(suppressedFixture, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(suppressedExit, suppressedIr, suppressedStderr, suppressedFixture);
		Assert.DoesNotContain("CVL1016", suppressedStderr.Replace("\r\n", "\n"));
		var suppressedDefinition = Assert.Single(suppressedIr.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValues", StringComparison.Ordinal));
		Assert.Contains("noalias", suppressedDefinition);
	}

	[Theory]
	[InlineData("NoAliasOnFunctionFail", "Attribute '[NoAlias]' cannot be applied in Safe context.")]
	[InlineData("ParamAttrContextFail", "Attribute '[NoAlias]' cannot be applied in Safe context.")]
	[InlineData("UnsafeBodyOnStructFail", "Attribute '[UnsafeBody]' cannot be applied to struct declarations.")]
	[InlineData("DuplicateAttrFail", "Duplicate attribute '[UnsafeBody]'.")]
	[InlineData("SuppressWarningBadArgFail", "Attribute '[SuppressWarning]' requires exactly one string literal argument.")]
	[InlineData("SuppressWarningUnknownIdFail", "Unknown warning id 'BogusWarning'.")]
	public void Safety_Rejections(string caseName, string expectedError)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}
}
