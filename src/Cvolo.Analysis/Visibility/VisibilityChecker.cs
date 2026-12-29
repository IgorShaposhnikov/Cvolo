using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.VisibilityChecks;

/// <summary>
/// Central access-control rule for the Visibility &amp; Access Control Specification.
///
/// Today every file in a compilation <c>build</c>/<c>check</c> invocation forms one
/// module (no package separation exists yet), so <c>internal</c> is always reachable
/// and <c>private</c> is the only real gate: it permits access solely within the
/// defining source file. The rule is shared by ValidationPass (member access,
/// struct literals, switch patterns) and SafetyPass (unbound refvar sandbox).
/// </summary>
public static class VisibilityChecker
{
	/// <summary>
	/// Checks whether a member with the target visibility is reachable from the accessing unit.
	/// </summary>
	/// <param name="target">
	/// The declared visibility of the member being accessed.
	/// </param>
	/// <param name="accessingUnit">
	/// The unit containing the access, or <see langword="null"/> for a unit-free origin.
	/// </param>
	/// <param name="declaringUnit">
	/// The unit that declares the member, or <see langword="null"/> for a shared origin.
	/// </param>
	/// <param name="legacy">
	/// When <see langword="true"/>, disables access checks for the legacy visibility mode.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the member is accessible; otherwise <see langword="false"/>.
	/// </returns>
	public static bool IsAccessible(Visibility target, CompilationUnitSyntax? accessingUnit, CompilationUnitSyntax? declaringUnit, bool legacy = false)
	{
		if (legacy)
			return true;

		// Primitives, shared stdlib symbols and unknown origins are always reachable.
		if (declaringUnit is null || accessingUnit is null)
			return true;

		return target switch
		{
			Visibility.Public => true,
			// Module scope: the whole compilation is currently one module.
			Visibility.Internal => true,
			Visibility.Private => ReferenceEquals(accessingUnit, declaringUnit),
			_ => true,
		};
	}

	/// <summary>
	/// Checks whether the candidate visibility is at most as wide as the enclosing visibility.
	/// </summary>
	/// <param name="candidate">
	/// The visibility proposed for the nested declaration.
	/// </param>
	/// <param name="enclosing">
	/// The visibility of the enclosing declaration.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the candidate does not widen the enclosing visibility; otherwise <see langword="false"/>.
	/// </returns>
	public static bool CanNarrowTo(Visibility candidate, Visibility enclosing)
	{
		return candidate switch
		{
			Visibility.Private => true,
			Visibility.Internal => enclosing is not Visibility.Private,
			Visibility.Public => enclosing == Visibility.Public,
			_ => false,
		};
	}
}
