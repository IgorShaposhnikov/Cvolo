namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Stable identity of the selected producer module. The current package format has one
/// language module per package; source files, API reconstruction units and target slices
/// are not separate modules. Artifact and dependency bindings are verified independently.
/// </summary>
public sealed record PackageModuleKey
{
	/// <summary>
	/// Normalizes the package identifier to uppercase and stores the module version.
	/// </summary>
	public PackageModuleKey(string packageId, string version)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(version);

		PackageId = packageId.ToUpperInvariant();
		Version = version;
	}

	/// <summary>
	/// Uppercase identifier of the package module.
	/// </summary>
	public string PackageId { get; }

	/// <summary>
	/// Producer-defined version of the package module.
	/// </summary>
	public string Version { get; }
}

/// <summary>
/// The non-overloadable nominal declaration families of the current language. Explicit
/// values belong to the external key schema and must not be renumbered.
/// </summary>
public enum NominalDeclarationKind
{
	/// <summary>
	/// A nominal struct declaration.
	/// </summary>
	Struct = 1,

	/// <summary>
	/// A nominal tagged or raw union declaration.
	/// </summary>
	Union = 2,

	/// <summary>
	/// A nominal enum declaration.
	/// </summary>
	Enum = 3,

	/// <summary>
	/// A nominal interface declaration.
	/// </summary>
	Interface = 4,

	/// <summary>
	/// A structural protocol declaration.
	/// </summary>
	Protocol = 5,

	/// <summary>
	/// A safe delegate declaration.
	/// </summary>
	SafeDelegate = 6,

	/// <summary>
	/// A native function-pointer delegate declaration.
	/// </summary>
	NativeDelegate = 7
}

/// <summary>
/// Stable producer key for a nominal type, after applying the declaration registry's
/// uniqueness rules. The namespace-qualified declaration name is unique within this
/// module for these non-overloadable families. Signatures, field shapes, source paths,
/// import aliases and process-local declaration tokens do not enter the key.
/// </summary>
public sealed record PackageDeclarationKey(PackageModuleKey Module, NominalDeclarationKind Kind, string QualifiedName);
