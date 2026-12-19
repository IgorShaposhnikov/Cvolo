using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Tests;

/// <summary>
/// Covers the independent type-fact predicates over delegates. Value containment,
/// reader exposure, return provenance and mutable borrow capability answer different
/// questions and must not collapse into one recursive flag.
/// </summary>
public sealed class DelegateTypeFactsTests
{
	private static readonly DelegateTypeSymbol Handler = new(
		"Handler",
		TypeSymbol.Int,
		[new ParameterSymbol("value", TypeSymbol.Int)],
		[], [],
		isNative: false,
		callingConvention: null);

	private static void AssertFacts(
		TypeSymbol type,
		bool containsSafeDelegate,
		bool mayExposeSafeDelegate,
		bool provenanceIndependentReturn,
		bool mutableBorrowCapability)
	{
		Assert.Equal(containsSafeDelegate, DelegateTypeHelpers.ContainsSafeDelegate(type));
		Assert.Equal(mayExposeSafeDelegate, DelegateTypeHelpers.MayExposeSafeDelegate(type));
		Assert.Equal(provenanceIndependentReturn, DelegateTypeHelpers.IsProvenanceIndependentReturn(type));
		Assert.Equal(mutableBorrowCapability, DelegateTypeHelpers.ContainsMutableBorrowCapability(type));
	}

	/// <summary>
	/// Scalars contain no delegate, expose none and are valid return shapes.
	/// </summary>
	[Fact]
	public void ScalarHasNoDelegateFacts()
	{
		AssertFacts(TypeSymbol.Int, containsSafeDelegate: false, mayExposeSafeDelegate: false,
			provenanceIndependentReturn: true, mutableBorrowCapability: false);
	}

	/// <summary>
	/// A safe delegate is a contained and exposable value but not a valid return or mutable borrow.
	/// </summary>
	[Fact]
	public void SafeDelegateIsContainedAndExposedButNotReturnable()
	{
		AssertFacts(Handler, containsSafeDelegate: true, mayExposeSafeDelegate: true,
			provenanceIndependentReturn: false, mutableBorrowCapability: false);
	}

	/// <summary>
	/// Read-only and mutable references expose the delegate but do not contain it physically.
	/// </summary>
	[Fact]
	public void ReferencesExposeButDoNotContainDelegate()
	{
		AssertFacts(new PointerTypeSymbol(Handler, isMutable: false), containsSafeDelegate: false,
			mayExposeSafeDelegate: true, provenanceIndependentReturn: false, mutableBorrowCapability: false);
		AssertFacts(new PointerTypeSymbol(Handler, isMutable: true), containsSafeDelegate: false,
			mayExposeSafeDelegate: true, provenanceIndependentReturn: false, mutableBorrowCapability: true);
	}

	/// <summary>
	/// A slice descriptor does not contain the element by value, but reading it may expose
	/// the delegate and a slice always carries mutable borrow capability.
	/// </summary>
	[Fact]
	public void SlicesExposeWithoutContaining()
	{
		AssertFacts(new SliceTypeSymbol(Handler), containsSafeDelegate: false,
			mayExposeSafeDelegate: true, provenanceIndependentReturn: false, mutableBorrowCapability: true);
		AssertFacts(new SliceTypeSymbol(TypeSymbol.Int), containsSafeDelegate: false,
			mayExposeSafeDelegate: false, provenanceIndependentReturn: false, mutableBorrowCapability: true);
	}

	/// <summary>
	/// Fixed arrays contain elements by value while aggregates expose and contain recursively.
	/// </summary>
	[Fact]
	public void AggregatesPreserveContainmentAndExposure()
	{
		AssertFacts(new ArrayTypeSymbol(Handler, 2), containsSafeDelegate: true,
			mayExposeSafeDelegate: true, provenanceIndependentReturn: false, mutableBorrowCapability: false);
		AssertFacts(new StructTypeSymbol("Box", [new StructFieldSymbol("Callback", Handler)]),
			containsSafeDelegate: true, mayExposeSafeDelegate: true,
			provenanceIndependentReturn: false, mutableBorrowCapability: false);
		AssertFacts(new StructTypeSymbol("RefBox", [new StructFieldSymbol("Value", new PointerTypeSymbol(TypeSymbol.Int, isMutable: false))]),
			containsSafeDelegate: false, mayExposeSafeDelegate: false,
			provenanceIndependentReturn: false, mutableBorrowCapability: false);
	}

	/// <summary>
	/// Raw pointers follow the unrelated unsafe pointer policy and expose no safe capability here.
	/// </summary>
	[Fact]
	public void RawPointerCarriesNoSafeDelegateFact()
	{
		AssertFacts(new RawPointerTypeSymbol(Handler), containsSafeDelegate: false,
			mayExposeSafeDelegate: false, provenanceIndependentReturn: true, mutableBorrowCapability: false);
	}
}
