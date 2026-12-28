using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Safety;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Coordinates the safety pass over concrete functions and extensions, then
/// checks monomorphized generic declarations.
/// </summary>
public sealed class SafetyPass
{
	private readonly BindingContext _context;
	private readonly IMirOwnershipFlowFactsSource _graphFacts;
	private SafetyAnalysisServices? _services;

	/// <summary>
	/// Lazily creates the safety-analysis service graph used by this pass instance.
	/// </summary>
	private SafetyAnalysisServices Services
	{
		get => _services ??= new SafetyAnalysisServices(_context, _graphFacts);
	}

	/// <summary>
	/// Creates the safety pass with the required source of verified graph
	/// facts for exact diagnostic projection.
	/// </summary>
	internal SafetyPass(BindingContext context, IMirOwnershipFlowFactsSource graphFacts)
	{
		_context = context;
		_graphFacts = graphFacts;
	}

	/// <summary>
	/// Checks concrete functions, exported functions, and extension members,
	/// then checks monomorphized generic declarations.
	/// </summary>
	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = _context.EnterResolutionEnvironment(unit);
			var members = _context.CurrentNamespace is not null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is FunctionDeclarationSyntax function && IsConcreteFunction(function))
				{
					Services.FunctionSafety.Check(function);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportedFunction in exportBlock.Functions)
					{
						if (IsConcreteFunction(exportedFunction))
						{
							Services.FunctionSafety.Check(exportedFunction);
						}
					}
				}
				else if (member is ExtensionDeclarationSyntax extensionDeclaration)
				{
					// Generic templates are checked through their monomorphized concrete instances below.
					if (_context.GenericStructTemplates.ContainsKey(extensionDeclaration.ExtendedTypeName))
						continue;

					if (_context.GenericUnionTemplates.ContainsKey(extensionDeclaration.ExtendedTypeName))
						continue;

					foreach (var method in extensionDeclaration.Methods)
					{
						Services.FunctionSafety.Check(method);
					}

					foreach (var destructor in extensionDeclaration.Destructors)
					{
						var destructorFunction = destructor.ToFunctionDeclaration();
						Services.FunctionSafety.Check(destructorFunction);
					}

					foreach (var constructor in extensionDeclaration.Constructors)
					{
						var constructorFunction = constructor.ToFunctionDeclaration();
						Services.FunctionSafety.Check(constructorFunction);
					}
				}
			}
		}

		// Enforce the safety pass on all monomorphized generic functions and extension methods.
		foreach (var instantiation in _context.MonomorphizedFunctionDecls)
		{
			using var substitutionScope = _context.EnterGeneratedGenericSubstitution(instantiation);
			Services.FunctionSafety.Check(instantiation);
		}

		foreach (var generatedDeclaration in _context.MonomorphizedExtensionDecls)
		{
			using var substitutionScope = _context.EnterGeneratedGenericSubstitution(generatedDeclaration);

			if (generatedDeclaration is FunctionDeclarationSyntax function)
			{
				Services.FunctionSafety.Check(function);
			}
			else if (generatedDeclaration is ConstructorDeclarationSyntax constructor)
			{
				var generatedFunction = constructor.ToFunctionDeclaration();
				Services.FunctionSafety.Check(generatedFunction);
			}
		}
	}

	/// <summary>
	/// Reports whether a declared function can be checked before monomorphization,
	/// excluding generic templates and generated names carrying type arguments.
	/// </summary>
	private static bool IsConcreteFunction(FunctionDeclarationSyntax function)
	{
		if (function.GenericParameters.Count == 0)
			return !function.Name.Contains('<');

		return false;
	}
}
