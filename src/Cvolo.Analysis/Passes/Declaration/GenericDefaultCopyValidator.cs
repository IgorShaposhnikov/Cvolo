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
				IReadOnlyDictionary<string, string> defaults;
				IReadOnlyList<string> genericParameters;
				SyntaxNode declaration;
				switch (member)
				{
					case StructDeclarationSyntax structDeclaration:
						defaults = structDeclaration.GenericParameterDefaults;
						genericParameters = structDeclaration.GenericParameters;
						declaration = structDeclaration;

						break;

					case UnionDeclarationSyntax unionDeclaration:
						defaults = unionDeclaration.GenericParameterDefaults;
						genericParameters = unionDeclaration.GenericParameters;
						declaration = unionDeclaration;

						break;

					case ExtensionDeclarationSyntax extensionDeclaration:
						defaults = extensionDeclaration.GenericParameterDefaults;
						genericParameters = extensionDeclaration.GenericParameters;
						declaration = extensionDeclaration;

						break;

					case FunctionDeclarationSyntax functionDeclaration:
						defaults = functionDeclaration.GenericParameterDefaults;
						genericParameters = functionDeclaration.GenericParameters;
						declaration = functionDeclaration;

						break;

					default:
						continue;
				}

				ValidateDefaults(defaults, declaration, unit, genericParameters);
			}
		}
	}

	/// <summary>
	/// Reports CVL1040 for each known default type whose copy classification is not
	/// <see cref="CopyKind.TrivialCopy"/>. Unknown types are left to the existing
	/// type-resolution diagnostics, preserving the previous declaration behavior.
	/// </summary>
	private void ValidateDefaults(
		IReadOnlyDictionary<string, string> defaults,
		SyntaxNode declaration,
		CompilationUnitSyntax unit,
		IReadOnlyList<string> genericParameters)
	{
		var substitution = context.CreateDeclarationSubstitution(declaration, genericParameters);

		foreach (var (parameterName, defaultTypeName) in defaults)
		{
			var defaultType = context.ResolveType(defaultTypeName, substitution);
			if (defaultType is null)
				continue;

			if (defaultType.Identity.IsDependent)
				continue;

			if (context.Classification.Classify(defaultType) is CopyKind.TrivialCopy or CopyKind.Unavailable)
				continue;

			var currentFileContext = context.FileContexts[unit];
			var message = $"Default value for generic parameter '{parameterName}' must be a Trivial Copy Type";
			context.Diagnostics.Report(currentFileContext, declaration.Span, message, DiagnosticIds.DefaultMustBeTrivialCopy);
		}
	}
}
