using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Pass 5: binds flow-sensitive ownership decisions for assignments whose destination may hold an
/// owned resource-move value. Runs after the safety pass so borrow/lifetime facts are available.
/// </summary>
public sealed class OwnershipPass
{
	private readonly BindingContext _context;
	private readonly OwnershipAnalyzer _analyzer;

	/// <summary>
	/// Creates the ownership pass with the required source of verified graph
	/// facts for exact diagnostic projection.
	/// </summary>
	internal OwnershipPass(BindingContext context, IMirOwnershipFlowFactsSource graphFacts)
	{
		_context = context;
		_analyzer = new OwnershipAnalyzer(context, graphFacts);
	}

	/// <summary>
	/// Analyzes ownership decisions for concrete functions and extensions, then
	/// for monomorphized generic declarations and heap return plans.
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
					_analyzer.Analyze(function);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportedFunction in exportBlock.Functions)
					{
						if (IsConcreteFunction(exportedFunction))
						{
							_analyzer.Analyze(exportedFunction);
						}
					}
				}
				else if (member is ExtensionDeclarationSyntax extensionDeclaration)
				{
					if (_context.GenericStructTemplates.ContainsKey(extensionDeclaration.ExtendedTypeName))
						continue;

					if (_context.GenericUnionTemplates.ContainsKey(extensionDeclaration.ExtendedTypeName))
						continue;

					foreach (var method in extensionDeclaration.Methods)
					{
						_analyzer.Analyze(method);
					}

					foreach (var destructor in extensionDeclaration.Destructors)
					{
						_analyzer.Analyze(
							destructor.ToFunctionDeclaration(),
							_context.FindDeclaredDestructor(destructor));
					}

					foreach (var constructor in extensionDeclaration.Constructors)
					{
						_analyzer.Analyze(constructor.ToFunctionDeclaration());
					}
				}
			}
		}

		foreach (var instantiation in _context.MonomorphizedFunctionDecls)
		{
			using var substitutionScope = _context.EnterGeneratedGenericSubstitution(instantiation);
			_analyzer.Analyze(instantiation);
		}

		foreach (var generatedDeclaration in _context.MonomorphizedExtensionDecls)
		{
			using var substitutionScope = _context.EnterGeneratedGenericSubstitution(generatedDeclaration);

			if (generatedDeclaration is FunctionDeclarationSyntax function)
			{
				_analyzer.Analyze(function);
			}
			else if (generatedDeclaration is ConstructorDeclarationSyntax constructor)
			{
				_analyzer.Analyze(constructor.ToFunctionDeclaration());
			}
		}

		_analyzer.CompleteHeapReturnPlans();
	}

	/// <summary>
	/// Reports whether a declared function can be analyzed before monomorphization,
	/// excluding generic templates and generated names carrying type arguments.
	/// </summary>
	private static bool IsConcreteFunction(FunctionDeclarationSyntax function)
	{
		if (function.GenericParameters.Count > 0)
			return false;

		return !function.Name.Contains('<');
	}
}
