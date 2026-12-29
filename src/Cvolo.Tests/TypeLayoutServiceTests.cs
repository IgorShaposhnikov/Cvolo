using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Layout;

namespace Cvolo.Tests;

/// <summary>
/// The single authoritative layout service: one set of rules behind <c>sizeof</c>,
/// <c>alignof</c>, <c>offsetof</c>, LLVM emission and the inspection tooling consumes. These
/// tests pin the numbers themselves, and pin the critical invariant that the inspection and the
/// compact layout never disagree.
/// </summary>
public sealed class TypeLayoutServiceTests
{
	private static TypeLayoutService Service(int pointerBytes = 8, string target = "x86_64-pc-windows-msvc")
		=> new(pointerBytes, target);

	private static StructTypeSymbol Struct(string name, params (string Name, TypeSymbol Type)[] fields)
		=> new(name, [.. fields.Select(field => new StructFieldSymbol(field.Name, field.Type))]);

	private static StructTypeSymbol SequentialStruct(string name, params (string Name, TypeSymbol Type)[] fields)
		=> new(name, [.. fields.Select(field => new StructFieldSymbol(field.Name, field.Type))])
		{
			IsSequentialLayout = true,
		};

	/// <summary>Primitive sizes and alignments are fixed by the language ABI.</summary>
	[Fact]
	public void Primitive_Layout_Matches_Declaration_Order()
	{
		var service = Service();

		Assert.Equal(new TypeLayout(1, 1), service.GetLayout(TypeSymbol.Byte));
		Assert.Equal(new TypeLayout(2, 2), service.GetLayout(TypeSymbol.Short));
		Assert.Equal(new TypeLayout(4, 4), service.GetLayout(TypeSymbol.Int));
		Assert.Equal(new TypeLayout(8, 8), service.GetLayout(TypeSymbol.Long));
		Assert.Equal(new TypeLayout(4, 4), service.GetLayout(TypeSymbol.Float));
		Assert.Equal(new TypeLayout(8, 8), service.GetLayout(TypeSymbol.Double));
	}

	/// <summary>nint/nuint/string follow the service pointer width, not the host's.</summary>
	[Fact]
	public void Pointer_Sized_Types_Follow_The_Active_Pointer_Width()
	{
		Assert.Equal(new TypeLayout(8, 8), Service().GetLayout(TypeSymbol.NInt));
		Assert.Equal(new TypeLayout(8, 8), Service().GetLayout(TypeSymbol.NUInt));
		Assert.Equal(new TypeLayout(8, 8), Service().GetLayout(TypeSymbol.String));
		Assert.Equal(new TypeLayout(4, 4), Service(pointerBytes: 4).GetLayout(TypeSymbol.NInt));
		Assert.Equal(new TypeLayout(4, 4), Service(pointerBytes: 4).GetLayout(TypeSymbol.String));
	}

	/// <summary>A struct that fits its natural alignment reports zero padding.</summary>
	[Fact]
	public void Struct_Without_Padding_Reports_No_Padding()
	{
		var layout = Service().Inspect(Struct("Packed", ("A", TypeSymbol.Int), ("B", TypeSymbol.Int), ("C", TypeSymbol.Int)));

		Assert.Equal(12, layout.Size);
		Assert.Equal(4, layout.Alignment);
		Assert.Equal(12, layout.PayloadSize);
		Assert.Equal(0, layout.PaddingSize);
		Assert.Empty(layout.Padding);
	}

	/// <summary>Sequential layout exposes both alignment gaps and trailing padding.</summary>
	[Fact]
	public void Struct_With_Internal_And_Tail_Padding_Reports_Both()
	{
		// The byte/int/byte example with automatic optimization disabled: int, long, byte
		// on a 64-bit target stays in source order and keeps its internal/tail padding.
		var layout = Service().Inspect(
			SequentialStruct("Header", ("Kind", TypeSymbol.Int), ("Payload", TypeSymbol.Long), ("Version", TypeSymbol.Byte)));

		Assert.Equal(24, layout.Size);
		Assert.Equal(8, layout.Alignment);
		Assert.Equal(13, layout.PayloadSize);
		Assert.Equal(11, layout.PaddingSize);

		Assert.Equal([0L, 8L, 16L], layout.Members.Select(member => member.Offset));
		Assert.Equal([4L, 8L, 1L], layout.Members.Select(member => member.Size));
		Assert.Equal([4L, 8L, 1L], layout.Members.Select(member => member.Alignment));
		Assert.Equal(["int", "long", "byte"], layout.Members.Select(member => member.TypeDisplay));

		Assert.Equal(2, layout.Padding.Count);
		Assert.Equal(new TypeLayoutPaddingInfo(4, 4, TypeLayoutPaddingKind.Internal), layout.Padding[0]);
		Assert.Equal(new TypeLayoutPaddingInfo(17, 7, TypeLayoutPaddingKind.Tail), layout.Padding[1]);
	}

	/// <summary>Exact-fit objects report zero padding without inventing regions.</summary>
	[Fact]
	public void Zero_Padding_Is_Reported_As_Zero_Rather_Than_Omitted()
	{
		// 8 + 4 fills the object exactly, so the 8-byte alignment introduces no extra tail.
		var exact = Service().Inspect(Struct("Exact", ("A", TypeSymbol.Long), ("B", TypeSymbol.Long)));

		Assert.Equal(16, exact.Size);
		Assert.Equal(16, exact.PayloadSize);
		Assert.Equal(0, exact.PaddingSize);
		Assert.Empty(exact.Padding);

		// A trailing half-word does need the rounded-up tail, and it is reported as such.
		var rounded = Service().Inspect(Struct("Rounded", ("A", TypeSymbol.Long), ("B", TypeSymbol.Int)));

		Assert.Equal(16, rounded.Size);
		Assert.Equal(12, rounded.PayloadSize);
		Assert.Equal(4, rounded.PaddingSize);
		Assert.Equal(new TypeLayoutPaddingInfo(12, 4, TypeLayoutPaddingKind.Tail), Assert.Single(rounded.Padding));
	}

	/// <summary>A nested struct contributes its full object size as a member.</summary>
	[Fact]
	public void Nested_Struct_Field_Reports_The_Nested_Size()
	{
		var inner = Struct("Inner", ("A", TypeSymbol.Int), ("B", TypeSymbol.Int));
		var layout = Service().Inspect(Struct("Outer", ("Nested", inner), ("Tail", TypeSymbol.Byte)));

		var nested = Assert.Single(layout.Members, member => member.Name == "Nested");
		Assert.Equal(0, nested.Offset);
		Assert.Equal(8, nested.Size);
		Assert.Equal(4, nested.Alignment);
		Assert.Equal(12, layout.Size);
		Assert.Equal(3, layout.PaddingSize);
	}

	/// <summary>Changing pointer width changes struct offsets and size.</summary>
	[Fact]
	public void Pointer_Width_Changes_Struct_Layout()
	{
		var type = Struct("Holds", ("Pointer", TypeSymbol.NInt), ("Byte", TypeSymbol.Byte));

		Assert.Equal(16, Service(pointerBytes: 8).Inspect(type).Size);
		Assert.Equal(8, Service(pointerBytes: 4).Inspect(type).Size);
	}

