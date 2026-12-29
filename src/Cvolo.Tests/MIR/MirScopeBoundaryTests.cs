using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Core.AST.Base;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Static exclusion boundary: excluded source and runtime features have no
/// activation hooks in any production assembly, the permission seam for
/// shared borrowing remains disabled, and the typed retirement ledger is
/// complete with deferred compatibility cutover ownership.
/// </summary>
public sealed class MirScopeBoundaryTests
{
	private static readonly string[] ExcludedFeatureMarkers =
	[
		"PackageAliasSyntax",
		"PackageAliasGrammar",
		"SharedRefvar",
		"SharedRefVar",
		"ReferenceCounted",
		"GarbageCollector",
		"CompileTimeExecut",
		"ConstGeneric",
		"ConstPackGeneric",
		"PackGeneric",
		"ReflectionFeature",
		"ReflectionSyntax",
		"TheoremProver",
		"NewEra",
		"RuntimeLock"
	];

	private static readonly string[] BaselineSyntaxKinds =
	[
		"CompilationUnit", "Attribute", "FunctionDeclaration", "ExternDeclaration",
		"Parameter", "BlockStatement", "ReturnStatement", "ExpressionStatement",
		"CallExpression", "StringLiteralExpression", "CharLiteralExpression",
		"IntegerLiteralExpression", "IdentifierExpression", "VariableDeclaration",
		"VariableAssignment", "BinaryExpression", "UnaryExpression", "IfStatement",
		"WhileStatement", "ForStatement", "ForEachStatement", "StructDeclaration",
		"ExtensionDeclaration", "DestructorDeclaration", "OperatorDeclaration",
		"GlobalVariableDeclaration", "ConstructorDeclaration", "DoubleLiteralExpression",
		"BooleanLiteralExpression", "NullLiteralExpression", "MemberAccessExpression",
		"StructInitializationExpression", "BorrowExpression", "HeapAllocationExpression",
		"HeapArrayAllocationExpression", "IndexExpression", "ArrayInitializationExpression",
		"ArrayReplicationExpression", "ParenthesizedStructInitializerExpression",
		"InterpolatedStringExpression", "TernaryExpression", "CoalesceExpression",
		"OptionalChainExpression", "UsingDirective", "ExposeUsingDirective",
		"NamespaceDeclaration", "UnsafeBlockStatement", "UnionDeclaration", "UnionField",
		"EnumDeclaration", "EnumVariant", "VoidLiteralExpression", "SwitchStatement",
		"SwitchCase", "InterfaceDeclaration", "InterfaceMember", "ProtocolDeclaration",
		"ProtocolMember", "DefaultExpression", "IsPatternExpression", "TypeAliasDeclaration",
		"DeferStatement", "BreakStatement", "ContinueStatement", "LabeledBlockStatement",
		"TryStatement", "CatchClause", "CatchExpression", "CatchLambdaExpression",
		"ExternBlock", "ExternBlockFunction", "ExposeExternBlock", "AsmExpression",
		"AsmOperand", "NameOfExpression", "TypeOfExpression", "SizeOfExpression",
		"AlignOfExpression", "OffsetOfExpression", "DelegateDeclaration",
		"DelegateBlockDeclaration", "LambdaExpression", "LambdaParameter"
	];

	private static readonly Regex PrematureActivation = new(
		@"(?:SharedPolicySeam\.Activated|ThreadAuthorization\.CrossThreadAuthorized)\s*=\s*true\b",
		RegexOptions.Compiled | RegexOptions.CultureInvariant);

	[Fact]
	public void ExcludedFeaturesHaveNoActivationHooks()
	{
		AssertProductionSourcesHaveNoExcludedMarkers(
		[
			Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Analysis"),
			Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM"),
			Path.Combine(FindRepositoryRoot(), "src", "Cvolo", "Drivers")
		]);
	}

	[Fact]
	public void ExcludedFeaturesHaveNoActivationHooksAcrossProductionAssemblies()
	{
		AssertProductionSourcesHaveNoExcludedMarkers(FindProductionRoots());
	}

	[Fact]
	public void NoNewSyntaxKindOrPublicSyntaxWasAdded()
	{
		Assert.Equal(BaselineSyntaxKinds, Enum.GetNames<SyntaxKind>());
		Assert.NotEmpty(HirSyntaxCoverageManifest.SyntaxKinds);
		Assert.All(HirSyntaxCoverageManifest.SyntaxKinds, row =>
		{
			Assert.True(Enum.IsDefined(row.Kind));
			Assert.False(string.IsNullOrWhiteSpace(row.MirLowering));
			Assert.False(string.IsNullOrWhiteSpace(row.VerifierRule));
		});
	}

