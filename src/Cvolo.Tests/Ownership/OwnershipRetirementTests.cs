using Cvolo.Analysis;
using Cvolo.Analysis.MIR;
using Cvolo.Emitter.LLVM.Codegen;
using System.Reflection;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Source guards ensure production emission and MIR lowering do not fall back
/// to syntax ownership maps or removed blanket cleanup suppression.
/// </summary>
public sealed class OwnershipRetirementTests
{
	private static readonly string[] EmitterForbiddenSymbols =
	[
		"OwnershipTransferFunction",
		"SelectCompatibilityCleanupOwners",
		"TypeEscapesHeap",
		"HasCompleteHeapCleanup",
		"HasCompleteOrdinaryHeapCleanup",
		"HasCompleteExactHeapCleanup",
		"HasCompletePartialHeapCleanup",
		"skipHeapFree",
		"ResolvedAssignments",
		"ResolvedWholeOwnerMoves",
		"ResolvedConditionalArrayResults",
		"ResolvedOwnedProjectionMoves",
		"ResolvedIsLiveQueries",
		"ResolvedCapturedIndexLoans",
		"ResolvedDynamicMoves",
		"ResolvedReferenceRebinds",
		"ResolvedDeclarationMoves",
		"GetResolvedWholeOwnerMove",
		"GetResolvedOwnedProjectionMove",
		"GetResolvedConditionalArrayResult",
		"GetDirectHeapReturnPlan"
	];

	private static readonly string[] MirForbiddenOwnershipMaps =
	[
		"ResolvedAssignments",
		"ResolvedWholeOwnerMoves",
		"ResolvedConditionalArrayResults",
		"ResolvedOwnedProjectionMoves",
		"ResolvedIsLiveQueries",
		"ResolvedCapturedIndexLoans",
		"ResolvedDynamicMoves",
		"ResolvedReferenceRebinds",
		"ResolvedDeclarationMoves",
		"GetResolvedWholeOwnerMove",
		"GetResolvedOwnedProjectionMove",
		"GetResolvedConditionalArrayResult"
	];

	/// <summary>
	/// Production LLVM emitter code contains no legacy transfer hint or blanket
	/// cleanup suppression and reads no ownership resolved maps.
	/// </summary>
	[Fact]
	public void ProductionEmitterHasNoOwnershipMapOrSuppressionAuthority()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var files = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).ToArray();
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			foreach (var symbol in EmitterForbiddenSymbols)
			{
				Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
			}
		}
	}

	/// <summary>
	/// MIR lowering consumes verified graph facts and never reads syntax
	/// ownership maps from the binding context.
	/// </summary>
	[Fact]
	public void MirLoweringHasNoSyntaxOwnershipFallback()
	{
		var root = FindRepositoryRoot();
		var mirRoot = Path.Combine(root, "src", "Cvolo.Analysis", "MIR");
		var ledger = Path.Combine(mirRoot, "Verification", "MirEffectRevisionBoundary.cs");
		var files = Directory.EnumerateFiles(mirRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !string.Equals(file, ledger, StringComparison.OrdinalIgnoreCase))
			.ToArray();
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			foreach (var symbol in MirForbiddenOwnershipMaps)
			{
				Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
			}
			Assert.DoesNotContain("new OwnershipAnalyzer", source, StringComparison.Ordinal);
		}
	}

	/// <summary>
	/// The emitter function context exposes only the explicit verified cleanup
	/// projection marker, not alternate owner selection switches.
	/// </summary>
	[Fact]
	public void FunctionContextExposesNoOwnerCleanupSwitches()
	{
		var type = typeof(FunctionCodegenContext);
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		Assert.Null(type.GetProperty("OwnershipTransferFunction", flags));
		Assert.Null(type.GetProperty("HasCompleteHeapCleanup", flags));
		Assert.Null(type.GetProperty("HasCompleteOrdinaryHeapCleanup", flags));
		Assert.Null(type.GetProperty("HasCompleteExactHeapCleanup", flags));
		Assert.Null(type.GetProperty("HasCompletePartialHeapCleanup", flags));
		Assert.Null(type.GetMethod("SelectCompatibilityCleanupOwners", flags));
		Assert.NotNull(type.GetProperty("HasVerifiedCleanupProjection", flags));
	}

	/// <summary>
	/// MIR lowering consumes the checked typed body without reading binding
	/// context ownership maps or constructing the retired analyzer.
	/// </summary>
	[Fact]
	public void RetiredOwnershipSurfaceIsNotReferenceable()
	{
		var root = FindRepositoryRoot();
		var loweringRoot = Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Lowering");
		var files = Directory.EnumerateFiles(loweringRoot, "*.cs", SearchOption.AllDirectories).ToArray();
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("BindingContext", source, StringComparison.Ordinal);
			Assert.DoesNotContain("OwnershipAnalyzer", source, StringComparison.Ordinal);
		}
		Assert.NotNull(typeof(MirOwnershipFlowFacts).GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
			{
				return current.FullName;
			}
			current = current.Parent;
		}
		throw new InvalidOperationException("Could not locate repository root.");
	}
}
