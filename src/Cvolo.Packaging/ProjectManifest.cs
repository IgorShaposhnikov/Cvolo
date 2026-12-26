using System.Xml.Linq;

namespace Cvolo.Packaging;

/// <summary>
/// A package reference declared in a .cvlproj &lt;ItemGroup&gt;.
/// </summary>
/// <param name="Id">The package ID (the &lt;Include&gt; value).</param>
/// <param name="Version">The requested version expression (exact, ^, ~, or floating like 1.*).</param>
public sealed record PackageReference(string Id, string Version);

/// <summary>
/// The package metadata and source layout of a Cvolo project, loaded from its .cvlproj.
/// The project file is located by walking up from the given path-or-directory.
/// </summary>
public sealed class ProjectManifest
{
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

	/// <summary>The absolute path of the .cvlproj file.</summary>
	public string ProjectPath { get; }

	/// <summary>The directory containing the .cvlproj file.</summary>
	public string ProjectDirectory { get; }

	/// <summary>The package ID (&lt;PackageId&gt;). Required; CVLP3000 when missing.</summary>
	public string PackageId { get; }

	/// <summary>The package version (&lt;Version&gt;). Required; CVLP3001 when missing, CVLP3002 when not valid SemVer.</summary>
	public string Version { get; }

	/// <summary>The assembly/output name; defaults to the .cvlproj file name without extension.</summary>
	public string OutputName { get; }

	/// <summary>True when &lt;OutputType&gt; is 'Library' (no main entry point required).</summary>
	public bool IsLibrary { get; }

	/// <summary>When &lt;StrictOption&gt; is true, optional syntax is rejected (mirrors CompilationProject).</summary>
	public bool StrictOption { get; }

	/// <summary>Project-local feed path from &lt;LocalFeed&gt;, if declared.</summary>
	public string? LocalFeed { get; }

	/// <summary>The target frameworks (&lt;TargetFrameworks&gt;), a semicolon-separated list of portable triples.</summary>
	public IReadOnlyList<string> TargetFrameworks { get; }

	/// <summary>The declared package references.</summary>
	public IReadOnlyList<PackageReference> Dependencies { get; }

	/// <summary>The declared &lt;NativeLibraries&gt; target groups (application native-library resolution).</summary>
	public IReadOnlyList<NativeLibrariesGroup> NativeLibraries { get; }

	/// <summary>Non-fatal manifest advisories (e.g. absolute-path portability warnings) keyed by diagnostic code.</summary>
	public IReadOnlyList<(string Code, string Message)> Warnings { get; }

	/// <summary>
	/// Loads and validates the nearest .cvlproj by walking up from <paramref name="pathOrDirectory"/>.
	/// </summary>
	public static ProjectManifest Load(string pathOrDirectory)
	{
		var fullPath = Path.GetFullPath(pathOrDirectory);
		var startDir = Directory.Exists(fullPath)
			? new DirectoryInfo(fullPath)
			: new DirectoryInfo(Path.GetDirectoryName(fullPath) ?? fullPath);

		var projectFile = FindProject(startDir);
		if (projectFile is not null)
			return LoadFromProjectFile(projectFile);

		throw new FileNotFoundException($"Could not find a .cvlproj file from '{startDir.FullName}' or any parent directory.");
	}

	/// <summary>
	/// Loads ONLY the &lt;NativeLibraries&gt; target groups from the nearest .cvlproj, tolerating
	/// application projects that are not packages (no &lt;PackageId&gt;/&lt;Version&gt; properties).
	/// The final application declares native mappings without package identity, so this path must
	/// not demand package identity — while native-structure validation (CVLP31xx) still throws.
	/// </summary>
	public static (IReadOnlyList<NativeLibrariesGroup> NativeLibraries, IReadOnlyList<(string Code, string Message)> Warnings) LoadNativeLibraries(string pathOrDirectory)
	{
		var fullPath = Path.GetFullPath(pathOrDirectory);
		var startDir = Directory.Exists(fullPath)
			? new DirectoryInfo(fullPath)
			: new DirectoryInfo(Path.GetDirectoryName(fullPath) ?? fullPath);

		var projectFile = FindProject(startDir);
		if (projectFile is null)
			throw new FileNotFoundException($"Could not find a .cvlproj file from '{startDir.FullName}' or any parent directory.");

		XDocument doc;
		try
		{
			doc = XDocument.Load(projectFile.FullName);
		}
		catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
		{
			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"Failed to read '{projectFile.Name}'.", ex.Message);
		}

