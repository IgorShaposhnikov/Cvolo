using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Packaging;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Implements the <c>CaptureUniverseV1</c> / <c>BuildSnapshotFromCaptureV1</c> producer/consumer
/// contract: <see cref="Capture"/> discovers the full transitive semantic universe through an
/// <see cref="ICompilerInputReader"/> and records every byte it consumed; <see cref="Build"/>
/// reconstructs a generation-owned snapshot from that capture with no further input reads, parsing
/// every document and external unit fresh so no live AST object is shared across generations.
/// </summary>
internal static class ToolingCaptureService
{
	private const string HostTarget = "host";

	public static CaptureResult Capture(CvoloWorkspace workspace, ToolingCaptureRequest request, ICompilerInputReader reader, CancellationToken cancellation = default)
	{
		ArgumentNullException.ThrowIfNull(request);
		ArgumentNullException.ThrowIfNull(reader);
		cancellation.ThrowIfCancellationRequested();

		if (!IsSupportedTarget(request.RequestedTarget))
			return new CaptureResult.Unavailable(CaptureUnavailableReason.UnsupportedTarget, [request.RequestedTarget!]);

		try
		{
			var projectPath = Path.GetFullPath(request.ProjectPath);

			var (documents, externalUnits, packageSources, baseSourceFiles) = CompilerProjectAdapter.DiscoverDocuments(
				projectPath,
				workspace.AllocateDocumentId,
				request.LibraryPaths,
				packageCache: null,
				sourceOverrides: request.SourceOverrides,
				existingDocumentIds: null,
				allowRestore: request.AllowRestore,
				readText: reader.ReadAllText);

			var baseSet = new HashSet<string>(baseSourceFiles, PathComparer);
			var sources = documents.Values
				.Select(d => new CapturedSource(
					d.FilePath,
					d.Text.ToString(),
					MapOrigin(baseSet.Contains(d.FilePath) ? SourceOrigin.BaseSdk : SourceOrigin.Project)))
				.ToArray();

			var capturedExternal = externalUnits
				.Select(u => new CapturedExternalUnit(
					u.Unit.Context.FilePath,
					string.IsNullOrWhiteSpace(u.Unit.Context.Source)
						? CvoloSourcePrinter.Print(u.Unit)
						: u.Unit.Context.Source,
					u.Kind == ExternalSemanticUnitKind.ExternalPackageApi
						? CapturedExternalUnitKind.ExternalPackageApi
						: CapturedExternalUnitKind.PackageTemplate,
					u.PackageId,
					u.PackageVersion,
					u.DefaultabilityCertificates is { Count: > 0 } certificates
						? certificates.ToDictionary(
							pair => pair.Key,
							pair => new CapturedDefaultabilityCertificate(pair.Value.State, pair.Value.Reason, pair.Value.Fingerprint),
							StringComparer.Ordinal)
						: null,
					u.StructLayouts is { Count: > 0 } layouts
						? layouts.ToDictionary(pair => pair.Key, pair => CaptureLayout(pair.Value), StringComparer.Ordinal)
						: null,
					u.CallableDefaults is { Count: > 0 } callableDefaults
						? callableDefaults.ToDictionary(
							pair => pair.Key,
							pair => CaptureCallableDefault(u.Unit.Context.FilePath, pair.Key, pair.Value),
							StringComparer.Ordinal)
						: null,
					u.SpecializationEvidenceKeys is { Count: > 0 } evidenceKeys
						? evidenceKeys.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
						: null,
					u.SpecializationEvidenceSchemaVersion,
					CaptureGenericMetadata(u.Unit)))
				.ToArray();

			var capturedPackageSources = packageSources
				.Select(p => new CapturedPackageSource(p.PackageId, p.Version, p.RelativePath, p.FilePath, p.Source))
				.ToArray();

			var projectAndLockFiles = ReadProjectAndLockFiles(projectPath, reader);

			var digest = ComputeDigest(projectPath, sources, projectAndLockFiles, capturedExternal, capturedPackageSources);

			var capture = new FrozenUniverseCapture(
				FrozenUniverseCapture.CurrentSchemaVersion,
				projectPath,
				HostTarget,
				sources,
				projectAndLockFiles,
				capturedExternal,
				capturedPackageSources,
				baseSourceFiles,
				digest);

			return new CaptureResult.Captured(capture);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (IOException ex)
		{
			return new CaptureResult.Failed(CaptureFailureReason.ReadFailed, ex.Message);
		}
		catch (UnauthorizedAccessException ex)
		{
			return new CaptureResult.Failed(CaptureFailureReason.ReadFailed, ex.Message);
		}
		catch (Exception ex)
		{
			return new CaptureResult.Failed(CaptureFailureReason.DiscoveryFailed, ex.Message);
		}
	}

	public static BuildResult Build(CvoloWorkspace workspace, FrozenUniverseCapture capture, CvoloProject? priorProject, CancellationToken cancellation = default)
	{
		ArgumentNullException.ThrowIfNull(capture);
		cancellation.ThrowIfCancellationRequested();

		if (capture.SchemaVersion != FrozenUniverseCapture.CurrentSchemaVersion)
			return new BuildResult.Unavailable($"Unsupported capture schema version {capture.SchemaVersion}.");

		var projectId = priorProject?.Id ?? workspace.AllocateProjectId();

		var priorIds = new Dictionary<string, DocumentId>(PathComparer);
		if (priorProject is not null)
		{
			foreach (var document in priorProject.InitialSnapshot.Documents.Values)
				priorIds[document.FilePath] = document.Id;
		}

		var documents = new Dictionary<DocumentId, DocumentSnapshot>(capture.Sources.Count);
		foreach (var source in capture.Sources)
		{
			cancellation.ThrowIfCancellationRequested();
			var docId = priorIds.TryGetValue(source.Path, out var existing)
				? existing
				: workspace.AllocateDocumentId();
			documents[docId] = new DocumentSnapshot(docId, source.Path, SourceText.From(source.Text), null);
		}

		var externalUnits = new List<ExternalSemanticUnit>(capture.ExternalUnits.Count);
		foreach (var external in capture.ExternalUnits)
		{
			cancellation.ThrowIfCancellationRequested();
			if (!ValidateSpecializationEvidence(external, out var evidenceError))
				return new BuildResult.Failed(evidenceError!, capture.CaptureDigest);

			if (!ValidateGenericMetadataSchema(external, out var genericSchemaError))
				return new BuildResult.Failed(genericSchemaError!, capture.CaptureDigest);

			var context = new CompilationContext(external.SourceText, external.FilePath);
			var unit = new AntlrSyntaxParser().Parse(context);
			if (unit is null)
				return new BuildResult.Failed($"Captured external unit '{external.FilePath}' could not be parsed.", capture.CaptureDigest);

			if (!ValidateGenericMetadata(external, unit, out var genericError))
				return new BuildResult.Failed(genericError!, capture.CaptureDigest);

			var kind = external.Kind == CapturedExternalUnitKind.ExternalPackageApi
				? ExternalSemanticUnitKind.ExternalPackageApi
				: ExternalSemanticUnitKind.PackageTemplate;

			Dictionary<string, BoundDefaultArgument>? restoredDefaults = null;
			if (external.CallableDefaults is { Count: > 0 } callableDefaults)
			{
				try
				{
					ValidateCallableDefaultsTrailing(external.FilePath, unit, callableDefaults);
					restoredDefaults = callableDefaults.ToDictionary(
						pair => pair.Key,
						pair => RestoreCallableDefault(external.FilePath, pair.Key, pair.Value, cancellation),
						StringComparer.Ordinal);
				}
				catch (InvalidDataException ex)
				{
					return new BuildResult.Failed(ex.Message, capture.CaptureDigest);
				}
			}

			externalUnits.Add(new ExternalSemanticUnit(
				unit,
				kind,
				external.PackageId,
				external.PackageVersion,
				external.DefaultabilityCertificates is { Count: > 0 } certificates
					? certificates.ToDictionary(
						pair => pair.Key,
						pair => new PackageApiDefaultability
						{
							State = pair.Value.State,
							Reason = pair.Value.Reason,
							Fingerprint = pair.Value.Fingerprint,
						},
						StringComparer.Ordinal)
					: null,
				external.StructLayouts is { Count: > 0 } layouts
					? layouts.ToDictionary(pair => pair.Key, pair => RestoreLayout(pair.Value), StringComparer.Ordinal)
					: null,
				restoredDefaults,
				SpecializationEvidenceKeys: external.SpecializationEvidenceKeys is { Count: > 0 } evidenceKeys
					? evidenceKeys.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
					: null,
				SpecializationEvidenceSchemaVersion: external.SpecializationEvidenceSchemaVersion));
		}

		var packageSources = capture.PackageSources
			.Select(p => new PackageSourceDocument(p.PackageId, p.Version, p.RelativePath, p.FilePath, p.Source))
			.ToArray();

		// Generation-owned parse: fresh AST objects, no process-wide cache, no disk access.
		var preparsed = ParserAdapter.ParseFresh(documents, workspace.Observer);

		var snapshot = ProjectSnapshot.CreateOwned(
			projectId,
			documents,
			externalUnits,
			packageSources,
			capture.BaseSourceFiles,
			preparsed,
			workspace.Observer,
			previous: priorProject?.InitialSnapshot);

		var project = new CvoloProject(workspace, projectId, capture.ProjectPath, snapshot);

		return new BuildResult.Ready(project, snapshot, capture.CaptureDigest, capture.CaptureDigest);
	}

	/// <summary>
	/// Fails closed when captured specialization evidence uses an unsupported schema or malformed
	/// external key. Tooling never reinterprets stale proof layouts as current identities.
	/// </summary>
	private static bool ValidateSpecializationEvidence(CapturedExternalUnit external, out string? error)
	{
		error = null;
		if (external.SpecializationEvidenceSchemaVersion != 1)
		{
			error = $"Captured external unit '{external.FilePath}' uses unsupported specialization evidence schema version {external.SpecializationEvidenceSchemaVersion}.";
			return false;
		}

		if (external.SpecializationEvidenceKeys is not { Count: > 0 } keys)
			return true;

		foreach (var (symbol, key) in keys)
		{
			string? keyError = null;
			var valid = !string.IsNullOrWhiteSpace(symbol) && TypeIdentity.TryValidateExternalKey(key, out keyError);
			if (!valid)
			{
				error = $"Captured external unit '{external.FilePath}' has invalid specialization evidence for '{symbol}': {keyError ?? "empty symbol key"}";
				return false;
			}
		}

		return true;
	}

	private static IReadOnlyDictionary<string, CapturedGenericMetadata>? CaptureGenericMetadata(CompilationUnitSyntax unit)
	{
		var entries = new List<CapturedGenericMetadata>();
		var namespaceName = unit.NamespaceDeclaration?.Name ?? string.Empty;
		var members = unit.NamespaceDeclaration?.Members ?? unit.Members;

		void Add(string kind, string name, string signature, IReadOnlyList<string> parameters,
			IReadOnlyDictionary<string, List<string>> constraints, IReadOnlyDictionary<string, string> defaults)
		{
			if (parameters.Count == 0)
				return;

			var declarations = entries.Where(entry => string.Equals(entry.Kind, kind, StringComparison.Ordinal)
				&& string.Equals(entry.Namespace, namespaceName, StringComparison.Ordinal)
				&& string.Equals(entry.Name, name, StringComparison.Ordinal)
				&& string.Equals(entry.DeclarationKey, BuildGenericDeclarationKey(kind, namespaceName, name, signature, parameters, 0), StringComparison.Ordinal)).Count();
			var key = BuildGenericDeclarationKey(kind, namespaceName, name, signature, parameters, declarations);
			entries.Add(new CapturedGenericMetadata(
				key,
				kind,
				namespaceName,
				name,
				parameters.ToArray(),
				constraints.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray(), StringComparer.Ordinal),
				defaults.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));
		}

		foreach (var member in members)
		{
			switch (member)
			{
				case FunctionDeclarationSyntax function:
					Add("function", function.Name, string.Join(",", function.Parameters.Select(parameter => parameter.Type)),
						function.GenericParameters, function.GenericParameterConstraints, function.GenericParameterDefaults);
					break;

				case StructDeclarationSyntax structure:
					Add("struct", structure.Name, string.Empty, structure.GenericParameters, structure.GenericParameterConstraints, structure.GenericParameterDefaults);
					break;

				case UnionDeclarationSyntax union:
					Add("union", union.Name, string.Empty, union.GenericParameters, union.GenericParameterConstraints, union.GenericParameterDefaults);
					break;

				case ExtensionDeclarationSyntax extension:
					Add("extension", extension.ExtendedTypeName, string.Empty, extension.GenericParameters,
						extension.GenericParameterConstraints, extension.GenericParameterDefaults);
					foreach (var method in extension.Methods)
					{
						Add("extension-method", $"{extension.ExtendedTypeName}.{method.Name}",
							string.Join(",", method.Parameters.Select(parameter => parameter.Type)),
							method.GenericParameters, method.GenericParameterConstraints, method.GenericParameterDefaults);
					}
					break;

				case DelegateDeclarationSyntax @delegate:
					Add("delegate", @delegate.Name, string.Empty, @delegate.GenericParameters,
						new Dictionary<string, List<string>>(), new Dictionary<string, string>());
					break;

				case InterfaceDeclarationSyntax @interface:
					Add("interface", @interface.Name, string.Empty, @interface.GenericParameters,
						new Dictionary<string, List<string>>(), new Dictionary<string, string>());
					break;

				case ProtocolDeclarationSyntax protocol:
					Add("protocol", protocol.Name, string.Empty, protocol.GenericParameters,
						new Dictionary<string, List<string>>(), new Dictionary<string, string>());
					break;

				case TypeAliasDeclarationSyntax alias:
					Add("alias", alias.Name, string.Empty, alias.GenericParameters,
						new Dictionary<string, List<string>>(), new Dictionary<string, string>());
					break;
			}
		}

		if (entries.Count == 0)
			return null;

		return entries
			.OrderBy(entry => entry.DeclarationKey, StringComparer.Ordinal)
			.ToDictionary(entry => entry.DeclarationKey, StringComparer.Ordinal);
	}

