using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Materializes package-ready ProjectReference libraries in dependency-first order and reuses
/// clean .cvlib artifacts. Projects without package identity keep the historical source-merge
/// behavior so adopting independent project artifacts remains backward compatible.
/// When the root requires verified emission, every rebuilt referenced artifact
/// must use the same strict producer and its distinct project build key.
/// </summary>
public static class ProjectReferenceBuildPipeline
{
	/// <summary>
	/// Builds or reuses referenced project artifacts in dependency-first order.
	/// </summary>
	/// <param name="graph">
	/// The dependency-first project build graph.
	/// </param>
	/// <param name="plan">
	/// The per-project build plan describing which nodes require rebuilding.
	/// </param>
	/// <param name="buildKey">
	/// The compiler build key recorded after a successful referenced project build.
	/// </param>
	/// <param name="configuration">
	/// The build configuration used to locate and build artifacts.
	/// </param>
	/// <param name="verbose">
	/// Whether disabled-mode diagnostics are written to standard output.
	/// </param>
	/// <returns>
	/// The artifact preparation result, including whether artifact mode was enabled.
	/// </returns>
	public static ProjectReferenceBuildResult Prepare(
		ProjectBuildGraph graph,
		ProjectBuildPlan plan,
		string buildKey,
		string configuration = BuildOutputLayout.DefaultConfiguration,
		bool verbose = false)
	{
		ArgumentNullException.ThrowIfNull(graph);
		ArgumentNullException.ThrowIfNull(plan);
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		if (graph.Nodes.Count <= 1)
			return new ProjectReferenceBuildResult(false, 0, 0, []);

		var manifests = new Dictionary<string, ProjectManifest>(StringComparer.OrdinalIgnoreCase);

		foreach (var node in graph.Nodes)
		{
			if (string.Equals(node.ProjectPath, graph.RootProjectPath, StringComparison.OrdinalIgnoreCase))
				continue;

			ProjectManifest manifest;

			try
			{
				manifest = ProjectManifest.Load(node.ProjectPath);
			}
			catch (PackageException ex) when (ex.Code is PackageDiagnosticIds.MissingPackageId or PackageDiagnosticIds.MissingVersion)
			{
				if (verbose)
				{
					var message = $"ProjectReference artifact mode disabled: {Path.GetFileName(node.ProjectPath)} has no package identity.";
					Console.WriteLine(message);
				}

				return new ProjectReferenceBuildResult(false, 0, 0, []);
			}

			if (!manifest.IsLibrary)
			{
				if (verbose)
				{
					var message = $"ProjectReference artifact mode disabled: {Path.GetFileName(node.ProjectPath)} is not a library.";
					Console.WriteLine(message);
				}

				return new ProjectReferenceBuildResult(false, 0, 0, []);
			}

			manifests.Add(node.ProjectPath, manifest);
		}

		var planByProject = plan.Nodes.ToDictionary(node => node.Project.ProjectPath, StringComparer.OrdinalIgnoreCase);
		var outputs = new List<string>(manifests.Count);
		var built = 0;
		var reused = 0;

		foreach (var node in graph.Nodes)
		{
			if (!manifests.TryGetValue(node.ProjectPath, out var manifest))
				continue;

			var outputPath = LibraryBuildPipeline.GetOutputPath(manifest, configuration, TargetTriple.HostTriple());
			var requiresBuild = planByProject[node.ProjectPath].RequiresBuild || !File.Exists(outputPath);
			if (requiresBuild)
			{
				if (!LibraryBuildPipeline.TryBuild(
					node.ProjectPath,
					forceNativeShared: false,
					llvmOnly: false,
					emitIr: false,
					emitLowered: false,
					verbose,
					configuration,
					out var result))
				{
					var message = $"ProjectReference '{node.ProjectPath}' could not be built as a .cvlib artifact.";

					throw new InvalidOperationException(message);
				}

				outputPath = result!.OutputPath;
				ProjectBuildPlan.RecordSuccessful(node, buildKey, configuration);
				built++;
			}
			else
			{
				ValidateVerifiedArtifact(outputPath, manifest);
				reused++;
			}

			outputs.Add(outputPath);
		}

		return new ProjectReferenceBuildResult(true, built, reused, outputs);
	}

	/// <summary>
	/// The build state records input fingerprints and producer selection,
	/// but does not certify the bytes currently present at the output
	/// path. A clean strict cache hit must still name a published verified
	/// closure for the exact host slice. An older or substituted archive
	/// cannot inherit the proof of the previous compilation.
	/// </summary>
	/// <param name="path">
	/// The artifact path to open and validate.
	/// </param>
	/// <param name="manifest">
	/// The referenced project manifest supplying the expected identity.
	/// </param>
	internal static void ValidateVerifiedArtifact(string path, ProjectManifest manifest)
	{
		using var archive = CvlArchiveReader.Read(path, allowUnsigned: true);
		ValidateVerifiedArtifact(archive, path, manifest);
	}

