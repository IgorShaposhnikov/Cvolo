using Cvolo.Analysis;

namespace Cvolo.Tests;

public sealed class MonomorphizationIdentityTests
{
	[Fact]
	public void CanonicalKey_ComposesDefinitionAndOrderedTypeArguments()
	{
		var identity = MonomorphizationIdentity.For("Bank.IO.Make", ["Point", "int"]);
		Assert.Equal("Bank.IO.Make<Point,int>", identity.CanonicalKey);
	}

	[Fact]
	public void CanonicalKey_DistinguishesDefinitionsWithTheSameArguments()
	{
		var first = MonomorphizationIdentity.For("Bank.IO.Make", ["Point"]);
		var second = MonomorphizationIdentity.For("Bank.Other.Make", ["Point"]);

		Assert.NotEqual(first.CanonicalKey, second.CanonicalKey);
	}

	[Fact]
	public void CanonicalKey_DistinguishesArgumentOrder()
	{
		var first = MonomorphizationIdentity.For("Bank.IO.Pair", ["int", "bool"]);
		var second = MonomorphizationIdentity.For("Bank.IO.Pair", ["bool", "int"]);

		Assert.NotEqual(first.CanonicalKey, second.CanonicalKey);
	}

	[Fact]
	public void CanonicalKey_IsLinkageSpellingNotSemanticEvidenceIdentity()
	{
		var firstLinkage = MonomorphizationIdentity.For("Demo.Use", ["int"]).CanonicalKey;
		var secondLinkage = MonomorphizationIdentity.For("Demo.Use", ["int"]).CanonicalKey;
		Assert.Equal(firstLinkage, secondLinkage);

		var universe = new Cvolo.Analysis.Symbols.Base.TypeUniverse();
		var definition = universe.AllocateDeclaration(stableToken: "namespace:Demo:declaration:function:Use");
		var instance = Cvolo.Analysis.Symbols.Base.TypeIdentity.Constructed(
			definition, [Cvolo.Analysis.Symbols.Base.TypeSymbol.Int]);
		var first = Cvolo.Analysis.Symbols.Base.TypeIdentity.WithEvidence(instance,
			[Cvolo.Analysis.Symbols.Base.TypeIdentity.ForStableToken("requirement:Demo.IAlpha")]);
		var second = Cvolo.Analysis.Symbols.Base.TypeIdentity.WithEvidence(instance,
			[Cvolo.Analysis.Symbols.Base.TypeIdentity.ForStableToken("requirement:Demo.IBeta")]);

		Assert.NotEqual(first, second);
		Assert.True(first.TryGetExternalKey(out var firstKey));
		Assert.True(second.TryGetExternalKey(out var secondKey));
		Assert.NotEqual(firstKey, secondKey);
		Assert.DoesNotContain(firstLinkage, firstKey, StringComparison.Ordinal);
	}
}
