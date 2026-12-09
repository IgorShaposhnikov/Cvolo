using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ModularTests : CompilerTestBase
{
	[Fact]
	public void Compiler_MultiFile_Should_Compile_With_Namespaces()
	{
		// Analyze the entire 'App' directory (auto-includes standard library)
		var (ast, context) = AnalyzeProject("Modular/App");

		Assert.NotNull(ast);

		// Future-proof: Ensure core project files compiled successfully, ignoring standard library size
		Assert.Contains(ast, a => a.Context.FilePath.EndsWith("Geometry.cvl", StringComparison.OrdinalIgnoreCase));
		Assert.Contains(ast, a => a.Context.FilePath.EndsWith("Main.cvl", StringComparison.OrdinalIgnoreCase));

		Assert.False(context.Diagnostics.HasErrors, "Expected successful cross-file namespace compilation.");
	}

	[Fact]
	public void E2E_MultiFile_Should_Execute_With_Correct_Output()
	{
		// Compile the entire 'App' directory
		var (compileCode, stdout, stderr) = RunCompiler("Modular/App");
		AssertCompilationSucceeded(compileCode, stdout, stderr, "Modular/App");

		// Execute the binary (The output binary takes the name of the folder: 'App')
		var (runCode, runStdout) = ExecuteBinary("App", "Modular/App");

		Assert.Equal(0, runCode);
		Assert.Contains("Modular Vector: 10, 20", runStdout);
	}

	[Fact]
	public void E2E_String_Comparison_Across_Files()
	{
		// 1. Compile the project
		var (compileCode, stdout, stderr) = RunCompiler("Modular/StringComparison");
		AssertCompilationSucceeded(compileCode, stdout, stderr, "Modular/StringComparison");

		// 2. Run the binary
		var (runCode, runStdout) = ExecuteBinary("StringComparison", "Modular/StringComparison");
		Assert.Equal(0, runCode);

		// 3. Assert current behavior (Address-based comparison)
		Assert.Contains("RESULT:MATCH", runStdout);
	}

	[Fact]
	public void E2E_Complex_BankSystem_Generics_Project()
	{
		// 1. Semantic Analysis Check
		// This ensures that SymbolUnits and Namespace contexts are resolving correctly across 7 files.
		var (asts, context) = AnalyzeProject("Generics/BankSystem");

		Assert.NotNull(asts);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		// 2. Full Compilation Check
		// This verifies function deduplication, register numbering, and LLVM type safety (icmp vs fcmp).
		var (exitCode, stdout, stderr) = RunCompiler("Generics/BankSystem");
		AssertCompilationSucceeded(exitCode, stdout, stderr, "Generics/BankSystem");

		// 3. Runtime Execution Check
		// This verifies that monomorphized logic (math, swaps, etc.) produces correct values.
		var (runCode, runStdout) = ExecuteBinary("BankSystem", "Generics/BankSystem");

		Assert.Equal(0, runCode);

		// Verifies the double print overload and generic arithmetic (D03 migration).
		Assert.Contains("Balance: 1500.50", runStdout);

		// Verifies the int print overload and generic arithmetic.
		Assert.Contains("Balance: 4850", runStdout);

		// Verifies Generic Function Monomorphization worked
		Assert.Contains("After Swap:  a=84, b=42", runStdout);

		// Verifies UTF-8 string encoding worked (Borders/Header)
		Assert.Contains("ACCOUNT INFORMATION", runStdout);
	}

	[Fact]
	public void E2E_ImportedExtensionNamespace_Should_Resolve_Dotted_Call()
	{
		const string casePath = "Modular/ImportedExtension";

		var (asts, context) = AnalyzeProject(casePath);
		Assert.NotNull(asts);
		Assert.False(context.Diagnostics.HasErrors,
			"Imported and current-namespace extension methods should resolve through the same dotted-call lookup rules.");

		var (compileCode, stdout, stderr) = RunCompiler(casePath);
		AssertCompilationSucceeded(compileCode, stdout, stderr, casePath);

		var (runCode, _) = ExecuteBinary("ImportedExtension", casePath);
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void Compiler_UnimportedExtensionNamespace_Should_Not_Resolve_Dotted_Call()
	{
		const string casePath = "Modular/ImportedExtensionMissingUsing";

		var (asts, context) = AnalyzeProject(casePath);
		Assert.NotNull(asts);
		Assert.True(context.Diagnostics.HasErrors);
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic =>
			diagnostic.Message.Contains("No overload of function 's.Area' matches", StringComparison.Ordinal));
	}
}