	private static string BuildGenericDeclarationKey(string kind, string namespaceName, string name, string signature,
		IReadOnlyList<string> parameters, int occurrence)
	{
		var key = $"{kind}|{namespaceName}|{name}|{string.Join(",", parameters)}|{signature}";
		return occurrence == 0 ? key : $"{key}#{occurrence}";
	}

	private static bool ValidateGenericMetadataSchema(CapturedExternalUnit external, out string? error)
	{
		error = null;
		if (external.GenericMetadataSchemaVersion != 1)
		{
			error = $"Captured external unit '{external.FilePath}' uses unsupported generic metadata schema version {external.GenericMetadataSchemaVersion}.";
			return false;
		}

		return true;
	}

	private static bool ValidateGenericMetadata(CapturedExternalUnit external, CompilationUnitSyntax unit, out string? error)
	{
		error = null;
		var actual = external.GenericMetadata ?? new Dictionary<string, CapturedGenericMetadata>();
		foreach (var metadata in actual.Values)
		{
			if (!ValidateGenericMetadataShape(metadata, out var shapeError))
			{
				error = $"Captured external unit '{external.FilePath}' has invalid generic metadata for '{metadata?.DeclarationKey ?? "<null>"}': {shapeError}";
				return false;
			}
		}

		var expected = CaptureGenericMetadata(unit) ?? new Dictionary<string, CapturedGenericMetadata>();
		if (expected.Count == 0 && actual.Count == 0)
			return true;

		if (expected.Count > 0 && actual.Count == 0)
		{
			var first = expected.Keys.OrderBy(key => key, StringComparer.Ordinal).First();
			error = $"Captured external unit '{external.FilePath}' is missing generic metadata for declaration '{first}'.";
			return false;
		}

		if (expected.Count == 0)
		{
			var first = actual.Keys.OrderBy(key => key, StringComparer.Ordinal).First();
			error = $"Captured external unit '{external.FilePath}' has generic metadata for unknown declaration '{first}'.";
			return false;
		}

		foreach (var key in expected.Keys.Union(actual.Keys).OrderBy(key => key, StringComparer.Ordinal))
		{
			if (!expected.TryGetValue(key, out var wanted))
			{
				error = $"Captured external unit '{external.FilePath}' has generic metadata for unknown declaration '{key}'.";
				return false;
			}

			if (!actual.TryGetValue(key, out var captured))
			{
				error = $"Captured external unit '{external.FilePath}' is missing generic metadata for declaration '{key}'.";
				return false;
			}

			if (!GenericMetadataEquals(wanted, captured))
			{
				error = $"Captured external unit '{external.FilePath}' has generic metadata that does not match declaration '{key}'.";
				return false;
			}
		}

		return true;
	}

