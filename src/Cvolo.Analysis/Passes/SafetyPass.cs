using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Safety;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes;

public sealed class SafetyPass
{
	private readonly BindingContext context;
	private readonly IMirOwnershipFlowFactsSource graphFacts;
	private SafetyAnalysisServices? _services;

	/// <summary>
	/// Creates the safety pass with the required source of verified graph
	/// facts for exact diagnostic projection.
	/// </summary>
	internal SafetyPass(BindingContext context, IMirOwnershipFlowFactsSource graphFacts)
	{
		this.context = context;
		this.graphFacts = graphFacts;
	}

	/// <summary>
	/// Lazily creates the safety-analysis service graph used by this pass instance.
	/// </summary>
	private SafetyAnalysisServices Services => _services ??= new SafetyAnalysisServices(context, graphFacts);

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
					Services.FunctionSafety.Check(func);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportFunc in exportBlock.Functions)
					{
						if (exportFunc.GenericParameters.Count == 0 && !exportFunc.Name.Contains('<'))
							Services.FunctionSafety.Check(exportFunc);
					}
				}
				else if (member is ExtensionDeclarationSyntax extDecl)
				{
					// Skip generic templates; their monomorphized concrete instances are checked below
					if (context.GenericStructTemplates.ContainsKey(extDecl.ExtendedTypeName) ||
						context.GenericUnionTemplates.ContainsKey(extDecl.ExtendedTypeName))
					{
						continue;
					}

					foreach (var method in extDecl.Methods
						.Concat(extDecl.Destructors.Select(static d => d.ToFunctionDeclaration())))
					{
						Services.FunctionSafety.Check(method);
					}

					foreach (var ctor in extDecl.Constructors)
					{
						Services.FunctionSafety.Check(ctor.ToFunctionDeclaration());
					}
				}
			}
		}

		// Enforce safety pass on all monomorphized generic functions and extension methods!
		foreach (var instDecl in context.MonomorphizedFunctionDecls)
		{
			using var substitutionScope = context.EnterGeneratedGenericSubstitution(instDecl);
			Services.FunctionSafety.Check(instDecl);
		}

		foreach (var decl in context.MonomorphizedExtensionDecls)
		{
			using var substitutionScope = context.EnterGeneratedGenericSubstitution(decl);
			if (decl is FunctionDeclarationSyntax func)
			{
				Services.FunctionSafety.Check(func);
			}
			else if (decl is ConstructorDeclarationSyntax ctor)
			{
				Services.FunctionSafety.Check(ctor.ToFunctionDeclaration());
			}
		}
	}
}
