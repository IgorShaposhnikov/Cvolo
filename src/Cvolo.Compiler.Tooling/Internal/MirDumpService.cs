using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Projects deterministic MIR inspection dumps through the tooling snapshot
/// boundary. Only verified or explicitly unavailable lowering results are
/// rendered; no backend or provisional graph is exposed as executable MIR.
/// </summary>
internal static class MirDumpService
{
	internal static IReadOnlyList<ToolingMirDump> GetMirDump(ProjectSnapshot snapshot, DocumentId document)
	{
		var analysis = snapshot.GetAnalysis();
		if (!analysis.UnitsByDocument.TryGetValue(document, out var unit) || unit is null
			|| analysis.BinderContext is not { } context)
			return [];

		var declarations = SourceBodies(unit)
			.Select(declaration => (Declaration: declaration, Span: declaration.Span.Start))
			.OrderBy(item => item.Span)
			.ThenBy(item => item.Declaration.Kind)
			.ThenBy(item => Describe(item.Declaration), StringComparer.Ordinal)
			.ToArray();

		var result = new List<ToolingMirDump>(declarations.Length);
		var effects = MirCallEffects.Analyze(context);
		foreach (var (declaration, _) in declarations)
		{
			var name = Describe(declaration);
			var input = context.GetHirBodyResult(declaration);
			var lowered = input is HirConcreteBody concrete
				? MirLowerer.Lower(concrete)
				: input is HirUnavailableBody unavailable
					? new MirUnavailableBody(MirUnavailableKind.UnavailableHir, unavailable.Origin, unavailable.Kind.ToString(), unavailable)
					: new MirUnavailableBody(MirUnavailableKind.UnavailableHir, default!, "Missing HIR publication.");
			var dump = MirDump.Write(lowered, unit.Context.Origin, unit.Context.FilePath, declaration.Span, effects);
			result.Add(new ToolingMirDump(name, declaration is FunctionDeclarationSyntax function ? function.Name : name, dump));
		}

		return result;
	}

	private static IEnumerable<SyntaxNode> SourceBodies(CompilationUnitSyntax unit)
	{
		foreach (var member in unit.NamespaceDeclaration?.Members ?? unit.Members)
		{
			switch (member)
			{
				case FunctionDeclarationSyntax { HasBody: true, IsBuiltin: false } function:
					yield return function;
					break;

				case ExposeExternBlockSyntax exports:
					foreach (var exported in exports.Functions.Where(function => function.HasBody && !function.IsBuiltin))
						yield return exported;
					break;

				case ExtensionDeclarationSyntax extension:
					foreach (var method in extension.Methods.Where(function => function.HasBody && !function.IsBuiltin))
						yield return method;
					foreach (var op in extension.Operators.Where(declaration => declaration.HasBody))
						yield return op;
					foreach (var constructor in extension.Constructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
						yield return constructor;
					foreach (var destructor in extension.Destructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
						yield return destructor;
					break;
			}
		}
	}

	private static string Describe(SyntaxNode declaration)
	{
		var name = declaration switch
		{
			FunctionDeclarationSyntax function => function.Name,
			OperatorDeclarationSyntax op => op.DisplayName,
			ConstructorDeclarationSyntax constructor => constructor.StructName,
			DestructorDeclarationSyntax destructor => $"~{destructor.StructName}",
			_ => declaration.Kind.ToString()
		};
		var span = declaration.Span;
		return $"{declaration.Kind} {name} @{span.Start}+{span.Length - span.Start}";
	}
}
