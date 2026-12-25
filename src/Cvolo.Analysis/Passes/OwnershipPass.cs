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
	private readonly BindingContext context;
	private readonly OwnershipAnalyzer _analyzer;

	/// <summary>
	/// Creates the ownership pass with the required source of verified graph
	/// facts for exact diagnostic projection.
	/// </summary>
	internal OwnershipPass(BindingContext context, IMirOwnershipFlowFactsSource graphFacts)
	{
		this.context = context;
		_analyzer = new OwnershipAnalyzer(context, graphFacts);
	}

	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);
			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is FunctionDeclarationSyntax func && func.GenericParameters.Count == 0 && !func.Name.Contains('<'))
				{
					_analyzer.Analyze(func);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportFunc in exportBlock.Functions)
					{
						if (exportFunc.GenericParameters.Count == 0 && !exportFunc.Name.Contains('<'))
							_analyzer.Analyze(exportFunc);
					}
				}
				else if (member is ExtensionDeclarationSyntax extDecl)
				{
					if (context.GenericStructTemplates.ContainsKey(extDecl.ExtendedTypeName) ||
						context.GenericUnionTemplates.ContainsKey(extDecl.ExtendedTypeName))
					{
						continue;
					}

					foreach (var method in extDecl.Methods)
					{
						_analyzer.Analyze(method);
					}

					foreach (var destructor in extDecl.Destructors)
					{
						_analyzer.Analyze(destructor.ToFunctionDeclaration(), context.FindDeclaredDestructor(destructor));
					}

					foreach (var ctor in extDecl.Constructors)
					{
						_analyzer.Analyze(ctor.ToFunctionDeclaration());
					}
				}
			}
		}

		foreach (var instDecl in context.MonomorphizedFunctionDecls)
		{
			using var substitutionScope = context.EnterGeneratedGenericSubstitution(instDecl);
			_analyzer.Analyze(instDecl);
		}

		foreach (var decl in context.MonomorphizedExtensionDecls)
		{
			using var substitutionScope = context.EnterGeneratedGenericSubstitution(decl);
			if (decl is FunctionDeclarationSyntax func)
			{
				_analyzer.Analyze(func);
			}
			else if (decl is ConstructorDeclarationSyntax ctor)
			{
				_analyzer.Analyze(ctor.ToFunctionDeclaration());
			}
		}

		_analyzer.CompleteHeapReturnPlans();
	}
}
