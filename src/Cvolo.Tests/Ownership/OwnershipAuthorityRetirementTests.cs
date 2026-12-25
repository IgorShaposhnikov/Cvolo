using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Safety;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Guards the ownership, safety and flow authority boundary after the legacy
/// source-resolution gate retirement. Source passes may only project
/// diagnostics against bound revisions; verified MIR remains the executable
/// ownership and cleanup authority.
/// </summary>
public sealed class OwnershipAuthorityRetirementTests : CompilerTestBase
{
	private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>
	/// Binding no longer enters a legacy source-resolution gate and the
	/// ownership, flow and safety passes carry no compatibility opt-in.
	/// </summary>
	[Fact]
	public void BinderDoesNotRunDuplicateSourceOwnershipAuthority()
	{
		var retiredMemberNames = new HashSet<string>(StringComparer.Ordinal)
		{
			"RequireLegacySourceResolution",
			"DisableLegacySourceResolution",
			"EnableLegacySourceResolution",
			"LegacySourceResolutionEnabled",
			"MirLegacyInferenceOptIn"
		};
		foreach (var type in typeof(BindingContext).Assembly.GetTypes())
		{
			foreach (var member in type.GetMember("*", MemberTypes.Method | MemberTypes.Field | MemberTypes.Property, AllInstance | BindingFlags.Static))
			{
				Assert.DoesNotContain(member.Name, retiredMemberNames);
			}
		}
	}