	private static bool ValidateGenericMetadataShape(CapturedGenericMetadata? metadata, out string? error)
	{
		error = null;
		if (metadata is null)
		{
			error = "metadata entry is null";
			return false;
		}

		if (string.IsNullOrWhiteSpace(metadata.DeclarationKey)
			|| string.IsNullOrWhiteSpace(metadata.Kind)
			|| string.IsNullOrWhiteSpace(metadata.Name))
		{
			error = "declaration key, kind, and name must be non-empty";
			return false;
		}

		var parameters = metadata.GenericParameters;
		if (parameters is null || parameters.Count == 0)
		{
			error = "generic parameters must be a non-empty list";
			return false;
		}

		var distinct = new HashSet<string>(StringComparer.Ordinal);
		foreach (var parameter in parameters)
		{
			if (string.IsNullOrWhiteSpace(parameter))
			{
				error = "generic parameter names must be non-empty";
				return false;
			}

			if (!distinct.Add(parameter))
			{
				error = $"duplicate generic parameter '{parameter}'";
				return false;
			}
		}

		if (metadata.Constraints is null)
		{
			error = "constraints must be a dictionary";
			return false;
		}

		foreach (var (parameter, bounds) in metadata.Constraints)
		{
			if (!distinct.Contains(parameter))
			{
				error = $"constraint references unknown generic parameter '{parameter}'";
				return false;
			}

			if (bounds is null || bounds.Count == 0 || bounds.Any(string.IsNullOrWhiteSpace))
			{
				error = $"constraint for '{parameter}' must list non-empty bounds";
				return false;
			}
		}

		if (metadata.Defaults is null)
		{
			error = "defaults must be a dictionary";
			return false;
		}

		foreach (var (parameter, value) in metadata.Defaults)
		{
			if (!distinct.Contains(parameter))
			{
				error = $"default references unknown generic parameter '{parameter}'";
				return false;
			}

			if (string.IsNullOrWhiteSpace(value))
			{
				error = $"default for '{parameter}' must be non-empty";
				return false;
			}
		}

		return true;
	}

