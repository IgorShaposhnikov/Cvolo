using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Checks semantic owner selection and specialization reuse for generic extension members.
/// </summary>
public sealed class GenericExtensionIdentityTests : CompilerTestBase
{
	private const string FileName = "Generics/Templates/GenericExtensionIdentity.cvl";

	/// <summary>
	/// Lookup must not treat a different nominal declaration with the same display name as
	/// the registered extension owner. Transparent aliases retain the original owner identity.
	/// </summary>
	[Fact]
	public void GenericExtensionLookupRequiresTheRegisteredOwnerIdentity()
	{
		var (_, context) = AnalyzeProject(FileName);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var owner = context.StructTypes["ScaleBox"];
		var sameSpelling = new StructTypeSymbol(owner.Name, []);
		var unit = context.SymbolUnits[owner.Name];

		Assert.Single(context.GetGenericExtensionMethodTemplates(owner, unit, "Scale"));
		Assert.Empty(context.GetGenericExtensionMethodTemplates(sameSpelling, unit, "Scale"));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name.StartsWith("ScaleBox.Scale<", StringComparison.Ordinal)));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name.StartsWith("OtherBox.Scale<", StringComparison.Ordinal)));
	}

	/// <summary>
	/// Identical type arguments on distinct owners select their respective bodies, while
	/// spelling an argument through an alias reuses the same specialization.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericExtensionSpecializationsExecuteSelectedBodies(string optimization)
	{
		var (exitCode, stdout, stderr) = RunCompiler(FileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, FileName);

		var (runCode, output) = ExecuteBinary("GenericExtensionIdentity", "Generics/Templates");
		Assert.Equal(0, runCode);
		Assert.Equal("14:14:27", output.Trim());
	}
	/// <summary>
	/// Explicit generic member selection excludes ordinary overloads and does not demand
	/// the losing declaration's body, even after a prior concrete call.
	/// </summary>
	[Fact]
	public void GenericMemberRankingCommitsOnlyWinningCandidate()
	{
		var (_, context) = AnalyzeProject("Generics/Templates/GenericMemberCandidateRanking.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name.StartsWith("Box.Read<int>", StringComparison.Ordinal)));
	}

	/// <summary>
	/// Overloaded generic extension siblings receive deterministic linkage discrimination
	/// and stable external identity across independent analyses.
	/// </summary>
	[Fact]
	public void ExtensionOverloadSiblingIdentityIsDeterministic()
	{
		const string file = "Generics/Templates/GenericMemberCandidateRanking.cvl";
		var (_, first) = AnalyzeProject(file);
		var (_, second) = AnalyzeProject(file);
		Assert.False(first.Diagnostics.HasErrors, string.Join(Environment.NewLine, first.Diagnostics.Diagnostics));
		Assert.False(second.Diagnostics.HasErrors, string.Join(Environment.NewLine, second.Diagnostics.Diagnostics));
		var firstName = Assert.Single(first.MonomorphizedFunctions.Keys, name => name.StartsWith("Box.Read<int>", StringComparison.Ordinal));
		var secondName = Assert.Single(second.MonomorphizedFunctions.Keys, name => name.StartsWith("Box.Read<int>", StringComparison.Ordinal));
		Assert.Equal(firstName, secondName);
		Assert.Contains("$overload$", firstName);
		Assert.True(first.TryGetSpecializationExternalKey(first.MonomorphizedFunctions[firstName], out var firstKey));
		Assert.True(second.TryGetSpecializationExternalKey(second.MonomorphizedFunctions[secondName], out var secondKey));
		Assert.Equal(firstKey, secondKey);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericMemberRankingExecutesEffectiveSignature(string optimization)
	{
		const string file = "Generics/Templates/GenericMemberCandidateRanking.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("GenericMemberCandidateRanking", "Generics/Templates");
		Assert.Equal(0, runCode);
		Assert.Equal("42:42:7", output.Trim());
	}

	/// <summary>
	/// Lowering clones source declarations even when their bodies have no foreach.
	/// An ordinary extension retains its exact symbol across that boundary.
	/// </summary>
	[Fact]
	public void LoweredExtensionDeclarationRetainsItsBoundSymbol()
	{
		var (units, context) = AnalyzeProject("Generics/Templates/GenericMemberCandidateRanking.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = units.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>()
			.SelectMany(extension => extension.Methods)
			.Single(method => method.Name == "Read" && method.GenericParameters.Count == 0);
		var symbol = context.FindDeclaredExtensionSymbol(original);
		Assert.NotNull(symbol);
		var rewriter = new Cvolo.Syntax.Rewriters.ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding);
		var lowered = (Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax)rewriter.Rewrite(original);
		Assert.NotSame(original, lowered);
		Assert.Same(symbol, context.FindDeclaredExtensionSymbol(lowered));
	}

}