	/// <summary>Arrays expose element stride/count derived from the element layout.</summary>
	[Fact]
	public void Array_Exposes_Element_Stride_And_Count()
	{
		var layout = Service().Inspect(new ArrayTypeSymbol(Struct("Entry", ("A", TypeSymbol.Int), ("B", TypeSymbol.Int), ("C", TypeSymbol.Int)), 32));

		Assert.Equal(384, layout.Size);
		Assert.Equal(4, layout.Alignment);
		Assert.Equal(12, layout.Stride);
		Assert.Equal(32, layout.ElementCount);
	}

	/// <summary>Enums use their storage type's layout.</summary>
	[Fact]
	public void Enum_Layout_Is_Its_Storage_Type()
	{
		var enumType = new EnumTypeSymbol("Status", [new("Ready", 0), new("Running", 1)], TypeSymbol.Byte);
		var layout = Service().Inspect(enumType);

		Assert.Equal(1, layout.Size);
		Assert.Equal(1, layout.Alignment);
	}

	/// <summary>A raw union's size is the largest variant size.</summary>
	[Fact]
	public void Raw_Union_Takes_The_Largest_Variant()
	{
		var union = new UnionTypeSymbol(
			"Value",
			[
				new UnionFieldSymbol("IntValue", TypeSymbol.Int, false),
				new UnionFieldSymbol("FloatValue", TypeSymbol.Double, false),
			])
		{ IsUnsafe = true };

		var layout = Service().Inspect(union);

		Assert.Equal(8, layout.Size);
		Assert.Equal(8, layout.Alignment);
		Assert.All(layout.Members, member => Assert.Equal(0, member.Offset));
		Assert.Equal(8, layout.PayloadSize);
	}

	/// <summary>Raw union alignment comes from the widest variant.</summary>
	[Fact]
	public void Raw_Union_Alignment_Comes_From_The_Widest_Variant()
	{
		var union = new UnionTypeSymbol(
			"Mixed",
			[
				new UnionFieldSymbol("A", TypeSymbol.Byte, false),
				new UnionFieldSymbol("B", TypeSymbol.Long, false),
			])
		{ IsUnsafe = true };

		Assert.Equal(8, Service().Inspect(union).Alignment);
	}

	/// <summary>Tagged unions include one authoritative tag byte.</summary>
	[Fact]
	public void Tagged_Union_Carries_An_Authoritative_Tag_Byte()
	{
		var union = new UnionTypeSymbol(
			"Maybe",
			[
				new UnionFieldSymbol("None", TypeSymbol.Void, true),
				new UnionFieldSymbol("Some", TypeSymbol.Long, false),
			]);

		var layout = Service().Inspect(union);

		Assert.Equal(16, layout.Size);
		Assert.Equal(8, layout.Alignment);
		Assert.Equal("tag", layout.Members[0].Name);
		Assert.Equal(8, layout.Members[0].Offset);
		Assert.Equal(0, layout.Members[1].Offset);
	}

	/// <summary>Null-pointer optimization can collapse a tagged union to one pointer.</summary>
	[Fact]
	public void Null_Pointer_Optimized_Union_Is_A_Single_Pointer()
	{
		var union = new UnionTypeSymbol(
			"MaybeRef",
			[
				new UnionFieldSymbol("None", TypeSymbol.Void, true),
				new UnionFieldSymbol("Some", new PointerTypeSymbol(TypeSymbol.Int, isMutable: false), false),
			]);

		Assert.True(union.IsNpoEligible);
		Assert.Equal(new TypeLayout(8, 8), Service().GetLayout(union));
	}

	/// <summary>Empty structs use the compiler's fixed representation.</summary>
	[Fact]
	public void Empty_Struct_Follows_The_Compiler_Representation()
	{
		var layout = Service().Inspect(Struct("Empty"));

		Assert.Equal(0, layout.Size);
		Assert.Equal(1, layout.Alignment);
		Assert.Equal(0, layout.PayloadSize);
		Assert.Empty(layout.Members);
	}

	/// <summary>
	/// A zero-byte array still has its declared logical extent. Its
	/// payload layout cannot serve as an owner-state or overlap index.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	public void ZeroSizedArrayLayoutDoesNotDependOnLogicalExtent(int extent)
	{
		var service = Service();
		var element = Struct("Empty");
		var array = new ArrayTypeSymbol(element, extent);
		Assert.Equal(extent, array.Size);
		Assert.True(service.TryGetLayout(array, out var layout));
		Assert.Equal(new TypeLayout(0, 1), layout);
	}

	/// <summary>
	/// Unresolved inline shapes cannot be mistaken for a concrete zero-sized object.
	/// </summary>
	[Fact]
	public void ConcreteLayout_DistinguishesEmptyAndIncompleteShapes()
	{
		var service = Service();
		var empty = Struct("Empty");
		Assert.True(service.TryGetLayout(empty, out var emptyLayout));
		Assert.Equal(new TypeLayout(0, 1), emptyLayout);

		var pending = Struct("Pending");
		pending.MarkLayoutIncomplete();
		var outer = Struct("Outer", ("Field", pending));
		Assert.False(service.TryGetLayout(pending, out _));
		Assert.False(service.TryGetLayout(outer, out _));
		Assert.False(service.TryGetLayout(new ArrayTypeSymbol(outer, 2), out _));

		pending.PopulateFields([new StructFieldSymbol("Value", TypeSymbol.Long)]);
		Assert.True(service.TryGetLayout(outer, out var completed));
		Assert.Equal(new TypeLayout(8, 8), completed);
	}

	/// <summary>
	/// An incomplete union and an open type parameter must propagate through by-value storage.
	/// </summary>
	[Fact]
	public void ConcreteLayout_RejectsIncompleteUnionAndOpenArray()
	{
		var service = Service();
		var pending = new UnionTypeSymbol("Pending", []);
		pending.MarkLayoutIncomplete();
		Assert.False(service.TryGetLayout(pending, out _));
		Assert.False(service.TryGetLayout(Struct("Outer", ("Value", pending)), out _));

		var openArray = new ArrayTypeSymbol(new TypeParameterSymbol("T"), 2);
		Assert.False(service.TryGetLayout(openArray, out _));

		pending.PopulateFields([new UnionFieldSymbol("Value", TypeSymbol.Long, false)]);
		Assert.True(service.TryGetLayout(pending, out var layout));
		Assert.Equal(new TypeLayout(16, 8), layout);
	}

	/// <summary>
	/// A recursively embedded type or an overflowing allocation has no concrete layout result.
	/// </summary>
	[Fact]
	public void ConcreteLayout_RejectsInlineRecursionAndOverflow()
	{
		var service = Service();
		var recursive = Struct("Recursive");
		recursive.PopulateFields([new StructFieldSymbol("Child", recursive)]);
		Assert.False(service.TryGetLayout(recursive, out _));

		var inner = new ArrayTypeSymbol(TypeSymbol.Long, int.MaxValue);
		var overflowing = new ArrayTypeSymbol(inner, int.MaxValue);
		Assert.False(service.TryGetLayout(overflowing, out _));
		Assert.False(Service(pointerBytes: 4).TryGetLayout(inner, out _));
	}

