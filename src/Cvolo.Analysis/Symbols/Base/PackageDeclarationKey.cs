namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Stable identity of the selected producer module. The current package format has one
/// language module per package; source files, API reconstruction units and target slices
/// are not separate modules. Artifact and dependency bindings are verified independently.
/// </summary>
public sealed record PackageModuleKey
{
	public PackageModuleKey(string packageId, string version)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(version);

		PackageId = packageId.ToUpperInvariant();
		Version = version;
	}

	public string PackageId { get; }
	public string Version { get; }
}

/// <summary>
/// The non-overloadable nominal declaration families of the current language. Explicit
/// values belong to the external key schema and must not be renumbered.
/// </summary>
public enum NominalDeclarationKind
{
	Struct = 1,
	Union = 2,
	Enum = 3,
	Interface = 4,
	Protocol = 5,
	SafeDelegate = 6,
	NativeDelegate = 7
}

/// <summary>
/// Stable producer key for a nominal type, after applying the declaration registry's
/// uniqueness rules. The namespace-qualified declaration name is unique within this
/// module for these non-overloadable families. Signatures, field shapes, source paths,
/// import aliases and process-local declaration tokens do not enter the key.
/// </summary>
public sealed record PackageDeclarationKey(PackageModuleKey Module, NominalDeclarationKind Kind, string QualifiedName);
