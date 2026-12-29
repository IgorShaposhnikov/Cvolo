using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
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
	/// <summary>
	/// The canonical host target name accepted by the capture contract.
	/// </summary>
	private const string HostTarget = "host";

	/// <summary>
	/// Discovers and records the transitive semantic universe for a workspace project,
	/// freezing every consumed source, external unit, and input file into a capture result.
	/// </summary>
	/// <param name="workspace">
	/// The workspace that owns allocated document identifiers.
	/// </param>
	/// <param name="request">
	/// The capture request describing the project, target, and source overrides.
	/// </param>
	/// <param name="reader">
	/// The input reader used to read every consumed source and project file.
	/// </param>
	/// <param name="cancellation">
	/// Cancels discovery and input reads when the caller no longer needs the capture.
	/// </param>
	/// <returns>
	/// A captured universe on success, or an unavailable or failed result describing why capture could not complete.
	/// </returns>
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
				.Select(document => new CapturedSource(
					document.FilePath,
					document.Text.ToString(),
					MapOrigin(baseSet.Contains(document.FilePath) ? SourceOrigin.BaseSdk : SourceOrigin.Project)))
				.ToArray();

			var capturedExternal = externalUnits
				.Select(external => new CapturedExternalUnit(
					external.Unit.Context.FilePath,
					string.IsNullOrWhiteSpace(external.Unit.Context.Source)
						? CvoloSourcePrinter.Print(external.Unit)
						: external.Unit.Context.Source,
					external.Kind == ExternalSemanticUnitKind.ExternalPackageApi
						? CapturedExternalUnitKind.ExternalPackageApi
						: CapturedExternalUnitKind.PackageTemplate,
					external.PackageId,
					external.PackageVersion,
					external.GetImportedDefaultabilityCertificates() is { Count: > 0 } certificates
						? certificates.ToDictionary(
							pair => pair.Key,
							pair => new CapturedDefaultabilityCertificate(pair.Value.State, pair.Value.Reason, pair.Value.Fingerprint),
							StringComparer.Ordinal)
						: null,
					external.StructLayouts is { Count: > 0 } layouts
						? layouts.ToDictionary(pair => pair.Key, pair => CaptureLayout(pair.Value), StringComparer.Ordinal)
						: null,
					external.CallableDefaults is { Count: > 0 } callableDefaults
						? callableDefaults.ToDictionary(
							pair => pair.Key,
							pair => CaptureCallableDefault(external.Unit.Context.FilePath, pair.Key, pair.Value),
							StringComparer.Ordinal)
						: null,
					external.SpecializationEvidenceKeys is { Count: > 0 } evidenceKeys
						? evidenceKeys.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
						: null,
					external.SpecializationEvidenceSchemaVersion,
					CaptureGenericMetadata(external.Unit)))
				.ToArray();

			var capturedPackageSources = packageSources
				.Select(package => new CapturedPackageSource(package.PackageId, package.Version, package.RelativePath, package.FilePath, package.Source))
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

	/// <summary>
	/// Rebuilds a generation-owned project snapshot from a frozen capture without reading
	/// any external input, reparsing every captured document and external unit fresh.
	/// </summary>
	/// <param name="workspace">
	/// The workspace that owns identifiers and observers for the new generation.
	/// </param>
	/// <param name="capture">
	/// The frozen capture produced by <see cref="Capture"/>.
	/// </param>
	/// <param name="priorProject">
	/// The previous project generation whose document identities are reused when possible.
	/// </param>
	/// <param name="cancellation">
	/// Cancels validation, parsing, and rebuilding between captured items.
	/// </param>
	/// <returns>
	/// A ready build result on success, or an unavailable or failed result describing the rejection.
	/// </returns>
	public static BuildResult Build(CvoloWorkspace workspace, FrozenUniverseCapture capture, CvoloProject? priorProject, CancellationToken cancellation = default)
	{
		ArgumentNullException.ThrowIfNull(capture);
		cancellation.ThrowIfCancellationRequested();

		if (capture.SchemaVersion != FrozenUniverseCapture.CurrentSchemaVersion)
		{
			var message = $"Unsupported capture schema version {capture.SchemaVersion}.";

			return new BuildResult.Unavailable(message);
		}

		var projectId = priorProject?.Id ?? workspace.AllocateProjectId();

		var priorIds = new Dictionary<string, DocumentId>(PathComparer);

		if (priorProject is not null)
		{
			foreach (var document in priorProject.InitialSnapshot.Documents.Values)
			{
				priorIds[document.FilePath] = document.Id;
			}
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
			{
				var message = $"Captured external unit '{external.FilePath}' could not be parsed.";

				return new BuildResult.Failed(message, capture.CaptureDigest);
			}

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

			externalUnits.Add(ExternalSemanticUnit.CreateNeutral(
				unit,
				kind,
				external.PackageId,
				external.PackageVersion,
				external.DefaultabilityCertificates is { Count: > 0 } certificates
					? certificates.ToDictionary(
						pair => pair.Key,
						pair => new ImportedDefaultCertificate(pair.Value.State, pair.Value.Reason, pair.Value.Fingerprint),
						StringComparer.Ordinal)
					: null,
				external.StructLayouts is { Count: > 0 } layouts
					? layouts.ToDictionary(pair => pair.Key, pair => RestoreLayout(pair.Value), StringComparer.Ordinal)
					: null,
				restoredDefaults,
				external.SpecializationEvidenceKeys is { Count: > 0 } evidenceKeys
					? evidenceKeys.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
					: null,
				external.SpecializationEvidenceSchemaVersion));
		}

		var packageSources = capture.PackageSources
			.Select(package => new PackageSourceDocument(package.PackageId, package.Version, package.RelativePath, package.FilePath, package.Source))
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
			var message = $"Captured external unit '{external.FilePath}' uses unsupported specialization evidence schema version {external.SpecializationEvidenceSchemaVersion}.";
			error = message;

			return false;
		}

		if (external.SpecializationEvidenceKeys is not { Count: > 0 } keys)
			return true;

		foreach (var (symbol, key) in keys)
		{
			if (string.IsNullOrWhiteSpace(symbol))
			{
				var message = $"Captured external unit '{external.FilePath}' has invalid specialization evidence for '{symbol}': empty symbol key";
				error = message;

				return false;
			}

			string? keyError = null;
			if (!TypeIdentity.TryValidateExternalKey(key, out keyError))
			{
				var message = $"Captured external unit '{external.FilePath}' has invalid specialization evidence for '{symbol}': {keyError ?? "empty symbol key"}";
				error = message;

				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Collects canonical generic metadata for every generic declaration in a parsed unit,
	/// keying duplicate declarations by occurrence so captured and rebuilt units can be compared.
	/// </summary>
	/// <param name="unit">
	/// The parsed compilation unit whose top-level declarations are inspected.
	/// </param>
	/// <returns>
	/// A dictionary keyed by declaration identity, or <see langword="null"/> when the unit declares no generic metadata.
	/// </returns>
	private static IReadOnlyDictionary<string, CapturedGenericMetadata>? CaptureGenericMetadata(CompilationUnitSyntax unit)
	{
		var entries = new List<CapturedGenericMetadata>();
		var namespaceName = unit.NamespaceDeclaration?.Name ?? string.Empty;
		var members = unit.NamespaceDeclaration?.Members ?? unit.Members;

		// <summary>
		// Adds metadata for one generic declaration, assigning an occurrence suffix for duplicate identities.
		// </summary>
		void Add(
			string kind,
			string name,
			string signature,
			IReadOnlyList<string> parameters,
			IReadOnlyDictionary<string, List<string>> constraints,
			IReadOnlyDictionary<string, string> defaults)
		{
			if (parameters.Count == 0)
				return;

			var baseKey = BuildGenericDeclarationKey(kind, namespaceName, name, signature, parameters, 0);
			var declarations = entries
				.Where(entry => IsSameGenericDeclaration(entry, kind, namespaceName, name, baseKey))
				.Count();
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

		// <summary>
		// Adds metadata for an extension declaration and each of its generic methods.
		// </summary>
		void AddExtension(ExtensionDeclarationSyntax extension)
		{
			Add(
				"extension",
				extension.ExtendedTypeName,
				string.Empty,
				extension.GenericParameters,
				extension.GenericParameterConstraints,
				extension.GenericParameterDefaults);

			foreach (var method in extension.Methods)
			{
				Add(
					"extension-method",
					$"{extension.ExtendedTypeName}.{method.Name}",
					string.Join(",", method.Parameters.Select(parameter => parameter.Type)),
					method.GenericParameters,
					method.GenericParameterConstraints,
					method.GenericParameterDefaults);
			}
		}

		foreach (var member in members)
		{
			switch (member)
			{
				case FunctionDeclarationSyntax function:
					Add(
						"function",
						function.Name,
						string.Join(",", function.Parameters.Select(parameter => parameter.Type)),
						function.GenericParameters,
						function.GenericParameterConstraints,
						function.GenericParameterDefaults);

					break;

				case StructDeclarationSyntax structure:
					Add(
						"struct",
						structure.Name,
						string.Empty,
						structure.GenericParameters,
						structure.GenericParameterConstraints,
						structure.GenericParameterDefaults);

					break;

				case UnionDeclarationSyntax union:
					Add(
						"union",
						union.Name,
						string.Empty,
						union.GenericParameters,
						union.GenericParameterConstraints,
						union.GenericParameterDefaults);

					break;

				case ExtensionDeclarationSyntax extension:
					AddExtension(extension);

					break;

				case DelegateDeclarationSyntax @delegate:
					Add(
						"delegate",
						@delegate.Name,
						string.Empty,
						@delegate.GenericParameters,
						new Dictionary<string, List<string>>(),
						new Dictionary<string, string>());

					break;

				case InterfaceDeclarationSyntax @interface:
					Add(
						"interface",
						@interface.Name,
						string.Empty,
						@interface.GenericParameters,
						new Dictionary<string, List<string>>(),
						new Dictionary<string, string>());

					break;

				case ProtocolDeclarationSyntax protocol:
					Add(
						"protocol",
						protocol.Name,
						string.Empty,
						protocol.GenericParameters,
						new Dictionary<string, List<string>>(),
						new Dictionary<string, string>());

					break;

				case TypeAliasDeclarationSyntax alias:
					Add(
						"alias",
						alias.Name,
						string.Empty,
						alias.GenericParameters,
						new Dictionary<string, List<string>>(),
						new Dictionary<string, string>());

					break;
			}
		}

		if (entries.Count == 0)
			return null;

		return entries
			.OrderBy(entry => entry.DeclarationKey, StringComparer.Ordinal)
			.ToDictionary(entry => entry.DeclarationKey, StringComparer.Ordinal);
	}

	/// <summary>
	/// Checks whether an existing generic metadata entry has the same declaration identity as
	/// the current declaration, ignoring occurrence suffixes.
	/// </summary>
	/// <param name="entry">
	/// The previously captured metadata entry to compare.
	/// </param>
	/// <param name="kind">
	/// The declaration kind to match.
	/// </param>
	/// <param name="namespaceName">
	/// The namespace to match.
	/// </param>
	/// <param name="name">
	/// The declared name to match.
	/// </param>
	/// <param name="baseKey">
	/// The occurrence-free declaration key to match.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when all identity components match; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsSameGenericDeclaration(CapturedGenericMetadata entry, string kind, string namespaceName, string name, string baseKey)
	{
		if (!string.Equals(entry.Kind, kind, StringComparison.Ordinal))
			return false;

		if (!string.Equals(entry.Namespace, namespaceName, StringComparison.Ordinal))
			return false;

		if (!string.Equals(entry.Name, name, StringComparison.Ordinal))
			return false;

		return string.Equals(entry.DeclarationKey, baseKey, StringComparison.Ordinal);
	}

	/// <summary>
	/// Builds the stable declaration key used to match captured and rebuilt generic metadata,
	/// adding an occurrence suffix when the same declaration identity appears more than once.
	/// </summary>
	/// <param name="kind">
	/// The declaration kind included in the identity.
	/// </param>
	/// <param name="namespaceName">
	/// The namespace included in the identity.
	/// </param>
	/// <param name="name">
	/// The declared name included in the identity.
	/// </param>
	/// <param name="signature">
	/// The signature fragment distinguishing overloads.
	/// </param>
	/// <param name="parameters">
	/// The generic parameter names included in the identity.
	/// </param>
	/// <param name="occurrence">
	/// The zero-based occurrence index among declarations with the same base identity.
	/// </param>
	/// <returns>
	/// The occurrence-free key for the first declaration, or the suffixed key for later duplicates.
	/// </returns>
	private static string BuildGenericDeclarationKey(
		string kind,
		string namespaceName,
		string name,
		string signature,
		IReadOnlyList<string> parameters,
		int occurrence)
	{
		var key = $"{kind}|{namespaceName}|{name}|{string.Join(",", parameters)}|{signature}";

		return occurrence == 0 ? key : $"{key}#{occurrence}";
	}

	/// <summary>
	/// Validates that a captured external unit uses the supported generic metadata schema version.
	/// </summary>
	/// <param name="external">
	/// The captured external unit to validate.
	/// </param>
	/// <param name="error">
	/// The diagnostic message when validation fails; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the schema version is supported; otherwise <see langword="false"/>.
	/// </returns>
	private static bool ValidateGenericMetadataSchema(CapturedExternalUnit external, out string? error)
	{
		error = null;

		if (external.GenericMetadataSchemaVersion != 1)
		{
			var message = $"Captured external unit '{external.FilePath}' uses unsupported generic metadata schema version {external.GenericMetadataSchemaVersion}.";
			error = message;

			return false;
		}

		return true;
	}

	/// <summary>
	/// Validates captured generic metadata against the metadata freshly derived from the parsed unit,
	/// rejecting malformed entries, missing or unknown declarations, and payload differences.
	/// </summary>
	/// <param name="external">
	/// The captured external unit whose metadata is validated.
	/// </param>
	/// <param name="unit">
	/// The freshly parsed compilation unit used to derive expected metadata.
	/// </param>
	/// <param name="error">
	/// The diagnostic message when validation fails; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the captured metadata matches the parsed unit; otherwise <see langword="false"/>.
	/// </returns>
	private static bool ValidateGenericMetadata(CapturedExternalUnit external, CompilationUnitSyntax unit, out string? error)
	{
		error = null;
		var actual = external.GenericMetadata ?? new Dictionary<string, CapturedGenericMetadata>();

		foreach (var metadata in actual.Values)
		{
			if (!ValidateGenericMetadataShape(metadata, out var shapeError))
			{
				var message = $"Captured external unit '{external.FilePath}' has invalid generic metadata for '{metadata?.DeclarationKey ?? "<null>"}': {shapeError}";
				error = message;

				return false;
			}
		}

		var expected = CaptureGenericMetadata(unit) ?? new Dictionary<string, CapturedGenericMetadata>();
		if (expected.Count == 0 && actual.Count == 0)
			return true;

		if (expected.Count > 0 && actual.Count == 0)
		{
			var first = expected.Keys
				.OrderBy(key => key, StringComparer.Ordinal)
				.First();
			var message = $"Captured external unit '{external.FilePath}' is missing generic metadata for declaration '{first}'.";
			error = message;

			return false;
		}

		if (expected.Count == 0)
		{
			var first = actual.Keys
				.OrderBy(key => key, StringComparer.Ordinal)
				.First();
			var message = $"Captured external unit '{external.FilePath}' has generic metadata for unknown declaration '{first}'.";
			error = message;

			return false;
		}

		var allKeys = expected.Keys
			.Union(actual.Keys)
			.OrderBy(key => key, StringComparer.Ordinal);

		foreach (var key in allKeys)
		{
			if (!expected.TryGetValue(key, out var wanted))
			{
				var message = $"Captured external unit '{external.FilePath}' has generic metadata for unknown declaration '{key}'.";
				error = message;

				return false;
			}

			if (!actual.TryGetValue(key, out var captured))
			{
				var message = $"Captured external unit '{external.FilePath}' is missing generic metadata for declaration '{key}'.";
				error = message;

				return false;
			}

			if (!GenericMetadataEquals(wanted, captured))
			{
				var message = $"Captured external unit '{external.FilePath}' has generic metadata that does not match declaration '{key}'.";
				error = message;

				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Validates the structural shape of a captured generic metadata entry, rejecting missing
	/// fields, unknown generic parameters, and malformed constraints or defaults.
	/// </summary>
	/// <param name="metadata">
	/// The metadata entry to validate.
	/// </param>
	/// <param name="error">
	/// The diagnostic message when validation fails; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the entry is well formed; otherwise <see langword="false"/>.
	/// </returns>
	private static bool ValidateGenericMetadataShape(CapturedGenericMetadata? metadata, out string? error)
	{
		error = null;

		if (metadata is null)
		{
			error = "metadata entry is null";

			return false;
		}

		if (!HasCompleteDeclarationIdentity(metadata))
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

	/// <summary>
	/// Checks whether a generic metadata entry has non-empty declaration key, kind, and name.
	/// </summary>
	/// <param name="metadata">
	/// The metadata entry to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when all three identity fields are non-empty; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasCompleteDeclarationIdentity(CapturedGenericMetadata metadata)
	{
		if (string.IsNullOrWhiteSpace(metadata.DeclarationKey))
			return false;

		if (string.IsNullOrWhiteSpace(metadata.Kind))
			return false;

		return !string.IsNullOrWhiteSpace(metadata.Name);
	}

	/// <summary>
	/// Compares two generic metadata entries by identity, generic parameters, constraints, and defaults.
	/// </summary>
	/// <param name="expected">
	/// The metadata derived from the parsed unit.
	/// </param>
	/// <param name="actual">
	/// The metadata restored from the capture.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both entries describe the same declaration; otherwise <see langword="false"/>.
	/// </returns>
	private static bool GenericMetadataEquals(CapturedGenericMetadata expected, CapturedGenericMetadata actual)
	{
		if (!string.Equals(expected.Kind, actual.Kind, StringComparison.Ordinal))
			return false;

		if (!string.Equals(expected.Namespace, actual.Namespace, StringComparison.Ordinal))
			return false;

		if (!string.Equals(expected.Name, actual.Name, StringComparison.Ordinal))
			return false;

		if (!expected.GenericParameters.SequenceEqual(actual.GenericParameters, StringComparer.Ordinal))
			return false;

		if (!DictionaryOfListsEquals(expected.Constraints, actual.Constraints))
			return false;

		if (!DictionaryEquals(expected.Defaults, actual.Defaults))
			return false;

		return true;
	}

	/// <summary>
	/// Compares two string-to-list dictionaries by key set and element-wise sequence equality.
	/// </summary>
	/// <param name="expected">
	/// The dictionary derived from the parsed unit.
	/// </param>
	/// <param name="actual">
	/// The dictionary restored from the capture.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both dictionaries have identical keys and value sequences; otherwise <see langword="false"/>.
	/// </returns>
	private static bool DictionaryOfListsEquals(
		IReadOnlyDictionary<string, IReadOnlyList<string>> expected,
		IReadOnlyDictionary<string, IReadOnlyList<string>> actual)
	{
		if (expected.Count != actual.Count)
			return false;

		foreach (var (key, values) in expected)
		{
			if (!actual.TryGetValue(key, out var other))
				return false;

			if (!values.SequenceEqual(other, StringComparer.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Compares two string dictionaries by key set and ordinal value equality.
	/// </summary>
	/// <param name="expected">
	/// The dictionary derived from the parsed unit.
	/// </param>
	/// <param name="actual">
	/// The dictionary restored from the capture.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both dictionaries have identical keys and values; otherwise <see langword="false"/>.
	/// </returns>
	private static bool DictionaryEquals(
		IReadOnlyDictionary<string, string> expected,
		IReadOnlyDictionary<string, string> actual)
	{
		if (expected.Count != actual.Count)
			return false;

		foreach (var (key, value) in expected)
		{
			if (!actual.TryGetValue(key, out var other))
				return false;

			if (!string.Equals(value, other, StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Captures the physical layout plan of a struct into a frozen transport shape.
	/// </summary>
	/// <param name="plan">
	/// The layout plan to capture.
	/// </param>
	/// <returns>
	/// The captured layout and padding representation.
	/// </returns>
	private static CapturedStructLayout CaptureLayout(StructLayoutPlan plan)
	{
		return new CapturedStructLayout(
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
	}

	/// <summary>
	/// Restores and validates a physical struct layout plan from its captured representation,
	/// rejecting unknown policy or padding tokens before the plan is used.
	/// </summary>
	/// <param name="layout">
	/// The captured layout to restore.
	/// </param>
	/// <returns>
	/// The validated layout plan.
	/// </returns>
	/// <exception cref="InvalidDataException">
	/// The captured layout has an unknown policy or padding kind, or fails self-validation.
	/// </exception>
	private static StructLayoutPlan RestoreLayout(CapturedStructLayout layout)
	{
		var unknownPolicyMessage = $"Captured layout for '{layout.Name}' has an unknown policy '{layout.Policy}'.";

		if (!Enum.TryParse<StructLayoutPolicy>(layout.Policy, ignoreCase: false, out var policy))
			throw new InvalidDataException(unknownPolicyMessage);

		if (!Enum.IsDefined(policy))
			throw new InvalidDataException(unknownPolicyMessage);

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
			.Select(region => RestorePadding(layout.Name, region))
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

	/// <summary>
	/// Restores one padding region from its captured form, rejecting unknown padding kinds
	/// so an invalid layout cannot silently reach the rest of the build.
	/// </summary>
	/// <param name="layoutName">
	/// The owning layout name used in the diagnostic message.
	/// </param>
	/// <param name="region">
	/// The captured padding region to restore.
	/// </param>
	/// <returns>
	/// The restored padding information.
	/// </returns>
	/// <exception cref="InvalidDataException">
	/// The captured padding kind is unknown.
	/// </exception>
	private static TypeLayoutPaddingInfo RestorePadding(string layoutName, CapturedStructLayoutPadding region)
	{
		var unknownKindMessage = $"Captured layout for '{layoutName}' has an unknown padding kind '{region.Kind}'.";

		if (!Enum.TryParse<TypeLayoutPaddingKind>(region.Kind, ignoreCase: false, out var kind))
			throw new InvalidDataException(unknownKindMessage);

		if (!Enum.IsDefined(kind))
			throw new InvalidDataException(unknownKindMessage);

		return new TypeLayoutPaddingInfo(region.Offset, region.Size, kind);
	}

	/// <summary>
	/// Captures a bound default argument into its frozen representation after validating that
	/// it can be restored with a valid canonical payload.
	/// </summary>
	/// <param name="filePath">
	/// The external unit path used in validation diagnostics.
	/// </param>
	/// <param name="key">
	/// The callable default key used in validation diagnostics.
	/// </param>
	/// <param name="value">
	/// The bound default argument to capture.
	/// </param>
	/// <returns>
	/// The captured default argument representation.
	/// </returns>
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

	/// <summary>
	/// Restores and validates a bound default argument from its captured representation,
	/// rejecting unknown kinds and invalid canonical payloads.
	/// </summary>
	/// <param name="filePath">
	/// The external unit path used in validation diagnostics.
	/// </param>
	/// <param name="key">
	/// The callable default key used in validation diagnostics.
	/// </param>
	/// <param name="value">
	/// The captured default argument to restore.
	/// </param>
	/// <param name="cancellation">
	/// Cancels restoration before validation work begins.
	/// </param>
	/// <returns>
	/// The restored bound default argument.
	/// </returns>
	/// <exception cref="InvalidDataException">
	/// The captured kind is unknown or the restored payload is invalid.
	/// </exception>
	private static BoundDefaultArgument RestoreCallableDefault(string filePath, string key, CapturedCallableDefault value, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
		var unknownKindMessage = $"Captured callable default '{key}' in '{filePath}' has an unknown kind '{value.Kind}'.";

		if (!Enum.TryParse<BoundDefaultArgumentKind>(value.Kind, ignoreCase: false, out var kind))
			throw new InvalidDataException(unknownKindMessage);

		if (!Enum.IsDefined(kind))
			throw new InvalidDataException(unknownKindMessage);

		var restored = new BoundDefaultArgument(kind, value.TypeName, value.Value, value.EnumTypeName)
		{
			FloatingBits = value.FloatingBits,
			EnumIdentity = value.EnumIdentity,
			EnumBits = value.EnumBits,
		};
		if (!restored.HasValidPayload())
		{
			var message = $"Captured callable default '{key}' in '{filePath}' has an invalid canonical payload.";

			throw new InvalidDataException(message);
		}

		return restored;
	}

	/// <summary>
	/// Validates that captured callable default keys reference declared positions and form a
	/// trailing parameter sequence for every function.
	/// </summary>
	/// <param name="filePath">
	/// The external unit path used in validation diagnostics.
	/// </param>
	/// <param name="unit">
	/// The parsed compilation unit whose function declarations define valid keys.
	/// </param>
	/// <param name="defaults">
	/// The captured callable defaults keyed by function identity and parameter index.
	/// </param>
	/// <exception cref="InvalidDataException">
	/// A key does not match a declared parameter or the keys do not form a trailing sequence.
	/// </exception>
	private static void ValidateCallableDefaultsTrailing(
		string filePath,
		CompilationUnitSyntax unit,
		IReadOnlyDictionary<string, CapturedCallableDefault> defaults)
	{
		if (defaults.Count == 0)
			return;

		var namespaceDeclaration = unit.NamespaceDeclaration;
		var members = namespaceDeclaration is null ? unit.Members : namespaceDeclaration.Members;
		var parameterCounts = new Dictionary<string, int>(StringComparer.Ordinal);

		foreach (var function in members.OfType<FunctionDeclarationSyntax>())
		{
			var parameterTypes = function.Parameters.Select(parameter => parameter.Type).ToArray();
			var prefix = DefaultKeyPrefix(namespaceDeclaration?.Name, function.Name, parameterTypes);
			parameterCounts[prefix] = function.Parameters.Count;
		}

		var indicesByFunction = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);

		foreach (var key in defaults.Keys)
		{
			var lastSeparator = key.LastIndexOf('|');
			var index = -1;
			var hasIndex = lastSeparator >= 0;
			if (hasIndex)
			{
				hasIndex = int.TryParse(key[(lastSeparator + 1)..], out index);
			}

			var prefix = hasIndex ? key[..(lastSeparator + 1)] : string.Empty;
			var invalidDefaultMessage = $"Captured callable default '{key}' in '{filePath}' does not match a declared parameter.";

			if (!hasIndex)
				throw new InvalidDataException(invalidDefaultMessage);

			if (!parameterCounts.TryGetValue(prefix, out var parameterCount))
				throw new InvalidDataException(invalidDefaultMessage);

			if (index < 0 || index >= parameterCount)
				throw new InvalidDataException(invalidDefaultMessage);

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
				var message = $"Captured callable defaults in '{filePath}' are not a trailing parameter sequence.";

				throw new InvalidDataException(message);
			}
		}
	}

	/// <summary>
	/// Builds the lookup prefix shared by every callable default key of one function.
	/// </summary>
	/// <param name="namespaceName">
	/// The optional namespace containing the function.
	/// </param>
	/// <param name="functionName">
	/// The declared function name.
	/// </param>
	/// <param name="parameterTypes">
	/// The ordered parameter type names forming the signature segment.
	/// </param>
	/// <returns>
	/// The signature prefix ending with the key separator.
	/// </returns>
	private static string DefaultKeyPrefix(string? namespaceName, string functionName, IReadOnlyList<string> parameterTypes)
	{
		return $"{namespaceName ?? string.Empty}|{functionName}|{string.Join(",", parameterTypes)}|";
	}

	/// <summary>
	/// Maps a discovered source origin to the transport origin stored in a capture.
	/// </summary>
	/// <param name="origin">
	/// The source origin discovered from the workspace.
	/// </param>
	/// <returns>
	/// The corresponding captured origin, defaulting unknown origins to project sources.
	/// </returns>
	private static CapturedSourceOrigin MapOrigin(SourceOrigin origin)
	{
		return origin switch
		{
			SourceOrigin.BaseSdk => CapturedSourceOrigin.BaseSdk,
			SourceOrigin.SystemSdk => CapturedSourceOrigin.SystemSdk,
			SourceOrigin.Package => CapturedSourceOrigin.Package,
			_ => CapturedSourceOrigin.Project,
		};
	}

	/// <summary>
	/// Checks whether a requested capture target is supported by the tooling host contract.
	/// </summary>
	/// <param name="target">
	/// The requested target name, or <see langword="null"/> to select the default host target.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the target is empty or a recognized host target; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsSupportedTarget(string? target)
	{
		if (string.IsNullOrWhiteSpace(target))
			return true;

		if (string.Equals(target, HostTarget, StringComparison.OrdinalIgnoreCase))
			return true;

		if (string.Equals(target, "default", StringComparison.OrdinalIgnoreCase))
			return true;

		return string.Equals(target, "host/default", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Reads all project and lock files relevant to the capture, deduplicating paths by the host path comparison.
	/// </summary>
	/// <param name="projectPath">
	/// The project file or project directory path supplied by the capture request.
	/// </param>
	/// <param name="reader">
	/// The input reader used to read each existing file.
	/// </param>
	/// <returns>
	/// The deduplicated captured files in discovery order.
	/// </returns>
	private static IReadOnlyList<CapturedFile> ReadProjectAndLockFiles(string projectPath, ICompilerInputReader reader)
	{
		var files = new List<CapturedFile>();
		var directory = Directory.Exists(projectPath)
			? Path.GetFullPath(projectPath)
			: Path.GetDirectoryName(Path.GetFullPath(projectPath))!;

		// <summary>
		// Captures one existing file once, skipping missing files and duplicate paths.
		// </summary>
		void Capture(string path)
		{
			var fullPath = Path.GetFullPath(path);
			if (!File.Exists(fullPath))
				return;

			if (files.Any(file => string.Equals(file.Path, fullPath, PathComparison)))
				return;

			files.Add(new CapturedFile(fullPath, reader.ReadAllText(fullPath)));
		}

		if (File.Exists(projectPath))
		{
			Capture(projectPath);
		}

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

	/// <summary>
	/// Computes the order-independent SHA-256 digest over every captured source, project file,
	/// external unit, imported metadata, and package source so any change invalidates the capture.
	/// </summary>
	/// <param name="projectPath">
	/// The normalized project path included in the digest.
	/// </param>
	/// <param name="sources">
	/// The captured project sources.
	/// </param>
	/// <param name="projectAndLockFiles">
	/// The captured project and lock files.
	/// </param>
	/// <param name="externalUnits">
	/// The captured external semantic units.
	/// </param>
	/// <param name="packageSources">
	/// The captured package source files.
	/// </param>
	/// <returns>
	/// The uppercase hexadecimal SHA-256 digest of the frozen universe.
	/// </returns>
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

		foreach (var source in sources.OrderBy(source => source.Path, StringComparer.Ordinal))
		{
			builder.Append("src:").Append(source.Path).Append('|').Append(source.Origin).Append('|').Append(source.Text).Append('\n');
		}

		foreach (var file in projectAndLockFiles.OrderBy(file => file.Path, StringComparer.Ordinal))
		{
			builder.Append("proj:").Append(file.Path).Append('|').Append(file.Text).Append('\n');
		}

		foreach (var external in externalUnits.OrderBy(external => external.FilePath, StringComparer.Ordinal))
		{
			builder.Append("ext:").Append(external.FilePath).Append('|').Append(external.Kind).Append('|').Append(external.PackageId).Append('|').Append(external.PackageVersion).Append('|').Append(external.GenericMetadataSchemaVersion).Append('|').Append(external.SpecializationEvidenceSchemaVersion).Append('|').Append(external.SourceText).Append('\n');

			// imported defaultability certificates are part of the frozen universe â€” a
			// capture that drops them would silently downgrade certified defaults to Unverified. Fold
			// them into the digest so a certificate change invalidates a cached capture.
			if (external.DefaultabilityCertificates is { Count: > 0 } certificates)
			{
				foreach (var (typeName, certificate) in certificates.OrderBy(pair => pair.Key, StringComparer.Ordinal))
				{
					builder.Append("extcert:").Append(external.FilePath).Append('|').Append(typeName).Append('|').Append(certificate.State).Append('|').Append(certificate.Reason).Append('|').Append(certificate.Fingerprint).Append('\n');
				}
			}

			// Imported physical layouts are part of the frozen ABI. A plan change must invalidate
			// the capture or tooling could display offsets from a different layout revision.
			if (external.StructLayouts is { Count: > 0 } layouts)
			{
				foreach (var (typeName, plan) in layouts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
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
				foreach (var (key, defaultArgument) in callableDefaults.OrderBy(pair => pair.Key, StringComparer.Ordinal))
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

		var orderedPackageSources = packageSources
			.OrderBy(source => source.PackageId, StringComparer.Ordinal)
			.ThenBy(source => source.RelativePath, StringComparer.Ordinal);

		foreach (var source in orderedPackageSources)
		{
			builder.Append("pkg:").Append(source.PackageId).Append('|').Append(source.Version).Append('|').Append(source.RelativePath).Append('|').Append(source.Source).Append('\n');
		}

		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));

		return Convert.ToHexString(bytes);
	}

	/// <summary>
	/// Selects the path comparer matching the host file system's case sensitivity.
	/// </summary>
	private static StringComparer PathComparer
	{
		get => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	}

	/// <summary>
	/// Selects the path comparison matching the host file system's case sensitivity.
	/// </summary>
	private static StringComparison PathComparison
	{
		get => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
	}
}