	/// <summary>
	/// Declared pointer recursion is a pointer boundary (valid layout), not inline embedding.
	/// </summary>
	[Fact]
	public void DeclaredPointerRecursion_HasConcretePointerLayout()
	{
		var service = Service(pointerBytes: 8, target: "x86_64-pc-linux-gnu");
		var node = Struct("Node");
		node.PopulateFields([new StructFieldSymbol("Next", new PointerTypeSymbol(node, isMutable: false))]);

		Assert.True(service.TryGetLayout(node, out var layout));
		Assert.Equal(new TypeLayout(8, 8), layout);
		Assert.Equal<long?>(0, service.TryGetFieldOffset(node, ["Next"], cancellation: TestContext.Current.CancellationToken));

		var rawNode = Struct("RawNode");
		rawNode.PopulateFields([new StructFieldSymbol("Next", new RawPointerTypeSymbol(rawNode))]);
		Assert.True(service.TryGetLayout(rawNode, out var rawLayout));
		Assert.Equal(new TypeLayout(8, 8), rawLayout);
	}

	/// <summary>Inline self-containment is an invalid layout cycle (no fallback/guess).</summary>
	[Fact]
	public void InlineLayoutCycle_IsRejectedAsInvalidLayout()
	{
		var service = Service();
		var node = Struct("CycleNode");
		node.PopulateFields([new StructFieldSymbol("Self", node)]);

		var query = service.QueryLayout(node);
		Assert.Equal(TypeLayoutStatus.Invalid, query.Status);
		Assert.Null(query.Layout);
		Assert.False(service.TryGetLayout(node, out _));
	}

	/// <summary>Inspect() and GetLayout() never disagree for any primitive or aggregate.</summary>
	[Fact]
	public void Inspection_Numbers_Always_Agree_With_The_Compact_Layout()
	{
		var service = Service();
		var types = new TypeSymbol[]
		{
			TypeSymbol.Byte,
			TypeSymbol.Int,
			TypeSymbol.Long,
			TypeSymbol.Double,
			TypeSymbol.NUInt,
			TypeSymbol.String,
			Struct("Header", ("Kind", TypeSymbol.Int), ("Payload", TypeSymbol.Long), ("Version", TypeSymbol.Byte)),
			new ArrayTypeSymbol(TypeSymbol.Int, 12),
			new EnumTypeSymbol("Status", [new("Ready", 0)], TypeSymbol.Byte),
		};

		foreach (var type in types)
		{
			var compact = service.GetLayout(type);
			var inspection = service.Inspect(type);

			Assert.Equal(compact.Size, inspection.Size);
			Assert.Equal(compact.Alignment, inspection.Alignment);
			Assert.Equal(inspection.Size, inspection.PayloadSize + inspection.PaddingSize);
			Assert.Equal(inspection.Padding.Sum(region => region.Size), inspection.PaddingSize);
		}
	}

	/// <summary>Every inspection carries the active target identity.</summary>
	[Fact]
	public void Layout_Carries_Target_Identity()
	{
		Assert.Equal("x86_64-pc-windows-msvc", Service().Inspect(TypeSymbol.Int).TargetDisplay);
		Assert.Equal("aarch64-unknown-linux-gnu", Service(target: "aarch64-unknown-linux-gnu").Inspect(TypeSymbol.Int).TargetDisplay);
	}

	/// <summary>offsetof-equivalent lookup matches the inspected member offset.</summary>
	[Fact]
	public void Field_Offset_Matches_The_Inspection_Member_Offset()
	{
		var service = Service();
		var type = Struct("Header", ("Kind", TypeSymbol.Int), ("Payload", TypeSymbol.Long), ("Version", TypeSymbol.Byte));
		var inspection = service.Inspect(type);

		Assert.Equal(inspection.Members.Single(member => member.Name == "Payload").Offset, service.TryGetFieldOffset(type, ["Payload"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(inspection.Members.Single(member => member.Name == "Version").Offset, service.TryGetFieldOffset(type, ["Version"], cancellation: TestContext.Current.CancellationToken));
	}

	/// <summary>Nested field offsets accumulate through enclosing structs.</summary>
	[Fact]
	public void Nested_Field_Offset_Accumulates()
	{
		var inner = Struct("Inner", ("A", TypeSymbol.Int), ("B", TypeSymbol.Int));
		var outer = Struct("Outer", ("Nested", inner));

		Assert.Equal(0, Service().TryGetFieldOffset(outer, ["Nested", "A"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4, Service().TryGetFieldOffset(outer, ["Nested", "B"], cancellation: TestContext.Current.CancellationToken));
	}

	/// <summary>A real zero offset is a valid result, while an unknown member path is unavailable.</summary>
	[Fact]
	public void Field_Offset_Zero_Is_Distinct_From_Unknown()
	{
		var type = Struct("Pair", ("First", TypeSymbol.Int), ("Second", TypeSymbol.Long));
		var service = Service();

		Assert.Equal(0L, service.TryGetFieldOffset(type, ["First"], cancellation: TestContext.Current.CancellationToken));
		Assert.Null(service.TryGetFieldOffset(type, ["Missing"], cancellation: TestContext.Current.CancellationToken));
		Assert.Null(service.TryGetFieldOffset(type, ["First", "Nested"], cancellation: TestContext.Current.CancellationToken));
	}

	/// <summary>Stable alignment sorting is adopted only on a strict size win.</summary>
	[Fact]
	public void Optimization_Reorders_Only_When_A_Smaller_Object_Results()
	{
		var service = Service();
		var data = Struct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte));
		var plan = service.GetStructPlan(data);

		Assert.Equal(StructLayoutPolicy.Optimized, plan.Policy);
		Assert.Equal(8, plan.Size);
		Assert.Equal(4, plan.Alignment);
		Assert.Equal([0, 1, 2], plan.Fields.Select(field => field.DeclarationIndex));
		Assert.Equal([1, 0, 2], plan.Fields.Select(field => field.PhysicalIndex));
		Assert.Equal([4L, 0L, 5L], plan.Fields.Select(field => field.Offset));
		Assert.Equal(["Value", "Kind", "Flags"], plan.PhysicalFields.Select(field => field.Name));
		Assert.Equal(4, service.TryGetFieldOffset(data, ["Kind"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(0, service.TryGetFieldOffset(data, ["Value"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(5, service.TryGetFieldOffset(data, ["Flags"], cancellation: TestContext.Current.CancellationToken));

		// long,int has no size win: source order is retained, and the type is still a
		// consecutive 16-byte object with no internal padding.
		var noGain = service.GetStructPlan(Struct("NoGain", ("Wide", TypeSymbol.Long), ("Narrow", TypeSymbol.Int)));
		Assert.Equal(StructLayoutPolicy.Sequential, noGain.Policy);
		Assert.Equal(16, noGain.Size);
		Assert.Equal([0L, 8L], noGain.Fields.Select(field => field.Offset));
	}

	/// <summary>[SequentialLayout] keeps source order but keeps natural alignment.</summary>
	[Fact]
	public void Sequential_Layout_Keeps_Declaration_Order_And_Natural_Alignment()
	{
		var service = Service();
		var data = SequentialStruct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte));
		var plan = service.GetStructPlan(data);

		Assert.Equal(StructLayoutPolicy.Sequential, plan.Policy);
		Assert.Equal(12, plan.Size);
		Assert.Equal(4, plan.Alignment);
		Assert.Equal([0L, 4L, 8L], plan.Fields.Select(field => field.Offset));
		Assert.Equal([0, 1, 2], plan.Fields.Select(field => field.PhysicalIndex));
	}

	/// <summary>Plan fingerprints are deterministic for the same plan and target.</summary>
	[Fact]
	public void Plan_Fingerprint_Is_Stable_For_The_Same_Plan_And_Target()
	{
		var data = Struct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte));
		var first = Service().GetStructPlan(data);
		var second = Service().GetStructPlan(data);
		var sequential = Service().GetStructPlan(SequentialStruct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte)));

		Assert.Equal(first.Fingerprint, second.Fingerprint);
		Assert.NotEqual(first.Fingerprint, sequential.Fingerprint);
		Assert.NotEqual(first.Fingerprint, Service(target: "aarch64-unknown-linux-gnu").GetStructPlan(data).Fingerprint);
	}

	/// <summary>
	/// Every array element must preserve the alignment of the widest variant, including when
	/// a payload is borrowed or passed to a destructor by reference.
	/// </summary>
	[Fact]
	public void Safe_Tagged_Union_Array_Stride_Preserves_Payload_Alignment()
	{
		var service = Service();
		var union = new UnionTypeSymbol(
			"Tagged",
			[
				new UnionFieldSymbol("Small", TypeSymbol.Int, false),
				new UnionFieldSymbol("Wide", TypeSymbol.Long, false),
			]);

		var layout = service.Inspect(union);
		Assert.Equal(16, layout.Size);
		Assert.Equal(8, layout.Alignment);
		Assert.Equal(9, layout.PayloadSize);
		Assert.Equal(7, layout.PaddingSize);
		Assert.Equal(8, layout.Members[0].Offset);
		Assert.All(layout.Members.Skip(1), member => Assert.Equal(0, member.Offset));

		var array = service.Inspect(new ArrayTypeSymbol(union, 3));
		Assert.Equal(48, array.Size);
		Assert.Equal(8, array.Alignment);
		Assert.Equal(16, array.Stride);
		Assert.Equal(16, array.ElementSize);
		Assert.Equal(8, array.ElementAlignment);
	}

	/// <summary>
	/// A raw union's array stride is its C-aligned object size, and an NPO option's stride is one
	/// pointer, so aggregate layout never assumes the tagged-union aligned stride for those cases.
	/// </summary>
	[Fact]
	public void Raw_And_Npo_Union_Array_Strides_Use_Their_Own_Storage_Rules()
	{
		var service = Service();
		var raw = new UnionTypeSymbol(
			"Raw",
			[
				new UnionFieldSymbol("Small", TypeSymbol.Byte, false),
				new UnionFieldSymbol("Wide", TypeSymbol.Long, false),
			])
		{ IsUnsafe = true };
		var rawArray = service.Inspect(new ArrayTypeSymbol(raw, 3));
		Assert.Equal(24, rawArray.Size);
		Assert.Equal(8, rawArray.Alignment);
		Assert.Equal(8, rawArray.Stride);

		var npo = new UnionTypeSymbol(
			"MaybeRef",
			[
				new UnionFieldSymbol("None", TypeSymbol.Void, true),
				new UnionFieldSymbol("Some", new PointerTypeSymbol(TypeSymbol.Int, isMutable: false), false),
			]);
		var npoArray = service.Inspect(new ArrayTypeSymbol(npo, 2));
		Assert.Equal(16, npoArray.Size);
		Assert.Equal(8, npoArray.Alignment);
		Assert.Equal(8, npoArray.Stride);
	}

	/// <summary>
	/// An imported producer plan wins over the plan this compiler would otherwise infer. The
	/// consumer must return the persisted object itself so no field offset can drift during a
	/// second local computation.
	/// </summary>
	[Fact]
	public void Imported_Plan_Is_Authoritative_Instead_Of_Locally_Recomputed()
	{
		var service = Service();
		var declaration = Struct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte));
		var producerShape = SequentialStruct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte));
		var imported = service.GetStructPlan(producerShape);

