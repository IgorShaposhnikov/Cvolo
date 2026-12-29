using System.Xml.Linq;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Projects;

/// <summary>
/// Represents the resolved source inputs and project settings of one Cvolo compilation unit.
/// </summary>
public sealed class CompilationProject
{
	/// <summary>
	/// Gets the ordered project source files including any standard-library sources.
	/// </summary>
	public IReadOnlyList<string> SourceFiles { get; }

	/// <summary>
	/// Gets the assembly or executable name configured for the project.
	/// </summary>
	public string OutputName { get; }

	/// <summary>
	/// Gets whether the project produces a shared library rather than an executable.
	/// </summary>
	public bool IsShared { get; private set; }

	/// <summary>
	/// Gets whether strict checking was enabled by the project file.
	/// </summary>
	public bool StrictOption { get; }

	/// <summary>
	/// Gets the full directory that owns the project sources.
	/// </summary>
	public string ProjectDirectory { get; }

	/// <summary>
	/// Gets the project paths merged as references into this compilation.
	/// </summary>
	public IReadOnlyList<string> ProjectReferences { get; }

	/// <summary>
	/// Gets whether the compilation runs without the normal system environment.
	/// </summary>
	public bool IsFreestanding { get; }

	/// <summary>
	/// Gets the System SDK namespaces required by loaded package artifacts.
	/// </summary>
	public IReadOnlyList<string> RequiredSystemNamespaces { get; }

	/// <summary>
	/// Gets SDK namespace mismatches detected while resolving the standard library.
	/// </summary>
	public IReadOnlyList<SdkNamespaceMismatch> NamespaceMismatches { get; }

	/// <summary>
	/// Gets the Base-tier standard-library source files selected for the compilation.
	/// </summary>
	public IReadOnlyList<string> BaseSourceFiles { get; }

	/// <summary>
	/// Gets the remaining system standard-library source files selected for the compilation.
	/// </summary>
	public IReadOnlyList<string> SystemSourceFiles { get; }

	/// <summary>
	/// Initializes a compilation project from the already resolved source lists and settings,
	/// normalizing omitted optional lists to empty collections.
	/// </summary>
	private CompilationProject(
		IReadOnlyList<string> sourceFiles,
		string outputName,
		bool isShared,
		string projectDirectory,
		bool strictOption = false,
		IReadOnlyList<string>? projectReferences = null,
		bool isFreestanding = false,
		IReadOnlyList<string>? requiredSystemNamespaces = null,
		IReadOnlyList<SdkNamespaceMismatch>? namespaceMismatches = null,
		IReadOnlyList<string>? baseSourceFiles = null,
		IReadOnlyList<string>? systemSourceFiles = null)
	{
		SourceFiles = sourceFiles;
		OutputName = outputName;
		IsShared = isShared;
		StrictOption = strictOption;
		ProjectDirectory = projectDirectory;
		ProjectReferences = projectReferences ?? [];
		IsFreestanding = isFreestanding;
		RequiredSystemNamespaces = requiredSystemNamespaces ?? [];
		NamespaceMismatches = namespaceMismatches ?? [];
		BaseSourceFiles = baseSourceFiles ?? [];
		SystemSourceFiles = systemSourceFiles ?? [];
	}