	private static bool GenericMetadataEquals(CapturedGenericMetadata expected, CapturedGenericMetadata actual)
	{
		if (!string.Equals(expected.Kind, actual.Kind, StringComparison.Ordinal)
			|| !string.Equals(expected.Namespace, actual.Namespace, StringComparison.Ordinal)
			|| !string.Equals(expected.Name, actual.Name, StringComparison.Ordinal)
			|| !expected.GenericParameters.SequenceEqual(actual.GenericParameters, StringComparer.Ordinal))
		{
			return false;
		}

		if (!DictionaryOfListsEquals(expected.Constraints, actual.Constraints)
			|| !DictionaryEquals(expected.Defaults, actual.Defaults))
		{
			return false;
		}

		return true;
	}

	private static bool DictionaryOfListsEquals(
		IReadOnlyDictionary<string, IReadOnlyList<string>> expected,
		IReadOnlyDictionary<string, IReadOnlyList<string>> actual)
	{
		if (expected.Count != actual.Count)
			return false;

		foreach (var (key, values) in expected)
		{
			if (!actual.TryGetValue(key, out var other) || !values.SequenceEqual(other, StringComparer.Ordinal))
				return false;
		}

		return true;
	}

	private static bool DictionaryEquals(
		IReadOnlyDictionary<string, string> expected,
		IReadOnlyDictionary<string, string> actual)
	{
		if (expected.Count != actual.Count)
			return false;

		foreach (var (key, value) in expected)
		{
			if (!actual.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	private static CapturedStructLayout CaptureLayout(StructLayoutPlan plan) => new(
		plan.TypeName,
		plan.TargetDisplay,
		plan.PointerBytes,
		plan.Policy.ToString(),
		plan.Size,
		plan.Alignment,
		plan.PayloadSize,
		plan.Fingerprint,
		plan.CanonicalIdentity,
		plan.Fields
			.Select(field => new CapturedStructLayoutField(
				field.Name,
				field.TypeDisplay,
				field.DeclarationIndex,
				field.PhysicalIndex,
				field.Offset,
				field.Size,
				field.Alignment))
			.ToArray(),
		plan.Padding
			.Select(region => new CapturedStructLayoutPadding(region.Offset, region.Size, region.Kind.ToString()))
			.ToArray());

	private static StructLayoutPlan RestoreLayout(CapturedStructLayout layout)
	{
		if (!Enum.TryParse<StructLayoutPolicy>(layout.Policy, ignoreCase: false, out var policy) || !Enum.IsDefined(policy))
			throw new InvalidDataException($"Captured layout for '{layout.Name}' has an unknown policy '{layout.Policy}'.");

		var fields = layout.Fields
			.Select(field => new StructLayoutField(
				field.Name,
				field.Type,
				field.DeclarationIndex,
				field.PhysicalIndex,
				field.Offset,
				field.Size,
				field.Alignment))
			.ToArray();
		var padding = layout.Padding
			.Select(region =>
			{
				if (!Enum.TryParse<TypeLayoutPaddingKind>(region.Kind, ignoreCase: false, out var kind) || !Enum.IsDefined(kind))
					throw new InvalidDataException($"Captured layout for '{layout.Name}' has an unknown padding kind '{region.Kind}'.");
				return new TypeLayoutPaddingInfo(region.Offset, region.Size, kind);
			})
			.ToArray();

		var restored = new StructLayoutPlan(
			layout.Name,
			layout.Target,
			layout.PointerBytes,
			policy,
			fields,
			layout.Size,
			layout.Alignment,
			layout.PayloadSize,
			padding,
			layout.Fingerprint,
			layout.CanonicalIdentity);
		restored.ValidateSelf();
		return restored;
	}

	private static CapturedCallableDefault CaptureCallableDefault(string filePath, string key, BoundDefaultArgument value)
	{
		var captured = new CapturedCallableDefault(
			value.Kind.ToString(),
			value.TypeName,
			value.Value,
			value.EnumTypeName,
			value.FloatingBits,
			value.EnumIdentity,
			value.EnumBits);
		RestoreCallableDefault(filePath, key, captured);
		return captured;
	}

	private static BoundDefaultArgument RestoreCallableDefault(string filePath, string key, CapturedCallableDefault value, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
		var validKind = Enum.TryParse<BoundDefaultArgumentKind>(value.Kind, ignoreCase: false, out var kind)
			&& Enum.IsDefined(kind);
		if (!validKind)
		{
			throw new InvalidDataException($"Captured callable default '{key}' in '{filePath}' has an unknown kind '{value.Kind}'.");
		}

		var restored = new BoundDefaultArgument(kind, value.TypeName, value.Value, value.EnumTypeName)
		{
			FloatingBits = value.FloatingBits,
			EnumIdentity = value.EnumIdentity,
			EnumBits = value.EnumBits,
		};

		if (!restored.HasValidPayload())
		{
			throw new InvalidDataException($"Captured callable default '{key}' in '{filePath}' has an invalid canonical payload.");
		}

		return restored;
	}

	private static void ValidateCallableDefaultsTrailing(
		string filePath,
		CompilationUnitSyntax unit,
		IReadOnlyDictionary<string, CapturedCallableDefault> defaults)
	{
		if (defaults.Count == 0)
			return;

		var ns = unit.NamespaceDeclaration;
		var members = ns is null ? unit.Members : ns.Members;
		var parameterCounts = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var function in members.OfType<FunctionDeclarationSyntax>())
		{
			var parameterTypes = function.Parameters.Select(parameter => parameter.Type).ToArray();
			var prefix = DefaultKeyPrefix(ns?.Name, function.Name, parameterTypes);
			parameterCounts[prefix] = function.Parameters.Count;
		}

		var indicesByFunction = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
		foreach (var key in defaults.Keys)
		{
			var lastSeparator = key.LastIndexOf('|');
			var index = -1;
			var hasIndex = lastSeparator >= 0
				&& int.TryParse(key[(lastSeparator + 1)..], out index);
			var prefix = hasIndex ? key[..(lastSeparator + 1)] : string.Empty;
			if (!hasIndex
				|| !parameterCounts.TryGetValue(prefix, out var parameterCount)
				|| index < 0
				|| index >= parameterCount)
			{
				throw new InvalidDataException(
					$"Captured callable default '{key}' in '{filePath}' does not match a declared parameter.");
			}

			if (!indicesByFunction.TryGetValue(prefix, out var indices))
			{
				indices = [];
				indicesByFunction[prefix] = indices;
			}

			indices.Add(index);
		}

		foreach (var (prefix, indices) in indicesByFunction)
		{
			var parameterCount = parameterCounts[prefix];
			var expected = Enumerable.Range(parameterCount - indices.Count, indices.Count);
			if (!indices.SequenceEqual(expected))
			{
				throw new InvalidDataException(
					$"Captured callable defaults in '{filePath}' are not a trailing parameter sequence.");
			}
		}
	}

	private static string DefaultKeyPrefix(string? namespaceName, string functionName, IReadOnlyList<string> parameterTypes)
	{
		return $"{namespaceName ?? string.Empty}|{functionName}|{string.Join(",", parameterTypes)}|";
	}

	private static CapturedSourceOrigin MapOrigin(SourceOrigin origin)
		=> origin switch
		{
			SourceOrigin.BaseSdk => CapturedSourceOrigin.BaseSdk,
			SourceOrigin.SystemSdk => CapturedSourceOrigin.SystemSdk,
			SourceOrigin.Package => CapturedSourceOrigin.Package,
			_ => CapturedSourceOrigin.Project,
		};

	private static bool IsSupportedTarget(string? target)
		=> string.IsNullOrWhiteSpace(target)
			|| string.Equals(target, "host", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(target, "default", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(target, "host/default", StringComparison.OrdinalIgnoreCase);

	private static IReadOnlyList<CapturedFile> ReadProjectAndLockFiles(string projectPath, ICompilerInputReader reader)
	{
		var files = new List<CapturedFile>();
		var directory = Directory.Exists(projectPath)
			? Path.GetFullPath(projectPath)
			: Path.GetDirectoryName(Path.GetFullPath(projectPath))!;

		void Capture(string path)
		{
			var full = Path.GetFullPath(path);
			if (!File.Exists(full))
				return;
			if (files.Any(f => string.Equals(f.Path, full, PathComparison)))
				return;
			files.Add(new CapturedFile(full, reader.ReadAllText(full)));
		}

		if (File.Exists(projectPath))
			Capture(projectPath);

		if (Directory.Exists(directory))
		{
			foreach (var project in Directory.GetFiles(directory, "*.cvlproj", SearchOption.TopDirectoryOnly))
			{
				Capture(project);
				Capture(Path.Combine(Path.GetDirectoryName(project)!, "cvolo.lock.json"));
			}

			Capture(Path.Combine(directory, "cvolo.lock.json"));
		}

		return files;
	}

	private static string ComputeDigest(
		string projectPath,
		IReadOnlyList<CapturedSource> sources,
		IReadOnlyList<CapturedFile> projectAndLockFiles,
		IReadOnlyList<CapturedExternalUnit> externalUnits,
		IReadOnlyList<CapturedPackageSource> packageSources)
	{
		var builder = new StringBuilder();
		builder.Append("schema=").Append(FrozenUniverseCapture.CurrentSchemaVersion).Append('\n');
		builder.Append("project=").Append(projectPath).Append('\n');

		foreach (var source in sources.OrderBy(s => s.Path, StringComparer.Ordinal))
		{
			builder.Append("src:").Append(source.Path).Append('|').Append(source.Origin).Append('|').Append(source.Text).Append('\n');
		}

		foreach (var file in projectAndLockFiles.OrderBy(f => f.Path, StringComparer.Ordinal))
		{
			builder.Append("proj:").Append(file.Path).Append('|').Append(file.Text).Append('\n');
		}

		foreach (var external in externalUnits.OrderBy(e => e.FilePath, StringComparer.Ordinal))
		{
			builder.Append("ext:").Append(external.FilePath).Append('|').Append(external.Kind).Append('|').Append(external.PackageId).Append('|').Append(external.PackageVersion).Append('|').Append(external.GenericMetadataSchemaVersion).Append('|').Append(external.SpecializationEvidenceSchemaVersion).Append('|').Append(external.SourceText).Append('\n');

			// imported defaultability certificates are part of the frozen universe — a
			// capture that drops them would silently downgrade certified defaults to Unverified. Fold
			// them into the digest so a certificate change invalidates a cached capture.
			if (external.DefaultabilityCertificates is { Count: > 0 } certificates)
			{
				foreach (var (typeName, certificate) in certificates.OrderBy(c => c.Key, StringComparer.Ordinal))
				{
					builder.Append("extcert:").Append(external.FilePath).Append('|').Append(typeName).Append('|').Append(certificate.State).Append('|').Append(certificate.Reason).Append('|').Append(certificate.Fingerprint).Append('\n');
				}
			}

			// Imported physical layouts are part of the frozen ABI. A plan change must invalidate
			// the capture or tooling could display offsets from a different layout revision.
			if (external.StructLayouts is { Count: > 0 } layouts)
			{
				foreach (var (typeName, plan) in layouts.OrderBy(p => p.Key, StringComparer.Ordinal))
				{
					builder.Append("extlayout:")
						.Append(external.FilePath)
						.Append('|')
						.Append(typeName)
						.Append('|')
						.Append(plan.Fingerprint)
						.Append('|')
						.Append(plan.CanonicalIdentity)
						.Append('|')
						.Append(plan.Target)
						.Append('|')
						.Append(plan.PointerBytes)
						.Append('\n');

				}
			}

			if (external.GenericMetadata is { Count: > 0 } genericMetadata)
			{
				foreach (var (key, metadata) in genericMetadata.OrderBy(pair => pair.Key, StringComparer.Ordinal))
				{
					builder.Append("extgeneric:")
						.Append(external.FilePath)
						.Append('|')
						.Append(key)
						.Append('|')
						.Append(metadata?.Kind)
						.Append('|')
						.Append(metadata?.Namespace)
						.Append('|')
						.Append(metadata?.Name)
						.Append('|')
						.Append(metadata?.GenericParameters is { } parameters ? string.Join(",", parameters) : string.Empty)
						.Append('|');

					if (metadata?.Constraints is { } constraints)
					{
						foreach (var (parameter, bounds) in constraints.OrderBy(pair => pair.Key, StringComparer.Ordinal))
						{
							builder.Append(parameter).Append('=').Append(bounds is null ? string.Empty : string.Join(",", bounds)).Append(';');
						}
					}

					builder.Append('|');

					if (metadata?.Defaults is { } defaults)
					{
						foreach (var (parameter, value) in defaults.OrderBy(pair => pair.Key, StringComparer.Ordinal))
						{
							builder.Append(parameter).Append('=').Append(value).Append(';');
						}
					}

					builder.Append('\n');
				}
			}

			if (external.SpecializationEvidenceKeys is { Count: > 0 } evidenceKeys)
			{
				foreach (var (symbol, externalKey) in evidenceKeys.OrderBy(pair => pair.Key, StringComparer.Ordinal))
				{
					builder.Append("extevidence:")
						.Append(external.FilePath)
						.Append('|')
						.Append(symbol)
						.Append('|')
						.Append(externalKey)
						.Append('\n');
				}
			}

			// Canonical callable defaults are part of the imported declaration surface. A change must
			// invalidate the capture so tooling cannot show stale required/optional slots.
			if (external.CallableDefaults is { Count: > 0 } callableDefaults)
			{
				foreach (var (key, defaultArgument) in callableDefaults.OrderBy(p => p.Key, StringComparer.Ordinal))
				{
					builder.Append("extdefault:")
						.Append(external.FilePath)
						.Append('|')
						.Append(key)
						.Append('|')
						.Append(defaultArgument.Kind)
						.Append('|')
						.Append(defaultArgument.TypeName)
						.Append('|')
						.Append(defaultArgument.Value)
						.Append('|')
						.Append(defaultArgument.EnumTypeName)
						.Append('|')
						.Append(defaultArgument.FloatingBits)
						.Append('|')
						.Append(defaultArgument.EnumIdentity)
						.Append('|')
						.Append(defaultArgument.EnumBits)
						.Append('\n');
				}
			}
		}

		foreach (var source in packageSources.OrderBy(p => p.PackageId, StringComparer.Ordinal).ThenBy(p => p.RelativePath, StringComparer.Ordinal))
		{
			builder.Append("pkg:").Append(source.PackageId).Append('|').Append(source.Version).Append('|').Append(source.RelativePath).Append('|').Append(source.Source).Append('\n');
		}

		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
		return Convert.ToHexString(bytes);
	}

	private static StringComparer PathComparer
		=> OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	private static StringComparison PathComparison
		=> OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
