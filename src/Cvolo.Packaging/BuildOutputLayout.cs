namespace Cvolo.Packaging;

/// <summary>
/// Centralizes the on-disk layout used by normal Cvolo builds.
/// Final runnable/native artifacts live under bin/&lt;configuration&gt;, while
/// compiler intermediates and diagnostics live under obj/&lt;configuration&gt;.
/// Host-targeted .cvlib artifacts keep their target-triple subdirectory so
/// multiple package slices can coexist without changing the executable layout.
/// </summary>
public static class BuildOutputLayout
{
	/// <summary>
	/// The Debug build configuration name.
	/// </summary>
	public const string DebugConfiguration = "Debug";

	/// <summary>
	/// The Release build configuration name.
	/// </summary>
	public const string ReleaseConfiguration = "Release";

	/// <summary>
	/// The build configuration used when no configuration is supplied.
	/// </summary>
	public const string DefaultConfiguration = DebugConfiguration;

	/// <summary>
	/// Resolves the absolute bin root directory for the project.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose bin folder is resolved.</param>
	/// <returns>
	/// The absolute bin directory path.
	/// </returns>
	public static string GetBinRoot(string projectDirectory)
	{
		return Path.Combine(Path.GetFullPath(projectDirectory), "bin");
	}

	/// <summary>
	/// Resolves the absolute obj root directory for the project.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose obj folder is resolved.</param>
	/// <returns>
	/// The absolute obj directory path.
	/// </returns>
	public static string GetObjRoot(string projectDirectory)
	{
		return Path.Combine(Path.GetFullPath(projectDirectory), "obj");
	}

	/// <summary>
	/// Resolves the configuration-specific bin directory for the project.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose bin folder is used.</param>
	/// <param name="configuration">The build configuration to normalize and select.</param>
	/// <returns>
	/// The absolute configuration-specific bin directory path.
	/// </returns>
	public static string GetBinDirectory(string projectDirectory, string configuration = DefaultConfiguration)
	{
		return Path.Combine(GetBinRoot(projectDirectory), NormalizeConfiguration(configuration));
	}

	/// <summary>
	/// Resolves the configuration-specific obj directory for the project.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose obj folder is used.</param>
	/// <param name="configuration">The build configuration to normalize and select.</param>
	/// <returns>
	/// The absolute configuration-specific obj directory path.
	/// </returns>
	public static string GetObjDirectory(string projectDirectory, string configuration = DefaultConfiguration)
	{
		return Path.Combine(GetObjRoot(projectDirectory), NormalizeConfiguration(configuration));
	}

	/// <summary>
	/// Resolves the intermediate LLVM IR path for the project output name and configuration.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose obj folder stores intermediates.</param>
	/// <param name="outputName">The validated output file name used as the IR stem.</param>
	/// <param name="configuration">The build configuration whose obj directory receives the file.</param>
	/// <returns>
	/// The absolute intermediate .ll file path.
	/// </returns>
	public static string GetIntermediateIrPath(string projectDirectory, string outputName, string configuration = DefaultConfiguration)
	{
		return Path.Combine(GetObjDirectory(projectDirectory, configuration), ValidateOutputName(outputName) + ".ll");
	}

	/// <summary>
	/// Resolves the directory that stores compiler failure diagnostics for the configuration.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose obj folder stores failures.</param>
	/// <param name="configuration">The build configuration whose obj directory is used.</param>
	/// <returns>
	/// The absolute CompilationFailures directory path.
	/// </returns>
	public static string GetCompilationFailuresDirectory(string projectDirectory, string configuration = DefaultConfiguration)
	{
		return Path.Combine(GetObjDirectory(projectDirectory, configuration), "CompilationFailures");
	}

	/// <summary>
	/// Resolves the incremental build-state file path for the configuration.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose obj folder stores the state.</param>
	/// <param name="configuration">The build configuration whose obj directory is used.</param>
	/// <returns>
	/// The absolute cvolo.build-state.json path.
	/// </returns>
	public static string GetBuildStatePath(string projectDirectory, string configuration = DefaultConfiguration)
	{
		return Path.Combine(GetObjDirectory(projectDirectory, configuration), "cvolo.build-state.json");
	}

	/// <summary>
	/// Resolves the native executable or shared-library output path for the project and configuration.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose bin folder receives the artifact.</param>
	/// <param name="outputName">The validated output file name without extension.</param>
	/// <param name="shared">When true, requests a shared library extension; otherwise an executable extension.</param>
	/// <param name="configuration">The build configuration whose output directory is used.</param>
	/// <returns>
	/// The absolute native output path.
	/// </returns>
	public static string GetNativeOutputPath(
		string projectDirectory,
		string outputName,
		bool shared,
		string configuration = DefaultConfiguration)
	{
		var extension = shared
			? (OperatingSystem.IsWindows() ? ".dll" : ".so")
			: (OperatingSystem.IsWindows() ? ".exe" : string.Empty);

		return Path.Combine(GetBinDirectory(projectDirectory, configuration), ValidateOutputName(outputName) + extension);
	}

