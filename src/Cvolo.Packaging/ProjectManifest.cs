using System.Xml.Linq;

namespace Cvolo.Packaging;

/// <summary>
/// A package reference declared in a .cvlproj &lt;ItemGroup&gt;.
/// </summary>
/// <param name="Id">
/// The package ID (the &lt;Include&gt; value).
/// </param>
/// <param name="Version">
/// The requested version expression (exact, ^, ~, or floating like 1.*).
/// </param>
public sealed record PackageReference(string Id, string Version);

/// <summary>
/// The package metadata and source layout of a Cvolo project, loaded from its .cvlproj.
/// The project file is located by walking up from the given path-or-directory.
/// </summary>
public sealed class ProjectManifest
{
	/// <summary>
	/// Creates a manifest from the validated project properties and parsed item groups.
	/// </summary>
	/// <param name="projectPath">
	/// The absolute path of the .cvlproj file.
	/// </param>
	/// <param name="projectDirectory">
	/// The directory containing the .cvlproj file.
	/// </param>
	/// <param name="packageId">
	/// The trimmed package ID.
	/// </param>
	/// <param name="version">
	/// The trimmed and validated package version.
	/// </param>
	/// <param name="outputName">
	/// The assembly and artifact output name.
	/// </param>
	/// <param name="isLibrary">
	/// Whether the project declares a library output type.
	/// </param>
	/// <param name="strictOption">
	/// Whether optional syntax is rejected for the project.
	/// </param>
	/// <param name="localFeed">
	/// The project-local feed path, or <see langword="null"/> when absent.
	/// </param>
	/// <param name="targetFrameworks">
	/// The declared target frameworks.
	/// </param>
	/// <param name="dependencies">
	/// The declared package references.
	/// </param>
	/// <param name="nativeLibraries">
	/// The declared native library target groups.
	/// </param>
	/// <param name="warnings">
	/// Non-fatal manifest advisories keyed by diagnostic code.
	/// </param>
	private ProjectManifest(
		string projectPath,
		string projectDirectory,
		string packageId,
		string version,
		string outputName,
		bool isLibrary,
		bool strictOption,
		string? localFeed,
		IReadOnlyList<string> targetFrameworks,
		IReadOnlyList<PackageReference> dependencies,
		IReadOnlyList<NativeLibrariesGroup> nativeLibraries,
		IReadOnlyList<(string Code, string Message)> warnings)
	{
		ProjectPath = projectPath;
		ProjectDirectory = projectDirectory;
		PackageId = packageId;
		Version = version;
		OutputName = outputName;
		IsLibrary = isLibrary;
		StrictOption = strictOption;
		LocalFeed = localFeed;
		TargetFrameworks = targetFrameworks;
		Dependencies = dependencies;
		NativeLibraries = nativeLibraries;
		Warnings = warnings;
	}

	/// <summary>
	/// The absolute path of the .cvlproj file.
	/// </summary>
	public string ProjectPath { get; }

	/// <summary>
	/// The directory containing the .cvlproj file.
	/// </summary>
	public string ProjectDirectory { get; }

	/// <summary>
	/// The package ID (&lt;PackageId&gt;). Required; CVLP3000 when missing.
	/// </summary>
	public string PackageId { get; }

	/// <summary>
	/// The package version (&lt;Version&gt;). Required; CVLP3001 when missing, CVLP3002 when not valid SemVer.
	/// </summary>
	public string Version { get; }

	/// <summary>
	/// The assembly/output name; defaults to the .cvlproj file name without extension.
	/// </summary>
	public string OutputName { get; }

	/// <summary>
	/// True when &lt;OutputType&gt; is 'Library' (no main entry point required).
	/// </summary>
	public bool IsLibrary { get; }

	/// <summary>
	/// When &lt;StrictOption&gt; is true, optional syntax is rejected (mirrors CompilationProject).
	/// </summary>
	public bool StrictOption { get; }

	/// <summary>
	/// Project-local feed path from &lt;LocalFeed&gt;, if declared.
	/// </summary>
	public string? LocalFeed { get; }

	/// <summary>
	/// The target frameworks (&lt;TargetFrameworks&gt;), a semicolon-separated list of portable triples.
	/// </summary>
	public IReadOnlyList<string> TargetFrameworks { get; }

	/// <summary>
	/// The declared package references.
	/// </summary>
	public IReadOnlyList<PackageReference> Dependencies { get; }

	/// <summary>
	/// The declared &lt;NativeLibraries&gt; target groups (application native-library resolution).
	/// </summary>
	public IReadOnlyList<NativeLibrariesGroup> NativeLibraries { get; }

	/// <summary>
	/// Non-fatal manifest advisories (e.g. absolute-path portability warnings) keyed by diagnostic code.
	/// </summary>
	public IReadOnlyList<(string Code, string Message)> Warnings { get; }