		var root = doc.Root ?? throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"'{projectFile.Name}' has no root element.");
		var warnings = new List<(string Code, string Message)>();
		var groups = NativeLibrariesParser.Parse(root, warnings);
		return (groups, warnings);
	}

	/// <summary>
	/// Loads optional runtime hook selections from the nearest project file.
	/// Presence is preserved separately from the raw value so an empty explicit
	/// property remains a configuration error instead of behaving as absent.
	/// </summary>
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
			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"Failed to read '{projectFile.Name}'.", ex.Message);
		}

		var root = doc.Root ?? throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"'{projectFile.Name}' has no root element.");
		var allocatorElement = root.Elements("PropertyGroup").SelectMany(group => group.Elements("DefaultAllocator")).FirstOrDefault();
		var panicElement = root.Elements("PropertyGroup").SelectMany(group => group.Elements("PanicHandler")).FirstOrDefault();

		return new RuntimeSelectionProperties(
			HasDefaultAllocator: allocatorElement is not null,
			DefaultAllocator: allocatorElement is null ? null : ((string?)allocatorElement ?? string.Empty).Trim(),
			HasPanicHandler: panicElement is not null,
			PanicHandler: panicElement is null ? null : ((string?)panicElement ?? string.Empty).Trim());
	}

	private static FileInfo? FindProject(DirectoryInfo start)
	{
		for (var dir = start; dir is not null; dir = dir.Parent)
		{
			var found = dir.GetFiles("*.cvlproj").FirstOrDefault();
			if (found is not null)
				return found;
		}

		return null;
	}

	private static ProjectManifest LoadFromProjectFile(FileInfo projectFile)
	{
		XDocument doc;
		try
		{
			doc = XDocument.Load(projectFile.FullName);
		}
		catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
		{
			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"Failed to read '{projectFile.Name}'.", ex.Message);
		}

		var root = doc.Root ?? throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"'{projectFile.Name}' has no root element.");
		var propertyGroup = root.Elements("PropertyGroup").FirstOrDefault();

		var packageId = (string?)propertyGroup?.Element("PackageId");
		if (string.IsNullOrWhiteSpace(packageId))
			throw new PackageException(PackageDiagnosticIds.MissingPackageId, ".cvlproj is missing the required <PackageId> property.");

		// Keep the original layout vs. trimmed for output paths: trim whitespace, preserve internal case.
		var version = (string?)propertyGroup?.Element("Version");
		if (string.IsNullOrWhiteSpace(version))
			throw new PackageException(PackageDiagnosticIds.MissingVersion, ".cvlproj is missing the required <Version> property.");

		version = version.Trim();
		SemanticVersion.Parse(version); // throws CVLP3002 when invalid.

		var targetFrameworks = ((string?)propertyGroup?.Element("TargetFrameworks") ?? string.Empty)
			.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		var outputName = (string?)propertyGroup?.Element("AssemblyName");
		if (string.IsNullOrWhiteSpace(outputName))
			outputName = Path.GetFileNameWithoutExtension(projectFile.Name);

		var outputType = (string?)propertyGroup?.Element("OutputType");
		var isLibrary = string.Equals(outputType, "Library", StringComparison.OrdinalIgnoreCase);

		var strictOptionValue = (string?)propertyGroup?.Element("StrictOption");
		var strictOption = string.Equals(strictOptionValue, "true", StringComparison.OrdinalIgnoreCase);
		var localFeed = ((string?)propertyGroup?.Element("LocalFeed"))?.Trim();
		if (string.IsNullOrWhiteSpace(localFeed))
			localFeed = null;

		var dependencies = new List<PackageReference>();
		foreach (var itemGroup in root.Elements("ItemGroup"))
		{
			foreach (var reference in itemGroup.Elements("PackageReference"))
			{
				var id = (string?)reference.Attribute("Include");
				if (string.IsNullOrWhiteSpace(id))
					continue;

				dependencies.Add(new PackageReference(id.Trim(), ((string?)reference.Attribute("Version"))?.Trim() ?? string.Empty));
			}
		}

		var warnings = new List<(string Code, string Message)>();
		var nativeLibraries = NativeLibrariesParser.Parse(root, warnings);

		return new ProjectManifest(
			projectPath: projectFile.FullName,
			projectDirectory: projectFile.Directory?.FullName ?? throw new InvalidOperationException("Project file has no directory."),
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
public sealed record RuntimeSelectionProperties(bool HasDefaultAllocator, string? DefaultAllocator, bool HasPanicHandler, string? PanicHandler)
{
	public static RuntimeSelectionProperties None { get; } = new(false, null, false, null);
}
