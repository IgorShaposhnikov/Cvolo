using System.Collections.Immutable;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Immutable source and target inputs captured before workspace analysis. A document's
/// stable session identity identifies its input, while path and content determine its version.
/// </summary>
internal static class WorkspaceSemanticInputs
{
	/// <summary>
	/// The captured path and source content of a document identified by its session id.
	/// </summary>
	internal sealed record DocumentInput(string FilePath, string Content);

	/// <summary>
	/// The captured host target triple and pointer width used for analysis.
	/// </summary>
	internal sealed record TargetInput(string Triple, int PointerBytes);

	/// <summary>
	/// The immutable identity and content digest of one workspace document.
	/// </summary>
	internal sealed record DocumentClosure(int DocumentId, string FilePath, string ContentDigest);

	/// <summary>
	/// The immutable identity, provenance, and contract digest of one external package unit.
	/// </summary>
	internal sealed record PackageClosure(
		string? PackageId,
		string? PackageVersion,
		ExternalSemanticUnitKind Kind,
		string FilePath,
		string? ArtifactFingerprint,
		string? SerializedApi,
		string SourceDigest,
		string Contracts);

	/// <summary>
	/// The captured path and content digest of one base source file.
	/// </summary>
	internal sealed record BaseSourceFileClosure(string FilePath, string ContentDigest);

	/// <summary>
	/// Typed immutable workspace closure; nested arrays compare by full content.
	/// </summary>
	internal sealed record WorkspaceModuleClosure(
		ImmutableArray<DocumentClosure> Documents,
		ImmutableArray<PackageClosure> Packages,
		ImmutableArray<BaseSourceFileClosure> BaseSourceFiles) : IStructuralInputValue;

	/// <summary>
	/// The query input carrying the captured workspace module closure.
	/// </summary>
	internal static readonly QueryInput<WorkspaceModuleClosure> ModuleClosure = new("compilation.module-closure");

	/// <summary>
	/// Creates the package input descriptor for one external unit index.
	/// </summary>
	/// <param name="index">
	/// The index of the external unit in the workspace closure.
	/// </param>
	/// <returns>
	/// The query input descriptor for that package index.
	/// </returns>
	internal static QueryInput<BodyEnvironmentInputs.PackageInput> Package(int index)
	{
		return BodyEnvironmentInputs.Package(index);
	}

	/// <summary>
	/// The query input carrying the captured host target profile.
	/// </summary>
	internal static readonly QueryInput<TargetInput> Target = new("compilation.target");

	/// <summary>
	/// Creates the query input descriptor for one document identity.
	/// </summary>
	/// <param name="id">
	/// The document identity whose input descriptor is requested.
	/// </param>
	/// <returns>
	/// The query input descriptor for <paramref name="id"/>.
	/// </returns>
	internal static QueryInput<DocumentInput> Document(DocumentId id)
	{
		return new QueryInput<DocumentInput>($"compilation.document:{id.WorkspaceSession:N}:{id.Value}");
	}