	/// <summary>
	/// Loads and validates the nearest .cvlproj by walking up from <paramref name="pathOrDirectory"/>.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point for the upward search.
	/// </param>
	/// <returns>
	/// The loaded project manifest.
	/// </returns>
	public static ProjectManifest Load(string pathOrDirectory)
	{
		var fullPath = Path.GetFullPath(pathOrDirectory);
		var startDir = Directory.Exists(fullPath)
			? new DirectoryInfo(fullPath)
			: new DirectoryInfo(Path.GetDirectoryName(fullPath) ?? fullPath);

		var projectFile = FindProject(startDir);
		if (projectFile is not null)
			return LoadFromProjectFile(projectFile);

		var message = $"Could not find a .cvlproj file from '{startDir.FullName}' or any parent directory.";

		throw new FileNotFoundException(message);
	}

	/// <summary>
	/// Loads ONLY the &lt;NativeLibraries&gt; target groups from the nearest .cvlproj, tolerating
	/// application projects that are not packages (no &lt;PackageId&gt;/&lt;Version&gt; properties).
	/// The final application declares native mappings without package identity, so this path must
	/// not demand package identity — while native-structure validation (CVLP31xx) still throws.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point for the upward search.
	/// </param>
	/// <returns>
	/// The parsed native library groups and any manifest advisories.
	/// </returns>
	public static (IReadOnlyList<NativeLibrariesGroup> NativeLibraries, IReadOnlyList<(string Code, string Message)> Warnings) LoadNativeLibraries(string pathOrDirectory)
	{
		var fullPath = Path.GetFullPath(pathOrDirectory);
		var startDir = Directory.Exists(fullPath)
			? new DirectoryInfo(fullPath)
			: new DirectoryInfo(Path.GetDirectoryName(fullPath) ?? fullPath);

		var projectFile = FindProject(startDir);
		if (projectFile is null)
		{
			var message = $"Could not find a .cvlproj file from '{startDir.FullName}' or any parent directory.";

			throw new FileNotFoundException(message);
		}

		XDocument doc;

		try
		{
			doc = XDocument.Load(projectFile.FullName);
		}
		catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
		{
			var message = $"Failed to read '{projectFile.Name}'.";

			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, message, ex.Message);
		}

		var rootMessage = $"'{projectFile.Name}' has no root element.";
		var root = doc.Root
			?? throw new PackageException(PackageDiagnosticIds.InvalidSemVer, rootMessage);
		var warnings = new List<(string Code, string Message)>();
		var groups = NativeLibrariesParser.Parse(root, warnings);

