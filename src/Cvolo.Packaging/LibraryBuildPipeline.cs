namespace Cvolo.Packaging;

/// <summary>
/// Produces the normal developer build artifact for a Cvolo library project.
/// Unlike <c>cvolo pack</c>, this is host-only, unsigned, and written into the
/// project's configuration/target output directory.
/// </summary>
public static class LibraryBuildPipeline
{
	/// <summary>
	/// The default build configuration used when no configuration is supplied.
	/// </summary>
	public const string DefaultConfiguration = BuildOutputLayout.DefaultConfiguration;

	/// <summary>
	/// Attempts to build a library project into an unsigned host .cvlib artifact using the default configuration.
	/// </summary>
	/// <param name="pathOrDirectory">The project directory or .cvlproj file path.</param>
	/// <param name="forceNativeShared">When true, requests a native shared library instead of a package.</param>
	/// <param name="llvmOnly">When true, stops after LLVM IR emission instead of building a package.</param>
	/// <param name="emitIr">When true, emits LLVM IR to the compiler output.</param>
	/// <param name="emitLowered">When true, emits lowered input to the compiler output.</param>
	/// <param name="verbose">When true, enables progress logging.</param>
	/// <param name="result">Receives the package result when the build succeeds, or <see langword="null"/> otherwise.</param>
	/// <returns>
	/// <see langword="true"/> when a host package was produced; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryBuild(
		string pathOrDirectory,
		bool forceNativeShared,
		bool llvmOnly,
		bool emitIr,
		bool emitLowered,
		bool verbose,
		out PackResult? result)
	{
		return TryBuild(pathOrDirectory, forceNativeShared, llvmOnly, emitIr, emitLowered, verbose, DefaultConfiguration, out result);
	}

	/// <summary>
	/// Attempts to build a library project into an unsigned host .cvlib artifact using the requested configuration.
	/// </summary>
	/// <param name="pathOrDirectory">The project directory or .cvlproj file path.</param>
	/// <param name="forceNativeShared">When true, requests a native shared library instead of a package.</param>
	/// <param name="llvmOnly">When true, stops after LLVM IR emission instead of building a package.</param>
	/// <param name="emitIr">When true, emits LLVM IR to the compiler output.</param>
	/// <param name="emitLowered">When true, emits lowered input to the compiler output.</param>
	/// <param name="verbose">When true, enables progress logging.</param>
	/// <param name="configuration">The build configuration used for output layout and compiler intermediates.</param>
	/// <param name="result">Receives the package result when the build succeeds, or <see langword="null"/> otherwise.</param>
	/// <returns>
	/// <see langword="true"/> when a host package was produced; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryBuild(
		string pathOrDirectory,
		bool forceNativeShared,
		bool llvmOnly,
		bool emitIr,
		bool emitLowered,
		bool verbose,
		string configuration,
		out PackResult? result)
	{
		result = null;

		// A direct source-file build remains a normal compiler invocation even when
		// that file happens to live below a library project directory.
		if (!IsProjectPath(pathOrDirectory))
			return false;

		// Explicit compiler-output modes keep their existing meaning. In particular,
		// --shared continues to request a native .dll/.so rather than a .cvlib.
		var requestsCompilerOutput = RequestsCompilerOutputMode(forceNativeShared, llvmOnly, emitIr, emitLowered);
		if (requestsCompilerOutput)
			return false;

		ProjectManifest manifest;

		try
		{
			manifest = ProjectManifest.Load(pathOrDirectory);
		}
		catch (FileNotFoundException)
		{
			return false;
		}
		catch (PackageException exception) when (exception.Code is PackageDiagnosticIds.MissingPackageId or PackageDiagnosticIds.MissingVersion)
		{
			// `cvolo build` must retain normal compiler semantics for ordinary library
			// projects that are not package-ready yet. In particular, semantic
			// diagnostics (for example StrictOption) must not be hidden behind CVLP3000/1.
			// Once package identity is present, the dev build emits the host .cvlib.
			return false;
		}

		if (!manifest.IsLibrary)
			return false;

		var target = TargetTriple.HostTriple();
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);
		var outputPath = GetOutputPath(manifest, configuration, target);
		result = PackPipeline.Execute(manifest.ProjectPath, new PackOptions
		{
			Targets = [target],
			OutputPath = outputPath,
			NoSign = true,
			Verbose = verbose,
			Configuration = configuration
		});

		return true;
	}

	/// <summary>
	/// Resolves the output path of the host package for the project and configuration.
	/// </summary>
	/// <param name="manifest">The library project manifest whose output name is used.</param>
	/// <param name="configuration">The normalized build configuration.</param>
	/// <param name="targetTriple">The target triple whose subdirectory receives the package.</param>
	/// <returns>
	/// The absolute .cvlib output path for the host package.
	/// </returns>
	public static string GetOutputPath(ProjectManifest manifest, string configuration, string targetTriple)
	{
		ArgumentNullException.ThrowIfNull(manifest);

		return BuildOutputLayout.GetPackageOutputPath(
			manifest.ProjectDirectory,
			manifest.OutputName,
			targetTriple,
			configuration);
	}

	/// <summary>
	/// Checks whether the argument names an existing directory or a .cvlproj file path.
	/// </summary>
	/// <param name="pathOrDirectory">The project path supplied by the caller.</param>
	/// <returns>
	/// <see langword="true"/> when the path can name a library project; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsProjectPath(string pathOrDirectory)
	{
		if (Directory.Exists(pathOrDirectory))
			return true;

		return pathOrDirectory.EndsWith(".cvlproj", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Checks whether any explicit compiler-output mode was requested instead of package building.
	/// </summary>
	/// <param name="forceNativeShared">When true, requests a native shared library.</param>
	/// <param name="llvmOnly">When true, stops after LLVM IR emission.</param>
	/// <param name="emitIr">When true, emits LLVM IR to the compiler output.</param>
	/// <param name="emitLowered">When true, emits lowered input to the compiler output.</param>
	/// <returns>
	/// <see langword="true"/> when an explicit compiler-output mode is active; otherwise <see langword="false"/>.
	/// </returns>
	private static bool RequestsCompilerOutputMode(
		bool forceNativeShared,
		bool llvmOnly,
		bool emitIr,
		bool emitLowered)
	{
		if (forceNativeShared)
			return true;

		if (llvmOnly)
			return true;

		if (emitIr)
			return true;

		return emitLowered;
	}
}
