using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// A producer-published union layout is persisted, validated and consumed as the
/// authoritative representation instead of being recomputed from rehydrated API syntax.
/// </summary>
public sealed class PackageUnionLayoutCompatibilityTests
{
	private const string Source = "namespace Layout; union Choice { int Number; long Wide; }";

	[Theory]
	[InlineData("x86_64-pc-windows-msvc")]
	[InlineData("x86_64-unknown-linux-gnu")]
	public void ProducerUnionLayoutRoundTripsThroughConsumer(string target)
	{
		var (metadata, expected) = ProducerMetadata(target);
		var persisted = Assert.Single(metadata.TargetLayouts).UnionLayouts;
		var layout = Assert.Single(persisted);
		Assert.Equal("Layout.Choice", layout.Name);
		Assert.Equal(expected.Representation.ToString(), layout.Representation);
		Assert.Equal(expected.Size, layout.Size);
		Assert.Equal(expected.Alignment, layout.Alignment);

		var consumer = ConsumerBinder(target);
		var union = Assert.Single(consumer.Context.UnionTypes.Values);
		var resolved = Assert.Single(metadata.ResolveUnionLayouts(target, IntPtr.Size));
		Assert.Equal("Layout.Choice", resolved.Key);
		consumer.Context.LayoutService.RegisterImportedUnionPlan(resolved.Value);
		var imported = consumer.Context.LayoutService.GetUnionPlan(union);
		Assert.Equal(expected.Representation, imported.Representation);
		Assert.Equal(expected.Size, imported.Size);
		Assert.Equal(expected.Alignment, imported.Alignment);
		Assert.Equal(expected.PayloadExtent, imported.PayloadExtent);
		Assert.Equal(expected.TagOffset, imported.TagOffset);
		Assert.Equal(layout.CanonicalIdentity, imported.CanonicalIdentity);
		Assert.False(string.IsNullOrEmpty(imported.CanonicalIdentity));
	}

	[Fact]
	public void RejectsTamperedUnionRepresentationAndFingerprint()
	{
		var (metadata, _) = ProducerMetadata("x86_64-pc-windows-msvc");
		var original = Assert.Single(Assert.Single(metadata.TargetLayouts).UnionLayouts);
		Assert.Throws<PackageException>(() => ResolveWith(metadata, Copy(original, representation: "Raw")));
		Assert.Throws<PackageException>(() => ResolveWith(metadata, Copy(original, fingerprint: new string('0', 64))));
		Assert.Throws<PackageException>(() => ResolveWith(metadata, Copy(original, target: "aarch64-unknown-linux-gnu")));
	}

	private static PackageUnionLayout Copy(PackageUnionLayout source, string? representation = null,
		string? fingerprint = null, string? target = null) => new()
		{
			Name = source.Name,
			CanonicalIdentity = source.CanonicalIdentity,
			Target = target ?? source.Target,
			PointerBytes = source.PointerBytes,
			Representation = representation ?? source.Representation,
			Size = source.Size,
			Alignment = source.Alignment,
			PayloadExtent = source.PayloadExtent,
			TagOffset = source.TagOffset,
			AlignmentCarrierIndex = source.AlignmentCarrierIndex,
			Fingerprint = fingerprint ?? source.Fingerprint,
			Fields = source.Fields
		};

	[Fact]
	public void RejectsMissingDuplicateAndTargetMismatchedUnionLayouts()
	{
		var (metadata, _) = ProducerMetadata("x86_64-pc-windows-msvc");
		var original = Assert.Single(Assert.Single(metadata.TargetLayouts).UnionLayouts);
		var target = metadata.TargetLayouts[0].Target;
		var missing = WithUnionLayouts(metadata, []);
		Assert.Throws<PackageException>(() => missing.ResolveUnionLayouts(target, IntPtr.Size));
		var duplicate = WithUnionLayouts(metadata, [original, original]);
		Assert.Throws<PackageException>(() => duplicate.ResolveUnionLayouts(target, IntPtr.Size));
		var pointerMismatch = IntPtr.Size == 8 ? 4 : 8;
		Assert.Throws<PackageException>(() => metadata.ResolveUnionLayouts(target, pointerMismatch));
	}

	private static PackageApiMetadata WithUnionLayouts(PackageApiMetadata metadata, IReadOnlyList<PackageUnionLayout> layouts)
	{
		return new PackageApiMetadata
		{
			Format = metadata.Format,
			Units = metadata.Units,
			TargetLayouts = [new PackageApiTargetLayout
			{
				Target = metadata.TargetLayouts[0].Target,
				PointerBytes = metadata.TargetLayouts[0].PointerBytes,
				LayoutRevision = metadata.TargetLayouts[0].LayoutRevision,
				AbiRevision = metadata.TargetLayouts[0].AbiRevision,
				AbiContracts = metadata.TargetLayouts[0].AbiContracts,
				UnionLayouts = layouts
			}.WithVerifiedDigests()]
		};
	}

	private static void ResolveWith(PackageApiMetadata metadata, PackageUnionLayout tampered)
	{
		var tamperedMetadata = new PackageApiMetadata
		{
			Format = metadata.Format,
			Units = metadata.Units,
			TargetLayouts = [new PackageApiTargetLayout
			{
				Target = metadata.TargetLayouts[0].Target,
				PointerBytes = metadata.TargetLayouts[0].PointerBytes,
				LayoutRevision = metadata.TargetLayouts[0].LayoutRevision,
				AbiRevision = metadata.TargetLayouts[0].AbiRevision,
				AbiContracts = metadata.TargetLayouts[0].AbiContracts,
				UnionLayouts = [tampered]
			}.WithVerifiedDigests()]
		};
		_ = tamperedMetadata.ResolveUnionLayouts(metadata.TargetLayouts[0].Target, metadata.TargetLayouts[0].PointerBytes);
	}

	private static (PackageApiMetadata Metadata, UnionLayoutPlan Plan) ProducerMetadata(string target)
	{
		var unit = Parse(Source);
		var binder = ProducerBinder(unit, target);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var union = Assert.Single(binder.Context.UnionTypes.Values);
		var plan = binder.Context.LayoutService.GetUnionPlan(union);
		var layout = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = IntPtr.Size,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			ProducerUnionPlans = new Dictionary<string, UnionLayoutPlan> { ["Layout.Choice"] = plan }
		};
		var metadata = PackageApiMetadata.FromCompilationUnits([unit], targetLayouts: [layout]);
		return (metadata, plan);
	}

	private static Binder ProducerBinder(CompilationUnitSyntax unit, string target)
	{
		var binder = new Binder();
		binder.Context.FileContexts[unit] = unit.Context;
		binder.Context.NativeTargetDisplay = target;
		binder.Context.NativePointerBytes = IntPtr.Size;
		binder.Bind([unit]);
		return binder;
	}

	private static Binder ConsumerBinder(string target)
	{
		var binder = new Binder();
		var unit = Parse(Source);
		binder.Context.FileContexts[unit] = unit.Context;
		binder.Context.NativeTargetDisplay = target;
		binder.Context.NativePointerBytes = IntPtr.Size;
		binder.Bind([unit]);
		return binder;
	}

	private static CompilationUnitSyntax Parse(string source)
	{
		var unit = new AntlrSyntaxParser().Parse(new CompilationContext(source, "<union-layout-test>"));
		Assert.NotNull(unit);
		return unit;
	}
}