	/// <summary>
	/// Validate the exact already opened archive that will supply the
	/// compiled implementation. The loader must not reopen a path after
	/// checking its closure, allowing another file to replace the input
	/// between admission and materialization.
	/// </summary>
	/// <param name="archive">
	/// The already opened artifact archive to validate.
	/// </param>
	/// <param name="path">
	/// The artifact path used in diagnostics.
	/// </param>
	/// <param name="manifest">
	/// The referenced project manifest supplying the expected identity.
	/// </param>
	internal static void ValidateVerifiedArtifact(CvlArchive archive, string path, ProjectManifest manifest)
	{
		var metadata = PackageMetadata.Read(archive);
		var triple = TargetTriple.HostTriple();
		var api = PackageApiMetadata.Read(archive);
		var slice = api.TargetLayouts.SingleOrDefault(candidate =>
			candidate.Target == triple && candidate.PointerBytes == IntPtr.Size);

		if (HasMismatchedPackageIdentity(metadata, manifest))
		{
			throw CreateInvalidVerifiedArtifactException(path, manifest, triple);
		}

		if (slice is null)
		{
			throw CreateInvalidVerifiedArtifactException(path, manifest, triple);
		}

		if (HasInvalidVerifiedSlice(slice))
		{
			throw CreateInvalidVerifiedArtifactException(path, manifest, triple);
		}

		slice.ValidateVerifiedClosure();
	}

	/// <summary>
	/// Checks whether archive metadata differs from the referenced project identity.
	/// </summary>
	/// <param name="metadata">
	/// The package metadata read from the archive.
	/// </param>
	/// <param name="manifest">
	/// The referenced project manifest supplying the expected identity.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the package ID or version differs; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasMismatchedPackageIdentity(PackageMetadata metadata, ProjectManifest manifest)
	{
		if (!string.Equals(metadata.PackageId, manifest.PackageId, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return !string.Equals(metadata.Version, manifest.Version, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a host target layout slice fails the verified publication contract.
	/// </summary>
	/// <param name="slice">
	/// The non-null target layout slice for the host triple and pointer width.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when any verified publication field is invalid; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasInvalidVerifiedSlice(PackageApiTargetLayout slice)
	{
		if (slice.PublicationMode != PackageApiTargetLayout.VerifiedPublicationMode)
		{
			return true;
		}

		if (slice.VerifiedClosureRevision != PackageApiTargetLayout.CurrentVerifiedClosureRevision)
		{
			return true;
		}

		if (slice.VerifiedContractRevision != PackageApiTargetLayout.CurrentVerifiedContractRevision)
		{
			return true;
		}

		if (slice.VerifiedEffectRevision != PackageApiTargetLayout.CurrentVerifiedEffectRevision)
		{
			return true;
		}

		if (slice.VerifiedDependencies is null)
		{
			return true;
		}

		if (slice.RequiresHostedRuntime is null)
		{
			return true;
		}

		return slice.DeferredSdkContracts is null;
	}

	/// <summary>
	/// Creates the diagnostic exception used when an artifact lacks a verified host slice.
	/// </summary>
	/// <param name="path">
	/// The cached artifact path that failed validation.
	/// </param>
	/// <param name="manifest">
	/// The referenced project manifest supplying the package identity.
	/// </param>
	/// <param name="triple">
	/// The host target triple required by the consumer.
	/// </param>
	/// <returns>
	/// The exception describing the missing verified implementation.
	/// </returns>
	private static PackageException CreateInvalidVerifiedArtifactException(string path, ProjectManifest manifest, string triple)
	{
		var message = $"ProjectReference '{manifest.PackageId}@{manifest.Version}' has no verified implementation for '{triple}'.";
		var suggestion = $"The cached artifact '{path}' cannot satisfy the verified implementation contract. Rebuild the referenced project.";

		return new PackageException(
			PackageDiagnosticIds.LayoutMetadataInvalid,
			message,
			suggestion);
	}
}

/// <summary>
/// Describes the result of preparing referenced project artifacts for a root build.
/// </summary>
/// <param name="UseArtifacts">
/// Whether referenced projects are consumed as .cvlib artifacts instead of merged sources.
/// </param>
/// <param name="BuiltProjects">
/// The number of referenced projects rebuilt during preparation.
/// </param>
/// <param name="ReusedProjects">
/// The number of existing referenced artifacts reused after validation.
/// </param>
/// <param name="ArtifactPaths">
/// The resolved artifact paths in dependency-first order.
/// </param>
public sealed record ProjectReferenceBuildResult(
	bool UseArtifacts,
	int BuiltProjects,
	int ReusedProjects,
	IReadOnlyList<string> ArtifactPaths);
