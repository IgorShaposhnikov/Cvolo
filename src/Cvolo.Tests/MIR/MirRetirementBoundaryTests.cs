using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;
using ReflectionBindingFlags = System.Reflection.BindingFlags;

namespace Cvolo.Tests.MIR;

public sealed class MirRetirementBoundaryTests : CompilerTestBase
{
	/// <summary>
	/// A legacy source emitter cannot silently recompute a missing lowering
	/// decision from binding context; the verified route remains independent
	/// of the missing source map.
	/// </summary>
	[Fact]
	public void EmitterCannotResolveMissingLoweringFromBindingContext()
	{
		using var generator = new CodeGenerator("retirement-missing-binding", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule();
		context.ResolvedBinaryExpressions.Clear();

		var error = Assert.Throws<InvalidOperationException>(() => generator.Emit(executable, file));
		Assert.Contains("canonical binding", error.Message, StringComparison.Ordinal);

		using var verifiedGenerator = new CodeGenerator("retirement-missing-binding-verified", new TargetLayout());
		var ir = verifiedGenerator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
		verifiedGenerator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Once MIR is sealed, emission consumes only the verified graph and its
	/// revision contract; mutable source expressions and resolved maps are not
	/// required.
	/// </summary>
	[Fact]
	public void SourceExpressionNotRequiredAfterMirSealed()
	{
		using var generator = new CodeGenerator("retirement-sealed-source", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule();
		ClearResolvedMaps(context);
		Assert.All(module.Plan.Bodies, body => Assert.NotNull(body.EffectRevision));

		using var sealedGenerator = new CodeGenerator("retirement-sealed-emission", new TargetLayout());
		var ir = sealedGenerator.Emit(module, file);
		Assert.True(sealedGenerator.VerifiedSemanticMapsDetached);
		Assert.Contains("mir_prologue", ir);
		sealedGenerator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Bounded legacy inference requires an explicit opt-in and cannot make a
	/// malformed or provisional graph eligible for final proof evidence.
	/// </summary>
	[Fact]
	public void ProvisionalInferenceCannotMakeInvalidGraphAccepted()
	{
		var (_, context) = AnalyzeProject("Memory/DirectHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
			ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(declaration, callable);
		Assert.True(provisional is not null, builder.CaptureFailure);
		var source = provisional!.Body;
		var effects = MirCallEffects.Analyze(context);

		Assert.Throws<InvalidOperationException>(() =>
			MirLowerer.InferBackingTransfers(default, source, effects));

		var inferred = MirLowerer.InferBackingTransfers(MirLegacyInferenceOptIn.Explicit, source, out var failure, effects);
		Assert.True(inferred.HasValue, failure);
		var graph = inferred.Value.Graph;
		var invalid = graph with { CleanupReceipt = null };
		Assert.False(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(invalid, effects, out _));
		Assert.False(MirEffectRevisionBoundary.TrySupplyReceipt(
			MirLocalOwnershipEffectFactsSupplier.Instance, invalid, effects, out _));
	}

	/// <summary>
	/// Absence of every legacy resolved map still allows verified module
	/// creation and emission from the sealed MIR contract.
	/// </summary>
	[Fact]
	public void ResolvedMapAbsenceStillAllowsVerifiedEmission()
	{
		using var generator = new CodeGenerator("retirement-empty-resolved", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		ClearResolvedMaps(context);

		var module = executable.GetVerifiedModule();
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Disabling the legacy compatibility route rejects legacy source emission
	/// unless the caller explicitly opts back into it; verified emission is
	/// unaffected.
	/// </summary>
	[Fact]
	public void LegacyRouteRequiresExplicitOptOut()
	{
		using var generator = new CodeGenerator("retirement-legacy-opt-out", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule();
		context.DisableLegacySourceResolution();

		var error = Assert.Throws<InvalidOperationException>(() => generator.Emit(executable, file));
		Assert.Contains("explicit legacy source-resolution compatibility route", error.Message, StringComparison.Ordinal);

		using var verifiedGenerator = new CodeGenerator("retirement-legacy-opt-out-verified", new TargetLayout());
		var ir = verifiedGenerator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);

		context.EnableLegacySourceResolution();
		using var legacyGenerator = new CodeGenerator("retirement-legacy-opt-in", new TargetLayout());
		var legacy = legacyGenerator.Emit(executable, file);
		Assert.False(string.IsNullOrWhiteSpace(legacy));
	}

	private static (BindingContext Context, PreparedExecutableCompilation Executable, CompilationContext File) Prepare(
		string source, CodeGenerator generator)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target,
			TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(source, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		return (binder.Context, executable, file);
	}

	private static readonly HashSet<string> PreservedPreparationMaps =
	[
		"ResolvedCalls",
		"ResolvedNativeFunctionAddresses",
		"ResolvedLambdas",
		"ResolvedFunctionConversions",
		"ResolvedDelegateCalls",
		"ResolvedDelegateTargets"
	];

	private static void ClearResolvedMaps(BindingContext context)
	{
		const ReflectionBindingFlags flags = ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Instance;
		foreach (var property in typeof(BindingContext).GetProperties(flags))
		{
			if (!property.Name.StartsWith("Resolved", StringComparison.Ordinal)
				|| property.GetIndexParameters().Length != 0
				|| PreservedPreparationMaps.Contains(property.Name))
			{
				continue;
			}

			if (property.GetValue(context) is { } value)
			{
				ClearMap(value);
			}
		}

		foreach (var field in typeof(BindingContext).GetFields(flags))
		{
			if (!field.Name.StartsWith("Resolved", StringComparison.Ordinal)
				|| PreservedPreparationMaps.Contains(field.Name))
			{
				continue;
			}

			if (field.GetValue(context) is { } value)
			{
				ClearMap(value);
			}
		}
	}

	private static void ClearMap(object value)
	{
		var method = value.GetType().GetMethod("Clear", ReflectionBindingFlags.Public | ReflectionBindingFlags.Instance, null, Type.EmptyTypes, null);
		method?.Invoke(value, null);
	}
}
