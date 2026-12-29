using System.Reflection;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Binder = Cvolo.Analysis.Binder;

namespace Cvolo.Tests;

/// <summary>
/// Layout mismatches injected into verified physical contracts must be rejected during
/// declaration verification, before aggregate bodies or functions are emitted.
/// </summary>
public sealed class DeclarationLayoutVerificationTests
{
	private const string Source = """
		struct Pair
		{
			byte Kind;
			long Value;
			int Count;
		}

		unsafe union RawValue
		{
			byte Small;
			long Wide;
		}

		union TaggedValue
		{
			byte Small;
			long Wide;
		}

		union MixedValue
		{
			long Number;
			byte[9] Buffer;
		}

		int main()
		{
			Pair pair = Pair { Kind: (byte)1, Value: (long)2, Count: 3 };
			TaggedValue tagged = TaggedValue { Small: (byte)4 };
			MixedValue mixed = MixedValue { Number: (long)5 };
			var int total = pair.Count + tagged.Small + (int)mixed.Number;
			unsafe
			{
				RawValue raw = RawValue { Small: (byte)6 };
				total += raw.Small;
			}
			return total;
		}
		""";

	[Theory]
	[InlineData("struct-offset", "Pair", "offset")]
	[InlineData("struct-size", "Pair", "expected size")]
	[InlineData("raw-as-tagged", "RawValue", "representation")]
	[InlineData("tagged-as-raw", "TaggedValue", "representation")]
	[InlineData("raw-as-null-pointer", "RawValue", "representation")]
	[InlineData("tagged-carrier", "MixedValue", "expected size")]
	[InlineData("union-size", "MixedValue", "expected size")]
	public void VerifiedAggregateLayoutMismatchIsRejectedBeforeEmission(string mutation, string typeName, string expectedMessage)
	{
		using var generator = new CodeGenerator("layout-mismatch", new TargetLayout());
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target, TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(Source, $"layout-mismatch-{mutation}.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		executable.ValidateForEmission();
		var moduleProof = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var contracts = moduleProof.PhysicalContracts;

		TypeSymbol type = typeName switch
		{
			"Pair" => binder.Context.StructTypes[typeName],
			_ => binder.Context.UnionTypes[typeName]
		};
		var receipt = contracts.Storage[type.Identity];
		var replacement = mutation switch
		{
			"struct-offset" => receipt with { Structure = ForgeStructPlan(receipt.Structure!, "Kind", field => field with { Offset = field.Offset + 1 }) },
			"struct-size" => receipt with { Structure = ForgeStructPlan(receipt.Structure!, null, field => field, sizeDelta: 8) },
			"raw-as-tagged" => receipt with { Union = receipt.Union! with { Representation = UnionRepresentation.Tagged, TagOffset = receipt.Union!.PayloadExtent } },
			"tagged-as-raw" => receipt with { Union = receipt.Union! with { Representation = UnionRepresentation.Raw, TagOffset = null } },
			"raw-as-null-pointer" => receipt with { Union = receipt.Union! with { Representation = UnionRepresentation.NullPointer } },
			"tagged-carrier" => receipt with { Union = receipt.Union! with { AlignmentCarrier = null, AlignmentCarrierIndex = null } },
			"union-size" => receipt with { Union = receipt.Union! with { Size = receipt.Union.Size + 8 } },
			_ => throw new ArgumentOutOfRangeException(nameof(mutation))
		};
		InjectStorage(contracts, type, replacement);

		var exception = Assert.Throws<InvalidOperationException>(() =>
		{
			generator.Emit(moduleProof, file, cancellationToken: TestContext.Current.CancellationToken);
		});
		Assert.Contains(typeName, exception.Message);
		Assert.Contains(expectedMessage, exception.Message);
		Assert.DoesNotContain("define ", generator.Module.PrintToString());
	}

	private static StructLayoutPlan ForgeStructPlan(
		StructLayoutPlan original,
		string? changedField,
		Func<StructLayoutField, StructLayoutField> transform,
		long sizeDelta = 0)
	{
		var fields = original.Fields.Select(field => string.Equals(field.Name, changedField, StringComparison.Ordinal) ? transform(field) : field).ToArray();
		return new StructLayoutPlan(
			original.TypeName,
			original.TargetDisplay,
			original.PointerBytes,
			original.Policy,
			fields,
			original.Size + sizeDelta,
			original.Alignment,
			original.PayloadSize + sizeDelta,
			original.Padding,
			canonicalIdentity: original.CanonicalIdentity);
	}

	private static void InjectStorage(PreparedPhysicalContracts contracts, TypeSymbol type, PreparedStorageReceipt replacement)
	{
		var field = typeof(PreparedPhysicalContracts).GetField("<Storage>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
			?? throw new InvalidOperationException("Prepared physical storage receipt field was not found.");
		field.SetValue(contracts, contracts.Storage.SetItem(type.Identity, replacement));
	}
}
