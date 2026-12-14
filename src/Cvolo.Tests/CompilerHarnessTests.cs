using System.Diagnostics;
using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

/// <summary>
/// Verifies that integration process timeouts fail the actual case and
/// preserve ordinary exit codes and both redirected output streams.
/// </summary>
public sealed class CompilerHarnessTests
{
	/// <summary>
	/// Executable preparation retains the source registration and export
	/// membership of rewritten units while external API units remain
	/// untouched. The raw source view is not added to executable membership.
	/// </summary>
	[Fact]
	public void ExecutablePreparationPreservesUnitIdentityAndMembership()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var project = Parse("int Calculate() { return 1; }", "project.cvl");
		var template = Parse("int Template() { return 2; }", "template.cvl");
		var external = Parse("int External() { return 3; }", "external.cvl");
		binder.Context.PackageTemplateUnits.Add(template);
		binder.Context.ExternalPackageUnits.Add(external);
		var tracked = new HashSet<CompilationUnitSyntax> { project };

		var prepared = binder.PrepareExecutableSources([project, template, external], parser, false, tracked);

		Assert.True(binder.Context.EnableBoundTryExecution);
		Assert.Equal(3, prepared.Count);
		Assert.NotSame(project, prepared[0]);
		Assert.NotSame(template, prepared[1]);
		Assert.Same(external, prepared[2]);
		Assert.Same(project.Context, binder.Context.FileContexts[prepared[0]]);
		Assert.Same(template.Context, binder.Context.FileContexts[prepared[1]]);
		Assert.Same(external.Context, binder.Context.FileContexts[external]);
		Assert.False(binder.Context.FileContexts.ContainsKey(project));
		Assert.False(binder.Context.FileContexts.ContainsKey(template));
		Assert.Same(prepared[0], Assert.Single(tracked));
		Assert.Same(prepared[1], Assert.Single(binder.Context.PackageTemplateUnits));
		Assert.Same(external, Assert.Single(binder.Context.ExternalPackageUnits));
		Assert.False(binder.Diagnostics.HasErrors);

		CompilationUnitSyntax Parse(string source, string path)
		{
			var context = new CompilationContext(source, path);
			var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
			binder.Context.FileContexts.Add(unit, context);
			return unit;
		}
	}

	/// <summary>
	/// Executable preparation retains original HIR and graph identities
	/// and rejects a changed external membership before emission.
	/// </summary>
	[Fact]
	public void ExecutableInventoryRetainsExactBodyProducts()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Calculate(int value) { return value + 1; } int main() { return Calculate(1); }", "inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);

		var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var entry = Assert.Single(executable.Bodies, body => ReferenceEquals(body.Declaration, declaration));
		Assert.True(entry.Selected);
		Assert.Equal(PreparedBodyKind.Source, entry.Kind);
		Assert.Same(prepared[0], entry.SourceUnit);
		Assert.Same(lowered[0], entry.ExecutionUnit);
		var hir = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(entry.Hir).Body;
		var mir = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(entry.Mir).Body;
		Assert.Same(hir.Revision, mir.SourceRevision);
		Assert.True(entry.MatchesCurrentPublication(binder.Context));

		var inspection = new PreparedMirInspection(binder.Context);
		Assert.Same(inspection.Lower(hir), inspection.Lower(hir));
		executable.ValidateForEmission();

		binder.Context.ExternalPackageUnits.Add(lowered[0]);
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// A materialized generic body has its own exact identity and state.
	/// The dependent template never supplies an executable graph, even
	/// when one of its instances has been independently verified.
	/// </summary>
	[Fact]
	public void ExecutableInventoryDistinguishesTemplateAndSpecialization()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Identity<T>(T value) { return value; } int main() { return Identity<int>(1); }", "generic-inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);

		var template = Assert.Single(executable.Bodies, body => body.Declaration is Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax { Name: "Identity" });
		Assert.Equal(PreparedBodyKind.Source, template.Kind);
		Assert.False(template.Selected);
		Assert.Equal(Cvolo.Analysis.HIR.HirUnavailableBodyKind.Dependent, Assert.IsType<Cvolo.Analysis.HIR.HirUnavailableBody>(template.Hir).Kind);
		Assert.Null(template.Mir);

		var declaration = Assert.Single(binder.Context.MonomorphizedFunctionDecls, function => function.Name.StartsWith("Identity<", StringComparison.Ordinal));
		var instance = Assert.Single(executable.Bodies, body => ReferenceEquals(body.Declaration, declaration));
		Assert.Equal(PreparedBodyKind.Generated, instance.Kind);
		Assert.True(instance.Selected);
		Assert.Equal((MonomorphizationState?)MonomorphizationState.Ready, instance.Specialization);
		Assert.NotSame(template.Declaration, instance.Declaration);
		Assert.Same(template.SourceUnit, instance.SourceUnit);
		Assert.Same(template.ExecutionUnit, instance.ExecutionUnit);
		Assert.True(instance.MatchesCurrentPublication(binder.Context));

		// A generated declaration cannot disappear from an already
		// prepared emission product without invalidating that product.
		binder.Context.MonomorphizedFunctionDecls.Remove(declaration);
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	[Fact]
	public void ProcessResultPreservesExitCodeAndOutput()
	{
		using var process = StartShell("echo ready& echo problem 1>&2& exit /b 7", "printf 'ready\\n'; printf 'problem\\n' >&2; exit 7");
		var result = CompilerHarness.ReadProcessResult(process, "ordinary process", TimeSpan.FromSeconds(15));

		Assert.Equal(7, result.ExitCode);
		Assert.Equal("ready", result.StdOut.Trim());
		Assert.Equal("problem", result.StdErr.Trim());
	}

	[Fact]
	public void TimedOutProcessFailsWithCaseIdentityAndTerminates()
	{
		using var process = StartShell("ping -n 30 127.0.0.1 >nul", "sleep 30");
		var error = Assert.Throws<TimeoutException>(() =>
			CompilerHarness.ReadProcessResult(process, "stalled test case", TimeSpan.FromSeconds(1)));

		Assert.Contains("stalled test case", error.Message);
		Assert.True(process.HasExited);
	}

	/// <summary>
	/// Uses a platform shell to exercise both ordinary output and a
	/// subprocess that cannot finish inside the supplied timeout.
	/// </summary>
	private static Process StartShell(string windowsCommand, string unixCommand)
	{
		var windows = OperatingSystem.IsWindows();
		var start = new ProcessStartInfo
		{
			FileName = windows ? "cmd.exe" : "/bin/sh",
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};

		if (windows)
			start.ArgumentList.Add("/d");

		start.ArgumentList.Add(windows ? "/c" : "-c");
		start.ArgumentList.Add(windows ? windowsCommand : unixCommand);
		return Process.Start(start) ?? throw new InvalidOperationException("Cannot start process test shell.");
	}
}
