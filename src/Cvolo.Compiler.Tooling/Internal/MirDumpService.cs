using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Queries;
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
	/// <summary>
	/// Builds deterministic MIR dumps for every inspectable declaration in a document.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis products.
	/// </param>
	/// <param name="document">
	/// The document whose declarations are dumped.
	/// </param>
	/// <returns>
	/// The ordered MIR dumps, or an empty list when the document has no usable analysis.
	/// </returns>
	internal static IReadOnlyList<ToolingMirDump> GetMirDump(ProjectSnapshot snapshot, DocumentId document)
	{
		var analysis = snapshot.GetAnalysis();
		if (!analysis.UnitsByDocument.TryGetValue(document, out var unit))
		{
			return [];
		}

		if (unit is null)
		{
			return [];
		}

		if (analysis.SemanticSnapshot is not { } semantics)
		{
			return [];
		}

		var declarations = SourceBodies(unit)
			.Select(declaration => (Declaration: declaration, Span: declaration.Span.Start))
			.OrderBy(entry => entry.Span)
			.ThenBy(entry => entry.Declaration.Kind)
			.ThenBy(entry => Describe(entry.Declaration), StringComparer.Ordinal)
			.ToArray();

		var result = new List<ToolingMirDump>(declarations.Length);
		var identity = InspectionDumpIdentity.From(semantics);

		foreach (var (declaration, _) in declarations)
		{
			var name = Describe(declaration);
			var lowered = semantics.GetInspectionMir(declaration)
				?? new MirUnavailableBody(MirUnavailableKind.UnavailableHir, default!, "Missing HIR publication.");
			var effects = semantics.GetInspectionEffects(declaration);
			var dump = MirDump.Write(lowered, unit.Context.Origin, unit.Context.FilePath, declaration.Span, effects, identity);
			result.Add(new ToolingMirDump(name, declaration is FunctionDeclarationSyntax function ? function.Name : name, dump));
		}

		return result;
	}

	/// <summary>
	/// Enumerates the body-bearing declarations in a compilation unit in source order.
	/// </summary>
	/// <param name="unit">
	/// The compilation unit to inspect.
	/// </param>
	/// <returns>
	/// The declarations whose HIR or MIR can be inspected.
	/// </returns>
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
					{
						yield return exported;
					}

					break;

				case ExtensionDeclarationSyntax extension:
					foreach (var method in extension.Methods.Where(function => function.HasBody && !function.IsBuiltin))
					{
						yield return method;
					}

					foreach (var op in extension.Operators.Where(declaration => declaration.HasBody))
					{
						yield return op;
					}

					foreach (var constructor in extension.Constructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
					{
						yield return constructor;
					}

					foreach (var destructor in extension.Destructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
					{
						yield return destructor;
					}

					break;
			}
		}
	}

	/// <summary>
	/// Produces the stable display name used to order and label a dumped declaration.
	/// </summary>
	/// <param name="declaration">
	/// The declaration to describe.
	/// </param>
	/// <returns>
	/// A stable description combining the declaration kind, name, and span.
	/// </returns>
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