	/// <summary>
	/// Captures the current source universe without inheriting documents removed from it.
	/// The host target is selected at the adapter boundary, not during semantic evaluation.
	/// </summary>
	internal static QueryInputs Capture(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents, IReadOnlyList<ExternalSemanticUnit> externalUnits, IReadOnlyList<string> baseSourceFiles, QueryInputs? previous, TargetInput? target = null)
	{
		// An ordinary document edit preserves the selected compilation target.
		// Only a newly created session without an explicit selection uses the host.
		var effectiveTarget = target ?? (previous is not null
			? (TargetInput)previous.Read(Target).Value!
			: HostTarget());
		var targetContext = TargetContext.Create(effectiveTarget.Triple, effectiveTarget.PointerBytes);
		var sources = documents
			.Select(pair => new CompilationSourceInput(
				pair.Value.FilePath,
				pair.Value.FilePath,
				pair.Value.Text.ToString(),
				SourceOrigin.Project))
			.ToList();
		var packages = externalUnits
			.Select(CreatePackageInput)
			.ToList();
		var policy = new CompilationSessionPolicy(false, false, [.. baseSourceFiles], []);

		return CompilationSession.CaptureWorkspaceRevision(
			targetContext,
			sources,
			packages,
			policy,
			previous,
			AttachInputs);

		// <summary>
		// Attaches captured document, package, and closure inputs to one workspace revision so the
		// revision callback stays separate from the adapter's workspace capture flow.
		// </summary>
		QueryInputs AttachInputs(QueryInputs captured, QueryInputs? prior)
		{
			var inputs = captured.Capture(Target, effectiveTarget, prior);

			foreach (var (id, document) in documents)
			{
				inputs = inputs.Capture(Document(id), new DocumentInput(document.FilePath, document.Text.ToString()), prior);
			}

			var documentClosures = documents
				.Select(pair => new DocumentClosure(
					pair.Key.Value,
					pair.Value.FilePath,
					CompilationInputDomain.ContentDigest(pair.Value.Text.ToString())))
				.ToImmutableArray();
			var packageClosures = externalUnits
				.Select(CreatePackageClosure)
				.ToImmutableArray();
			var baseSourceClosures = baseSourceFiles
				.Select(path => new BaseSourceFileClosure(path, FileContentDigest(path)))
				.ToImmutableArray();
			var closure = new WorkspaceModuleClosure(documentClosures, packageClosures, baseSourceClosures);
			inputs = inputs.Capture(ModuleClosure, closure, prior);
			inputs = inputs.Capture(BodyEnvironmentInputs.PackageCount, externalUnits.Count, prior);

			for (var index = 0; index < externalUnits.Count; index++)
			{
				var unit = externalUnits[index];
				var contracts = SerializeContracts(unit);
				// Never claim equality for a synthetic declaration without its exact producer data.
				var unverified = HasUnverifiedSyntheticPackage(unit)
					? new object()
					: null;
				var value = new BodyEnvironmentInputs.PackageInput(
					unit.Unit.Context.FilePath,
					unit.Kind == ExternalSemanticUnitKind.ExternalPackageApi,
					unit.PackageId,
					unit.PackageVersion,
					unit.ArtifactFingerprint,
					unit.Unit.Context.Source,
					unit.SerializedApi,
					contracts,
					unverified);
				inputs = inputs.Capture(Package(index), value, prior);
			}

			return inputs;
		}
	}

	/// <summary>
	/// Projects one external semantic unit into the package input shape used for workspace capture.
	/// </summary>
	/// <param name="unit">
	/// The external unit to project.
	/// </param>
	/// <returns>
	/// The package input describing <paramref name="unit"/>.
	/// </returns>
	private static CompilationPackageInput CreatePackageInput(ExternalSemanticUnit unit)
	{
		var contracts = SerializeContracts(unit);
		var packageId = unit.PackageId ?? $"external:{unit.Unit.Context.FilePath}:{unit.Kind}";

		return new CompilationPackageInput(
			unit.Kind.ToString(),
			packageId,
			unit.PackageVersion ?? "0.0.0",
			unit.ArtifactFingerprint,
			unit.Unit.Context.FilePath,
			unit.Unit.Context.Source,
			contracts)
		{
			IsTemplate = unit.Kind == ExternalSemanticUnitKind.PackageTemplate,
			Api = unit.SerializedApi,
			TemplateClosure = unit.Kind == ExternalSemanticUnitKind.PackageTemplate ? unit.ArtifactFingerprint : null,
			ImplementationRevision = unit.ArtifactFingerprint
		};
	}

	/// <summary>
	/// Projects one external semantic unit into its immutable workspace closure record.
	/// </summary>
	/// <param name="unit">
	/// The external unit to project.
	/// </param>
	/// <returns>
	/// The package closure identifying <paramref name="unit"/> and its contracts.
	/// </returns>
	private static PackageClosure CreatePackageClosure(ExternalSemanticUnit unit)
	{
		return new PackageClosure(
			unit.PackageId,
			unit.PackageVersion,
			unit.Kind,
			unit.Unit.Context.FilePath,
			unit.ArtifactFingerprint,
			unit.SerializedApi,
			CompilationInputDomain.ContentDigest(unit.Unit.Context.Source),
			SerializeContracts(unit));
	}

