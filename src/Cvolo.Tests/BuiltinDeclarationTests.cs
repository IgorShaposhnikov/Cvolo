using Cvolo.Analysis;
using Cvolo.Analysis.Builtins;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests;

public class BuiltinDeclarationTests : CompilerTestBase
{
	[Fact]
	public void BuiltinOutsideBase_IsRejected()
	{
		var (exitCode, _, stderr) = RunCompilerCheck("BuiltinDeclarations/BuiltinSpoof.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL2112", stderr);
	}

	[Fact]
	public void BuiltinExtensionMethodOutsideBase_IsRejected()
	{
		var (exitCode, _, stderr) = RunCompilerCheck("BuiltinDeclarations/BuiltinExtensionOutsideBase.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL2112", stderr);
	}

	[Fact]
	public void OrdinaryProgram_CompilesWithoutBuiltinManifestErrors()
	{
		var (exitCode, stdout, stderr) = RunCompilerCheck("BuiltinDeclarations/Ordinary.cvl");
		AssertCompilationSucceeded(exitCode, stdout, stderr, "BuiltinDeclarations/Ordinary.cvl");
	}

	[Fact]
	public void BaseSdkBuiltinExtensionMethod_AllowsBodylessBuiltinAndOrdinaryHelperInSameBlock()
	{
		var diagnostics = CompileBaseSourcesWith("""
public builtin struct Formatter { }

public extension Formatter
{
    public builtin void Write(string value);

    public void WriteTwice(string value)
    {
    }
}
""", excludeFormattingLibrary: true);

		Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
	}

