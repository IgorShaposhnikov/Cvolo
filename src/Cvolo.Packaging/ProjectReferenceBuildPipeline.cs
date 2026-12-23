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
	public static ProjectReferenceBuildResult Prepare(
		ProjectBuildGraph graph,
		ProjectBuildPlan plan,
		string buildKey,
		string configuration = BuildOutputLayout.DefaultConfiguration,
		bool verbose = false,
		bool requireVerifiedModule = false)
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
					Console.WriteLine($"ProjectReference artifact mode disabled: {Path.GetFileName(node.ProjectPath)} has no package identity.");
				return new ProjectReferenceBuildResult(false, 0, 0, []);
			}

			if (!manifest.IsLibrary)
			{
				if (verbose)
					Console.WriteLine($"ProjectReference artifact mode disabled: {Path.GetFileName(node.ProjectPath)} is not a library.");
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
					requireVerifiedModule,
					out var result))
				{
					throw new InvalidOperationException($"ProjectReference '{node.ProjectPath}' could not be built as a .cvlib artifact.");
				}

				outputPath = result!.OutputPath;
				ProjectBuildPlan.RecordSuccessful(node, buildKey, configuration);
				built++;
			}
			else
			{
				if (requireVerifiedModule)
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
	internal static void ValidateVerifiedArtifact(CvlArchive archive, string path, ProjectManifest manifest)
	{
		var metadata = PackageMetadata.Read(archive);
		var triple = TargetTriple.HostTriple();
		var api = PackageApiMetadata.Read(archive);
		var slice = api.TargetLayouts.SingleOrDefault(candidate =>
			candidate.Target == triple && candidate.PointerBytes == IntPtr.Size);

		if (!string.Equals(metadata.PackageId, manifest.PackageId, StringComparison.OrdinalIgnoreCase)
			|| !string.Equals(metadata.Version, manifest.Version, StringComparison.Ordinal)
			|| slice is null || slice.PublicationMode != PackageApiTargetLayout.VerifiedPublicationMode
			|| slice.VerifiedClosureRevision != PackageApiTargetLayout.CurrentVerifiedClosureRevision
			|| slice.VerifiedContractRevision != PackageApiTargetLayout.CurrentVerifiedContractRevision
			|| slice.VerifiedEffectRevision != PackageApiTargetLayout.CurrentVerifiedEffectRevision
			|| slice.VerifiedDependencies is null || slice.RequiresHostedRuntime is null
			|| slice.DeferredSdkContracts is null)
		{
			throw new PackageException(PackageDiagnosticIds.LayoutMetadataInvalid,
				$"ProjectReference '{manifest.PackageId}@{manifest.Version}' has no verified implementation for '{triple}'.",
				$"The cached artifact '{path}' cannot satisfy --verified. Rebuild the referenced project.");
		}

		slice.ValidateVerifiedClosure();
	}
}

public sealed record ProjectReferenceBuildResult(
	bool UseArtifacts,
	int BuiltProjects,
	int ReusedProjects,
	IReadOnlyList<string> ArtifactPaths);
