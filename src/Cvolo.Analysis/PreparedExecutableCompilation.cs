using System.Collections.Immutable;
using Cvolo.Analysis.Ownership;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Intermediate managed product of the current executable source
/// adapter. Only the binder constructs it after import validation and
/// checked heap projection. Unit order and plan membership are frozen;
/// the existing mutable binding context remains a temporary dependency.
/// This is deliberately not the final immutable VerifiedModule proof.
/// </summary>
public sealed class PreparedExecutableCompilation
{
	internal PreparedExecutableCompilation(IReadOnlyList<CompilationUnitSyntax> units, BindingContext context,
		IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> heapCleanupPlans)
	{
		Units = units.ToImmutableArray();
		Context = context;
		HeapCleanupPlans = heapCleanupPlans.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// Ordered executable source containers, including external API units.
	/// </summary>
	public ImmutableArray<CompilationUnitSyntax> Units { get; }

	/// <summary>
	/// Transitional source binding consumed by existing physical emitters.
	/// </summary>
	public BindingContext Context { get; }

	/// <summary>
	/// Checked selections computed once at the managed preparation boundary.
	/// Missing ordinary or partial projections still have their existing
	/// explicitly temporary compatibility behavior.
	/// </summary>
	public IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> HeapCleanupPlans { get; }

	/// <summary>
	/// Rejects a product whose registered source containers were replaced
	/// or whose context has acquired errors. This does not constitute
	/// general mutation tracking of the legacy context.
	/// </summary>
	public void ValidateForEmission()
	{
		if (Context.Diagnostics.HasErrors || Units.Any(unit => !Context.FileContexts.ContainsKey(unit)))
			throw new InvalidOperationException("Prepared executable compilation no longer matches its binding context.");
	}
}