	[Fact]
	public void BaseSdkBuiltinExtensionMethod_WithBody_ReportsBuiltinCallableHasBody()
	{
		var diagnostics = CompileBaseSourcesWith("""
public builtin struct Formatter { }

public extension Formatter
{
    public builtin void Write(int value)
    {
    }

    public void Helper(int value)
    {
    }
}
""", excludeFormattingLibrary: true);

		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.BuiltinCallableHasBody);
		Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.MethodMustDeclareABodyUnlessDecoratedWithIntrinsic);
	}

	[Theory]
	[InlineData("public builtin void Write(Formatter value);")]
	[InlineData("public builtin string Write(int value);")]
	[InlineData("public builtin void Write(int value, int count);")]
	[InlineData("public builtin void Write<T>(int value);")]
	public void BaseSdkBuiltinExtensionMethod_UnknownSignature_IsRejected(string declaration)
	{
		var source = $$"""
public builtin struct Formatter { }

public extension Formatter
{
    {{declaration}}
}
""";
		var diagnostics = CompileBaseSourcesWith(source, excludeFormattingLibrary: true);

		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.UnknownBuiltinDeclaration);
	}

	[Fact]
	public void BaseSdkBuiltinExtensionMethod_DuplicateDeclaration_IsRejected()
	{
		var diagnostics = CompileBaseSourcesWith("""
public extension Formatter
{
    public builtin void Write(string value);
}
""");

		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.DuplicateBuiltinDeclaration);
	}

	[Fact]
	public void FormattingLibrary_DeclaresDistinctBuiltinWriteOperationIdentities()
	{
		var (asts, context) = AnalyzeProject("FormattingContracts/FormatterIFormattable.cvl");

		var methods = asts!
			.SelectMany(unit => unit.Members.OfType<ExtensionDeclarationSyntax>())
			.Where(extension => extension.ExtendedTypeName == "Formatter")
			.SelectMany(extension => extension.Methods)
			.Where(method => method.Name == "Write" && method.IsBuiltin)
			.ToList();

		Assert.Equal(16, methods.Count);
		var seen = new HashSet<BuiltinId>();
		foreach (var method in methods)
		{
			Assert.False(method.HasBody);

			Assert.True(context.BuiltinBindings.TryGetValue(method, out var id));
			SetTypeId(id, seen);
			Assert.True(BuiltinCatalog.TryGetExtension(id, out var entry));
			Assert.Equal("Formatter", entry.Receiver);
			Assert.Equal("Write", entry.Name);
			Assert.Equal("void", entry.ReturnType);
			Assert.Equal(0, entry.GenericArity);
			Assert.Equal(method.Parameters[0].Type, Assert.Single(entry.ParameterTypes));

			var signature = new BuiltinExtensionSignature(
				"Formatter",
				"Write",
				"void",
				[method.Parameters[0].Type],
				0);
			Assert.True(BuiltinCatalog.TryGetExtension(signature, out var bySignature));
			Assert.Equal(id, bySignature.Id);

			Assert.Null(context.GetHirBody(method));
		}

		Assert.Equal(16, seen.Count);
	}

	private static void SetTypeId(BuiltinId id, HashSet<BuiltinId> seen)
	{
		Assert.NotEqual(BuiltinId.Unknown, id);
		Assert.True(seen.Add(id), $"Duplicate builtin operation identity '{id}'.");
	}

	private static IReadOnlyList<Diagnostic> CompileBaseSourcesWith(string extraSource, bool excludeFormattingLibrary = false)
	{
		var fixturePath = TestCases.PathOf("BuiltinDeclarations/Ordinary.cvl");
		var project = CompilationProject.Load(fixturePath);
		var parser = new AntlrSyntaxParser();
		var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		var baseSources = project.BaseSourceFiles
			.Where(file => !excludeFormattingLibrary || !file.EndsWith(Path.Combine("Base", "Formatting.cvl"), StringComparison.OrdinalIgnoreCase))
			.Select(Path.GetFullPath)
			.ToHashSet(pathComparer);
		var systemSources = project.SystemSourceFiles.Select(Path.GetFullPath).ToHashSet(pathComparer);
		var parsedUnits = new List<(CompilationUnitSyntax Ast, CompilationContext Context)>();
		var sourceInputs = new List<CompilationSourceInput>();

		foreach (var file in project.BaseSourceFiles.Concat(project.SystemSourceFiles))
		{
			var sourcePath = Path.GetFullPath(file);
			var origin = baseSources.Contains(sourcePath) ? SourceOrigin.BaseSdk : SourceOrigin.SystemSdk;
			if (origin == SourceOrigin.SystemSdk && !systemSources.Contains(sourcePath))
			{
				continue;
			}

			var sourceCode = File.ReadAllText(file);
			var context = new CompilationContext(sourceCode, file)
			{
				Origin = origin
			};
			var ast = parser.Parse(context);
			if (ast is null)
			{
				continue;
			}

			parsedUnits.Add((ast, context));
			sourceInputs.Add(new CompilationSourceInput(sourcePath, sourcePath, sourceCode, origin));
		}

		var extraPath = Path.Combine(Path.GetTempPath(), $"cvolo-builtin-extension-{Guid.NewGuid():N}.cvl");
		var extraContext = new CompilationContext(extraSource, extraPath)
		{
			Origin = SourceOrigin.BaseSdk
		};
		var extraAst = parser.Parse(extraContext);
		Assert.NotNull(extraAst);
		parsedUnits.Add((extraAst!, extraContext));
		sourceInputs.Add(new CompilationSourceInput(extraPath, extraPath, extraSource, SourceOrigin.BaseSdk));
		baseSources.Add(Path.GetFullPath(extraPath));

		var policy = new CompilationSessionPolicy(
			false,
			false,
			[.. baseSources.OrderBy(path => path, StringComparer.Ordinal)],
			[.. systemSources.OrderBy(path => path, StringComparer.Ordinal)]);
		using var service = CompilationService.Create(CompilationTargetProfile.ResolveHost(), sourceInputs, policy: policy);
		foreach (var (ast, context) in parsedUnits)
		{
			service.RegisterSourceUnit(ast, context);
		}

		service.BindAndValidateImports(parsedUnits.Select(item => item.Ast).ToList());
		return [.. service.Diagnostics.Diagnostics];
	}
}
