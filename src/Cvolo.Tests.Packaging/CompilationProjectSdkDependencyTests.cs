using Cvolo.Projects;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

public sealed class CompilationProjectSdkDependencyTests : IDisposable
{
	private readonly string _root = Path.Combine(
		Path.GetTempPath(),
		"cvolo-compilation-project-sdk-tests",
		Guid.NewGuid().ToString("N"));

	public CompilationProjectSdkDependencyTests() => Directory.CreateDirectory(_root);

	[Fact]
	public void Load_TracksBaseAndSystemSdkSourcesSeparately_WhenSystemIsReferencedThroughAlias()
	{
		var libraries = Path.Combine(_root, "libraries");
		var baseDirectory = Path.Combine(libraries, "Base");
		var consoleDirectory = Path.Combine(libraries, "System.Console");
		Directory.CreateDirectory(baseDirectory);
		Directory.CreateDirectory(consoleDirectory);

		var baseSource = Path.Combine(baseDirectory, "Core.cvl");
		var systemSource = Path.Combine(consoleDirectory, "Console.cvl");
		TestCases.CopyFile("CompilationProjectSdkDependency/Base/Core.cvl", baseSource);
		TestCases.CopyFile("CompilationProjectSdkDependency/System.Console/Console.cvl", systemSource);

		var projectDirectory = Path.Combine(_root, "App");
		Directory.CreateDirectory(projectDirectory);
		File.WriteAllText(Path.Combine(projectDirectory, "App.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
  </PropertyGroup>
</Project>
""");
		var appSource = Path.Combine(projectDirectory, "Main.cvl");
		TestCases.CopyFile("CompilationProjectSdkDependency/App/Main.cvl", appSource);

		var project = CompilationProject.Load(projectDirectory, compilerBaseDir: _root);

		Assert.Contains(Path.GetFullPath(baseSource), project.BaseSourceFiles.Select(Path.GetFullPath));
		Assert.Contains(Path.GetFullPath(systemSource), project.SystemSourceFiles.Select(Path.GetFullPath));
		Assert.Contains("System.Console", project.RequiredSystemNamespaces);
		Assert.Contains(Path.GetFullPath(baseSource), project.SourceFiles.Select(Path.GetFullPath));
		Assert.Contains(Path.GetFullPath(systemSource), project.SourceFiles.Select(Path.GetFullPath));
		Assert.Contains(Path.GetFullPath(appSource), project.SourceFiles.Select(Path.GetFullPath));
	}

	/// <summary>
	/// Unselected SDK modules do not contribute transitive references,
	/// but their namespace mismatches remain visible. Selecting the
	/// module later must discover its dependencies in the new load.
	/// </summary>
	[Fact]
	public void Load_ResolvesReferencesOnlyFromSelectedSdkModules()
	{
		var libraries = Path.Combine(_root, "libraries");
		var baseDirectory = Path.Combine(libraries, "Base");
		var unusedDirectory = Path.Combine(libraries, "System.Unused");
		var dependencyDirectory = Path.Combine(libraries, "System.Dependency");
		var mismatchDirectory = Path.Combine(libraries, "System.Mismatch");
		foreach (var directory in new[] { baseDirectory, unusedDirectory, dependencyDirectory, mismatchDirectory })
		{
			Directory.CreateDirectory(directory);
		}

		TestCases.CopyFile("CompilationProjectSdkDependency/Base/Core.cvl", Path.Combine(baseDirectory, "Core.cvl"));
		var unused = Path.Combine(unusedDirectory, "Unused.cvl");
		var dependency = Path.Combine(dependencyDirectory, "Dependency.cvl");
		var mismatch = Path.Combine(mismatchDirectory, "Mismatch.cvl");
		File.WriteAllText(unused, "namespace System.Unused; public void Touch() { System.Dependency.Touch(); }");
		File.WriteAllText(dependency, "namespace System.Dependency; public void Touch() { }");
		File.WriteAllText(mismatch, "namespace System.Other; public void Touch() { }");
		var app = Path.Combine(_root, "Main.cvl");
		File.WriteAllText(app, "int Main() { return 0; }");

		var initial = CompilationProject.Load(app, compilerBaseDir: _root);
		Assert.Empty(initial.SystemSourceFiles);
		Assert.DoesNotContain("System.Dependency", initial.RequiredSystemNamespaces);
		Assert.Contains(initial.NamespaceMismatches, item => item.FilePath == mismatch && item.ActualNamespace == "System.Other");

		File.WriteAllText(app, "int Main() { System.Unused.Touch(); return 0; }");
		var selected = CompilationProject.Load(app, compilerBaseDir: _root);
		Assert.Contains(unused, selected.SystemSourceFiles);
		Assert.Contains(dependency, selected.SystemSourceFiles);
		Assert.Contains("System.Dependency", selected.RequiredSystemNamespaces);
		Assert.DoesNotContain(mismatch, selected.SystemSourceFiles);
	}

	public void Dispose()
	{
		try
		{
			if (Directory.Exists(_root))
				Directory.Delete(_root, recursive: true);
		}
		catch
		{
			// Best-effort cleanup only; assertion failures must not be hidden by temp-file cleanup.
		}
	}
}
