using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Binder = Cvolo.Analysis.Binder;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Guards the verified-only production emitter boundary and the immutable
/// capability that carries verified facts across that boundary.
/// </summary>
public sealed class MirVerifiedBoundaryCutoverTests
{
	[Fact]
	public void OnlyVerifiedModuleCanReachProductionEmitter()
	{
		var emit = typeof(CodeGenerator).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(method => method.Name == "Emit")
			.ToArray();
		Assert.Equal(2, emit.Length);
		Assert.All(emit, overload => Assert.Equal(typeof(VerifiedModule), overload.GetParameters()[0].ParameterType));
		var publicEmit = Assert.Single(emit, overload => overload.IsPublic);
		Assert.Equal([typeof(VerifiedModule), typeof(CompilationContext), typeof(CancellationToken)],
			publicEmit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
		var runtimeEmit = Assert.Single(emit, overload => !overload.IsPublic);
		Assert.Equal(
			[typeof(VerifiedModule), typeof(CompilationContext), typeof(RuntimePlanResolution), typeof(FinalRuntimeInputs), typeof(CancellationToken)],
			runtimeEmit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());

		var interfaceEmit = Assert.Single(typeof(IEmitter).GetMethods(BindingFlags.Instance | BindingFlags.Public));
		Assert.Equal("Emit", interfaceEmit.Name);
		Assert.Equal(typeof(VerifiedModule), interfaceEmit.GetParameters()[0].ParameterType);

		var root = FindRepositoryRoot();
		var driver = File.ReadAllText(Path.Combine(root, "src", "Cvolo", "Drivers", "CompilerDriver.cs"));
		var pack = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Packaging", "PackCompilation.cs"));
		Assert.Contains("emitter.Emit(verifiedEmission,", driver, StringComparison.Ordinal);
		Assert.Contains("emitter.Emit(verifiedModule,", pack, StringComparison.Ordinal);
		Assert.DoesNotContain("emitter.Emit(executable", driver, StringComparison.Ordinal);
		Assert.DoesNotContain("emitter.Emit(executable", pack, StringComparison.Ordinal);
		Assert.DoesNotContain("RequireVerifiedModule", File.ReadAllText(Path.Combine(root, "src", "Cvolo.CLI.Packages", "PackCommand.cs")), StringComparison.Ordinal);
	}

	[Fact]
	public void LegacyAstEmitterEntryIsUnavailableToProduction()
	{
		var legacyParameterTypes = new[]
		{
			typeof(IReadOnlyList<CompilationUnitSyntax>),
			typeof(BindingContext),
			typeof(PreparedExecutableCompilation)
		};
		foreach (var method in typeof(CodeGenerator).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(method => method.Name == "Emit"))
		{
			Assert.All(method.GetParameters(), parameter =>
				Assert.DoesNotContain(parameter.ParameterType, legacyParameterTypes));
		}
		foreach (var method in typeof(IEmitter).GetMethods(BindingFlags.Instance | BindingFlags.Public))
		{
			Assert.All(method.GetParameters(), parameter =>
				Assert.DoesNotContain(parameter.ParameterType, legacyParameterTypes));
		}

		Assert.Null(typeof(CodeGenerator).GetMethod("EmitCore", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));

		var emitterRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM");
		foreach (var deleted in new[]
		{
			"Codegen/FunctionCodegenContext.cs",
			"Codegen/Values/ExpressionTypeResolver.cs",
			"Codegen/Values/ValueLoader.cs",
			"Codegen/Values/ValueCoercion.cs",
			"Codegen/Emitters/ExpressionEmitter.cs",
			"Codegen/Emitters/StatementEmitter.cs",
			"Codegen/Emitters/FunctionEmitter.cs",
			"Codegen/Emitters/DelegateEmitter.cs",
			"Codegen/Emitters/AggregateEmitter.cs",
			"Codegen/Emitters/CleanupEmitter.cs",
			"Codegen/Emitters/MemoryEmitter.cs"
		})
		{
			Assert.False(File.Exists(Path.Combine(emitterRoot, deleted.Replace('/', Path.DirectorySeparatorChar))), deleted);
		}

		var generated = typeof(CodeGenerator).Assembly.GetType("Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext");
		Assert.Null(generated);
		var context = typeof(Cvolo.Emitter.LLVM.Codegen.CodegenContext);
		Assert.Null(context.GetProperty("BindingContext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		Assert.Null(context.GetProperty("PreparedCompilation", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		Assert.Null(context.GetProperty("IsVerifiedEmission", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
	}

	[Fact]
	public void PreparedCompilationCannotEmitWithoutAdmission()
	{
		using var generator = new CodeGenerator("prepared-no-admission", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		var original = generator.Module.PrintToString();

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Null(typeof(CodeGenerator).GetMethod("Emit",
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
			null, [typeof(PreparedExecutableCompilation), typeof(CompilationContext)], null));
		Assert.Equal(original, generator.Module.PrintToString());
		Assert.NotNull(file);
	}

	[Fact]
	public void VerifiedModuleOwnsImmutableFactsAfterContextChange()
	{
		using var generator = new CodeGenerator("verified-frozen-facts", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var plan = module.Plan;
		var boundaries = module.Boundaries;
		var physical = module.PhysicalContracts;

		var fields = typeof(VerifiedModule).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		Assert.NotEmpty(fields);
		foreach (var field in fields)
		{
			Assert.False(typeof(PreparedExecutableCompilation).IsAssignableFrom(field.FieldType));
			Assert.False(typeof(BindingContext).IsAssignableFrom(field.FieldType));
			var isMutableDictionary = field.FieldType.IsGenericType
				&& field.FieldType.GetGenericTypeDefinition() == typeof(Dictionary<,>);
			Assert.False(isMutableDictionary);
		}
		Assert.Empty(typeof(VerifiedModule).GetConstructors(BindingFlags.Instance | BindingFlags.Public));

		var calls = executable.Context.Facts.Calls.ToArray();
		var delegateCalls = executable.Context.Facts.DelegateCalls.ToArray();
		var binaries = executable.Context.Facts.BinaryExpressions.ToArray();
		Assert.True(executable.Context.Facts.IsFrozen);
		Assert.Throws<InvalidOperationException>(() => executable.Context.FactsWriter);
		Assert.Equal(calls, executable.Context.Facts.Calls);
		Assert.Equal(delegateCalls, executable.Context.Facts.DelegateCalls);
		Assert.Equal(binaries, executable.Context.Facts.BinaryExpressions);
		executable.Context.CompileTimeOnlyBuiltinTypes.Add("__unrelated_builtin_policy__");

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir, StringComparison.Ordinal);
		Assert.Same(plan, module.Plan);
		Assert.Same(boundaries, module.Boundaries);
		Assert.Same(physical, module.PhysicalContracts);
	}

	[Theory]
	[InlineData("MirEmission/GeneratedBodies/ForeachBody.cvl")]
	[InlineData("MirEmission/GeneratedBodies/DeferBody.cvl")]
	[InlineData("MirEmission/GeneratedBodies/ClosureBody.cvl")]
	[InlineData("MirEmission/GeneratedBodies/HeapOwnerBody.cvl")]
	public void GeneratedClosureConstructorDestructorAndDeferBodiesRequireProof(string fixture)
	{
		using var generator = new CodeGenerator("verified-generated-proof", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotEmpty(module.Plan.Bodies);
		Assert.All(module.Plan.Bodies, body => Assert.NotNull(body.EffectRevision));
		Assert.Contains("mir_prologue", generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken), StringComparison.Ordinal);

		using var invalidGenerator = new CodeGenerator("verified-generated-invalid", new TargetLayout());
		var (invalid, _) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", invalidGenerator);
		Assert.Throws<InvalidOperationException>(() => invalid.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
	}

	[Fact]
	public void WrongTargetPolicyAbiRevisionAndCancellationRejectedBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-consumption-guards", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();

		using var wrongPolicy = new CodeGenerator("wrong-policy", new TargetLayout(), checkedFfiBounds: true);
		Assert.Throws<InvalidOperationException>(() => wrongPolicy.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		using var wrongDemand = new CodeGenerator("wrong-demand", new TargetLayout(), definedGlobalNames: new HashSet<string>(StringComparer.Ordinal));
		Assert.Throws<InvalidOperationException>(() => wrongDemand.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));

		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		Assert.Throws<OperationCanceledException>(() => generator.Emit(module, file, cancelled.Token));
		Assert.Equal(original, generator.Module.PrintToString());

		var native = generator.Module;
		var triple = native.Target;
		var dataLayout = native.DataLayout;
		try
		{
			var wrongTriple = triple.Contains("windows", StringComparison.OrdinalIgnoreCase)
				? "x86_64-unknown-linux-gnu"
				: "x86_64-pc-windows-msvc";
			native.Target = wrongTriple;
			var wrongTargetText = native.PrintToString();
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(wrongTargetText, native.PrintToString());

			native.Target = triple;
			native.DataLayout = dataLayout + "-i24:32";
			var wrongLayoutText = native.PrintToString();
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(wrongLayoutText, native.PrintToString());
		}
		finally
		{
			native.Target = triple;
			native.DataLayout = dataLayout;
		}

		using var delegateGenerator = new CodeGenerator("verified-abi-revision", new TargetLayout());
		var (delegateExecutable, delegateFile) = Prepare("MirEmission/StaticAndAggregateDelegateTransport.cvl", delegateGenerator);
		var delegateModule = delegateExecutable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var delegateOriginal = delegateGenerator.Module.PrintToString();
		var callable = delegateModule.Plan.Types.Values.OfType<Cvolo.Analysis.Symbols.Structs.DelegateTypeSymbol>()
			.First(type => !type.IsNative && type.Parameters.Count > 0);
		callable.CompleteSignature(callable.ReturnType == Cvolo.Analysis.Symbols.Base.TypeSymbol.Int
			? Cvolo.Analysis.Symbols.Base.TypeSymbol.UInt : Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, callable.Parameters);
		Assert.Throws<InvalidOperationException>(() => delegateGenerator.Emit(delegateModule, delegateFile, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(delegateOriginal, delegateGenerator.Module.PrintToString());
	}

	[Fact]
	public void MissingOrFailedBodyCannotPublishModule()
	{
		foreach (var fixture in new[]
		{
			"MirEmission/ForeignNestedBooleanStorage.cvl"
		})
		{
			using var generator = new CodeGenerator("missing-proof", new TargetLayout());
			var (executable, _) = Prepare(fixture, generator);
			var original = generator.Module.PrintToString();
			Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
			Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(original, generator.Module.PrintToString());
		}
	}

	[Fact]
	public void LegacyInferenceOptInIsNotReachableFromProduction()
	{
		var root = FindRepositoryRoot();
		var production = new[]
		{
			Path.Combine(root, "src", "Cvolo"),
			Path.Combine(root, "src", "Cvolo.Analysis"),
			Path.Combine(root, "src", "Cvolo.Packaging"),
			Path.Combine(root, "src", "Cvolo.CLI.Packages"),
			Path.Combine(root, "src", "Cvolo.Compiler.Tooling")
		};
		var callPattern = new Regex(@"MirLegacyInferenceOptIn\s*\.\s*Explicit|MirLowerer\.(?:InferBackingTransfers|InferPrivateBackingReleases)\s*\(",
			RegexOptions.CultureInvariant);
		var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "MirLowerer.cs"),
			Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Lowering", "BodyLowerer.cs"),
			Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Verification", "MirEffectRevisionBoundary.cs")
		};
		foreach (var directory in production)
		{
			foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
			{
				if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
					|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
					|| excluded.Contains(file))
				{
					continue;
				}

				var source = File.ReadAllText(file);
				Assert.False(callPattern.IsMatch(source), $"Legacy inference opt-in remains reachable from {file}.");
			}
		}
	}

	[Fact]
	public void VerifierFailureNeverFallsBackToLegacySource()
	{
		using var generator = new CodeGenerator("failure-no-fallback", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		var original = generator.Module.PrintToString();

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Null(typeof(CodeGenerator).GetMethod("Emit",
			BindingFlags.Instance | BindingFlags.Public,
			null, [typeof(PreparedExecutableCompilation), typeof(CompilationContext)], null));
		var emitterRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM");
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("EmitCore", source, StringComparison.Ordinal);
			Assert.DoesNotContain("RequireLegacySourceResolution", source, StringComparison.Ordinal);
		}
		Assert.Equal(original, generator.Module.PrintToString());
	}

	private static (PreparedExecutableCompilation Executable, CompilationContext File) Prepare(string fixture, CodeGenerator generator)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target,
			TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(Cvolo.Tests.Shared.TestCases.ReadText(fixture), Cvolo.Tests.Shared.TestCases.PathOf(fixture));
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		return (executable, file);
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}
}
