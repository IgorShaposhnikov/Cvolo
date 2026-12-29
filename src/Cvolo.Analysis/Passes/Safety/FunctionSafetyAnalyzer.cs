using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns the lifecycle of one function safety-analysis session: resets per-function analyzer state,
/// establishes the function safety tier and local scope, registers parameters, and starts the shared traversal.
/// </summary>
internal sealed class FunctionSafetyAnalyzer(
	BindingContext context,
	IMirOwnershipFlowFactsSource graphFactsSource,
	Func<BorrowTracker> getBorrows,
	Func<UnsafeContextValidator> getUnsafeContext,
	Func<ReferenceLifetimeAnalyzer> getReferenceLifetimes,
	Func<UnboundValidator> getUnbound,
	Func<SafeDelegateAnalyzer> getSafeDelegates,
	Func<SafetyTraversal> getTraversal)
{
	/// <summary>
	/// Verified graph facts resolved for the function currently being checked.
	/// </summary>
	internal IMirOwnershipFlowFacts? GraphFacts { get; private set; }

	/// <summary>
	/// Runs the existing safety checks for one concrete function body without adding another syntax traversal.
	/// </summary>
	public void Check(FunctionDeclarationSyntax function)
	{
		if (!function.HasBody)
			return;

		var resolvedFacts = graphFactsSource.Resolve(function);
		GraphFacts = BindingOwnershipFlowFactsSource.RequireVerifiedFacts(
			context,
			function,
			"Function safety analysis",
			resolvedFacts);
		getTraversal().SetGraphFacts(GraphFacts);
		getBorrows().Reset();
		getReferenceLifetimes().Reset();
		getUnbound().Reset();
		getSafeDelegates().Reset(function);

		// Look up the resolved function symbol to get the actual tier.
		var baseName = function.Name == "main"
			? "main"
			: context.GetMangledName(function.Name, context.CurrentNamespace);
		var parameterTypes = function.Parameters
			.Select(parameter => context.ResolveType(parameter.Type) ?? TypeSymbol.Int)
			.ToList();
		var overloadedName = context.GetOverloadedMangledName(baseName, parameterTypes);
		var functionSymbol = context.Globals.Lookup(overloadedName) as FunctionSymbol;

		// Determine the tier from attributes ([UnsafeBody]), modifier, or global symbol table.
		var isUnsafeBody = function.Attributes.Any(attribute => IsUnsafeBodyAttributeName(attribute.Name));
		var tier = SafetyTier.Safe;

		if (isUnsafeBody || function.Modifier == SafetyTier.Unsafe)
		{
			tier = SafetyTier.Unsafe;
		}
		else if (function.Modifier == SafetyTier.Unbound)
		{
			tier = SafetyTier.Unbound;
		}

		getUnsafeContext().Reset(tier);

		// Unsafe tier: skip all safety checks entirely.
		if (tier == SafetyTier.Unsafe)
			return;

		var scope = new SymbolTable(context.Globals);

		foreach (var parameter in function.Parameters)
		{
			var parameterType = context.ResolveType(parameter.Type);
			if (parameterType is not null)
			{
				scope.Declare(new VariableSymbol(parameter.Name, parameterType, false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter
				});
				getSafeDelegates().TrackParameter(parameter.Name, parameterType);
			}
		}

		// Unbound tier: relaxed checks (skip borrow exclusivity, but still do basic flow).
		if (function.Body is not { } body)
			return;

		getTraversal().CheckBlockSafety(body, scope, function);
	}

	/// <summary>
	/// Returns whether an attribute name marks the function body as explicitly unsafe.
	/// </summary>
	private static bool IsUnsafeBodyAttributeName(string attributeName)
	{
		if (string.Equals(attributeName, "UnsafeBody", StringComparison.OrdinalIgnoreCase))
			return true;

		if (string.Equals(attributeName, "System.UnsafeBody", StringComparison.OrdinalIgnoreCase))
			return true;

		return string.Equals(attributeName, "UnsafeBodyAttribute", StringComparison.OrdinalIgnoreCase);
	}
}