	/// <summary>
	/// Loads a project from a directory, project file, or source file, resolving standard-library
	/// sources and optional package-required system namespaces.
	/// </summary>
	public static CompilationProject Load(
		string inputPath,
		string? compilerBaseDir = null,
		bool forceShared = false,
		bool mergeProjectReferences = true,
		bool includeSystem = true,
		IReadOnlyDictionary<string, string>? sourceOverrides = null,
		bool freestanding = false,
		IReadOnlyList<string>? extraSystemNamespaces = null)
	{
		List<string> sourceFiles = [];
		var outputName = "main";
		var isShared = forceShared;
		var strictOption = false;
		var projectFreestanding = false;
		var projectReferences = new List<string>();

		var projectDir = Directory.Exists(inputPath) ? Path.GetFullPath(inputPath) : Path.GetDirectoryName(Path.GetFullPath(inputPath))!;

		// 1. Locate the active "libraries" folder. A local library tree found by walking up
		// from the project is authoritative: a workspace that carries its own stdlib sources
		// must be checked against exactly those sources, not against a bundled copy. Only
		// when no local tree exists do we fall back to the compiler's bundled libraries.
		// Those library paths are deduplicated against the project glob below, so a tree that
		// both contains the project and is globbed as project sources is never loaded twice.
		var localLibraryRoot = FindStandardLibraryPath(projectDir);
		var stdLibFullPath = localLibraryRoot
			?? FindStandardLibraryPath(compilerBaseDir ?? AppContext.BaseDirectory)
			?? FindStandardLibraryPath(Directory.GetCurrentDirectory());

		// 2. Add user project files. A directory containing one .cvlproj is treated the
		// same as passing that project file explicitly, which keeps `cvolo run App`
		// and `cvolo run App/App.cvlproj` equivalent.
		string? projectFilePath = null;

		if (inputPath.EndsWith(".cvlproj", StringComparison.OrdinalIgnoreCase) && File.Exists(inputPath))
		{
			projectFilePath = Path.GetFullPath(inputPath);
		}
		else if (Directory.Exists(inputPath))
		{
			var candidates = Directory.GetFiles(Path.GetFullPath(inputPath), "*.cvlproj", SearchOption.TopDirectoryOnly);
			if (candidates.Length > 1)
			{
				var message = $"Multiple .cvlproj files found in '{inputPath}'. Pass the project file explicitly.";

				throw new InvalidOperationException(message);
			}

			projectFilePath = candidates.SingleOrDefault();
		}

		if (projectFilePath is not null)
		{
			var projDir = Path.GetDirectoryName(projectFilePath)!;
			projectDir = projDir;

			try
			{
				var graph = ProjectGraph.Load(projectFilePath);

				foreach (var node in graph.Nodes)
				{
					var isRoot = string.Equals(node.ProjectPath, graph.RootProjectPath, StringComparison.OrdinalIgnoreCase);
					if (isRoot || mergeProjectReferences)
					{
						foreach (var sourceFile in node.SourceFiles)
						{
							if (!sourceFiles.Contains(sourceFile, StringComparer.OrdinalIgnoreCase))
							{
								sourceFiles.Add(sourceFile);
							}
						}
					}

					if (!isRoot)
					{
						projectReferences.Add(node.ProjectPath);
					}
				}

				var xml = XDocument.Load(projectFilePath);
				var assemblyName = xml.Root?.Element("PropertyGroup")?.Element("AssemblyName")?.Value;
				var outputType = xml.Root?.Element("PropertyGroup")?.Element("OutputType")?.Value;
				var strictOptionValue = xml.Root?.Element("PropertyGroup")?.Element("StrictOption")?.Value;
				var freestandingValue = xml.Root?.Element("PropertyGroup")?.Element("Freestanding")?.Value;

				if (!string.IsNullOrEmpty(assemblyName))
				{
					outputName = assemblyName;
				}
				else
				{
					outputName = Path.GetFileNameWithoutExtension(projectFilePath);
				}

				if (outputType == "Library")
				{
					isShared = true;
				}

				if (string.Equals(strictOptionValue, "true", StringComparison.OrdinalIgnoreCase))
				{
					strictOption = true;
				}

				if (string.Equals(freestandingValue, "true", StringComparison.OrdinalIgnoreCase))
				{
					projectFreestanding = true;
				}
			}
			catch (Exception ex) when (ex is not (FileNotFoundException or InvalidOperationException))
			{
				outputName = Path.GetFileNameWithoutExtension(projectFilePath);
			}
		}
		else if (Directory.Exists(inputPath))
		{
			var root = Path.GetFullPath(inputPath);
			var nestedProjectDirectories = Directory.GetFiles(root, "*.cvlproj", SearchOption.AllDirectories)
				.Select(Path.GetDirectoryName)
				.OfType<string>()
				.Select(Path.GetFullPath)
				.ToList();
			var files = Directory.GetFiles(root, "*.cvl", SearchOption.AllDirectories)
				.Where(file => !IsInNestedProject(file))
				.ToList();
			sourceFiles.AddRange(files);
			outputName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));