		service.RegisterImportedPlan(imported);

		var actual = service.GetStructPlan(declaration);
		Assert.Same(imported, actual);
		Assert.Equal(12, actual.Size);
		Assert.Equal([0L, 4L, 8L], actual.Fields.Select(field => field.Offset));

		// Without the persisted plan the same declaration would be reordered into 8 bytes. This
		// contrast proves the consumer did not silently fall back to its own ABI decision.
		Assert.Equal(8, Service().GetStructPlan(declaration).Size);
	}

	/// <summary>
	/// Two producer plans with different physical facts for one type name are a conflict, not a
	/// "last writer wins" situation.
	/// </summary>
	[Fact]
	public void Conflicting_Imported_Plans_For_The_Same_Type_Are_Rejected()
	{
		var service = Service();
		var optimized = service.GetStructPlan(
			Struct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte)));
		var sequential = service.GetStructPlan(
			SequentialStruct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte)));

		service.RegisterImportedPlan(optimized);

		var conflict = Assert.Throws<LayoutPlanConflictException>(() => service.RegisterImportedPlan(sequential));
		Assert.Equal("Data", conflict.TypeName);
		Assert.Equal(optimized.Fingerprint, conflict.ExistingFingerprint);
		Assert.Equal(sequential.Fingerprint, conflict.NewFingerprint);
	}

	/// <summary>
	/// A producer plan from another target is rejected at registration; reusing it for the current
	/// target would silently mix ABI decisions.
	/// </summary>
	[Fact]
	public void Imported_Plan_For_Another_Target_Is_Rejected()
	{
		var service = Service();
		var foreign = Service(target: "aarch64-unknown-linux-gnu").GetStructPlan(
			Struct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte)));

		var conflict = Assert.Throws<LayoutPlanConflictException>(() => service.RegisterImportedPlan(foreign));
		Assert.Equal("Data", conflict.TypeName);
		Assert.Equal(foreign.Fingerprint, conflict.NewFingerprint);
	}

	/// <summary>
	/// A persisted plan whose field shapes no longer describe the declaration fails closed when
	/// the plan is requested instead of being replaced by a local recomputation.
	/// </summary>
	[Fact]
	public void Imported_Plan_With_A_Different_Declaration_Shape_Fails_Closed()
	{
		var service = Service();
		var imported = service.GetStructPlan(
			Struct("Shape", ("Known", TypeSymbol.Int), ("Changed", TypeSymbol.Byte)));
		service.RegisterImportedPlan(imported);

		var mismatch = Struct("Shape", ("Known", TypeSymbol.Int), ("Changed", TypeSymbol.Long));
		var conflict = Assert.Throws<LayoutPlanConflictException>(() => service.GetStructPlan(mismatch));
		Assert.Equal("Shape", conflict.TypeName);
		Assert.Equal(imported.Fingerprint, conflict.ExistingFingerprint);
	}

	/// <summary>
	/// A by-value nested field must contribute the imported representation, including its size and
	/// offsets, to the enclosing struct's authoritative plan.
	/// </summary>
	[Fact]
	public void Imported_Plan_Propagates_Through_Nested_By_Value_Fields()
	{
		var service = Service();
		var inner = Struct("ImportedInner", ("First", TypeSymbol.Byte), ("Second", TypeSymbol.Long), ("Third", TypeSymbol.Byte));
		var producerShape = SequentialStruct("ImportedInner", ("First", TypeSymbol.Byte), ("Second", TypeSymbol.Long), ("Third", TypeSymbol.Byte));
		var imported = service.GetStructPlan(producerShape);
		service.RegisterImportedPlan(imported);

		var outer = Struct("Outer", ("Head", TypeSymbol.Byte), ("Inner", inner), ("Tail", TypeSymbol.Byte));
		var layout = service.Inspect(outer);
		var nested = Assert.Single(layout.Members, member => member.Name == "Inner");

		Assert.Equal(24, nested.Size);
		Assert.Equal(0, nested.Offset);
		Assert.Equal(32, layout.Size);
		Assert.Equal(8, service.TryGetFieldOffset(outer, ["Inner", "Second"], cancellation: TestContext.Current.CancellationToken));

		// Without the imported plan the inner struct would be optimized to 16 bytes and the outer
		// object to 24 bytes, so these numbers show the dependency used the producer's plan.
		Assert.Equal(16, Service().GetStructPlan(inner).Size);
	}

	/// <summary>
	/// Imported plan validation compares canonical field type identity, not merely the
	/// display text. Two distinct declarations named Inner with identical layout remain
	/// different field types and cannot share the producer plan.
	/// </summary>
	[Fact]
	public void Imported_Plan_With_CanonicalFieldIdentityMismatch_Is_Rejected()
	{
		var service = Service();
		var universe = new TypeUniverse();
		var firstKey = new PackageDeclarationKey(new PackageModuleKey("Physics", "1.0.0"), NominalDeclarationKind.Struct, "Shared.Inner");
		var secondKey = new PackageDeclarationKey(new PackageModuleKey("Graphics", "1.0.0"), NominalDeclarationKind.Struct, "Shared.Inner");
		var firstInner = new StructTypeSymbol("Shared.Inner", [new StructFieldSymbol("Value", TypeSymbol.Int)], identity: TypeIdentity.ForDeclaration(universe, 1, firstKey));
		var secondInner = new StructTypeSymbol("Shared.Inner", [new StructFieldSymbol("Value", TypeSymbol.Int)], identity: TypeIdentity.ForDeclaration(universe, 2, secondKey));
		var producer = Struct("Holder", ("Field", firstInner));
		var imported = service.GetStructPlan(producer);
		Assert.All(imported.Fields, field => Assert.False(string.IsNullOrWhiteSpace(field.CanonicalTypeKey)));
		service.RegisterImportedPlan(imported);

		var distinctDeclaration = Struct("Holder", ("Field", secondInner));
		Assert.Throws<LayoutPlanConflictException>(() => service.GetStructPlan(distinctDeclaration));
	}

	/// <summary>
	/// Layout availability distinguishes an unsupported target from a dependent substitution
	/// and an invalid recursive representation, never collapsing them into one status.
	/// </summary>
	[Fact]
	public void LayoutStatus_DistinguishesUnsupportedFromDependentAndInvalid()
	{
		var unsupported = new TypeLayoutService(TargetContext.Create("unknown-pc-linux-gnu", 8));
		Assert.Equal(TypeLayoutStatus.Unsupported, unsupported.QueryLayout(TypeSymbol.Int).Status);
		Assert.Null(unsupported.QueryLayout(TypeSymbol.Int).Layout);

		var service = Service();
		var dependent = new TypeParameterSymbol("T");
		var cyclic = new StructTypeSymbol("Cycle", []);
		cyclic.PopulateFields([new StructFieldSymbol("Self", cyclic)]);
		Assert.Equal(TypeLayoutStatus.Dependent, service.QueryLayout(dependent).Status);
		Assert.Equal(TypeLayoutStatus.Invalid, service.QueryLayout(cyclic).Status);
		Assert.Equal(TypeLayoutStatus.Invalid, service.QueryLayout(new TypeSymbol("Unrelated")).Status);
	}

	/// <summary>
	/// The historical union value-passing limit keeps its payload-based metric and stays
	/// independent of the authoritative physical layout and D01 copy classification.
	/// </summary>
	[Theory]
	[InlineData("x86_64-pc-windows-msvc", 8)]
	[InlineData("i686-pc-linux-gnu", 4)]
	public void HistoricalUnionValuePassingLimitRemainsIndependentOfPhysicalLayout(string triple, int pointerBytes)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		var union = new UnionTypeSymbol("Payload", [
			new UnionFieldSymbol("Small", TypeSymbol.Byte, false),
			new UnionFieldSymbol("Wide", TypeSymbol.Long, false)
		]);

		var layout = context.LayoutService.GetLayout(union);
		var passingSize = context.Classification.CalculateValuePassingSize(union);
		Assert.Equal(9, passingSize);
		Assert.NotEqual(layout.Size, passingSize);
	}

	/// <summary>A self-consistent producer plan cannot lie about the size of a resolved field type.</summary>
	[Fact]
	public void Imported_Plan_With_Incorrect_Field_Size_Is_Rejected()
	{
		var service = Service();
		var declaration = Struct("Data", ("Value", TypeSymbol.Int));
		var imported = new StructLayoutPlan(
			declaration.Name,
			service.TargetDisplay,
			8,
			StructLayoutPolicy.Sequential,
			[new StructLayoutField("Value", TypeSymbol.Int.Name, 0, 0, 0, 8, 8)],
			8,
			8,
			8,
			[]);

		service.RegisterImportedPlan(imported);

		Assert.Throws<LayoutPlanConflictException>(() => service.GetStructPlan(declaration));
	}

	/// <summary>Sequential plans must preserve the declaration order, even with valid byte offsets.</summary>
	[Fact]
	public void Sequential_Plan_With_Reordered_Fields_Is_Rejected()
	{
		var service = Service();
		var optimized = service.GetStructPlan(
			Struct("Data", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Int), ("Flags", TypeSymbol.Byte)));
		var invalid = new StructLayoutPlan(
			optimized.TypeName,
			optimized.TargetDisplay,
			optimized.PointerBytes,
			StructLayoutPolicy.Sequential,
			optimized.Fields,
			optimized.Size,
			optimized.Alignment,
			optimized.PayloadSize,
			optimized.Padding);

		Assert.Throws<LayoutPlanConflictException>(() => service.RegisterImportedPlan(invalid));
	}

	/// <summary>Producer metadata cannot declare extra tail padding beyond natural alignment.</summary>
	[Fact]
	public void Imported_Plan_With_Excessive_Tail_Padding_Is_Rejected()
	{
		var service = Service();
		var invalid = new StructLayoutPlan(
			"Data",
			service.TargetDisplay,
			8,
			StructLayoutPolicy.Sequential,
			[new StructLayoutField("Value", TypeSymbol.Int.Name, 0, 0, 0, 4, 4)],
			8,
			4,
			4,
			[new TypeLayoutPaddingInfo(4, 4, TypeLayoutPaddingKind.Tail)]);

		Assert.Throws<LayoutPlanConflictException>(() => service.RegisterImportedPlan(invalid));
	}

	/// <summary>Completing a union placeholder must refresh the enclosing struct's size.</summary>
	[Fact]
	public void Completing_Union_Variants_Refreshes_Enclosing_Struct_Layout()
	{
		var service = Service();
		var union = new UnionTypeSymbol("Pending", []);
		var outer = Struct("Outer", ("Value", union));
		Assert.Equal(1, service.GetStructPlan(outer).Size);

		union.PopulateFields([new UnionFieldSymbol("Wide", TypeSymbol.Long, false)]);

		Assert.Equal(16, service.GetStructPlan(outer).Size);
	}


	/// <summary>Identical pointer widths do not imply identical ABI alignment for wide scalars.</summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", "e-p:32:32-f64:32:64", 4, 16)]
	[InlineData("i686-pc-windows-msvc", "e-p:32:32-i64:64", 8, 24)]
	public void Wide_Scalar_Alignment_Follows_Target_Data_Layout(
		string target,
		string dataLayout,
		int alignment,
		int size)
	{
		var service = new TypeLayoutService(4, target, dataLayout);
		Assert.Equal(new TypeLayout(8, alignment), service.GetLayout(TypeSymbol.Long));
		Assert.Equal(new TypeLayout(8, alignment), service.GetLayout(TypeSymbol.Double));

		var integer = SequentialStruct("Integer", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Long), ("Flags", TypeSymbol.Byte));
		var floating = SequentialStruct("Floating", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Double), ("Flags", TypeSymbol.Byte));

		foreach (var type in new[] { integer, floating })
		{
			var plan = service.GetStructPlan(type);
			Assert.Equal(alignment, plan.Alignment);
			Assert.Equal(size, plan.Size);
			Assert.Equal(alignment, plan.Field("Value").Offset);
			Assert.Equal(alignment + 8, plan.Field("Flags").Offset);
			Assert.Equal(size * 3, service.GetLayout(new ArrayTypeSymbol(type, 3)).Size);
		}
	}


	/// <summary>Managed host inspection and explicit LLVM ABI facts must agree for supported hosts.</summary>
	[Theory]
	[InlineData("x86_64-pc-windows-msvc", 8, "e-p:64:64-i64:64")]
	[InlineData("x86_64-pc-linux-gnu", 8, "e-p:64:64-i64:64")]
	[InlineData("aarch64-apple-darwin", 8, "e-p:64:64-i64:64")]
	[InlineData("i686-pc-linux-gnu", 4, "e-p:32:32-f64:32:64")]
	[InlineData("i686-pc-windows-msvc", 4, "e-p:32:32-i64:64")]
	public void Managed_And_Explicit_Target_Layouts_Agree(string target, int pointerBytes, string dataLayout)
	{
		var managed = new TypeLayoutService(pointerBytes, target);
		var native = new TypeLayoutService(pointerBytes, target, dataLayout);
		var type = Struct("Layout", ("First", TypeSymbol.Byte), ("Integer", TypeSymbol.Long), ("Floating", TypeSymbol.Double));

		Assert.Equal(native.GetStructPlan(type).Fingerprint, managed.GetStructPlan(type).Fingerprint);
	}

	/// <summary>Place the tag immediately after a nine-byte payload, not after its rounded size.</summary>
	[Fact]
	public void Tagged_Union_With_Odd_Sized_Payload_Uses_Only_Tail_Padding()
	{
		var service = Service();
		var union = new UnionTypeSymbol("Mixed",
		[
			new UnionFieldSymbol("Number", TypeSymbol.Long, false),
			new UnionFieldSymbol("Buffer", new ArrayTypeSymbol(TypeSymbol.Byte, 9), false),
		]);

		var layout = service.Inspect(union);
		Assert.Equal(16, layout.Size);
		Assert.Equal(8, layout.Alignment);
		Assert.Equal(10, layout.PayloadSize);
		Assert.Equal(6, layout.PaddingSize);
		Assert.Equal(9, layout.Members.Single(member => member.Name == "tag").Offset);
		Assert.All(layout.Members.Where(member => member.Name != "tag"), member => Assert.Equal(0, member.Offset));
		Assert.Equal(new TypeLayoutPaddingInfo(10, 6, TypeLayoutPaddingKind.Tail), Assert.Single(layout.Padding));
		Assert.Equal(32, service.GetLayout(new ArrayTypeSymbol(union, 2)).Size);
	}

	/// <summary>
	/// Layout consumers cannot mistake an unfinished declaration's first member for a valid zero offset.
	/// </summary>
	[Fact]
	public void IncompleteLayoutCannotProduceAnOffset()
	{
		var service = new TypeLayoutService(8);
		var pending = new StructTypeSymbol("Pending", [new StructFieldSymbol("first", TypeSymbol.Int)]);
		pending.MarkLayoutIncomplete();

		Assert.Null(service.TryGetFieldOffset(pending, ["first"], cancellation: TestContext.Current.CancellationToken));
		Assert.Throws<InvalidOperationException>(() => service.GetLayout(pending));

		pending.PopulateFields([new StructFieldSymbol("first", TypeSymbol.Int)]);
		Assert.Equal(0L, service.TryGetFieldOffset(pending, ["first"], cancellation: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// A declaration shell has no publishable physical plan or detailed inspection.
	/// Completion exposes the same legitimate zero layout through all query forms.
	/// </summary>
	[Fact]
	public void IncompleteLayoutCannotProduceAConcretePlanOrInspection()
	{
		var service = new TypeLayoutService(8);
		var pending = new StructTypeSymbol("Pending", []);
		pending.MarkLayoutIncomplete();

		Assert.False(service.TryInspect(pending, out _));
		Assert.Throws<InvalidOperationException>(() => service.Inspect(pending));
		Assert.Throws<InvalidOperationException>(() => service.GetStructPlan(pending));

		pending.PopulateFields([]);
		Assert.True(service.TryInspect(pending, out var inspection));
		Assert.Equal(0L, inspection.Size);
		Assert.Equal(0L, service.GetStructPlan(pending).Size);
	}


	/// <summary>
	/// A layout query fixes the target of a binding snapshot. Replacing target properties used
	/// to recreate the layout service while leaving cached semantic facts in the old target.
	/// </summary>
	[Fact]
	public void BindingTargetCannotChangeAfterPublishingLayoutFacts()
	{
		var context = new Cvolo.Analysis.BindingContext();
		var target = TargetContext.Create("x86_64-pc-windows-msvc", 8);
		context.ConfigureTarget(target);
		var layout = context.LayoutService;
		Assert.Same(target, layout.Target);
		Assert.Equal(new TypeLayout(8, 8), layout.GetLayout(TypeSymbol.NInt));

		Assert.Throws<InvalidOperationException>(() => context.NativePointerBytes = 4);
		Assert.Throws<InvalidOperationException>(() => context.NativeTargetDisplay = "i686-pc-linux-gnu");
		Assert.Throws<InvalidOperationException>(() => context.NativeDataLayout = "e-p:32:32");
		Assert.Throws<InvalidOperationException>(() => context.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4)));
		Assert.Same(layout, context.LayoutService);
	}

	/// <summary>
	/// The compiler must not interpret an unknown target, or a contradictory production
	/// triple/width pair, as an ordinary host layout.
	/// </summary>
	[Theory]
	[InlineData("unknown-pc-linux-gnu", 8)]
	[InlineData("x86_64-pc-windows-msvc", 4)]
	[InlineData("aarch64-unknown-none", 8)]
	public void UnsupportedProductionTargetHasNoConcreteLayout(string triple, int pointerBytes)
	{
		var target = TargetContext.Create(triple, pointerBytes);
		var layout = new TypeLayoutService(target);
		Assert.False(target.IsLayoutSupported);
		Assert.False(target.SupportsNativeAggregateAbi);
		Assert.False(layout.TryGetLayout(TypeSymbol.Int, out _));
	}

	/// <summary>
	/// Union lowering must consume the semantic storage decision rather than independently
	/// calculating the extent or selecting an alignment carrier.
	/// </summary>
	[Theory]
	[InlineData(false, UnionRepresentation.Tagged, 9)]
	[InlineData(true, UnionRepresentation.Raw, null)]
	public void UnionPlanPreservesPayloadExtentAndAlignment(bool isUnsafe, UnionRepresentation representation, int? tagOffset)
	{
		var service = Service();
		var union = new UnionTypeSymbol("Mixed",
		[
			new UnionFieldSymbol("Number", TypeSymbol.Long, false),
			new UnionFieldSymbol("Buffer", new ArrayTypeSymbol(TypeSymbol.Byte, 9), false),
		])
		{
			IsUnsafe = isUnsafe
		};

		var plan = service.GetUnionPlan(union);

		Assert.Equal(representation, plan.Representation);
		Assert.Equal(9, plan.PayloadExtent);
		Assert.Equal(16, plan.Size);
		Assert.Equal(8, plan.Alignment);
		Assert.Equal<long?>(tagOffset, plan.TagOffset);
		Assert.Same(TypeSymbol.Long, plan.AlignmentCarrier);
		Assert.Same(service.Target, plan.Target);
		Assert.Equal(new TypeLayout(plan.Size, plan.Alignment), service.GetLayout(union));
	}


	/// <summary>
	/// The actual layout consumer publishes child edges and reuses immutable physical results
	/// across independent binding universes. An edited child shape cannot reuse the old parent.
	/// </summary>
	[Fact]
	public void PhysicalLayoutReusesUnchangedShapesAcrossRevisions()
	{
		var inputs = new QueryInputs();
		var firstQueries = new QuerySnapshot(inputs);
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var first = new TypeLayoutService(target, firstQueries);
		var oldType = Struct("Outer", ("Child", Struct("Inner", ("Value", TypeSymbol.Int))));
		var oldPlan = first.GetStructPlan(oldType);
		Assert.Equal(4L, oldPlan.Size);
		Assert.Single(first.InspectLayoutDependencies(oldType));

		var secondQueries = firstQueries.ApplyChanges(inputs);
		var second = new TypeLayoutService(TargetContext.Create("x86_64-pc-linux-gnu", 8), secondQueries);
		var sameType = Struct("Outer", ("Child", Struct("Inner", ("Value", TypeSymbol.Int))));
		var reused = second.GetStructPlan(sameType);
		Assert.Same(oldPlan, reused);
		Assert.Equal(3L, second.QueryStatistics.Reuses);
		Assert.Equal(0L, second.QueryStatistics.Computations);
		Assert.Single(second.InspectLayoutDependencies(sameType));

		var changedType = Struct("Outer", ("Child", Struct("Inner", ("Value", TypeSymbol.Long))));
		Assert.Equal(8L, second.GetStructPlan(changedType).Size);
		Assert.Equal(3L, second.QueryStatistics.Computations);
		Assert.Equal(4L, first.GetStructPlan(oldType).Size);
		Assert.Equal(Service(target: "x86_64-pc-linux-gnu").GetStructPlan(changedType).Fingerprint, second.GetStructPlan(changedType).Fingerprint);
	}

	/// <summary>
	/// Reused union storage must refer to the current variant symbol, never one from a previous
	/// universe, even when two independent declarations have identical physical shapes.
	/// </summary>
	[Fact]
	public void ReusedUnionLayoutReattachesCurrentAlignmentCarrier()
	{
		var inputs = new QueryInputs();
		var oldQueries = new QuerySnapshot(inputs);
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var first = new TypeLayoutService(target, oldQueries);
		var oldPayload = Struct("Payload", ("Value", TypeSymbol.Long));
		var oldUnion = new UnionTypeSymbol("Union", [new UnionFieldSymbol("Value", oldPayload, false)]);
		Assert.Same(oldPayload, first.GetUnionPlan(oldUnion).AlignmentCarrier);

		var second = new TypeLayoutService(target, oldQueries.ApplyChanges(inputs));
		var newPayload = Struct("Payload", ("Value", TypeSymbol.Long));
		var newUnion = new UnionTypeSymbol("Union", [new UnionFieldSymbol("Value", newPayload, false)]);
		var reused = second.GetUnionPlan(newUnion);

		Assert.Same(newPayload, reused.AlignmentCarrier);
		Assert.NotSame(oldPayload, reused.AlignmentCarrier);
		Assert.Equal(3L, second.QueryStatistics.Reuses);
		Assert.Equal(0L, second.QueryStatistics.Computations);
	}

	/// <summary>
	/// A mutable declaration's storage changes must not be hidden by a cached physical plan.
	/// Both direct field-list edits and nested union mutations are visible at capture time.
	/// </summary>
	[Fact]
	public void PhysicalShapeChangesInvalidateLayoutWithoutGenerationHeuristics()
	{
		var service = Service();
		var union = new UnionTypeSymbol("Value", [new UnionFieldSymbol("A", TypeSymbol.Int, false)]);
		var outer = Struct("Outer", ("Value", union));
		Assert.Equal(8L, service.GetStructPlan(outer).Size);

		union.IsUnsafe = true;
		Assert.Equal(4L, service.GetStructPlan(outer).Size);

		outer.Fields.Add(new StructFieldSymbol("Extra", TypeSymbol.Long));
		Assert.Equal(16L, service.GetStructPlan(outer).Size);

		union.PopulateFields([new UnionFieldSymbol("A", TypeSymbol.Long, false)]);
		Assert.Equal(8L, service.GetStructPlan(outer).Field("Value").Size);

		union.MarkLayoutIncomplete();
		Assert.False(service.TryGetLayout(outer, out _));
		union.PopulateFields([new UnionFieldSymbol("A", TypeSymbol.Byte, false)]);
		Assert.True(service.TryGetLayout(outer, out var completed));
		Assert.Equal(16L, completed.Size);
	}

	/// <summary>
	/// Nested offset queries depend on the current physical shape and reuse only
	/// immutable plans. A removed member cannot inherit its former offset.
	/// </summary>
	[Fact]
	public void FieldOffsetsReuseAndInvalidateNestedPhysicalPlans()
	{
		var inputs = new QueryInputs();
		var firstQueries = new QuerySnapshot(inputs);
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var first = new TypeLayoutService(target, firstQueries);
		var oldType = SequentialStruct("Outer", ("Prefix", TypeSymbol.Byte),
			("Child", SequentialStruct("Inner", ("Prefix", TypeSymbol.Byte), ("Value", TypeSymbol.Int))));
		Assert.Equal<long?>(8L, first.TryGetFieldOffset(oldType, ["Child", "Value"], cancellation: TestContext.Current.CancellationToken));

		var nextQueries = firstQueries.ApplyChanges(inputs);
		var next = new TypeLayoutService(target, nextQueries);
		var inner = SequentialStruct("Inner", ("Prefix", TypeSymbol.Byte), ("Value", TypeSymbol.Int));
		var outer = SequentialStruct("Outer", ("Prefix", TypeSymbol.Byte), ("Child", inner));
		Assert.Equal<long?>(8L, next.TryGetFieldOffset(outer, ["Child", "Value"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(1L, nextQueries.GetFamilyStatistics("layout.offset").Reuses);

		inner.PopulateFields([new StructFieldSymbol("Prefix", TypeSymbol.Byte), new StructFieldSymbol("Value", TypeSymbol.Long)]);
		Assert.Equal<long?>(16L, next.TryGetFieldOffset(outer, ["Child", "Value"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(1L, nextQueries.GetFamilyStatistics("layout.offset").Computations);
		Assert.Null(next.TryGetFieldOffset(outer, ["Child", "Missing"], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal<long?>(8L, first.TryGetFieldOffset(oldType, ["Child", "Value"], cancellation: TestContext.Current.CancellationToken));
		GC.KeepAlive(firstQueries);
	}

	/// <summary>
	/// Pointer-like values follow the active target pointer width, not host width.
	/// This covers safe references, raw pointers, slices/views, and delegate carriers.
	/// </summary>
	[Theory]
	[InlineData(4, "i686-pc-linux-gnu")]
	[InlineData(8, "x86_64-pc-linux-gnu")]
	public void PointerWidthChangesLayoutForReferencesDelegatesAndSlices(int pointerBytes, string triple)
	{
		var service = Service(pointerBytes, triple);
		var reference = new PointerTypeSymbol(TypeSymbol.Int, isMutable: false);
		var refvar = new PointerTypeSymbol(TypeSymbol.Int, isMutable: true);
		var raw = new RawPointerTypeSymbol(TypeSymbol.Int);
		var slice = new SliceTypeSymbol(TypeSymbol.Int);
		var safeDelegate = new DelegateTypeSymbol("Handler", TypeSymbol.Void, [], [], [], isNative: false, callingConvention: null);
		var nativeDelegate = new DelegateTypeSymbol("Fn", TypeSymbol.Void, [], [], [], isNative: true, callingConvention: "C");

		Assert.Equal(new TypeLayout(pointerBytes, pointerBytes), service.GetLayout(reference));
		Assert.Equal(new TypeLayout(pointerBytes, pointerBytes), service.GetLayout(refvar));
		Assert.Equal(new TypeLayout(pointerBytes, pointerBytes), service.GetLayout(raw));
		Assert.Equal(new TypeLayout(pointerBytes * 2, pointerBytes), service.GetLayout(slice));
		Assert.Equal(new TypeLayout(pointerBytes * 2, pointerBytes), service.GetLayout(safeDelegate));
		Assert.Equal(new TypeLayout(pointerBytes, pointerBytes), service.GetLayout(nativeDelegate));
	}

	/// <summary>Pointer-width-sensitive aggregate cases (tagged union containing pointer / array stride) follow target pointer width.</summary>
	[Theory]
	[InlineData(8, "x86_64-pc-linux-gnu")]
	[InlineData(4, "i686-pc-linux-gnu")]
	public void PointerWidthChangesLayoutForTaggedUnionAndArrays(int pointerBytes, string triple)
	{
		var service = Service(pointerBytes, triple);
		var tagged = new UnionTypeSymbol(
			"PtrOrInt",
			[
				new UnionFieldSymbol("Ptr", new RawPointerTypeSymbol(TypeSymbol.Int), false),
				new UnionFieldSymbol("Value", TypeSymbol.Int, false),
			]);

		var layout = service.GetLayout(tagged);
		Assert.Equal(pointerBytes, layout.Alignment);
		Assert.Equal(pointerBytes * 2, layout.Size);

		var arr = service.GetLayout(new ArrayTypeSymbol(tagged, 3));
		Assert.Equal(pointerBytes * 2 * 3, arr.Size);
		Assert.Equal(pointerBytes, arr.Alignment);
	}

	/// <summary>
	/// Unsupported targets are reported explicitly; no fallback/native-aggregate guess.
	/// </summary>
	[Fact]
	public void UnsupportedTargetIsRejectedWithoutFallback()
	{
		var target = TargetContext.Create("mystery-unknown-none", 8);
		Assert.False(target.SupportsNativeAggregateAbi);
		Assert.Equal(NativeAggregateAbiFamily.Unsupported, target.NativeAggregateFamily);
		Assert.False(target.IsLayoutSupported);
	}

	/// <summary>
	/// Target facts expose native integer, pointer/function-pointer width and
	/// alignment, address spaces, primitive storage/value widths, calling
	/// conventions and endianness from one selected profile.
	/// </summary>
	[Theory]
	[InlineData("x86_64-pc-windows-msvc", 8, 8)]
	[InlineData("i686-pc-linux-gnu", 4, 4)]
	public void TargetContextExposesCompletePrimitiveAndPointerFacts(string triple, int pointerBytes, int longAlignment)
	{
		var target = CompilationTargetProfile.Resolve(triple, pointerBytes);
		Assert.True(target.IsLayoutSupported);
		Assert.Equal(TargetEndianness.Little, target.Endianness);
		Assert.Equal(pointerBytes * 8, target.NativeIntegerBitWidth);
		Assert.Equal(pointerBytes, target.NativeIntegerBytes);
		Assert.Equal(pointerBytes, target.PointerAlignment);
		Assert.Equal(pointerBytes, target.FunctionPointerBytes);
		Assert.Equal(pointerBytes, target.FunctionPointerAlignment);
		Assert.Equal(0, target.PointerAddressSpace);
		Assert.Equal(0, target.FunctionPointerAddressSpace);
		Assert.Contains("C", target.SupportedCallingConventions);
		Assert.Contains("system", target.SupportedCallingConventions);
		Assert.Equal(TargetCharSignedness.Unspecified, target.PlainCharSignedness);

		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Int, out var intFacts));
		Assert.Equal(new TargetPrimitiveFacts(4, 4, 32, TargetPrimitiveKind.Integer, true), intFacts);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Long, out var longFacts));
		Assert.Equal(8, longFacts.StorageBytes);
		Assert.Equal(longAlignment, longFacts.Alignment);
		Assert.Equal(64, longFacts.ValueBits);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Bool, out var boolFacts));
		Assert.Equal(new TargetPrimitiveFacts(1, 1, 1, TargetPrimitiveKind.Boolean, false), boolFacts);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.NUInt, out var nativeFacts));
		Assert.Equal(pointerBytes, nativeFacts.StorageBytes);
		Assert.Equal(pointerBytes * 8, nativeFacts.ValueBits);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Char, out var charFacts));
		Assert.Equal(4, charFacts.StorageBytes);
		Assert.Equal(32, charFacts.ValueBits);
		Assert.False(charFacts.IsSigned);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.NChar, out var ncharFacts));
		Assert.Equal(1, ncharFacts.StorageBytes);
		Assert.Equal(8, ncharFacts.ValueBits);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Double, out var doubleFacts));
		Assert.Equal(new TargetPrimitiveFacts(8, longAlignment, 64, TargetPrimitiveKind.FloatingPoint, true), doubleFacts);
	}

	/// <summary>
	/// Unknown targets and big-endian layouts remain explicitly unavailable;
	/// no host layout or little-endian assumption is substituted.
	/// </summary>
	[Fact]
	public void UnsupportedAndBigEndianTargetFactsStayUnavailable()
	{
		var unknown = CompilationTargetProfile.Resolve("riscv64-unknown-linux-gnu", 8);
		Assert.Null(unknown.DataLayout);
		Assert.False(unknown.IsLayoutSupported);
		Assert.Equal("riscv64-unknown-linux-gnu", unknown.Triple);

		var bigEndian = TargetContext.Create("x86_64-pc-linux-gnu", 8, "E-m:e-p:64:64-i64:64");
		Assert.Equal(TargetEndianness.Big, bigEndian.Endianness);
		Assert.False(bigEndian.IsLittleEndian);
		Assert.False(bigEndian.IsLayoutSupported);
	}
}
