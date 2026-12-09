using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<string, CallExpressionSyntax> _constructorDelegationCalls = new(StringComparer.Ordinal);
	private readonly Dictionary<ConstructorDeclarationSyntax, CallExpressionSyntax> _constructorDelegationOrigins = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<ConstructorDeclarationSyntax, FunctionSymbol> _declaredConstructorSymbols = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<ConstructorDeclarationSyntax, FunctionSymbol> _validatedConstructors = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Retains the exact declaration binding independently of its linkage name.
	/// Generated constructors already have a corresponding generated binding.
	/// </summary>
	internal void RegisterDeclaredConstructor(ConstructorDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_declaredConstructorSymbols.Add(declaration, symbol);
	}

	internal FunctionSymbol? FindConstructorSymbol(ConstructorDeclarationSyntax declaration)
	{
		return FindGeneratedFunctionSymbol(declaration) ?? _declaredConstructorSymbols.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Called only after constructor-specific validation has completed.
	/// Publication waits until all delegation edges and specialization states
	/// are available, including forward references.
	/// </summary>
	internal void RecordValidatedConstructor(ConstructorDeclarationSyntax declaration)
	{
		if (FindConstructorSymbol(declaration) is { } symbol)
			_validatedConstructors[declaration] = symbol;
	}

	internal CallExpressionSyntax? GetConstructorDelegationCall(ConstructorDeclarationSyntax declaration)
	{
		return _constructorDelegationOrigins.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Compatibility view of selected delegation targets. Both lookup and
	/// emission use the same binding as an ordinary direct call.
	/// </summary>
	public IReadOnlyDictionary<string, FunctionSymbol> ConstructorDelegationTargets
	{
		get
		{
			return _constructorDelegationCalls.ToDictionary(pair => pair.Key, pair => ResolvedCalls[pair.Value], StringComparer.Ordinal);
		}
	}

	internal void PublishConstructorDelegation(string callerName, ConstructorDeclarationSyntax constructor, CallExpressionSyntax call, FunctionSymbol target,
		IReadOnlyList<BoundDefaultArgument> defaults, IReadOnlyList<ExpressionSyntax> expressions, IReadOnlyList<TypeSymbol> argumentTypes)
	{
		var receiver = new HirReceiverSource(HirReceiverKind.DelegatingDestination, target.ReturnType.Identity, true, null);
		PublishSelectedCall(call, target, defaults, expressions, argumentTypes, receiver);
		_constructorDelegationCalls[callerName] = call;
		_constructorDelegationOrigins[constructor] = call;
	}

	/// <summary>
	/// Returns the initializer already selected and materialized during binding;
	/// the backend must not create a new semantic call.
	/// </summary>
	public CallExpressionSyntax? GetConstructorDelegationCall(string callerName)
	{
		return _constructorDelegationCalls.GetValueOrDefault(callerName);
	}

	/// <summary>
	/// The post-binding foreach transformation rebuilds declaration containers
	/// but leaves the initializer unchanged. Transfer only its inspection index.
	/// </summary>
	public void TransferLoweredConstructorBinding(ConstructorDeclarationSyntax original, ConstructorDeclarationSyntax lowered)
	{
		if (_constructorDelegationOrigins.TryGetValue(original, out var call))
		{
			_constructorDelegationOrigins[lowered] = call;
		}
	}

	public IReadOnlyList<ExpressionSyntax>? GetEffectiveConstructorArguments(ConstructorDeclarationSyntax constructor)
	{
		if (_constructorDelegationOrigins.TryGetValue(constructor, out var call))
			return GetEffectiveCallArguments(call);

		return constructor.ConstructorArguments;
	}
}