		return (groups, warnings);
	}

	/// <summary>
	/// Loads optional runtime hook selections from the nearest project file.
	/// Presence is preserved separately from the raw value so an empty explicit
	/// property remains a configuration error instead of behaving as absent.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory used to locate the project.
	/// </param>
	/// <returns>
	/// The runtime selection properties with presence flags.
	/// </returns>
	public static RuntimeSelectionProperties LoadRuntimeSelection(string pathOrDirectory)
	{
		FileInfo? projectFile = null;

		if (File.Exists(pathOrDirectory))
		{
			projectFile = new FileInfo(pathOrDirectory);
		}
		else if (Directory.Exists(pathOrDirectory))
		{
			projectFile = FindProject(new DirectoryInfo(pathOrDirectory));
		}
		else
		{
			projectFile = FindProject(new FileInfo(pathOrDirectory).Directory ?? new DirectoryInfo(pathOrDirectory));
		}

		if (projectFile is null)
			return RuntimeSelectionProperties.None;

		XDocument doc;

		try
		{
			doc = XDocument.Load(projectFile.FullName);
		}
		catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
		{
			var message = $"Failed to read '{projectFile.Name}'.";

			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, message, ex.Message);
		}

		var rootMessage = $"'{projectFile.Name}' has no root element.";
		var root = doc.Root
			?? throw new PackageException(PackageDiagnosticIds.InvalidSemVer, rootMessage);
		var allocatorElement = root
			.Elements("PropertyGroup")
			.SelectMany(group => group.Elements("DefaultAllocator"))
			.FirstOrDefault();
		var panicElement = root
			.Elements("PropertyGroup")
			.SelectMany(group => group.Elements("PanicHandler"))
			.FirstOrDefault();

		return new RuntimeSelectionProperties(
			HasDefaultAllocator: allocatorElement is not null,
			DefaultAllocator: allocatorElement is null
				? null
				: ((string?)allocatorElement ?? string.Empty).Trim(),
			HasPanicHandler: panicElement is not null,
			PanicHandler: panicElement is null
				? null
				: ((string?)panicElement ?? string.Empty).Trim());
	}

	/// <summary>
	/// Finds the nearest .cvlproj by walking from the starting directory toward the root.
	/// </summary>
	/// <param name="start">
	/// The directory where the upward search begins.
	/// </param>
	/// <returns>
	/// The first project file found, or <see langword="null"/> when none exists.
	/// </returns>
	private static FileInfo? FindProject(DirectoryInfo start)
	{
		for (var dir = start; dir is not null; dir = dir.Parent)
		{
			var found = dir.GetFiles("*.cvlproj").FirstOrDefault();
			if (found is not null)
			{
				return found;
			}
		}

		return null;
	}

	/// <summary>
	/// Parses and validates the manifest from an already located project file.
	/// </summary>
	/// <param name="projectFile">
	/// The project file to load.
	/// </param>
	/// <returns>
	/// The loaded project manifest.
	/// </returns>
	private static ProjectManifest LoadFromProjectFile(FileInfo projectFile)
	{
		XDocument doc;

		try
		{
			doc = XDocument.Load(projectFile.FullName);
		}
		catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
		{
			var message = $"Failed to read '{projectFile.Name}'.";

			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, message, ex.Message);
		}

		var rootMessage = $"'{projectFile.Name}' has no root element.";
		var root = doc.Root
			?? throw new PackageException(PackageDiagnosticIds.InvalidSemVer, rootMessage);
		var propertyGroup = root
			.Elements("PropertyGroup")
			.FirstOrDefault();

		var packageId = (string?)propertyGroup?.Element("PackageId");
		if (string.IsNullOrWhiteSpace(packageId))
		{
			var message = ".cvlproj is missing the required <PackageId> property.";

			throw new PackageException(PackageDiagnosticIds.MissingPackageId, message);
		}

		// Keep the original layout vs. trimmed for output paths: trim whitespace, preserve internal case.
		var version = (string?)propertyGroup?.Element("Version");
		if (string.IsNullOrWhiteSpace(version))
		{
			var message = ".cvlproj is missing the required <Version> property.";

			throw new PackageException(PackageDiagnosticIds.MissingVersion, message);
		}

		version = version.Trim();
		// Throws CVLP3002 when the version is not valid SemVer.
		SemanticVersion.Parse(version);

		var targetFrameworkList = (string?)propertyGroup?.Element("TargetFrameworks") ?? string.Empty;
		var targetFrameworks = targetFrameworkList.Split(
			';',
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		var outputName = (string?)propertyGroup?.Element("AssemblyName");
		if (string.IsNullOrWhiteSpace(outputName))
		{
			outputName = Path.GetFileNameWithoutExtension(projectFile.Name);
		}

		var outputType = (string?)propertyGroup?.Element("OutputType");
		var isLibrary = string.Equals(outputType, "Library", StringComparison.OrdinalIgnoreCase);

		var strictOptionValue = (string?)propertyGroup?.Element("StrictOption");
		var strictOption = string.Equals(strictOptionValue, "true", StringComparison.OrdinalIgnoreCase);
		var localFeed = ((string?)propertyGroup?.Element("LocalFeed"))?.Trim();
		if (string.IsNullOrWhiteSpace(localFeed))
		{
			localFeed = null;
		}

		var dependencies = new List<PackageReference>();

		foreach (var itemGroup in root.Elements("ItemGroup"))
		{
			foreach (var reference in itemGroup.Elements("PackageReference"))
			{
				var id = (string?)reference.Attribute("Include");
				if (string.IsNullOrWhiteSpace(id))
					continue;

				dependencies.Add(new PackageReference(
					id.Trim(),
					((string?)reference.Attribute("Version"))?.Trim() ?? string.Empty));
			}
		}

		var warnings = new List<(string Code, string Message)>();
		var nativeLibraries = NativeLibrariesParser.Parse(root, warnings);

		return new ProjectManifest(
			projectPath: projectFile.FullName,
			projectDirectory: projectFile.Directory?.FullName
				?? throw new InvalidOperationException("Project file has no directory."),
			packageId: packageId.Trim(),
			version: version,
			outputName: outputName,
			isLibrary: isLibrary,
			strictOption: strictOption,
			localFeed: localFeed,
			targetFrameworks: targetFrameworks,
			dependencies: dependencies,
			nativeLibraries: nativeLibraries,
			warnings: warnings);
	}
}

/// <summary>
/// Optional runtime provider properties from a .cvlproj file, preserving
/// presence so empty values stay explicit.
/// </summary>
/// <param name="HasDefaultAllocator">
/// Whether the project declares a default allocator property.
/// </param>
/// <param name="DefaultAllocator">
/// The trimmed default allocator value, or <see langword="null"/> when absent.
/// </param>
/// <param name="HasPanicHandler">
/// Whether the project declares a panic handler property.
/// </param>
/// <param name="PanicHandler">
/// The trimmed panic handler value, or <see langword="null"/> when absent.
/// </param>
public sealed record RuntimeSelectionProperties(
	bool HasDefaultAllocator,
	string? DefaultAllocator,
	bool HasPanicHandler,
	string? PanicHandler)
{
	/// <summary>
	/// The shared value representing a project without runtime selections.
	/// </summary>
	public static RuntimeSelectionProperties None { get; } = new(false, null, false, null);
}
