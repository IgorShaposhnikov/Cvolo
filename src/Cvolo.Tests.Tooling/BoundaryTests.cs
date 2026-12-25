using System.Reflection;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

public sealed class BoundaryTests
{
	private static readonly string[] ForbiddenAssemblies =
	[
		"Cvolo.Core",
		"Cvolo.Syntax",
		"Cvolo.Syntax.Antlr",
		"Cvolo.Analysis",
		"Cvolo.Packaging",
		"Antlr4.Runtime"
	];

	[Fact]
	public void PublicApi_DoesNotLeakCompilerInternalTypes()
	{
		var assembly = typeof(CvoloWorkspace).Assembly;
		var violations = new List<string>();

		foreach (var type in assembly.GetExportedTypes())
		{
			CheckType(type.BaseType, $"base of {type.FullName}", violations);

			foreach (var interfaceType in type.GetInterfaces())
				CheckType(interfaceType, $"interface of {type.FullName}", violations);

			const BindingFlags flags =
				BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

			foreach (var ctor in type.GetConstructors(flags))
				CheckMethod(ctor, violations);

			foreach (var property in type.GetProperties(flags))
				CheckType(property.PropertyType, $"property {type.Name}.{property.Name}", violations);

			foreach (var field in type.GetFields(flags))
				CheckType(field.FieldType, $"field {type.Name}.{field.Name}", violations);

			foreach (var method in type.GetMethods(flags).Where(m => !m.IsSpecialName))
				CheckMethod(method, violations);

			foreach (var evt in type.GetEvents(flags))
				CheckType(evt.EventHandlerType, $"event {type.Name}.{evt.Name}", violations);
		}

		Assert.True(
			violations.Count == 0,
			$"Cvolo.Compiler.Tooling public API references compiler-internal types:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
	}

	private static void CheckMethod(MethodBase method, List<string> violations)
	{
		foreach (var parameter in method.GetParameters())
			CheckType(parameter.ParameterType, $"parameter of {method.Name}", violations);

		if (method is MethodInfo methodInfo)
			CheckType(methodInfo.ReturnType, $"return of {method.Name}", violations);

		if (method.IsGenericMethodDefinition)
		{
			foreach (var genericArgument in method.GetGenericArguments())
				CheckType(genericArgument, $"generic argument of {method.Name}", violations);
		}
	}

	private static void CheckType(Type? type, string context, List<string> violations)
	{
		if (type is null)
			return;

		if (type.IsByRef || type.IsPointer || type.IsArray)
		{
			CheckType(type.GetElementType(), context, violations);
			return;
		}

		var assemblyName = type.Assembly.GetName().Name;
		if (ForbiddenAssemblies.Contains(assemblyName))
		{
			violations.Add($"{context}: {type.FullName} from {assemblyName}");
			return;
		}

		if (!type.IsGenericType)
			return;

		foreach (var genericArgument in type.GetGenericArguments())
			CheckType(genericArgument, $"{context} (generic argument)", violations);
	}

	[Fact]
	public void WorkspaceApi_ExposesOnlyToolingOwnedTypes()
	{
		var workspace = typeof(CvoloWorkspace);

		Assert.Equal("Cvolo.Compiler.Tooling", workspace.Namespace);
		Assert.Equal("Cvolo.Compiler.Tooling", typeof(CvoloProject).Namespace);
		Assert.Equal("Cvolo.Compiler.Tooling", typeof(ProjectSnapshot).Namespace);
		Assert.Equal("Cvolo.Compiler.Tooling", typeof(DocumentSnapshot).Namespace);
		Assert.Equal("Cvolo.Compiler.Tooling", typeof(Diagnostic).Namespace);
		Assert.Equal("Cvolo.Compiler.Tooling", typeof(SourceText).Namespace);
	}

	[Fact]
	public void CompilerInternals_AreNotExportedFromToolingAssembly()
	{
		var assembly = typeof(CvoloWorkspace).Assembly;

		var leaked = assembly.GetExportedTypes()
			.Where(t => t.Namespace?.StartsWith("Cvolo.Core", StringComparison.Ordinal) == true
				|| t.Namespace?.StartsWith("Cvolo.Syntax", StringComparison.Ordinal) == true
				|| t.Namespace?.StartsWith("Cvolo.Analysis", StringComparison.Ordinal) == true)
			.Select(t => t.FullName)
			.ToArray();

		Assert.Empty(leaked);
	}

	[Fact]
	public void PublicToolingTypesAreToolingOwnedOnly()
	{
		var assembly = typeof(CvoloWorkspace).Assembly;
		var foreignExports = assembly.GetExportedTypes()
			.Where(type =>
			{
				var ns = type.Namespace ?? string.Empty;
				return !(string.Equals(ns, "Cvolo.Compiler.Tooling", StringComparison.Ordinal)
					|| ns.StartsWith("Cvolo.Compiler.Tooling.", StringComparison.Ordinal));
			})
			.Select(type => type.FullName ?? type.Name)
			.ToArray();

		Assert.Empty(foreignExports);
		Assert.All(assembly.GetExportedTypes(), type =>
		{
			var ns = type.Namespace ?? string.Empty;
			Assert.False(ns.StartsWith("Cvolo.Core", StringComparison.Ordinal), type.FullName);
			Assert.False(ns.StartsWith("Cvolo.Syntax", StringComparison.Ordinal), type.FullName);
			Assert.False(ns.StartsWith("Cvolo.Analysis", StringComparison.Ordinal), type.FullName);
			Assert.False(ns.StartsWith("Cvolo.Packaging", StringComparison.Ordinal), type.FullName);
		});
	}

	[Fact]
	public void ToolingInspectionUsesOnlyImmutablePublicationFacts()
	{
		var sourceRoot = FindSourceRoot();
		foreach (var relative in new[] { "Internal/HirDumpService.cs", "Internal/MirDumpService.cs" })
		{
			var text = File.ReadAllText(Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling", relative));
			Assert.Contains("SemanticSnapshot", text, StringComparison.Ordinal);
			Assert.DoesNotContain("BinderContext", text, StringComparison.Ordinal);
			Assert.DoesNotContain("GetHirBodyResult", text, StringComparison.Ordinal);
			Assert.DoesNotContain("MirLowerer", text, StringComparison.Ordinal);
			Assert.DoesNotContain("MirCallEffects.Analyze", text, StringComparison.Ordinal);
		}

		var hir = File.ReadAllText(Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling", "Internal", "HirDumpService.cs"));
		var mir = File.ReadAllText(Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling", "Internal", "MirDumpService.cs"));
		Assert.Contains("GetBoundBody", hir, StringComparison.Ordinal);
		Assert.Contains("GetInspectionMir", mir, StringComparison.Ordinal);

		using var fixture = TempProject.Create(("Main.cvl", "int main() { return 0; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		Assert.NotEmpty(snapshot.GetHirDump(documentId));
		Assert.NotEmpty(snapshot.GetMirDump(documentId));
		Assert.NotNull(snapshot.GetAnalysis().SemanticSnapshot);
	}

	[Fact]
	public void ToolingDoesNotDriveCompilationOrVerification()
	{
		var sourceRoot = FindSourceRoot();
		var toolingRoot = Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling");
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories))
		{
			var text = File.ReadAllText(file);
			foreach (var forbidden in new[]
			{
				"CompilerDriver", "PrepareEmission", "VerifyExecutable", "GetVerifiedModule",
				"CodeGenerator", "MirLowerer", "MirCallEffects.Analyze"
			})
			{
				Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
			}
		}

		using var fixture = TempProject.Create(("Main.cvl", "int main() { return 0; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var semantics = snapshot.GetAnalysis().SemanticSnapshot!;
		Assert.Equal(SemanticFactStatus.Unavailable, semantics.Verification.Status);
		Assert.NotEmpty(snapshot.GetHirDump(documentId));
		Assert.NotEmpty(snapshot.GetMirDump(documentId));
	}

	[Fact]
	public void ToolingAssemblyReferencesNoEmitterOrPackagingAssembly()
	{
		var references = typeof(CvoloWorkspace).Assembly.GetReferencedAssemblies()
			.Select(assembly => assembly.Name ?? string.Empty)
			.ToArray();
		Assert.DoesNotContain(references, name => name.Contains("Emitter", StringComparison.OrdinalIgnoreCase)
			|| name.Contains("LLVM", StringComparison.OrdinalIgnoreCase));
		Assert.DoesNotContain("Cvolo.Packaging", references);
	}

	[Fact]
	public void ProjectSnapshotPublicApiRemainsToolingOwned()
	{
		const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
		var type = typeof(ProjectSnapshot);
		var violations = new List<string>();
		foreach (var property in type.GetProperties(flags))
			CheckToolingOwned(property.PropertyType, $"property {type.Name}.{property.Name}", violations);
		foreach (var method in type.GetMethods(flags))
		{
			CheckToolingOwned(method.ReturnType, $"return of {method.Name}", violations);
			foreach (var parameter in method.GetParameters())
				CheckToolingOwned(parameter.ParameterType, $"parameter of {method.Name}", violations);
		}

		foreach (var constructor in type.GetConstructors(flags))
		{
			foreach (var parameter in constructor.GetParameters())
				CheckToolingOwned(parameter.ParameterType, $"constructor parameter of {type.Name}", violations);
		}

		Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
	}

	private static void CheckToolingOwned(Type type, string context, List<string> violations)
	{
		if (type.IsByRef || type.IsPointer || type.IsArray)
		{
			CheckToolingOwned(type.GetElementType()!, context, violations);
			return;
		}

		if (type.IsGenericType)
		{
			foreach (var argument in type.GetGenericArguments())
				CheckToolingOwned(argument, $"{context} (generic argument)", violations);
			if (type.GetGenericTypeDefinition().Namespace?.StartsWith("Cvolo.Compiler.Tooling", StringComparison.Ordinal) != true)
				return;
		}

		var ns = type.Namespace ?? string.Empty;
		if (ns.StartsWith("Cvolo.Analysis", StringComparison.Ordinal)
			|| ns.StartsWith("Cvolo.Core", StringComparison.Ordinal)
			|| ns.StartsWith("Cvolo.Packaging", StringComparison.Ordinal)
			|| ns.StartsWith("Cvolo.Emitter", StringComparison.Ordinal)
			|| ns.StartsWith("Cvolo.Syntax", StringComparison.Ordinal))
		{
			violations.Add($"{context}: {type.FullName}");
		}
	}

	private static string FindSourceRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
		{
			directory = directory.Parent;
		}

		Assert.NotNull(directory);
		return Path.Combine(directory!.FullName, "src");
	}
}