	[Fact]
	public void SharedAndRuntimePolicySeamsRemainDisabled()
	{
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.True(OwnershipPolicyTable.IsClosed());
		Assert.True(EffectPolicyTable.IsClosed());
		Assert.False(SharedPolicySeam.Activated);
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.True(SharedPolicySeam.IsCrosswalkClosed());
		Assert.False(ThreadAuthorization.CrossThreadAuthorized);
		Assert.False(ThreadAuthorization.IsThreadAuthorizationThreadSafe);
		var requirements = ThreadAuthorizationRequirements.NotEstablished;
		Assert.True(requirements.IsClosed);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, requirements.Outcome);
		Assert.False(ThreadAuthorization.IsPermitted(requirements));
		var current = ThreadAuthorization.CurrentRequirements(
			ThreadOperationContext.CrossThreadAccess,
			ThreadEffectAuthority.ReadOnlyBorrow,
			ThreadRegionVisibility.CaptureRegion,
			retainsBeyondInvocation: true);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, current.Outcome);
		Assert.False(ThreadAuthorization.IsPermitted(current));
		Assert.All(OwnershipPolicyTable.Rows.Where(row => row.Gate == OwnershipPolicyGate.Shared),
			row => Assert.False(row.IsApproved));
		Assert.All(EffectPolicyTable.Rows.Where(row => row.Gate == OwnershipPolicyGate.Shared),
			row => Assert.False(row.IsApproved));
		Assert.False(global::Cvolo.Analysis.Effects.EffectTrustPolicy.CanGrantNoAlias(
			global::Cvolo.Analysis.Effects.EffectTrustAuthority.VerifiedCompilerPackageMetadata, "package"));
		Assert.False(global::Cvolo.Analysis.Effects.EffectTrustPolicy.CanGrantThreadAuthorization(
			global::Cvolo.Analysis.Effects.EffectTrustAuthority.VerifiedCompilerPackageMetadata, "package"));
		Assert.False(global::Cvolo.Analysis.Effects.EffectTrustPolicy.CanGrantSharedBorrow(
			global::Cvolo.Analysis.Effects.EffectTrustAuthority.VerifiedCompilerPackageMetadata, "package"));
	}

	[Fact]
	public void ExcludedFeatureFlagsAreNotPrematurelyActivated()
	{
		var roots = FindProductionRoots();
		var files = EnumerateProductionFiles(roots);
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			Assert.False(PrematureActivation.IsMatch(source),
				$"Premature feature activation assignment in {file}.");
		}

		const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
		var sharedFlag = typeof(SharedPolicySeam).GetField("Activated", flags);
		Assert.NotNull(sharedFlag);
		Assert.Equal(false, sharedFlag!.GetValue(null));
		var threadFlag = typeof(ThreadAuthorization).GetField("CrossThreadAuthorized", flags);
		Assert.NotNull(threadFlag);
		Assert.Equal(false, threadFlag!.GetValue(null));
	}

	[Fact]
	public void ClosedPolicyAndRetirementBoundaryAreComplete()
	{
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.DeferredAuthoritiesAwaitCutover());
		Assert.All(MirRetirementLedger.Entries, entry =>
		{
			Assert.False(string.IsNullOrWhiteSpace(entry.Helper));
			Assert.False(string.IsNullOrWhiteSpace(entry.Owner));
			Assert.False(string.IsNullOrWhiteSpace(entry.Contract));
			Assert.False(string.IsNullOrWhiteSpace(entry.Replacement));
			Assert.True(Enum.IsDefined(entry.Disposition));
			Assert.True(Enum.IsDefined(entry.Gate));
			Assert.True(Enum.IsDefined(entry.CutoverOwner));
			Assert.True(Enum.IsDefined(entry.Milestone));
		});
	}

	[Fact]
	public void NoPostClosureSourceSyntaxWasAdded()
	{
		Assert.NotEmpty(HirSyntaxCoverageManifest.SyntaxKinds);
		Assert.All(HirSyntaxCoverageManifest.SyntaxKinds, row =>
		{
			Assert.True(Enum.IsDefined(row.Kind));
			Assert.False(string.IsNullOrWhiteSpace(row.MirLowering));
			Assert.False(string.IsNullOrWhiteSpace(row.VerifierRule));
		});
	}

	private static string[] FindProductionRoots()
	{
		var sourceRoot = Path.Combine(FindRepositoryRoot(), "src");
		return Directory.EnumerateDirectories(sourceRoot, "Cvolo*", SearchOption.TopDirectoryOnly)
			.Where(directory =>
			{
				var name = Path.GetFileName(directory);
				return !name.Contains("Tests", StringComparison.OrdinalIgnoreCase)
					&& !name.Contains("Benchmarks", StringComparison.OrdinalIgnoreCase);
			})
			.Where(Directory.Exists)
			.ToArray();
	}

	private static string[] EnumerateProductionFiles(IEnumerable<string> roots)
	{
		return roots.SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			.ToArray();
	}

	private static void AssertProductionSourcesHaveNoExcludedMarkers(IEnumerable<string> roots)
	{
		var files = EnumerateProductionFiles(roots);
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			foreach (var marker in ExcludedFeatureMarkers)
			{
				Assert.DoesNotContain(marker, source, StringComparison.Ordinal);
			}
		}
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