			// <summary>
			// Checks whether the file belongs to one of the nested projects rather than the
			// directory being loaded, so nested sources are not merged into the parent.
			// </summary>
			bool IsInNestedProject(string file)
			{
				return nestedProjectDirectories.Any(projectDirectory => IsUnderDirectory(file, projectDirectory));
			}

			// <summary>
			// Checks by relative path whether the file resolves to the directory itself or a
			// descendant of it, independent of platform path casing.
			// </summary>
			bool IsUnderDirectory(string file, string projectDirectory)
			{
				var relative = Path.GetRelativePath(projectDirectory, file);
				if (Path.IsPathRooted(relative))
					return false;

				if (relative == "..")
					return false;

				var parentSeparatorPrefix = $"..{Path.DirectorySeparatorChar}";
				if (relative.StartsWith(parentSeparatorPrefix, StringComparison.Ordinal))
					return false;

				var alternateParentSeparatorPrefix = $"..{Path.AltDirectorySeparatorChar}";
				if (relative.StartsWith(alternateParentSeparatorPrefix, StringComparison.Ordinal))
					return false;

				return true;
			}
		}
		else if (File.Exists(inputPath))
		{
			outputName = Path.GetFileNameWithoutExtension(inputPath);

			// An explicit .cvl file compiles on its own (plus the standard library).
			if (string.Equals(Path.GetExtension(inputPath), ".cvl", StringComparison.OrdinalIgnoreCase))
			{
				sourceFiles.Add(Path.GetFullPath(inputPath));
			}
			else
			{
				var dir = Path.GetDirectoryName(Path.GetFullPath(inputPath))!;
				var files = Directory.GetFiles(dir, "*.cvl", SearchOption.AllDirectories).ToList();

				foreach (var file in files)
				{
					if (!sourceFiles.Contains(file))
					{
						sourceFiles.Add(file);
					}
				}
			}
		}
		else
		{
			var message = $"Input path '{inputPath}' not found";

			throw new FileNotFoundException(message);
		}

		var effectiveFreestanding = freestanding || projectFreestanding;
		SdkResolution? sdkResolution = null;

		if (stdLibFullPath is not null && Directory.Exists(stdLibFullPath))
		{
			sdkResolution = SdkLibraryResolver.Resolve(stdLibFullPath, sourceFiles, includeSystem && !effectiveFreestanding, sourceOverrides, extraSystemNamespaces);
			sourceFiles.InsertRange(0, sdkResolution.Sources);
		}

		var seenSourceFiles = new HashSet<string>(
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		var uniqueSourceFiles = new List<string>(sourceFiles.Count);

		foreach (var sourceFile in sourceFiles)
		{
			if (seenSourceFiles.Add(Path.GetFullPath(sourceFile)))
			{
				uniqueSourceFiles.Add(sourceFile);
			}
		}

		sourceFiles = uniqueSourceFiles;

		if (sourceFiles.Count == 0)
		{
			var message = $"No Cvolo source files found in '{inputPath}'";

			throw new InvalidOperationException(message);
		}

		return new CompilationProject(
			sourceFiles,
			outputName,
			isShared,
			projectDir,
			strictOption,
			projectReferences,
			effectiveFreestanding,
			sdkResolution?.RequiredSystemNamespaces,
			sdkResolution?.NamespaceMismatches,
			sdkResolution?.BaseSources,
			sdkResolution?.SystemSources);
	}

	/// <summary>
	/// Creates a new project directory with a starter project file, geometry source, and main source.
	/// </summary>
	public static void CreateNewProject(string projectName)
	{
		var projectDir = Path.GetFullPath(projectName);
		if (Directory.Exists(projectDir))
		{
			var message = $"Directory '{projectName}' already exists";

			throw new InvalidOperationException(message);
		}

		Directory.CreateDirectory(projectDir);

		// 1. Create .cvlproj file (Uses $$""" to allow literal { } braces)
		var projFile = Path.Combine(projectDir, $"{projectName}.cvlproj");
		var projXml = $$"""
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>{{projectName}}</AssemblyName>
  </PropertyGroup>
</Project>
""";
		File.WriteAllText(projFile, projXml);

		// 2. Create Geometry.cvl (Uses $$""" to allow literal { } braces)
		var geomFile = Path.Combine(projectDir, "Geometry.cvl");
		var geomSource = $$"""
namespace {{projectName}}.Geometry;

struct Point {
	int X;
	int Y;
}
""";
		File.WriteAllText(geomFile, geomSource);

		// 3. Create Main.cvl (Uses $$""" to allow literal { } braces)
		var mainFile = Path.Combine(projectDir, "Main.cvl");
		var mainSource = $$"""
using {{projectName}}.Geometry;

extern void printf(string format, ...);

int main() {
	printf("Hello Cvolo Project!\n");

	Point p = Point { X: 10, Y: 20 };
	printf("Point coords: X = %d, Y = %d\n", p.X, p.Y);

	return 0;
}
""";
		File.WriteAllText(mainFile, mainSource);

		Console.WriteLine($"Created Cvolo project '{projectName}' successfully.");
		Console.WriteLine($"To compile: dotnet run --project src/Cvolo -- {projectName}/{projectName}.cvlproj");
	}

	/// <summary>
	/// Checks whether a path resolves to the given root directory or to a descendant below it.
	/// </summary>
	private static bool IsPathUnder(string path, string root)
	{
		var fullPath = Path.GetFullPath(path);
		var fullRoot = Path.GetFullPath(root);
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (fullPath.Equals(fullRoot, comparison))
			return true;

		var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
			? fullRoot
			: fullRoot + Path.DirectorySeparatorChar;

		return fullPath.StartsWith(rootWithSeparator, comparison);
	}

	/// <summary>
	/// Walks upward from the starting directory and returns the nearest standard-library tree,
	/// or <see langword="null"/> when none is found.
	/// </summary>
	private static string? FindStandardLibraryPath(string startDir)
	{
		var dir = new DirectoryInfo(startDir);

		while (dir != null)
		{
			var libPath = Path.Combine(dir.FullName, "libraries");
			// The directory name alone is not evidence that a tree is the SDK: any project may
			// own a folder called "libraries". A tree is the standard library only when it
			// actually carries Base-tier sources, which is the tier SdkLibraryResolver always
			// selects and the only tier that is guaranteed complete. An arbitrary project-owned
			// "libraries" folder therefore never shadows the SDK.
			if (Directory.Exists(libPath) && IsStandardLibraryTree(libPath))
				return libPath;

			dir = dir.Parent;
		}

		return null;
	}

	/// <summary>
	/// True when <paramref name="libraryRoot"/> is a Cvolo standard-library source tree, i.e. it
	/// holds at least one Base-tier source under a <c>Base</c> or <c>Base.*</c> module directory.
	/// Tier classification itself (including dotted <c>System.Memory</c> modules) is owned by
	/// <c>SdkLibraryResolver</c>; this is only the "is this the SDK tree at all" test used to
	/// decide between a local tree and the bundled copy.
	/// </summary>
	internal static bool IsStandardLibraryTree(string libraryRoot)
	{
		if (!Directory.Exists(libraryRoot))
			return false;

		foreach (var moduleDirectory in Directory.EnumerateDirectories(libraryRoot))
		{
			var name = Path.GetFileName(moduleDirectory);
			if (!IsBaseTierModuleDirectoryName(name))
				continue;

			var hasCvlSources = Directory.EnumerateFiles(moduleDirectory, "*.cvl", SearchOption.AllDirectories).Any();
			if (hasCvlSources)
				return true;

			var hasCvSources = Directory.EnumerateFiles(moduleDirectory, "*.cv", SearchOption.AllDirectories).Any();
			if (hasCvSources)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a module directory name belongs to the Base tier, either exactly
	/// <c>Base</c> or a dotted variant such as <c>Base.*</c>.
	/// </summary>
	private static bool IsBaseTierModuleDirectoryName(string name)
	{
		if (string.Equals(name, "Base", StringComparison.Ordinal))
			return true;

		return name.StartsWith("Base.", StringComparison.Ordinal);
	}
}
