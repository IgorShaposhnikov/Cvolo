namespace Cvolo.Tests.Generics;

/// <summary>
/// Locks the G7 retirement ledger to the actual structured specialization boundary:
/// name-based and string-based projections remain documented compatibility/display
/// consumers and never become semantic identity or evidence authorities.
/// </summary>
public sealed class RetirementLedgerTests
{
	[Fact]
	public void RetirementLedgerDocumentsEveryCompatibilityConsumer()
	{
		var root = FindRepositoryRoot();
		var ledgerPath = Path.Combine(root, "docs", "architecture", "INC11.4-Retirement-Ledger.md");
		var ledger = File.ReadAllText(ledgerPath);
		foreach (var required in new[]
		{
			"MonomorphizationIdentity",
			"MonomorphizationStates",
			"IsMonomorphizationReady",
			"GetEvidenceSpecializationName",
			"QuerySubstitutedSignature",
			"GenericSubstitution.GetLexicalArguments",
			"GetSpecializationEvidenceKeys",
			"ImportedGenericTemplateBodyUnavailable",
		})
		{
			Assert.Contains(required, ledger, StringComparison.Ordinal);
		}
	}

	[Fact]
	public void StructuredKeysOwnSemanticIdentityAndEvidenceAuthority()
	{
		var sourceRoot = Path.Combine(FindRepositoryRoot(), "src");
		var callable = Read(sourceRoot, "Cvolo.Analysis/BindingContext.CallableSpecializations.cs");
		Assert.Contains("private readonly Dictionary<TypeIdentity, FunctionSymbol> _functionSpecializations", callable, StringComparison.Ordinal);
		Assert.Contains("key.IsEvidenceKey", callable, StringComparison.Ordinal);
		Assert.Contains("key.TryGetExternalKey", callable, StringComparison.Ordinal);
		Assert.DoesNotContain("GetEvidenceSpecializationName", callable, StringComparison.Ordinal);

		var identity = Read(sourceRoot, "Cvolo.Analysis/Resolution/MonomorphizationIdentity.cs");
		Assert.Contains("not a semantic identity", identity, StringComparison.OrdinalIgnoreCase);

		var instantiator = Read(sourceRoot, "Cvolo.Analysis/Resolution/GenericFunctionInstantiator.cs");
		Assert.Contains("GetFunctionSpecializationKey", instantiator, StringComparison.Ordinal);
		Assert.Contains("MonomorphizationIdentity.For", instantiator, StringComparison.Ordinal);

		var binding = Read(sourceRoot, "Cvolo.Analysis/BindingContext.cs");
		Assert.Contains("private static readonly QueryDefinition<SignatureSubstitutionKey, string> SignatureSubstitution", binding, StringComparison.Ordinal);
		Assert.DoesNotContain("SubstituteTypeString", binding, StringComparison.Ordinal);
	}

	[Fact]
	public void ToolingDisplaysConcreteSignaturesAndEvidenceWithoutStringCaches()
	{
		var sourceRoot = Path.Combine(FindRepositoryRoot(), "src");
		var signatureHelp = Read(sourceRoot, "Cvolo.Compiler.Tooling/Internal/SignatureHelpService.cs");
		Assert.Contains("TryDisplayIdentity", signatureHelp, StringComparison.Ordinal);
		Assert.Contains("GetSpecializationEvidenceDisplay", signatureHelp, StringComparison.Ordinal);
		Assert.Contains("BuildTemplateSignature", signatureHelp, StringComparison.Ordinal);
		Assert.DoesNotContain("QuerySubstitutedSignature", signatureHelp, StringComparison.Ordinal);
	}

	private static string Read(string sourceRoot, string relativePath)
	{
		var path = Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
		Assert.True(File.Exists(path), $"Expected production source '{relativePath}'.");
		return File.ReadAllText(path);
	}

	private static string FindRepositoryRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "docs")))
			directory = directory.Parent;

		Assert.NotNull(directory);
		return directory!.FullName;
	}
}
