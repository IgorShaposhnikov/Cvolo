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
