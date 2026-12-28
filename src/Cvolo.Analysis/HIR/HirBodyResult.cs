using System.Collections.Immutable;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// A source body result distinguishes verified typed binding from
/// non-executable source information. Only the concrete case contains
/// operations that can enter the executable HIR verifier.
/// </summary>
internal abstract record HirBodyResult;

/// <summary>
/// A completely bound and structurally verified concrete body product.
/// </summary>
internal sealed record HirConcreteBody(HirBody Body) : HirBodyResult;

/// <summary>
/// Reason why binding produced no executable body for a source declaration.
/// </summary>
internal enum HirUnavailableBodyKind
{
	/// <summary>
	/// The declaration has erroneous source input and retains recovery diagnostics.
	/// </summary>
	Recovery,

	/// <summary>
	/// The declaration depends on generic substitution that has not been provided.
	/// </summary>
	Dependent,

	/// <summary>
	/// The declaration uses syntax that has no represented HIR form yet.
	/// </summary>
	Unrepresented,

	/// <summary>
	/// The requested specialization was rejected by semantic validation.
	/// </summary>
	RejectedSpecialization
}

/// <summary>
/// The original diagnostic location and stable family, without a fabricated
/// executable operation or fallback type.
/// </summary>
internal sealed record HirRecoveryDiagnostic(HirOrigin Origin, string Id, string Message);

/// <summary>
/// Non-executable source body. A dependent body awaits substitution;
/// unrepresented denotes an incomplete migration rather than a language error.
/// </summary>
internal sealed record HirUnavailableBody(HirBodyRevision Revision, HirOrigin Origin, HirUnavailableBodyKind Kind,
	ImmutableArray<HirRecoveryDiagnostic> Diagnostics) : HirBodyResult
{
	/// <summary>
	/// Publication status corresponding to the unavailable body kind.
	/// </summary>
	internal HirBodyStatus Status => Kind switch
	{
		HirUnavailableBodyKind.Recovery => HirBodyStatus.Recovery,
		HirUnavailableBodyKind.Dependent => HirBodyStatus.Dependent,
		HirUnavailableBodyKind.Unrepresented => HirBodyStatus.Unrepresented,
		HirUnavailableBodyKind.RejectedSpecialization => HirBodyStatus.RejectedSpecialization,
		_ => HirBodyStatus.Recovery
	};
}
