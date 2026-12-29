namespace Cvolo.Packaging;

/// <summary>
/// Stable identifiers for package-manager diagnostics.
/// Range: CVLP3000 - CVLP3099 (reserved exclusively for the local package manager).
/// Container-format diagnostics keep the CVLF19xx prefix; language diagnostics keep CVLxxxx.
/// </summary>
public static class PackageDiagnosticIds
{
	/// <summary>
	/// Error: .cvlproj is missing the required &lt;PackageId&gt; property.
	/// </summary>
	public const string MissingPackageId = "CVLP3000";

	/// <summary>
	/// Error: .cvlproj is missing the required &lt;Version&gt; property.
	/// </summary>
	public const string MissingVersion = "CVLP3001";

	/// <summary>
	/// Error: the &lt;Version&gt; value is not valid SemVer 2.0.
	/// </summary>
	public const string InvalidSemVer = "CVLP3002";

	/// <summary>
	/// Error: no usable slice exists for the host triple during package installation.
	/// </summary>
	public const string MissingHostSlice = "CVLP3010";

	/// <summary>
	/// Error: the package ID does not match the target cache directory.
	/// </summary>
	public const string PackageIdMismatch = "CVLP3011";

	/// <summary>
	/// Error: same package + version already cached with a different content hash.
	/// </summary>
	public const string CachedContentMismatch = "CVLP3012";

	/// <summary>
	/// Error: a package artifact range is too large for the current extraction implementation.
	/// </summary>
	public const string ArtifactRangeTooLarge = "CVLP3013";

	/// <summary>
	/// Error: a cached .cvlib is not thinned to exactly the host target as required by cvlib v0.2.6.
	/// </summary>
	public const string CacheNotThinned = "CVLP3014";

	/// <summary>
	/// Error: the selected host slice has no Sector 3 bitcode and Sector 5 source fallback is unavailable.
	/// </summary>
	public const string BitcodeUnavailable = "CVLP3015";

	/// <summary>
	/// Error: package bitcode cannot be linked because clang/LLVM is unavailable.
	/// </summary>
	public const string BitcodeLinkerUnavailable = "CVLP3016";

	/// <summary>
	/// Error: Sector 5 package source framing or syntax is invalid.
	/// </summary>
	public const string InvalidSourceBundle = "CVLP3017";

	/// <summary>
	/// Error: a precompiled package omits the physical layout compatibility revision.
	/// </summary>
	public const string MissingLayoutRevision = "CVLP3018";

	/// <summary>
	/// Error: a precompiled package declares a layout revision this compiler cannot resolve.
	/// </summary>
	public const string UnsupportedLayoutRevision = "CVLP3019";

	/// <summary>
	/// Error: two transitive dependencies require incompatible version ranges.
	/// </summary>
	public const string VersionConflict = "CVLP3020";

	/// <summary>
	/// Error: the project does not reference the requested package.
	/// </summary>
	public const string PackageNotReferenced = "CVLP3021";

	/// <summary>
	/// Error: persisted struct layout metadata does not match the consumer's target ABI.
	/// </summary>
	public const string LayoutTargetMismatch = "CVLP3022";

	/// <summary>
	/// Error: persisted struct layout metadata does not match the canonical type identity.
	/// </summary>
	public const string LayoutIdentityMismatch = "CVLP3023";

	/// <summary>
	/// Error: persisted struct layout metadata is structurally invalid or self-inconsistent.
	/// </summary>
	public const string LayoutMetadataInvalid = "CVLP3024";

	/// <summary>
	/// Error: the archive was produced for an incompatible LLVM backend version.
	/// </summary>
	public const string IncompatibleBackendVersion = "CVLP3025";

	/// <summary>
	/// Error: persisted verified metadata carries a stale or unsupported contract, effect, closure, or schema revision, or a digest that does not match its recorded boundary.
	/// </summary>
	public const string MetadataRevisionMismatch = "CVLP3026";

	/// <summary>
	/// Error: cvolo.lock.json is out of sync with .cvlproj; run 'cvolo pkg install'.
	/// </summary>
	public const string LockOutOfSync = "CVLP3030";

	/// <summary>
	/// Error: cached package content recorded at install time does not match the lock file during build.
	/// </summary>
	public const string BuildCacheContentMismatch = "CVLP3032";

	/// <summary>
	/// Error: an extracted implementation file differs from its verified archive slice.
	/// </summary>
	public const string ExtractedArtifactMismatch = "CVLP3033";

	/// <summary>
	/// Error: trusted-key policy rejects an unsigned package.
	/// </summary>
	public const string UnsignedRejected = "CVLP3040";

	/// <summary>
	/// Error: a signed package is valid but its Ed25519 public key is not trusted.
	/// </summary>
	public const string UntrustedSigner = "CVLP3041";

	/// <summary>
	/// Error: keys/trusted.json is malformed or contains an invalid Ed25519 public key.
	/// </summary>
	public const string InvalidTrustedKeysPolicy = "CVLP3042";

	/// <summary>
	/// Warning: an unsigned package is accepted because no trusted-key policy is configured.
	/// </summary>
	public const string UnsignedWarning = "CVLP3050";

	// ── .cvlproj NativeLibraries groups (CVLP31xx) ──
	// Reserved exclusively for the application-level native-library declaration model
	// (Application-Native-Library-Resolution INC). These are project-configuration
	// diagnostics, distinct from the CVL1704-1707 resolution/staging diagnostics.

	/// <summary>
	/// Error: a &lt;NativeLibraries&gt; block is structurally invalid (unknown attribute/element, empty value).
	/// </summary>
	public const string NativeLibrariesInvalidStructure = "CVLP3100";

	/// <summary>
	/// Error: the &lt;NativeLibraries Target&gt; value is not windows, linux, or macos.
	/// </summary>
	public const string NativeLibrariesUnknownTarget = "CVLP3101";

	/// <summary>
	/// Error: the &lt;NativeLibraries Arch&gt; value is not x64, arm64, or x86.
	/// </summary>
	public const string NativeLibrariesUnknownArchitecture = "CVLP3102";

	/// <summary>
	/// Error: the &lt;NativeLibraries Configuration&gt; value is not Debug or Release.
	/// </summary>
	public const string NativeLibrariesUnknownConfiguration = "CVLP3103";

	/// <summary>
	/// Error: a library path is empty or contains an unsupported environment/MSBuild expression.
	/// </summary>
	public const string NativeLibrariesInvalidPath = "CVLP3104";

	/// <summary>
	/// Error: the same (For, Target, Arch, Configuration) selector is declared more than once.
	/// </summary>
	public const string NativeLibrariesDuplicateSelector = "CVLP3105";

	/// <summary>
	/// Error: two matching native-library mappings are incomparable and neither dominates the other.
	/// </summary>
	public const string NativeLibrariesAmbiguous = "CVLP3106";

	/// <summary>
	/// Warning: an absolute library path is accepted but is not portable across machines/projects.
	/// </summary>
	public const string NativeLibrariesAbsolutePath = "CVLP3107";
}
