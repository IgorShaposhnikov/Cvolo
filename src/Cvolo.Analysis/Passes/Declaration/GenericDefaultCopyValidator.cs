using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Enforces the declaration-time trivial-copy rule for default generic type arguments.
/// </summary>
internal sealed class GenericDefaultCopyValidator(BindingContext context)
{
	/// <summary>
	/// Checks defaults only after storage, embedded fields and destructor declarations have
	/// been registered. A declaration shell is not evidence of a trivial copy.
	/// </summary>
	public void Validate(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);
			var members = unit.NamespaceDeclaration is null ? unit.Members : unit.NamespaceDeclaration.Members;

			foreach (var member in members)
			{
				switch (member)
				{
					case StructDeclarationSyntax declaration:
						ValidateDefaults(declaration.GenericParameterDefaults, declaration, unit, context.CreateDeclarationSubstitution(declaration, declaration.GenericParameters));
						break;
					case UnionDeclarationSyntax declaration:
						ValidateDefaults(declaration.GenericParameterDefaults, declaration, unit, context.CreateDeclarationSubstitution(declaration, declaration.GenericParameters));
						break;
					case ExtensionDeclarationSyntax declaration:
						ValidateDefaults(declaration.GenericParameterDefaults, declaration, unit, context.CreateDeclarationSubstitution(declaration, declaration.GenericParameters));
						break;
					case FunctionDeclarationSyntax declaration:
						ValidateDefaults(declaration.GenericParameterDefaults, declaration, unit, context.CreateDeclarationSubstitution(declaration, declaration.GenericParameters));
						break;
				}
			}
		}
	}

	/// <summary>
	/// Reports CVL1040 for each known default type whose copy classification is not
	/// <see cref="CopyKind.TrivialCopy"/>. Unknown types are left to the existing
	/// type-resolution diagnostics, preserving the previous declaration behavior.
	/// </summary>
	private void ValidateDefaults(IReadOnlyDictionary<string, string> defaults, SyntaxNode declaration, CompilationUnitSyntax unit, BindingContext.GenericSubstitution substitution)
	{
		foreach (var (parameterName, defaultTypeName) in defaults)
		{
			var defaultType = context.ResolveType(defaultTypeName, substitution);
			if (defaultType is null || defaultType.Identity.IsDependent || context.Classification.Classify(defaultType) is CopyKind.TrivialCopy or CopyKind.Unavailable)
				continue;

			var currentFileContext = context.FileContexts[unit];
			context.Diagnostics.Report(
				currentFileContext,
				declaration.Span,
				$"Default value for generic parameter '{parameterName}' must be a Trivial Copy Type",
				DiagnosticIds.DefaultMustBeTrivialCopy);
		}
	}
}
