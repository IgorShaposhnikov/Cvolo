using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public abstract class AttributesTestBase : CompilerTestBase
{
	/// <summary>
	/// Asserts that no emitted LLVM function whose mangled symbol begins with
	/// <paramref name="symbolPrefix"/> carries '!tbaa' metadata. The module always
	/// contains standard-library code (for example the scalar 'Layout' constructor
	/// and allocator helpers), which legitimately tags its own scalar fields, so the
	/// suppression rules must be checked against the fixture's own functions rather
	/// than the whole module.
	/// </summary>
	protected static void AssertNoTbaaInFunction(string ir, string symbolPrefix)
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

	/// <summary>
	/// Extracts top-level LLVM function parameters while preserving attribute
	/// argument commas inside nested parentheses.
	/// </summary>
	protected static IReadOnlyList<string> SplitAbiFunctionParameters(string definition)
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

}


public sealed class AttributesTests : AttributesTestBase
{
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
