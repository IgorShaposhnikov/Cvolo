using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Validates declared default generic arguments after extension methods and contract
/// evidence have been registered.
/// </summary>
internal sealed class GenericDefaultConstraintValidator(BindingContext context)
{
	/// <summary>
	/// Re-checks every generic struct, union, and top-level function default against the
	/// declared constraints of the corresponding type parameter. This runs after extension
	/// registration because structural protocol conformance depends on the completed
	/// extension-method table.
	/// </summary>
	public void Validate(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				IReadOnlyDictionary<string, List<string>> constraints;
				IReadOnlyDictionary<string, string> defaults;
				IReadOnlyList<string> genericParameters;
				SyntaxNode declaration;
				TextSpan span;
				switch (member)
				{
					case StructDeclarationSyntax structDeclaration:
						constraints = structDeclaration.GenericParameterConstraints;
						defaults = structDeclaration.GenericParameterDefaults;
						genericParameters = structDeclaration.GenericParameters;
						declaration = structDeclaration;
						span = structDeclaration.Span;

						break;

					case UnionDeclarationSyntax unionDeclaration:
						constraints = unionDeclaration.GenericParameterConstraints;
						defaults = unionDeclaration.GenericParameterDefaults;
						genericParameters = unionDeclaration.GenericParameters;
						declaration = unionDeclaration;
						span = unionDeclaration.Span;

						break;

					case FunctionDeclarationSyntax functionDeclaration:
						constraints = functionDeclaration.GenericParameterConstraints;
						defaults = functionDeclaration.GenericParameterDefaults;
						genericParameters = functionDeclaration.GenericParameters;
						declaration = functionDeclaration;
						span = functionDeclaration.Span;

						break;

					case ExtensionDeclarationSyntax extensionDeclaration:
						constraints = extensionDeclaration.GenericParameterConstraints;
						defaults = extensionDeclaration.GenericParameterDefaults;
						genericParameters = extensionDeclaration.GenericParameters;
						declaration = extensionDeclaration;
						span = extensionDeclaration.Span;

						break;

					default:
						continue;
				}

				if (defaults.Count == 0 && constraints.Count == 0)
					continue;

				var currentFileContext = context.FileContexts[unit];
				var substitution = context.CreateDeclarationSubstitution(declaration, genericParameters);

				// Every constraint is resolved in full with the declaration's parameter
				// identities. Unknown contracts, malformed constructed bounds and missing
				// arguments report here even when the parameter has no default.
				foreach (var (paramName, contractNames) in constraints)
				{
					foreach (var constraintName in contractNames)
					{
						var constraintType = context.ResolveType(constraintName, substitution);
						if (constraintType is not null)
							continue;

						var message = $"Unknown contract '{constraintName}' in constraint for parameter '{paramName}'.";
						context.Diagnostics.Report(
							currentFileContext,
							span,
							message,
							DiagnosticIds.UnknownContractInConstraintForParameter);
					}
				}

				foreach (var (paramName, defaultTypeName) in defaults)
				{
					// An unresolved name must never be swallowed. Report a stable id so the
					// diagnostic survives from the binder to the editor instead of silently
					// leaving the generic parameter unbound.
					var defaultType = context.ResolveType(defaultTypeName, substitution);
					if (defaultType is null)
					{
						var message = $"Unknown type '{defaultTypeName}' in default for generic parameter '{paramName}'.";
						context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.UnknownType);

						continue;
					}

					// A default naming an earlier generic parameter carries a deferred
					// obligation; concrete conformance is checked at instantiation.
					if (defaultType.Identity.IsDependent)
						continue;

					if (!constraints.TryGetValue(paramName, out var contractNames))
						continue;

					foreach (var constraintName in contractNames)
					{
						var evaluation = context.EvaluateConstraint(paramName, constraintName, defaultType, substitution, unit);
						if (evaluation.Passed || evaluation.UnknownContract)
							continue;

						var message = $"Default type '{defaultTypeName}' does not satisfy constraint '{constraintName}' of generic parameter '{paramName}'.";
						context.Diagnostics.Report(
							currentFileContext,
							span,
							message,
							DiagnosticIds.DefaultTypeConstraintMismatch);
					}
				}
			}
		}
	}
}
