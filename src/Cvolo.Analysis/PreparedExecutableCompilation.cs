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
	private readonly ImmutableHashSet<CompilationUnitSyntax> _externalUnits;
	private readonly ImmutableArray<SyntaxNode> _generatedDeclarations;

	internal PreparedExecutableCompilation(IReadOnlyList<CompilationUnitSyntax> units, BindingContext context,
		IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> heapCleanupPlans, ImmutableArray<PreparedBodyEntry> bodies)
	{
		Units = units.ToImmutableArray();
		Context = context;
		HeapCleanupPlans = heapCleanupPlans.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
		Bodies = bodies;
		_externalUnits = context.ExternalPackageUnits.ToImmutableHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		_generatedDeclarations = context.MonomorphizedFunctionDecls.Cast<SyntaxNode>().Concat(context.MonomorphizedExtensionDecls).ToImmutableArray();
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
	/// Exact source and generated body inspection for this preparation.
	/// An unavailable result is retained rather than counted as verified.
	/// </summary>
	internal ImmutableArray<PreparedBodyEntry> Bodies { get; }

	/// <summary>
	/// Rejects a product whose registered source containers were replaced
	/// or whose context has acquired errors. This does not constitute
	/// general mutation tracking of the legacy context.
	/// </summary>
	public void ValidateForEmission()
	{
		if (Context.Diagnostics.HasErrors || Units.Any(unit => !Context.FileContexts.ContainsKey(unit))
			|| !_externalUnits.SetEquals(Context.ExternalPackageUnits)
			|| !_generatedDeclarations.SequenceEqual(Context.MonomorphizedFunctionDecls.Cast<SyntaxNode>().Concat(Context.MonomorphizedExtensionDecls), ReferenceEqualityComparer.Instance)
			|| Bodies.Any(body => !body.MatchesCurrentPublication(Context)))
			throw new InvalidOperationException("Prepared executable compilation no longer matches its binding context.");
	}
}
