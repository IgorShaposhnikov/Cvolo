using System.Text.Json;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;
using Cvolo.Packaging;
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

	internal static readonly QueryInput<string> ModuleClosure = new("compilation.module-closure");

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
		target ??= previous is not null ? (TargetInput)previous.Read(Target).Value! : new TargetInput(TargetTriple.HostTriple(), IntPtr.Size);
		var targetContext = TargetContext.Create(target.Triple, target.PointerBytes);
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
		return CompilationInputDomain.Capture(targetContext, sources, packages, policy, previous, (captured, prior) =>
		{
			var inputs = captured.Capture(Target, target, prior);
			foreach (var (id, document) in documents)
			{
				inputs = inputs.Capture(Document(id), new DocumentInput(document.FilePath, document.Text.ToString()), prior);
			}

			var closure = JsonSerializer.Serialize(new
			{
				Documents = documents.Select(pair => new
				{
					pair.Key.Value,
					pair.Value.FilePath,
					ContentHash = CompilationInputDomain.ContentDigest(pair.Value.Text.ToString())
				}).ToArray(),
				Packages = externalUnits.Select(unit => new
				{
					unit.PackageId,
					unit.PackageVersion,
					unit.Kind,
					unit.Unit.Context.FilePath,
					unit.ArtifactFingerprint,
					unit.SerializedApi,
					SourceHash = CompilationInputDomain.ContentDigest(unit.Unit.Context.Source),
					Contracts = SerializeContracts(unit)
				}).ToArray(),
				BaseSourceFiles = baseSourceFiles.Select(path => new
				{
					Path = path,
					ContentHash = FileContentDigest(path)
				}).ToArray()
			});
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
			unit.DefaultabilityCertificates?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.StructLayouts?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.UnionLayouts?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.CallableDefaults?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			unit.AbiContracts?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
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