	/// <summary>
	/// Returns the Windows program database produced next to the executable when a build links with
	/// debug information. The path is the one recorded in the PE debug directory, so it must match the
	/// linker invocation exactly.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose bin folder receives the artifact.</param>
	/// <param name="outputName">The validated output file name without extension.</param>
	/// <param name="configuration">The build configuration whose output directory is used.</param>
	/// <returns>
	/// The absolute .pdb path next to the native output.
	/// </returns>
	public static string GetNativePdbPath(
		string projectDirectory,
		string outputName,
		string configuration = DefaultConfiguration)
	{
		return Path.Combine(GetBinDirectory(projectDirectory, configuration), ValidateOutputName(outputName) + ".pdb");
	}

	/// <summary>
	/// Returns the Mach-O debug symbol bundle produced by <c>dsymutil</c> for a linked executable.
	/// </summary>
	/// <param name="nativeOutputPath">The linked executable path whose symbol bundle is resolved.</param>
	/// <returns>
	/// The .dSYM bundle path next to the native output.
	/// </returns>
	public static string GetNativeDsymPath(string nativeOutputPath)
	{
		return nativeOutputPath + ".dSYM";
	}

	/// <summary>
	/// Resolves the .cvlib output path for the project, target triple, and configuration.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose bin folder receives the package.</param>
	/// <param name="outputName">The validated package output name without extension.</param>
	/// <param name="targetTriple">The non-empty target triple whose sanitized subdirectory receives the package.</param>
	/// <param name="configuration">The build configuration whose output directory is used.</param>
	/// <returns>
	/// The absolute .cvlib output path.
	/// </returns>
	public static string GetPackageOutputPath(
		string projectDirectory,
		string outputName,
		string targetTriple,
		string configuration = DefaultConfiguration)
	{
		if (string.IsNullOrWhiteSpace(targetTriple))
			throw new ArgumentException("Target triple cannot be empty.", nameof(targetTriple));

		var targetDirectory = SanitizePathSegment(targetTriple);

		return Path.Combine(
			GetBinDirectory(projectDirectory, configuration),
			targetDirectory,
			ValidateOutputName(outputName) + ".cvlib");
	}

	/// <summary>
	/// Normalizes a build configuration name to its canonical Debug or Release spelling.
	/// </summary>
	/// <param name="configuration">The configuration name to normalize case-insensitively.</param>
	/// <returns>
	/// The canonical Debug or Release configuration name.
	/// </returns>
	public static string NormalizeConfiguration(string configuration)
	{
		if (string.IsNullOrWhiteSpace(configuration))
			throw new ArgumentException("Configuration cannot be empty.", nameof(configuration));

		if (string.Equals(configuration, DebugConfiguration, StringComparison.OrdinalIgnoreCase))
			return DebugConfiguration;

		if (string.Equals(configuration, ReleaseConfiguration, StringComparison.OrdinalIgnoreCase))
			return ReleaseConfiguration;

		var message = $"Unsupported build configuration '{configuration}'. Expected '{DebugConfiguration}' or '{ReleaseConfiguration}'.";

		throw new ArgumentException(message, nameof(configuration));
	}

	/// <summary>
	/// Validates that an output name is non-empty and safe as a single file-name segment.
	/// </summary>
	/// <param name="outputName">The output name to validate.</param>
	/// <returns>
	/// The validated output name unchanged.
	/// </returns>
	private static string ValidateOutputName(string outputName)
	{
		if (string.IsNullOrWhiteSpace(outputName))
			throw new ArgumentException("Output name cannot be empty.", nameof(outputName));

		if (IsInvalidFileName(outputName))
			throw new ArgumentException("Output name must be a single file name.", nameof(outputName));

		return outputName;
	}

	/// <summary>
	/// Checks whether the validated output name contains invalid file-name characters or directory separators.
	/// </summary>
	/// <param name="outputName">The output name to validate.</param>
	/// <returns>
	/// <see langword="true"/> when the name is not a single valid file name; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInvalidFileName(string outputName)
	{
		if (outputName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
			return true;

		if (outputName.Contains(Path.DirectorySeparatorChar))
			return true;

		return outputName.Contains(Path.AltDirectorySeparatorChar);
	}

	/// <summary>
	/// Replaces path separators and drive punctuation in a target triple with underscores.
	/// </summary>
	/// <param name="value">The target triple segment to sanitize.</param>
	/// <returns>
	/// The sanitized single directory name.
	/// </returns>
	private static string SanitizePathSegment(string value)
	{
		return value.Replace(':', '_').Replace('/', '_').Replace('\\', '_');
	}
}
