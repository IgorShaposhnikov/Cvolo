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
	internal sealed record DocumentInput(string FilePath, string Content);
	internal sealed record TargetInput(string Triple, int PointerBytes);
	internal sealed record DocumentClosure(int DocumentId, string FilePath, string ContentDigest);
	internal sealed record PackageClosure(string? PackageId, string? PackageVersion, ExternalSemanticUnitKind Kind,
		string FilePath, string? ArtifactFingerprint, string? SerializedApi, string SourceDigest, string Contracts);
	internal sealed record BaseSourceFileClosure(string FilePath, string ContentDigest);

	/// <summary>Typed immutable workspace closure; nested arrays compare by full content.</summary>
	internal sealed record WorkspaceModuleClosure(ImmutableArray<DocumentClosure> Documents,
		ImmutableArray<PackageClosure> Packages, ImmutableArray<BaseSourceFileClosure> BaseSourceFiles) : IStructuralInputValue;

	internal static readonly QueryInput<WorkspaceModuleClosure> ModuleClosure = new("compilation.module-closure");

	internal static QueryInput<BodyEnvironmentInputs.PackageInput> Package(int index)
	{
		return BodyEnvironmentInputs.Package(index);
	}

	internal static readonly QueryInput<TargetInput> Target = new("compilation.target");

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
		var sources = documents.Select(pair => new CompilationSourceInput(pair.Value.FilePath, pair.Value.FilePath,
			pair.Value.Text.ToString(), SourceOrigin.Project)).ToList();
		var packages = externalUnits.Select(unit =>
		{
			var contracts = SerializeContracts(unit);
			var packageId = unit.PackageId ?? $"external:{unit.Unit.Context.FilePath}:{unit.Kind}";
			return new CompilationPackageInput(unit.Kind.ToString(), packageId, unit.PackageVersion ?? "0.0.0",
				unit.ArtifactFingerprint, unit.Unit.Context.FilePath, unit.Unit.Context.Source, contracts)
			{
				IsTemplate = unit.Kind == ExternalSemanticUnitKind.PackageTemplate,
				Api = unit.SerializedApi,
				TemplateClosure = unit.Kind == ExternalSemanticUnitKind.PackageTemplate ? unit.ArtifactFingerprint : null,
				ImplementationRevision = unit.ArtifactFingerprint
			};
		}).ToList();
		var policy = new CompilationSessionPolicy(false, false, [.. baseSourceFiles], []);
		return CompilationSession.CaptureWorkspaceRevision(targetContext, sources, packages, policy, previous, (captured, prior) =>
		{
			var inputs = captured.Capture(Target, effectiveTarget, prior);
			foreach (var (id, document) in documents)
			{
				inputs = inputs.Capture(Document(id), new DocumentInput(document.FilePath, document.Text.ToString()), prior);
			}

			var closure = new WorkspaceModuleClosure(
				documents.Select(pair => new DocumentClosure(pair.Key.Value, pair.Value.FilePath,
					CompilationInputDomain.ContentDigest(pair.Value.Text.ToString()))).ToImmutableArray(),
				externalUnits.Select(unit => new PackageClosure(unit.PackageId, unit.PackageVersion, unit.Kind,
					unit.Unit.Context.FilePath, unit.ArtifactFingerprint, unit.SerializedApi,
					CompilationInputDomain.ContentDigest(unit.Unit.Context.Source), SerializeContracts(unit))).ToImmutableArray(),
				baseSourceFiles.Select(path => new BaseSourceFileClosure(path, FileContentDigest(path))).ToImmutableArray());
			inputs = inputs.Capture(ModuleClosure, closure, prior);
			inputs = inputs.Capture(BodyEnvironmentInputs.PackageCount, externalUnits.Count, prior);
			for (var index = 0; index < externalUnits.Count; index++)
			{
				var unit = externalUnits[index];
				var contracts = SerializeContracts(unit);
				// Never claim equality for a synthetic declaration without its exact producer data.
				var unverified = unit.Kind == ExternalSemanticUnitKind.ExternalPackageApi && unit.SerializedApi is null && string.IsNullOrEmpty(unit.Unit.Context.Source)
					? new object()
					: null;
				var value = new BodyEnvironmentInputs.PackageInput(unit.Unit.Context.FilePath, unit.Kind == ExternalSemanticUnitKind.ExternalPackageApi, unit.PackageId, unit.PackageVersion, unit.ArtifactFingerprint, unit.Unit.Context.Source, unit.SerializedApi, contracts, unverified);
				inputs = inputs.Capture(Package(index), value, prior);
			}

			return inputs;
		});
	}

	private static string SerializeContracts(ExternalSemanticUnit unit)
	{
		return CompilationInputDomain.SerializeContracts(
			unit.GetImportedDefaultabilityCertificates()?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.StructLayouts?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.UnionLayouts?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.CallableDefaults?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.AbiContracts?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.SpecializationEvidenceKeys?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
	}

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

	private static TargetInput HostTarget()
	{
		var target = CompilationTargetProfile.ResolveHost();
		return new TargetInput(target.Triple, target.PointerBytes);
	}

	internal static BodyEnvironmentInputs.PackageInput ReadPackage(QueryInputs inputs, int index)
	{
		return (BodyEnvironmentInputs.PackageInput)inputs.Read(Package(index)).Value!;
	}

	internal static DocumentInput ReadDocument(QueryInputs inputs, DocumentId id)
	{
		return (DocumentInput)inputs.Read(Document(id)).Value!;
	}

	internal static TargetContext ReadTarget(QueryInputs inputs)
	{
		var target = (TargetInput)inputs.Read(Target).Value!;
		return TargetContext.Create(target.Triple, target.PointerBytes);
	}
}
