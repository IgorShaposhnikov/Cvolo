using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests;

/// <summary>
/// Closure checks for target-aware native integer width, status-aware
/// recursive type predicates, and sealed binding target facts.
/// </summary>
public sealed class TargetAndTypeFactContractTests
{
	[Fact]
	public void NativeIntegerWidthRequiresTheSelectedTarget()
	{
		Assert.Throws<InvalidOperationException>(() => TypeSymbol.IntegerBitWidth(TypeSymbol.NInt));
		Assert.Throws<InvalidOperationException>(() => TypeSymbol.IntegerBitWidth(TypeSymbol.NUInt));

		var target32 = TargetContext.Create("i686-pc-windows-msvc", 4);
		Assert.Equal(32, target32.GetIntegerBitWidth(TypeSymbol.NInt));
		Assert.Equal(32, target32.GetIntegerBitWidth(TypeSymbol.NUInt));

		var target64 = TargetContext.Create("x86_64-pc-windows-msvc", 8);
		Assert.Equal(64, target64.GetIntegerBitWidth(TypeSymbol.NInt));
		Assert.Equal(64, target64.GetIntegerBitWidth(TypeSymbol.NUInt));

		var expression = new BinaryExpressionSyntax(default,
			new IntegerLiteralExpressionSyntax(default, 1, "nint"),
			"+",
			new IntegerLiteralExpressionSyntax(default, 1, "nint"));
		Assert.Null(BinaryExpressionBinder.BindNumericBuiltin(expression, TypeSymbol.NInt, TypeSymbol.NInt));
		var result = ConstantExpressionEvaluator.Evaluate(expression, null, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(result.Value is ConstantUnsupported or ConstantDependent, $"Unexpected result {result.Value.GetType().Name}.");
	}

	/// <summary>
	/// Native integer and enum storage facts follow the selected 32-bit or 64-bit target,
	/// including natural padding in sequential aggregate plans.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-windows-msvc", 4)]
	[InlineData("x86_64-pc-windows-msvc", 8)]
	public void TargetWidthsDriveNativeIntegerEnumAndAggregateStorage(string triple, int pointerBytes)
	{
		var target = TargetContext.Create(triple, pointerBytes);
		var service = new TypeLayoutService(target);
		var expectedPointerLayout = new TypeLayout(pointerBytes, pointerBytes);
		var status = new EnumTypeSymbol("Status", [new("Ready", 0), new("Running", 1)], TypeSymbol.NInt);
		var small = new EnumTypeSymbol("Small", [new("Off", 0), new("On", 1)], TypeSymbol.Int);
		var padded = new StructTypeSymbol("Padded",
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Pointer", TypeSymbol.NInt),
			new StructFieldSymbol("Tail", TypeSymbol.Byte)
		])
		{
			IsSequentialLayout = true
		};

		Assert.Equal(pointerBytes * 8, target.GetIntegerBitWidth(TypeSymbol.NInt));
		Assert.Equal(pointerBytes * 8, target.GetIntegerBitWidth(TypeSymbol.NUInt));
		Assert.Equal(expectedPointerLayout, service.GetLayout(TypeSymbol.NInt));
		Assert.Equal(expectedPointerLayout, service.GetLayout(TypeSymbol.NUInt));
		Assert.Equal(expectedPointerLayout, service.GetLayout(status));
		Assert.Equal(new TypeLayout(4, 4), service.GetLayout(small));

		var plan = service.GetStructPlan(padded);
		Assert.Equal(pointerBytes == 4 ? 12L : 24L, plan.Size);
		Assert.Equal(pointerBytes, plan.Alignment);
		Assert.Equal(0L, plan.Offset("Kind"));
		Assert.Equal((long)pointerBytes, plan.Offset("Pointer"));
		Assert.Equal((long)pointerBytes * 2, plan.Offset("Tail"));
	}

	[Fact]
	public void TypePredicatesKeepDependentOutcomesSeparateFromFalse()
	{
		var dependent = new TypeParameterSymbol("T");
		Assert.Equal(TypeFactStatus.Dependent, DelegateTypeHelpers.IsProvenanceIndependentReturnStatus(dependent));
		Assert.Equal(TypeFactStatus.Dependent, DelegateTypeHelpers.ContainsMutableBorrowCapabilityStatus(dependent));
		Assert.Equal(TypeFactStatus.Dependent, DelegateTypeHelpers.ContainsSafeDelegateStatus(dependent));
		Assert.Equal(TypeFactStatus.Dependent, DelegateTypeHelpers.MayExposeSafeDelegateStatus(dependent));
		Assert.Equal(TypeFactStatus.Dependent, DelegateTypeHelpers.IsDelegateEscapingStoreDestinationStatus(dependent));

		Assert.Equal(TypeFactStatus.False, DelegateTypeHelpers.ContainsSafeDelegateStatus(TypeSymbol.Int));
		Assert.Equal(TypeFactStatus.False, DelegateTypeHelpers.MayExposeSafeDelegateStatus(TypeSymbol.Int));
		Assert.Equal(TypeFactStatus.False, DelegateTypeHelpers.ContainsMutableBorrowCapabilityStatus(TypeSymbol.Int));
	}

	[Fact]
	public void BindingTargetFactsCannotMutateAfterPublication()
	{
		var context = new Binder().Context;
		_ = context.Target;
		Assert.Throws<InvalidOperationException>(() => context.NativePointerBytes = 4);
		Assert.Throws<InvalidOperationException>(() => context.ConfigureTarget(TargetContext.Create("i686-pc-windows-msvc", 4)));
	}

	/// <summary>
	/// An unsupported target produces an explicit unsupported layout result rather than a
	/// fabricated concrete or invalid concrete answer.
	/// </summary>
	[Fact]
	public void UnsupportedTargetReportsUnsupportedLayoutStatus()
	{
		var service = new TypeLayoutService(TargetContext.Create("aarch64-unknown-none", 8));
		var result = service.QueryLayout(new TypeParameterSymbol("T"));
		Assert.Equal(TypeLayoutStatus.Unsupported, result.Status);
		Assert.Null(result.Layout);
		Assert.False(service.TryGetLayout(TypeSymbol.Int, out _));
	}
}