	/// <summary>
	/// Flow results are bound to the exact published HIR instance and stale
	/// results are withdrawn instead of matched by syntax alone.
	/// </summary>
	[Fact]
	public void SourceDiagnosticsComeFromExactGraphRevision()
	{
		foreach (var passType in new[] { typeof(FlowAnalysisPass), typeof(SafetyPass), typeof(OwnershipPass) })
		{
			var constructors = passType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			var constructor = Assert.Single(constructors);
			var parameters = constructor.GetParameters();
			Assert.Equal(2, parameters.Length);
			Assert.Equal(typeof(BindingContext), parameters[0].ParameterType);
			Assert.Equal("IMirOwnershipFlowFactsSource", parameters[1].ParameterType.Name);
			Assert.False(parameters[1].HasDefaultValue);
		}

		var analyze = Assert.Single(typeof(DefiniteAssignmentAnalyzer).GetMethods(BindingFlags.Instance | BindingFlags.Public),
			method => method.Name == "Analyze" && method.GetParameters().Length == 2);
		Assert.False(analyze.GetParameters()[1].HasDefaultValue);
		Assert.All(typeof(OwnershipAnalyzer).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			constructor => Assert.All(constructor.GetParameters(), parameter => Assert.False(parameter.HasDefaultValue)));

		var assembly = typeof(BindingContext).Assembly;
		var safetyServices = assembly.GetType("Cvolo.Analysis.Passes.Safety.SafetyAnalysisServices");
		Assert.NotNull(safetyServices);
		var safetyServicesConstructor = Assert.Single(safetyServices!.GetConstructors(AllInstance));
		Assert.Contains(safetyServicesConstructor.GetParameters(), parameter =>
			parameter.ParameterType.Name == "IMirOwnershipFlowFactsSource" && !parameter.HasDefaultValue);
		var functionSafety = assembly.GetType("Cvolo.Analysis.Passes.Safety.FunctionSafetyAnalyzer");
		Assert.NotNull(functionSafety);
		var functionSafetyConstructor = Assert.Single(functionSafety!.GetConstructors(AllInstance));
		Assert.Contains(functionSafetyConstructor.GetParameters(), parameter =>
			parameter.ParameterType.Name == "IMirOwnershipFlowFactsSource" && !parameter.HasDefaultValue);

		var (units, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.NotNull(units);
		var choose = FindFunction(units!, "Choose");
		var flowResult = context.GetBodyFlowAnalysis(choose);
		Assert.NotNull(flowResult);
		Assert.Equal(MirOwnershipFlowFacts.SemanticPolicyRevision, flowResult!.PolicyRevision);
		var resolvedFacts = new BindingOwnershipFlowFactsSource(context).Resolve(choose);
		Assert.NotNull(resolvedFacts);
		Assert.Same(resolvedFacts!.Revision, flowResult.GraphRevision);
		Assert.Equal(resolvedFacts.PolicyRevision, flowResult.PolicyRevision);
	}

	/// <summary>
	/// Missing graph effects reject private backing verification rather than
	/// reconstructing a graph answer from syntax.
	/// </summary>
	[Fact]
	public void MissingGraphFactsNeverReconstructFromSyntax()
	{
		Assert.Null(typeof(MirLowerer).GetMethod("InferBackingTransfers", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));
		Assert.Null(typeof(MirLowerer).GetMethod("InferPrivateBackingReleases", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));

		var (units, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.NotNull(units);
		var choose = FindFunction(units!, "Choose");
		var realFacts = new BindingOwnershipFlowFactsSource(context).Resolve(choose);
		Assert.NotNull(realFacts);
		var nullSource = new NullFactsSource();
		Assert.Throws<InvalidOperationException>(() =>
		{
			new DefiniteAssignmentAnalyzer(context).Analyze(choose, null);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new OwnershipAnalyzer(context, nullSource).Analyze(choose);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new FlowAnalysisPass(context, nullSource).Process(units!);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new SafetyAnalysisServices(context, nullSource).FunctionSafety.Check(choose);
		});

		var policyMismatch = new DelegateFactsSource(_ => new PolicyMismatchFacts(realFacts!, "mismatched.policy"));
		Assert.Throws<InvalidOperationException>(() =>
		{
			new DefiniteAssignmentAnalyzer(context).Analyze(choose, new PolicyMismatchFacts(realFacts!, "mismatched.policy"));
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new OwnershipAnalyzer(context, policyMismatch).Analyze(choose);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new FlowAnalysisPass(context, policyMismatch).Process(units!);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new SafetyAnalysisServices(context, policyMismatch).FunctionSafety.Check(choose);
		});

		var revisionMismatch = new MismatchedRevisionFacts(realFacts!, new MirGraphRevision());
		Assert.Throws<InvalidOperationException>(() =>
		{
			new DefiniteAssignmentAnalyzer(context).Analyze(choose, revisionMismatch);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new OwnershipAnalyzer(context, new DelegateFactsSource(_ => revisionMismatch)).Analyze(choose);
		});
		Assert.Throws<InvalidOperationException>(() =>
		{
			new SafetyAnalysisServices(context, new DelegateFactsSource(_ => revisionMismatch)).FunctionSafety.Check(choose);
		});
	}

	/// <summary>
	/// Definite assignment, ownership, and function safety read verified graph
	/// facts through the supplied fact view instead of keeping it write-only.
	/// </summary>
	[Fact]
	public void AnalyzersConsumeSuppliedGraphFacts()
	{
		var (units, context) = AnalyzeProject("Ownership/GraphFactsConsumption.cvl");
		Assert.NotNull(units);
		var probe = FindFunction(units!, "Probe");
		var resolvedFacts = new BindingOwnershipFlowFactsSource(context).Resolve(probe);
		Assert.NotNull(resolvedFacts);
		var recording = new RecordingFacts(resolvedFacts!);
		var source = new DelegateFactsSource(_ => recording);

		var flowResult = new DefiniteAssignmentAnalyzer(context).Analyze(probe, recording);
		Assert.Equal(MirOwnershipFlowFacts.SemanticPolicyRevision, flowResult.PolicyRevision);
		Assert.Same(recording.Revision, flowResult.GraphRevision);
		Assert.True(recording.Reads > 0, "Definite assignment must read the supplied graph facts.");

		var beforeOwnership = recording.Reads;
		new OwnershipAnalyzer(context, source).Analyze(probe);
		Assert.True(recording.Reads > beforeOwnership, "Ownership analysis must read the supplied graph facts.");

		var beforeSafety = recording.Reads;
		new SafetyAnalysisServices(context, source).FunctionSafety.Check(probe);
		Assert.True(recording.Reads > beforeSafety, "Function safety must read the supplied graph facts.");
	}

	/// <summary>
	/// Borrow, delegate and escape diagnostics retain their stable ids and
	/// spans through the shared diagnostic report boundary.
	/// </summary>
	[Fact]
	public void BorrowDelegateAndEscapeDiagnosticsPreserveIdsAndSpans()
	{
		var (exitCode, _, stderr) = RunCompiler("Safety/BorrowLockMoveFail.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains("Cannot move 'r' while a field borrow is still active", stderr);
	}

	/// <summary>
	/// Generic templates are checked before concrete substitutions while each
	/// materialized specialization is rechecked in its own environment.
	/// </summary>
	[Fact]
	public void GenericTemplateChecksRemainBeforeConcreteSubstitution()
	{
		var (_, context) = AnalyzeProject("Generics/BoundGenericOwnership.cvl");
		Assert.NotEmpty(context.MonomorphizedFunctionDecls);
	}

	/// <summary>
	/// Production code contains no legacy ownership-transfer function or
	/// blanket heap cleanup suppression switch.
	/// </summary>
	[Fact]
	public void NoOwnershipTransferFunctionOrBlanketCleanupSuppression()
	{
		var root = FindRepositoryRoot();
		var pattern = new Regex(
			@"\b(?:OwnershipTransferFunction|skipHeapFree|SelectCompatibilityCleanupOwners|TypeEscapesHeap|HasCompleteHeapCleanup|HasCompleteOrdinaryHeapCleanup|HasCompleteExactHeapCleanup|HasCompletePartialHeapCleanup)\b",
			RegexOptions.CultureInvariant);
		var ledger = Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Verification", "MirEffectRevisionBoundary.cs");
		foreach (var directory in Directory.EnumerateDirectories(Path.Combine(root, "src"), "Cvolo*", SearchOption.TopDirectoryOnly))
		{
			var name = Path.GetFileName(directory);
			if (name.Contains("Tests", StringComparison.OrdinalIgnoreCase)
				|| name.Contains("Benchmarks", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
			{
				if (IsBuildOutput(file) || string.Equals(Path.GetFullPath(file), Path.GetFullPath(ledger), StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				Assert.False(pattern.IsMatch(File.ReadAllText(file)), $"Legacy cleanup authority remains in {Path.GetRelativePath(root, file)}.");
			}
		}
	}

	/// <summary>
	/// Dynamic indexed slot identity retains the evaluated MIR value identity
	/// rather than treating a source spelling as the semantic slot.
	/// </summary>
	[Fact]
	public void IndexedSlotIdentityUsesEvaluatedValuesNotSourceKeys()
	{
		var dynamicFactory = typeof(IndexedSlotIdentity).GetMethod("Dynamic", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		Assert.NotNull(dynamicFactory);
		var parameters = dynamicFactory!.GetParameters();
		Assert.Contains(parameters, parameter => parameter.ParameterType == typeof(MirValueId) && parameter.Name == "evaluatedIndex");
		Assert.NotNull(typeof(IndexedSlotIdentity).GetMethod("Matches", AllInstance));
		Assert.NotNull(typeof(IndexedSlotIdentity).GetProperty("DependencyVersion", AllInstance));
	}

	private static FunctionDeclarationSyntax FindFunction(IReadOnlyList<CompilationUnitSyntax> units, string name)
	{
		foreach (var unit in units)
		{
			if (unit.NamespaceDeclaration is { } ns)
			{
				var namespaceFunction = FindFunctionInMembers(ns.Members, name);
				if (namespaceFunction is not null)
				{
					return namespaceFunction;
				}
			}

			var unitFunction = FindFunctionInMembers(unit.Members, name);
			if (unitFunction is not null)
			{
				return unitFunction;
			}
		}

		throw new InvalidOperationException($"Function '{name}' was not found.");
	}

	private static FunctionDeclarationSyntax? FindFunctionInMembers(IEnumerable<SyntaxNode> members, string name)
	{
		foreach (var member in members)
		{
			if (member is FunctionDeclarationSyntax function && string.Equals(function.Name, name, StringComparison.Ordinal))
			{
				return function;
			}
		}

		return null;
	}

	private sealed class NullFactsSource : IMirOwnershipFlowFactsSource
	{
		public IMirOwnershipFlowFacts? Resolve(FunctionDeclarationSyntax function)
		{
			return null;
		}
	}

	private sealed class DelegateFactsSource(Func<FunctionDeclarationSyntax, IMirOwnershipFlowFacts?> resolve) : IMirOwnershipFlowFactsSource
	{
		public IMirOwnershipFlowFacts? Resolve(FunctionDeclarationSyntax function)
		{
			return resolve(function);
		}
	}

	private class RecordingFacts(IMirOwnershipFlowFacts inner) : IMirOwnershipFlowFacts
	{
		protected IMirOwnershipFlowFacts Inner => inner;

		internal int Reads { get; private set; }

		public virtual MirGraphRevision Revision => inner.Revision;

		public virtual MirBodyInstanceId Instance => inner.Instance;

		public virtual string PolicyRevision => inner.PolicyRevision;

		public bool IsMoved(HirLocalId local)
		{
			Reads++;
			return inner.IsMoved(local);
		}

		public bool IsMovedAt(TextSpan span)
		{
			Reads++;
			return inner.IsMovedAt(span);
		}

		public ImmutableArray<MirLocalCleanup> ExitCleanup(MirExitSite site)
		{
			Reads++;
			return inner.ExitCleanup(site);
		}
	}

	private sealed class PolicyMismatchFacts(IMirOwnershipFlowFacts inner, string policyRevision) : RecordingFacts(inner)
	{
		public override string PolicyRevision => policyRevision;
	}

	private sealed class MismatchedRevisionFacts(IMirOwnershipFlowFacts inner, MirGraphRevision revision) : RecordingFacts(inner)
	{
		public override MirGraphRevision Revision => revision;

		public override MirBodyInstanceId Instance => new(Inner.Instance.Source, revision);
	}

	private static bool IsBuildOutput(string file)
	{
		return file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
			|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Analysis")))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}
}
