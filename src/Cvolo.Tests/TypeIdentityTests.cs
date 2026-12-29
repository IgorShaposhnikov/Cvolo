using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using Cvolo.Syntax.Antlr;
using LLVMSharp.Interop;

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
	public void NominalDelegateDeclarationsWithIdenticalNamesRemainDistinct()
	{
		var first = new DelegateTypeSymbol("Handler", TypeSymbol.Void, [], [], [], isNative: false, callingConvention: null);
		var second = new DelegateTypeSymbol("Handler", TypeSymbol.Void, [], [], [], isNative: false, callingConvention: null);
		Assert.NotEqual<TypeSymbol>(first, second);
		Assert.Equal(2, new HashSet<TypeSymbol> { first, second }.Count);
	}

	/// <summary>
	/// Before the 0.0.21 identity migration, LLVM aggregate lookup could select storage
	/// by display name or fall back to i32. A distinct declaration with the same name
	/// must not acquire another declaration's representation. This fault injection
	/// uses a placeholder handle because rejection occurs before any LLVM operation.
	/// </summary>
	[Fact]
	public void MissingLlvmAggregateCannotBorrowSameNameStorage()
	{
		var registered = new StructTypeSymbol("Shared.Value", []);
		var missing = new StructTypeSymbol("Shared.Value", []);
		var registry = new Dictionary<TypeIdentity, LLVMTypeRef>
		{
			[registered.Identity] = default
		};
		var lowering = new LlvmTypeLowering(registry, 64);

		var exception = Assert.Throws<InvalidOperationException>(() => lowering.Lower(missing));
		Assert.Contains("No declared LLVM aggregate representation", exception.Message);
		Assert.Contains(missing.Name, exception.Message);
	}

	/// <summary>
	/// A raw pointer boundary must not demand a declared LLVM body for its pointee.
	/// The pointee may be incomplete or absent from the aggregate registry; only the
	/// opaque pointer representation is materialized.
	/// </summary>
	[Fact]
	public void RawPointerStorage_DoesNotLowerIncompletePointeeAggregate()
	{
		var incomplete = new StructTypeSymbol("Incomplete", []);
		incomplete.MarkLayoutIncomplete();
		var lowering = new LlvmTypeLowering(new Dictionary<TypeIdentity, LLVMTypeRef>(), 64);

		var physical = lowering.Lower(new RawPointerTypeSymbol(incomplete));

		Assert.Equal(LLVMTypeKind.LLVMPointerTypeKind, physical.Kind);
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

	/// <summary>
	/// The same declaration reconstructed from package API/source in different snapshots
	/// has a stable producer key, not a shared mutable symbol or a process allocation ID.
	/// Case-insensitive package IDs retain the selected resolver policy.
	/// </summary>
	[Fact]
	public void ProducerKeyIsStableAcrossSnapshotsAndIndependentOfArtifactBinding()
	{
		var first = BindPackageType("Physics", "1.0.0", "first-hash", "first.cvl");
		var same = BindPackageType("PHYSICS", "1.0.0", "replacement-hash", "reconstructed.cvl");
		var different = BindPackageType("Graphics", "1.0.0", "first-hash", "first.cvl");
		var version = BindPackageType("Physics", "2.0.0", "first-hash", "first.cvl");

		Assert.NotEqual(first.Identity, same.Identity);
		Assert.Equal(first.Identity.DeclarationKey, same.Identity.DeclarationKey);
		Assert.NotEqual(first.Identity.DeclarationKey, different.Identity.DeclarationKey);
		Assert.NotEqual(first.Identity.DeclarationKey, version.Identity.DeclarationKey);
		Assert.True(new PointerTypeSymbol(first, false).Identity.TryGetExternalKey(out var firstKey));
		Assert.True(new PointerTypeSymbol(same, false).Identity.TryGetExternalKey(out var sameKey));
		Assert.True(new PointerTypeSymbol(different, false).Identity.TryGetExternalKey(out var otherKey));
		Assert.Equal(firstKey, sameKey);
		Assert.NotEqual(firstKey, otherKey);
		Assert.False(new StructTypeSymbol("Shared.Value", []).Identity.TryGetExternalKey(out _));
	}

	/// <summary>
	/// A verified package plan belongs to the producer declaration rather than to its displayed
	/// name. Two producers can publish different physical facts for the same qualified name.
	/// A local declaration with that name must not inherit either package's plan.
	/// </summary>
	[Fact]
	public void ImportedLayoutSelectionUsesProducerDeclaration()
	{
		var first = BindPackageType("Physics", "1.0.0", "first", "physics.cvl");
		var second = BindPackageType("Graphics", "1.0.0", "second", "graphics.cvl");
		var service = new TypeLayoutService(8);
		var sequential = new StructTypeSymbol(first.Name, first.Fields) { IsSequentialLayout = true };
		var firstPlan = service.GetStructPlan(sequential);
		var secondPlan = service.GetStructPlan(second);
		service.RegisterImportedPlan(firstPlan, first.Identity.DeclarationKey!.Module);
		service.RegisterImportedPlan(secondPlan, second.Identity.DeclarationKey!.Module);

		Assert.Same(firstPlan, service.GetStructPlan(first));
		Assert.Same(secondPlan, service.GetStructPlan(second));
		var local = new StructTypeSymbol(first.Name, first.Fields);
		Assert.Equal(8L, service.GetStructPlan(local).Size);
		Assert.Equal(12L, firstPlan.Size);
	}

	/// <summary>
	/// An arbitrary symbol with a primitive spelling is not a primitive type. This also makes
	/// primitive keys independent of the order in which declaration identities were allocated.
	/// </summary>
	[Fact]
	public void PrimitiveFactsUseKindRatherThanSpelling()
	{
		var unrelated = new TypeSymbol("int");
		Assert.NotEqual(TypeSymbol.Int, unrelated);
		Assert.False(TypeSymbol.IsIntegerType(unrelated));
		Assert.False(new TypeLayoutService(8).TryGetLayout(unrelated, out _));
		Assert.True(TypeSymbol.Int.Identity.TryGetExternalKey(out var integer));
		Assert.True(TypeSymbol.UInt.Identity.TryGetExternalKey(out var unsigned));
		Assert.NotEqual(integer, unsigned);
	}

	/// <summary>
	/// Repeated compound keys are interned within one binding snapshot. A different snapshot's
	/// handle must never enter the first snapshot's compound identity domain, even when both
	/// handles denote the same external declaration.
	/// </summary>
	[Fact]
	public void CompoundKeysAreInternedAndRejectForeignUniverseHandles()
	{
		var first = BindPackageType("Physics", "1.0.0", "same-hash", "first.cvl");
		var second = BindPackageType("Physics", "1.0.0", "same-hash", "second.cvl");
		Assert.NotNull(first.Identity.Universe);
		Assert.NotSame(first.Identity.Universe, second.Identity.Universe);
		Assert.Same(new PointerTypeSymbol(first, false).Identity, new PointerTypeSymbol(first, false).Identity);
		Assert.Same(new ArrayTypeSymbol(first, 2).Identity, new ArrayTypeSymbol(first, 2).Identity);
		Assert.Throws<InvalidOperationException>(() => TypeIdentity.Constructed(first.Identity, [second]));
		Assert.Throws<InvalidOperationException>(() => first.Identity.Universe!.Intern(second.Identity));
	}

	[Fact]
	public void ConstructedTypeIdentityDependsOnDefinitionAndOrderedArguments()
	{
		var definition = BindPackageType("Container", "1.0.0", "same-hash", "container.cvl");

		var a = TypeIdentity.Constructed(definition.Identity, [TypeSymbol.Int]);
		var b = TypeIdentity.Constructed(definition.Identity, [TypeSymbol.Int]);
		var c = TypeIdentity.Constructed(definition.Identity, [TypeSymbol.Long]);
		var d = TypeIdentity.Constructed(definition.Identity, [TypeSymbol.Int, TypeSymbol.Long]);
		var e = TypeIdentity.Constructed(definition.Identity, [TypeSymbol.Long, TypeSymbol.Int]);

		Assert.Same(a, b);
		Assert.NotSame(a, c);
		Assert.NotSame(d, e);
		Assert.NotEqual(definition.Identity, a);
	}

	/// <summary>
	/// Package provenance alone does not establish a precompiled representation. The API-only
	/// import path retains local layout; an actual compiled import without its own verified
	/// plan must fail closed rather than borrowing an unrelated plan or recomputing it.
	/// </summary>
	[Fact]
	public void OnlyPrecompiledDeclarationsRequireProducerLayout()
	{
		var apiOnly = BindPackageType("Api", "1.0.0", "api", "api.cvl");
		var compiled = BindPackageType("Compiled", "1.0.0", "compiled", "compiled.cvl", requiresProducerLayout: true);
		var service = new TypeLayoutService(8);
		var unrelated = service.GetStructPlan(apiOnly);
		service.RegisterImportedPlan(unrelated, apiOnly.Identity.DeclarationKey!.Module);

		Assert.Equal(8L, service.GetStructPlan(apiOnly).Size);
		Assert.Throws<Cvolo.Core.Layout.LayoutPlanConflictException>(() => service.GetStructPlan(compiled));

		service.RegisterImportedPlan(unrelated, compiled.Identity.DeclarationKey!.Module);
		Assert.Same(unrelated, service.GetStructPlan(compiled));
	}

	/// <summary>
	/// A nested nominal declaration with the same display name is not a cycle in
	/// the ownership graph. Its owning descendants still require destruction.
	/// </summary>
	[Fact]
	public void OwnershipRecursionDoesNotMergeDistinctDeclarationsWithEqualNames()
	{
		var context = new BindingContext();
		var resource = new StructTypeSymbol("Resource", []);
		var destructor = new Cvolo.Analysis.Symbols.FunctionSymbol("Resource.~Resource", TypeSymbol.Void, []);
		context.RegisterDestructor(resource, destructor);
		var nested = new StructTypeSymbol("Shared", [new StructFieldSymbol("resource", resource)]);
		var outer = new StructTypeSymbol("Shared", [new StructFieldSymbol("nested", nested)]);

		Assert.True(Cvolo.Analysis.Ownership.OwnershipTypeFacts.NeedsDestruction(outer, context));
	}

	/// <summary>
	/// Destructor ownership is nominal and cannot leak into a distinct same-name
	/// declaration through classification or the native eligibility predicate.
	/// </summary>
	[Fact]
	public void DestructorFactsBelongToTheRegisteredOwner()
	{
		var context = new BindingContext();
		var owner = new StructTypeSymbol("Shared.Value", []);
		var other = new StructTypeSymbol("Shared.Value", []);
		var destructor = new Cvolo.Analysis.Symbols.FunctionSymbol("Shared.Value.~Value", TypeSymbol.Void, []);
		context.RegisterDestructor(owner, destructor);

		Assert.Same(destructor, context.Destructors[owner.Identity]);
		Assert.False(context.Destructors.ContainsKey(other.Identity));
		Assert.True(Cvolo.Analysis.Ownership.OwnershipTypeFacts.NeedsDestruction(owner, context));
		Assert.False(Cvolo.Analysis.Ownership.OwnershipTypeFacts.NeedsDestruction(other, context));
		var classification = new Cvolo.Analysis.Passes.ClassificationAnalyzer(context);
		Assert.Equal(Cvolo.Analysis.Passes.CopyKind.ResourceMove, classification.Classify(owner));
		Assert.Equal(Cvolo.Analysis.Passes.CopyKind.TrivialCopy, classification.Classify(other));
		Assert.True(Cvolo.Analysis.Symbols.FFI.NativeAbiSemanticSafety.ContainsResourceBearingValue(context, owner));
		Assert.False(Cvolo.Analysis.Symbols.FFI.NativeAbiSemanticSafety.ContainsResourceBearingValue(context, other));
	}

	/// <summary>
	/// Published conformance must not authorize a distinct owner or interface with
	/// the same display spelling, even when their member shapes are identical.
	/// </summary>
	[Fact]
	public void NominalConformanceDoesNotLeakAcrossEqualNames()
	{
		var path = Path.Combine(AppContext.BaseDirectory, "TestCases", "Interfaces", "NominalConformanceIdentity.cvl");
		var source = new CompilationContext(File.ReadAllText(path), path);
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(source)!;
		Assert.False(parser.Diagnostics.HasErrors);
		var binder = new Binder();
		binder.Context.FileContexts.Add(unit, source);
		binder.Bind([unit]);
		Assert.False(binder.Context.Diagnostics.HasErrors);

		var context = binder.Context;
		var owner = context.StructTypes["Value"];
		var contract = context.InterfaceTypes["IValue"];
		var unrelatedOwner = new StructTypeSymbol(owner.Name, []);
		var unrelatedContract = new InterfaceTypeSymbol(contract.Name, contract.Declaration);

		Assert.True(context.HasInterfaceConformance(owner, contract));
		Assert.False(context.HasInterfaceConformance(unrelatedOwner, contract));
		Assert.False(context.HasInterfaceConformance(owner, unrelatedContract));
	}

	/// <summary>
	/// Target width is independent of host width and fixed-width integer categories.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, 32)]
	[InlineData("x86_64-pc-linux-gnu", 8, 64)]
	public void IntegerValueWidthFollowsTarget(string triple, int pointerBytes, int expected)
	{
		var target = TargetContext.Create(triple, pointerBytes);
		Assert.Equal(expected, target.GetIntegerBitWidth(TypeSymbol.NInt));
		Assert.Equal(expected, target.GetIntegerBitWidth(TypeSymbol.NUInt));
		Assert.Equal(64, target.GetIntegerBitWidth(TypeSymbol.Long));
		Assert.Equal(8, target.GetIntegerBitWidth(TypeSymbol.Byte));
	}

	/// <summary>
	/// Empty storage, unresolved parameters and invalid inline recursion cannot
	/// be confused by physical layout consumers.
	/// </summary>
	[Fact]
	public void LayoutQueryDistinguishesConcreteDependentAndInvalid()
	{
		var service = new TypeLayoutService(8);
		var empty = new StructTypeSymbol("Empty", []);
		var recursive = new StructTypeSymbol("Recursive", []);
		recursive.PopulateFields([new StructFieldSymbol("Self", recursive)]);

		var concrete = service.QueryLayout(empty);
		var dependent = service.QueryLayout(new TypeParameterSymbol("T"));
		var invalid = service.QueryLayout(recursive);

		Assert.Equal(TypeLayoutStatus.Concrete, concrete.Status);
		Assert.Equal(0L, concrete.Layout!.Value.Size);
		Assert.Equal(TypeLayoutStatus.Dependent, dependent.Status);
		Assert.Null(dependent.Layout);
		Assert.Equal(TypeLayoutStatus.Invalid, invalid.Status);
		Assert.Null(invalid.Layout);
	}

	/// <summary>
	/// D01 classifies copyable aggregates using final object size, including padding.
	/// The threshold does not depend on the number of logical fields.
	/// </summary>
	[Theory]
	[InlineData(15, CopyKind.TrivialCopy)]
	[InlineData(16, CopyKind.TrivialCopy)]
	[InlineData(17, CopyKind.LargeCopy)]
	public void CopyClassificationUsesFinalObjectSize(int size, CopyKind expected)
	{
		var context = new BindingContext();
		var fields = Enumerable.Range(0, size).Select(index => new StructFieldSymbol($"Field{index}", TypeSymbol.Byte)).ToArray();
		var type = new StructTypeSymbol("Value", fields);
		var analyzer = new ClassificationAnalyzer(context);

		Assert.Equal(expected, analyzer.Classify(type, out var physicalSize));
		Assert.Equal((long)size, physicalSize);
	}

	/// <summary>
	/// A valid empty object retains its zero-byte copy classification, while inline
	/// recursion has no concrete storage and cannot be mistaken for zero size.
	/// </summary>
	[Fact]
	public void CopyClassificationDistinguishesEmptyStorageFromInvalidLayout()
	{
		var analyzer = new ClassificationAnalyzer(new BindingContext());
		var empty = new StructTypeSymbol("Empty", []);
		var recursive = new StructTypeSymbol("Recursive", []);
		recursive.PopulateFields([new StructFieldSymbol("Self", recursive)]);

		Assert.Equal(CopyKind.TrivialCopy, analyzer.Classify(empty, out var emptySize));
		Assert.Equal(0L, emptySize);
		Assert.Equal(CopyKind.Unavailable, analyzer.Classify(recursive, out var recursiveSize));
		Assert.Null(recursiveSize);
	}

	/// <summary>
	/// D01 classifies against the selected target's pointer padding, so the same
	/// sequential aggregate can cross the trivial-copy threshold between 32-bit and 64-bit targets.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, 12, CopyKind.TrivialCopy)]
	[InlineData("x86_64-pc-linux-gnu", 8, 24, CopyKind.LargeCopy)]
	public void CopyClassificationUsesTargetDependentPhysicalSize(
		string triple,
		int pointerBytes,
		int expectedSize,
		CopyKind expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		var type = new StructTypeSymbol("TargetPadded",
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Pointer", TypeSymbol.NInt),
			new StructFieldSymbol("Tail", TypeSymbol.Byte)
		])
		{
			IsSequentialLayout = true
		};
		var analyzer = new ClassificationAnalyzer(context);

		Assert.Equal(expected, analyzer.Classify(type, out var physicalSize));
		Assert.Equal((long)expectedSize, physicalSize);
	}

	/// <summary>
	/// Resource ownership takes precedence over the D01 size threshold,
	/// and an incomplete copyable declaration has no certified copy size.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(17)]
	public void CopyClassificationKeepsOwnershipIndependentOfSize(int size)
	{
		var context = new BindingContext();
		var fields = Enumerable.Range(0, size).Select(index => new StructFieldSymbol($"Field{index}", TypeSymbol.Byte)).ToArray();
		var owner = new StructTypeSymbol("Owner", fields);
		var incomplete = new StructTypeSymbol("Incomplete", fields);
		incomplete.MarkLayoutIncomplete();
		context.RegisterDestructor(owner, new Cvolo.Analysis.Symbols.FunctionSymbol("Owner.~Owner", TypeSymbol.Void, []));
		var analyzer = new ClassificationAnalyzer(context);

		Assert.Equal(CopyKind.ResourceMove, analyzer.Classify(owner, out var ownerSize));
		Assert.Null(ownerSize);
		Assert.Equal(CopyKind.Unavailable, analyzer.Classify(incomplete, out var incompleteSize));
		Assert.Null(incompleteSize);
	}

	/// <summary>
	/// D01 uses the selected physical layout instead of the logical payload
	/// when an ordinary struct can be reordered to eliminate padding.
	/// </summary>
	[Theory]
	[InlineData(false, 16, CopyKind.TrivialCopy)]
	[InlineData(true, 24, CopyKind.LargeCopy)]
	public void CopyClassificationUsesSelectedPaddingPolicy(bool sequential, int expectedSize, CopyKind expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		var type = new StructTypeSymbol("Padded",
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Wide", TypeSymbol.Long),
			new StructFieldSymbol("Value", TypeSymbol.Int)
		])
		{
			IsSequentialLayout = sequential
		};
		var analyzer = new ClassificationAnalyzer(context);

		Assert.Equal(expected, analyzer.Classify(type, out var physicalSize));
		Assert.Equal((long)expectedSize, physicalSize);
	}

	/// <summary>
	/// A recovery spelling must not certify a concrete copy classification.
	/// </summary>
	[Theory]
	[InlineData("int")]
	[InlineData("Unknown")]
	public void CopyClassificationRejectsRecoverySymbols(string name)
	{
		var analyzer = new ClassificationAnalyzer(new BindingContext());

		Assert.Equal(CopyKind.Unavailable, analyzer.Classify(new TypeSymbol(name), out var size));
		Assert.Null(size);
	}

	/// <summary>
	/// Nested aggregates use the completed outer physical size, including the nested
	/// member size and outer padding, rather than a flat field sum.
	/// </summary>
	[Theory]
	[InlineData(false, 16, CopyKind.TrivialCopy)]
	[InlineData(true, 24, CopyKind.LargeCopy)]
	public void CopyClassificationUsesNestedCompletedPhysicalSize(bool sequentialInner, int expectedSize, CopyKind expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		var inner = new StructTypeSymbol("Inner",
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Wide", TypeSymbol.Long),
			new StructFieldSymbol("Value", TypeSymbol.Int)
		])
		{
			IsSequentialLayout = sequentialInner
		};
		var outer = new StructTypeSymbol("Outer",
		[
			new StructFieldSymbol("Nested", inner)
		]);
		var analyzer = new ClassificationAnalyzer(context);

		Assert.Equal(expected, analyzer.Classify(outer, out var physicalSize));
		Assert.Equal((long)expectedSize, physicalSize);
	}

	/// <summary>
	/// Imported producer plans remain authoritative for D01 classification even when
	/// the consumer would otherwise select a smaller optimized layout.
	/// </summary>
	[Fact]
	public void CopyClassificationUsesValidatedImportedPlan()
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var consumer = new BindingContext();
		consumer.ConfigureTarget(target);
		var producerShape = new StructTypeSymbol("Padded",
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Wide", TypeSymbol.Long),
			new StructFieldSymbol("Value", TypeSymbol.Int)
		])
		{
			IsSequentialLayout = true
		};
		var imported = new TypeLayoutService(target).GetStructPlan(producerShape);
		consumer.LayoutService.RegisterImportedPlan(imported);

		var declaration = new StructTypeSymbol("Padded",
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Wide", TypeSymbol.Long),
			new StructFieldSymbol("Value", TypeSymbol.Int)
		]);
		var analyzer = new ClassificationAnalyzer(consumer);

		Assert.Equal(CopyKind.LargeCopy, analyzer.Classify(declaration, out var physicalSize));
		Assert.Equal(24L, physicalSize);
		Assert.Equal(CopyKind.TrivialCopy, new ClassificationAnalyzer(new BindingContext()).Classify(
			new StructTypeSymbol("Unimported",
			[
				new StructFieldSymbol("Kind", TypeSymbol.Byte),
				new StructFieldSymbol("Wide", TypeSymbol.Long),
				new StructFieldSymbol("Value", TypeSymbol.Int)
			]), out var localSize));
		Assert.Equal(16L, localSize);
	}

	/// <summary>
	/// Unions classify from their final physical representation; NPO options retain
	/// their existing reference-bearing ownership rules independently of size.
	/// </summary>
	[Fact]
	public void CopyClassificationUsesUnionLayoutAndKeepsNpoOwnership()
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		var analyzer = new ClassificationAnalyzer(context);
		var raw = new UnionTypeSymbol("Raw",
		[
			new UnionFieldSymbol("Small", TypeSymbol.Byte, false),
			new UnionFieldSymbol("Wide", TypeSymbol.Long, false)
		])
		{
			IsUnsafe = true
		};
		var largePayload = new StructTypeSymbol("Payload",
		[
			new StructFieldSymbol("A", TypeSymbol.Double),
			new StructFieldSymbol("B", TypeSymbol.Double),
			new StructFieldSymbol("C", TypeSymbol.Double)
		]);
		var tagged = new UnionTypeSymbol("Tagged",
		[
			new UnionFieldSymbol("None", TypeSymbol.Void, true),
			new UnionFieldSymbol("Some", largePayload, false)
		]);
		var npo = new UnionTypeSymbol("MaybeRef",
		[
			new UnionFieldSymbol("None", TypeSymbol.Void, true),
			new UnionFieldSymbol("Some", new PointerTypeSymbol(TypeSymbol.Int, isMutable: false), false)
		]);

		Assert.Equal(CopyKind.TrivialCopy, analyzer.Classify(raw, out var rawSize));
		Assert.Equal(8L, rawSize);
		Assert.Equal(CopyKind.LargeCopy, analyzer.Classify(tagged, out var taggedSize));
		Assert.True(taggedSize > 16, $"Expected tagged union size above 16 but was {taggedSize}.");
		Assert.Equal(CopyKind.ResourceMove, analyzer.Classify(npo, out var npoSize));
		Assert.Null(npoSize);
		Assert.Equal(new TypeLayout(8, 8), context.LayoutService.GetLayout(npo));
	}

	/// <summary>
	/// A detached user declaration named Formatter must not acquire the SDK
	/// carrier role or bypass the canonical LLVM aggregate registry.
	/// </summary>
	[Fact]
	public void UserFormatterCannotBorrowBuiltinStorage()
	{
		var type = new StructTypeSymbol("Formatter", [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		Assert.False(type.IsCanonicalFormatter);

		var lowering = new Cvolo.Emitter.LLVM.Codegen.TypeLowering.LlvmTypeLowering(new Dictionary<TypeIdentity, LLVMSharp.Interop.LLVMTypeRef>(), 64);
		Assert.Throws<InvalidOperationException>(() => lowering.Lower(type));
	}

	private static StructTypeSymbol BindPackageType(string packageId, string version, string fingerprint, string path, bool requiresProducerLayout = false)
	{
		var source = new CompilationContext("""
			namespace Shared;

			public struct Value
			{
				byte First;
				int Wide;
				byte Last;
			}
			""", path);
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(source)!;
		Assert.False(parser.Diagnostics.HasErrors);
		var binder = new Binder();
		binder.Context.FileContexts.Add(unit, source);
		binder.Context.RegisterPackageUnit(source, packageId, version, fingerprint, requiresProducerLayout);
		binder.Bind([unit]);
		Assert.False(binder.Context.Diagnostics.HasErrors);
		return binder.Context.StructTypes["Shared.Value"];
	}


	/// <summary>
	/// The shared primitive identity is a descriptor, not a mutable
	/// declaration. Changing a nominal declaration in one universe cannot
	/// change a primitive or another universe's declaration.
	/// </summary>
	[Theory]
	[InlineData("int")]
	[InlineData("nint")]
	[InlineData("bool")]
	[InlineData("void")]
	public void SharedPrimitiveVisibilityCannotBeMutated(string name)
	{
		var primitive = TypeSymbol.FromName(name)!;
		var first = new BindingContext();
		var second = new BindingContext();
		Assert.Same(primitive, first.ResolveType(name));
		Assert.Same(primitive, second.ResolveType(name));
		Assert.Equal(Cvolo.Core.AST.Base.Visibility.Internal, primitive.Visibility);
		Assert.Throws<InvalidOperationException>(() => primitive.Visibility = Cvolo.Core.AST.Base.Visibility.Public);
		Assert.Equal(Cvolo.Core.AST.Base.Visibility.Internal, second.ResolveType(name)!.Visibility);

		var nominal = new StructTypeSymbol("Local", []);
		nominal.Visibility = Cvolo.Core.AST.Base.Visibility.Public;
		Assert.Equal(Cvolo.Core.AST.Base.Visibility.Public, nominal.Visibility);
	}

	/// <summary>
	/// Same-named delegate declarations in different namespaces are distinct nominal
	/// declarations. Signature shape is not identity.
	/// </summary>
	[Fact]
	public void NominalDelegateIdentityAcrossNamespacesRemainsDistinct()
	{
		var parser = new AntlrSyntaxParser();
		var aSource = new CompilationContext("""
			namespace A;
			public delegate int Handler(int value);
			""", "A.cvl");
		var bSource = new CompilationContext("""
			namespace B;
			public delegate int Handler(int value);
			""", "B.cvl");
		var aUnit = parser.Parse(aSource)!;
		var bUnit = parser.Parse(bSource)!;
		Assert.False(parser.Diagnostics.HasErrors, string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics));

		var binder = new Binder();
		binder.Context.FileContexts.Add(aUnit, aSource);
		binder.Context.FileContexts.Add(bUnit, bSource);
		binder.Bind([aUnit, bUnit]);
		Assert.False(binder.Context.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Context.Diagnostics.Diagnostics));

		var a = binder.Context.DelegateTypes["A.Handler"];
		var b = binder.Context.DelegateTypes["B.Handler"];
		Assert.NotEqual<TypeSymbol>(a, b);
		Assert.NotEqual(a.Identity, b.Identity);
		Assert.NotSame(a, b);
		Assert.Equal("A.Handler", a.Name);
		Assert.Equal("B.Handler", b.Name);
	}

	/// <summary>
	/// Imported delegate identity is stable across source-stripped/API-style
	/// reconstruction snapshots for the same producer declaration, and distinct
	/// from a different producer module.
	/// </summary>
	[Fact]
	public void ImportedDelegateIdentityIsStableAcrossSnapshots()
	{
		var first = BindPackageDelegate("Physics", "1.0.0", "first-hash", "first.cvl");
		var same = BindPackageDelegate("PHYSICS", "1.0.0", "replacement-hash", "reconstructed.cvl");
		var different = BindPackageDelegate("Graphics", "1.0.0", "first-hash", "first.cvl");
		var version = BindPackageDelegate("Physics", "2.0.0", "first-hash", "first.cvl");

		Assert.NotEqual(first.Identity, same.Identity);
		Assert.Equal(first.Identity.DeclarationKey, same.Identity.DeclarationKey);
		Assert.NotEqual(first.Identity.DeclarationKey, different.Identity.DeclarationKey);
		Assert.NotEqual(first.Identity.DeclarationKey, version.Identity.DeclarationKey);
		Assert.True(new PointerTypeSymbol(first, false).Identity.TryGetExternalKey(out var firstKey));
		Assert.True(new PointerTypeSymbol(same, false).Identity.TryGetExternalKey(out var sameKey));
		Assert.True(new PointerTypeSymbol(different, false).Identity.TryGetExternalKey(out var otherKey));
		Assert.Equal(firstKey, sameKey);
		Assert.NotEqual(firstKey, otherKey);
	}

	/// <summary>
	/// Open/dependent constructed identities remain distinct by ordered arguments and
	/// cannot produce a concrete layout until closed.
	/// </summary>
	[Fact]
	public void OpenConstructedTypeIdentityIsDependentAndLayoutFree()
	{
		var definition = BindPackageType("Container", "1.0.0", "same-hash", "container.cvl");
		var t = new TypeParameterSymbol("T", TypeIdentity.Parameter(definition.Identity, 0));
		var u = new TypeParameterSymbol("U", TypeIdentity.Parameter(definition.Identity, 1));

		var openTU = TypeIdentity.Constructed(definition.Identity, [t, u]);
		var openUT = TypeIdentity.Constructed(definition.Identity, [u, t]);
		var openTU2 = TypeIdentity.Constructed(definition.Identity, [t, u]);
		var closed = TypeIdentity.Constructed(definition.Identity, [TypeSymbol.Int, TypeSymbol.Long]);

		Assert.Same(openTU, openTU2);
		Assert.NotSame(openTU, openUT);
		Assert.NotSame(openTU, closed);
		Assert.True(openTU.IsDependent);
		Assert.True(openUT.IsDependent);
		Assert.False(closed.IsDependent);

		var service = new TypeLayoutService(8);
		Assert.Equal(TypeLayoutStatus.Dependent, service.QueryLayout(t).Status);
		Assert.Equal(TypeLayoutStatus.Dependent, service.QueryLayout(u).Status);
	}

	/// <summary>Imported namespaced delegate keeps the same declaration identity when bound through a consumer unit.</summary>
	[Fact]
	public void ImportedDelegateIdentity_RemainsStableAcrossConsumerBind()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();

		var producer = new CompilationContext("""
			namespace Lib;
			public delegate int Handler(int value);
			""", "lib.cvl");
		var producerUnit = parser.Parse(producer)!;
		Assert.False(parser.Diagnostics.HasErrors, string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics));
		binder.Context.FileContexts.Add(producerUnit, producer);
		binder.Context.RegisterPackageUnit(producer, "LibPkg", "1.0.0", "hash-lib", requiresProducerLayout: false);
		binder.Bind([producerUnit]);
		Assert.False(binder.Context.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Context.Diagnostics.Diagnostics));

		var imported = binder.Context.DelegateTypes["Lib.Handler"];

		var consumer = new CompilationContext("""
			namespace App;
			using Lib;
			public struct S {
				public Lib.Handler Field;
			}
			""", "app.cvl");
		var consumerUnit = parser.Parse(consumer)!;
		Assert.False(parser.Diagnostics.HasErrors, string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics));
		binder.Context.FileContexts.Add(consumerUnit, consumer);
		binder.Bind([consumerUnit]);
		Assert.False(binder.Context.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Context.Diagnostics.Diagnostics));

		var afterConsumerBind = binder.Context.DelegateTypes["Lib.Handler"];
		Assert.Same(imported, afterConsumerBind);
		Assert.Equal(imported.Identity, afterConsumerBind.Identity);
	}

	/// <summary>
	/// Compound interning is order-deterministic for equivalent semantic keys:
	/// different construction order produces equal external keys and stable handles
	/// within each universe, without relying on transient IDs.
	/// </summary>
	[Fact]
	public void InterningOrderIsDeterministicForEquivalentKeys()
	{
		var firstUniverse = BindPackageType("Determinism", "1.0.0", "a", "a.cvl");
		var secondUniverse = BindPackageType("Determinism", "1.0.0", "a", "b.cvl");

		var a1 = TypeIdentity.Array(firstUniverse, 4);
		var b1 = TypeIdentity.Slice(firstUniverse);
		var c1 = TypeIdentity.Constructed(firstUniverse.Identity, [TypeSymbol.Int, TypeSymbol.Long]);
		var a1b = TypeIdentity.Array(firstUniverse, 4);
		var c1b = TypeIdentity.Constructed(firstUniverse.Identity, [TypeSymbol.Int, TypeSymbol.Long]);

		var c2 = TypeIdentity.Constructed(secondUniverse.Identity, [TypeSymbol.Int, TypeSymbol.Long]);
		var b2 = TypeIdentity.Slice(secondUniverse);
		var a2 = TypeIdentity.Array(secondUniverse, 4);

		Assert.Same(a1, a1b);
		Assert.Same(c1, c1b);
		Assert.True(a1.TryGetExternalKey(out var a1Key));
		Assert.True(a2.TryGetExternalKey(out var a2Key));
		Assert.True(c1.TryGetExternalKey(out var c1Key));
		Assert.True(c2.TryGetExternalKey(out var c2Key));
		Assert.Equal(a1Key, a2Key);
		Assert.Equal(c1Key, c2Key);
		Assert.NotEqual(a1Key, c1Key);
		Assert.NotSame(a1, b1);
		Assert.NotSame(a2, b2);
	}

	/// <summary>
	/// Existing transparent aliases are compilation-time names for their referent. Generic
	/// alias applications preserve the ordered argument identity instead of introducing a
	/// second nominal or constructed type.
	/// </summary>
	[Fact]
	public void TransparentTypeAliasesResolveToReferentIdentity()
	{
		var source = new CompilationContext("""
			struct Box<T> { T Value; }
			alias IntBox = Box<int>;
			alias MyBox<T> = Box<T>;
			int main() { return 0; }
			""", "alias.cvl");

		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(source)!;
		Assert.False(parser.Diagnostics.HasErrors, string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics));
		var binder = new Binder();
		binder.Context.FileContexts.Add(unit, source);
		binder.Bind([unit]);
		Assert.False(binder.Context.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Context.Diagnostics.Diagnostics));

		var boxInt = binder.Context.ResolveType("Box<int>");
		Assert.NotNull(boxInt);
		Assert.Same(boxInt, binder.Context.ResolveType("IntBox"));
		Assert.Same(boxInt, binder.Context.ResolveType("MyBox<int>"));
		Assert.Equal(boxInt.Identity, binder.Context.ResolveType("IntBox")!.Identity);

		var boxBool = binder.Context.ResolveType("MyBox<bool>");
		Assert.NotNull(boxBool);
		Assert.NotEqual(boxInt.Identity, boxBool.Identity);
	}

	/// <summary>
	/// External type keys encode stable declaration keys and semantic components, not a
	/// snapshot handle. Equivalent types in independent universes produce the same key, while
	/// qualifiers and array extents participate in the key.
	/// </summary>
	[Fact]
	public void ExternalTypeKeysRoundTripAcrossUniversesWithoutProcessHandles()
	{
		var first = BindPackageType("Physics", "1.0.0", "first-hash", "first.cvl");
		var second = BindPackageType("PHYSICS", "1.0.0", "replacement-hash", "second.cvl");

		TypeIdentity Wrap(TypeSymbol symbol)
		{
			return new ArrayTypeSymbol(new RawPointerTypeSymbol(new PointerTypeSymbol(symbol, false)), 3).Identity;
		}

		var firstIdentity = Wrap(first);
		var secondIdentity = Wrap(second);
		Assert.NotEqual(firstIdentity, secondIdentity);
		Assert.True(firstIdentity.TryGetExternalKey(out var firstKey));
		Assert.True(secondIdentity.TryGetExternalKey(out var secondKey));
		Assert.Equal(firstKey, secondKey);
		Assert.StartsWith("type-key-v1:", firstKey, StringComparison.Ordinal);
		Assert.DoesNotContain("#", firstKey, StringComparison.Ordinal);

		Assert.True(TypeIdentity.Parameter(first.Identity, 0).TryGetExternalKey(out var firstParameterKey));
		Assert.True(TypeIdentity.Parameter(second.Identity, 0).TryGetExternalKey(out var secondParameterKey));
		Assert.Equal(firstParameterKey, secondParameterKey);
		Assert.True(TypeIdentity.Parameter(first.Identity, 1).TryGetExternalKey(out var nextParameterKey));
		Assert.NotEqual(firstParameterKey, nextParameterKey);
	}

	/// <summary>
	/// Safe and native delegate declarations remain separate nominal families even when
	/// their source name and callable signature shape are identical.
	/// </summary>
	[Fact]
	public void NativeAndSafeDelegateFamiliesRemainDistinct()
	{
		var safe = new DelegateTypeSymbol("Handler", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: false, callingConvention: null);
		var native = new DelegateTypeSymbol("Handler", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: true, callingConvention: "C");

		Assert.NotEqual<TypeSymbol>(safe, native);
		Assert.NotEqual(safe.Identity, native.Identity);
		Assert.False(safe.IsNative);
		Assert.True(native.IsNative);
	}

	private static DelegateTypeSymbol BindPackageDelegate(string packageId, string version, string fingerprint, string path)
	{
		var source = new CompilationContext("""
			namespace Shared;

			public delegate int Handler(int value);
			""", path);
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(source)!;
		Assert.False(parser.Diagnostics.HasErrors);
		var binder = new Binder();
		binder.Context.FileContexts.Add(unit, source);
		binder.Context.RegisterPackageUnit(source, packageId, version, fingerprint, requiresProducerLayout: false);
		binder.Bind([unit]);
		Assert.False(binder.Context.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Context.Diagnostics.Diagnostics));
		return binder.Context.DelegateTypes["Shared.Handler"];
	}
}
