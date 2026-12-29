using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Packaging;

/// <summary>
/// Determines whether a compilation contains an entry point accessible to the runtime.
/// </summary>
public static class EntryPointDiscovery
{
	/// <summary>
	/// Checks whether the compilation has a global main identifier or a top-level
	/// function declaration named main in the file or namespace.
	/// </summary>
	/// <param name="context">
	/// The binding context whose global scope is inspected for a main binding.
	/// </param>
	/// <param name="units">
	/// The compilation units whose declarations are searched for a top-level entry point.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a valid entry point exists; otherwise <see langword="false"/>.
	/// </returns>
	public static bool HasEntryPoint(BindingContext context, IEnumerable<CompilationUnitSyntax> units)
	{
		if (context.Globals.Lookup("main") is not null || context.Globals.Lookup("Main") is not null)
			return true;

		return units.Any(ContainsEntryPointDeclaration);
	}

	/// <summary>
	/// Searches a compilation unit and its optional namespace for an entry point declaration.
	/// </summary>
	/// <param name="unit">
	/// The compilation unit to inspect at file and namespace scope.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a matching function declaration is present; otherwise <see langword="false"/>.
	/// </returns>
	private static bool ContainsEntryPointDeclaration(CompilationUnitSyntax unit)
	{
		if (unit.Members.Any(IsEntryPointDeclaration))
			return true;

		return unit.NamespaceDeclaration?.Members.Any(IsEntryPointDeclaration) == true;
	}

	/// <summary>
	/// Checks whether a syntax member is a parameterless, non-generic, non-receiver
	/// function declaration bound as the default main entry point.
	/// </summary>
	/// <param name="member">
	/// The member to test against the entry point declaration shape.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the member is an entry point function; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsEntryPointDeclaration(SyntaxNode member)
	{
		if (member is not FunctionDeclarationSyntax function)
		{
			return false;
		}

		if (function.Name != "main" && function.Name != "Main")
		{
			return false;
		}

		if (function.Parameters.Count != 0)
		{
			return false;
		}

		if (function.GenericParameters.Count != 0)
		{
			return false;
		}

		if (function.Receiver != ReceiverContract.None)
		{
			return false;
		}

		return function.BindingKind == FunctionBindingKind.Default;
	}
}
