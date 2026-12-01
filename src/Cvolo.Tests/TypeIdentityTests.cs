using Cvolo.Analysis;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Tests;

/// <summary>
/// Verifies semantic equality independently of display spelling, declaration completion and storage.
/// </summary>
public sealed class TypeIdentityTests
{
	[Fact]
	public void NominalDeclarationsWithIdenticalNamesRemainDistinct()
	{
		var first = new StructTypeSymbol("Box", []);
		var second = new StructTypeSymbol("Box", []);
		Assert.NotEqual<TypeSymbol>(first, second);
		Assert.NotEqual<object>(first, second);
		Assert.Equal(2, new HashSet<TypeSymbol> { first, second }.Count);
	}

	[Fact]
	public void CompoundIdentityUsesReferentAndQualifier()
	{
		var first = new StructTypeSymbol("Box", []);
		var second = new StructTypeSymbol("Box", []);
		var reference = new PointerTypeSymbol(first, false);
		var equivalent = new PointerTypeSymbol(first, false);

		Assert.Equal<TypeSymbol>(reference, equivalent);
		Assert.Equal(reference.GetHashCode(), equivalent.GetHashCode());
		Assert.NotEqual<TypeSymbol>(reference, new PointerTypeSymbol(first, true));
		Assert.NotEqual<TypeSymbol>(reference, new PointerTypeSymbol(second, false));
		Assert.NotEqual<TypeSymbol>(reference, new RawPointerTypeSymbol(first));
		Assert.Equal<TypeSymbol>(new ArrayTypeSymbol(first, 2), new ArrayTypeSymbol(first, 2));
		Assert.NotEqual<TypeSymbol>(new ArrayTypeSymbol(first, 2), new ArrayTypeSymbol(first, 3));
		Assert.NotEqual<TypeSymbol>(new SliceTypeSymbol(first), new SliceTypeSymbol(second));
	}

	[Fact]
	public void ParameterIdentityIsScopedToItsOwner()
	{
		var context = new BindingContext();
		context.PushGenericScope("struct", "First", ["T"]);
		var first = context.ResolveType("T");
		Assert.Equal(first, context.ResolveType("T"));
		var firstArray = context.ResolveType("T[2]");
		context.PushGenericScope("struct", "Second", ["T"]);
		Assert.NotEqual(first, context.ResolveType("T"));
		Assert.NotEqual(firstArray, context.ResolveType("T[2]"));
		context.PopGenericScope();
		Assert.Equal(first, context.ResolveType("T"));
		Assert.Equal(firstArray, context.ResolveType("T[2]"));
		context.PopGenericScope();
	}

	[Fact]
	public void CompletingDeclarationDoesNotChangeHash()
	{
		var symbol = new StructTypeSymbol("Box", []);
		symbol.MarkLayoutIncomplete();
		var reference = new PointerTypeSymbol(symbol, false);
		var keys = new HashSet<TypeSymbol> { symbol, reference };

		symbol.PopulateFields([new StructFieldSymbol("value", TypeSymbol.Int)]);
		Assert.Contains(symbol, keys);
		Assert.Contains(new PointerTypeSymbol(symbol, false), keys);
	}
}