	/// <summary>
	/// Checks whether a synthetic external package API lacks all producer data needed to prove
	/// equality across captures.
	/// </summary>
	/// <param name="unit">
	/// The external unit to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the unit is an unverifiable external package API; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool HasUnverifiedSyntheticPackage(ExternalSemanticUnit unit)
	{
		if (unit.Kind != ExternalSemanticUnitKind.ExternalPackageApi)
			return false;

		if (unit.SerializedApi is not null)
			return false;

		return string.IsNullOrEmpty(unit.Unit.Context.Source);
	}

	/// <summary>
	/// Serializes the imported layout and callable contracts of an external unit in deterministic
	/// ordinal order.
	/// </summary>
	/// <param name="unit">
	/// The external unit whose contracts are serialized.
	/// </param>
	/// <returns>
	/// The serialized contract representation.
	/// </returns>
	private static string SerializeContracts(ExternalSemanticUnit unit)
	{
		return CompilationInputDomain.SerializeContracts(
			unit.GetImportedDefaultabilityCertificates()
				?.OrderBy(certificate => certificate.Key, StringComparer.Ordinal)
				.ToArray(),
			unit.StructLayouts
				?.OrderBy(layout => layout.Key, StringComparer.Ordinal)
				.ToArray(),
			unit.UnionLayouts
				?.OrderBy(layout => layout.Key, StringComparer.Ordinal)
				.ToArray(),
			unit.CallableDefaults
				?.OrderBy(defaulted => defaulted.Key, StringComparer.Ordinal)
				.ToArray(),
			unit.AbiContracts
				?.OrderBy(contract => contract.Key, StringComparer.Ordinal)
				.ToArray(),
			unit.SpecializationEvidenceKeys
				?.OrderBy(evidence => evidence.Key, StringComparer.Ordinal)
				.ToArray());
	}

	/// <summary>
	/// Computes the content digest of a source file, classifying missing and unreadable files with
	/// stable sentinel values.
	/// </summary>
	/// <param name="path">
	/// The source file path to digest.
	/// </param>
	/// <returns>
	/// The content digest, or a stable missing or unreadable marker.
	/// </returns>
	private static string FileContentDigest(string path)
	{
		try
		{
			return File.Exists(path) ? CompilationInputDomain.ContentDigest(File.ReadAllText(path)) : "missing";
		}
		catch (IOException)
		{
			return "unreadable";
		}
		catch (UnauthorizedAccessException)
		{
			return "unreadable";
		}
	}

	/// <summary>
	/// Resolves the current host target profile and converts it into the captured target input.
	/// </summary>
	/// <returns>
	/// The target input for the running host.
	/// </returns>
	private static TargetInput HostTarget()
	{
		var target = CompilationTargetProfile.ResolveHost();

		return new TargetInput(target.Triple, target.PointerBytes);
	}

	/// <summary>
	/// Reads one captured package input from the supplied query inputs.
	/// </summary>
	/// <param name="inputs">
	/// The query inputs that contain the captured package entry.
	/// </param>
	/// <param name="index">
	/// The index of the external unit to read.
	/// </param>
	/// <returns>
	/// The captured package input for <paramref name="index"/>.
	/// </returns>
	internal static BodyEnvironmentInputs.PackageInput ReadPackage(QueryInputs inputs, int index)
	{
		return (BodyEnvironmentInputs.PackageInput)inputs.Read(Package(index)).Value!;
	}

	/// <summary>
	/// Reads one captured document input from the supplied query inputs.
	/// </summary>
	/// <param name="inputs">
	/// The query inputs that contain the captured document entry.
	/// </param>
	/// <param name="id">
	/// The document identity to read.
	/// </param>
	/// <returns>
	/// The captured document input for <paramref name="id"/>.
	/// </returns>
	internal static DocumentInput ReadDocument(QueryInputs inputs, DocumentId id)
	{
		return (DocumentInput)inputs.Read(Document(id)).Value!;
	}

	/// <summary>
	/// Reads the captured target input and recreates its analysis target context.
	/// </summary>
	/// <param name="inputs">
	/// The query inputs that contain the captured target entry.
	/// </param>
	/// <returns>
	/// The target context for the captured host target.
	/// </returns>
	internal static TargetContext ReadTarget(QueryInputs inputs)
	{
		var target = (TargetInput)inputs.Read(Target).Value!;

		return TargetContext.Create(target.Triple, target.PointerBytes);
	}
}
