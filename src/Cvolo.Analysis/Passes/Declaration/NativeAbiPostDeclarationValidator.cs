using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Validates post-declaration native ABI safety constraints for unions, delegates, functions, and globals.
/// </summary>
internal sealed class NativeAbiPostDeclarationValidator(BindingContext context)
{
	/// <summary>
	/// Reports resource-bearing types used by raw unsafe unions, native delegates, native ABI functions, and foreign globals.
	/// </summary>
	public void Validate()
	{
		foreach (var unionType in context.UnionTypes.Values.Where(static unionType => unionType.IsUnsafe))
		{
			if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, unionType))
			{
				var message = $"Raw unsafe union '{unionType.Name}' contains a resource-bearing value.";
				Report(unionType, message, DiagnosticIds.UnsafeUnionFieldNotAbiSafe);
			}
		}

		foreach (var delegateType in context.DelegateTypes.Values.Where(static delegateType => delegateType.IsNative))
		{
			if (Contains(delegateType.ReturnType, delegateType.Parameters))
			{
				var message = $"Native delegate '{delegateType.Name}' contains a resource-bearing type.";
				Report(delegateType, message, DiagnosticIds.NativeAbiResourceBearing);
			}
		}

		var nativeFunctions = context.OverloadedFunctions.Values
			.SelectMany(static functions => functions)
			.Where(static function => function.IsExtern || function.IsNativeAbi || function.IsExported);

		foreach (var function in nativeFunctions)
		{
			if (Contains(function.ReturnType, function.Parameters))
			{
				var message = $"Native ABI function '{function.Name}' contains a resource-bearing type.";
				Report(function, message, DiagnosticIds.NativeAbiResourceBearing);
			}
		}

		foreach (var (_, globalVariable) in context.GlobalVariables)
		{
			if (!globalVariable.IsForeign)
				continue;

			if (!NativeAbiSemanticSafety.ContainsResourceBearingValue(context, globalVariable.Type))
				continue;

			var message = $"Foreign global '{globalVariable.Name}' uses a resource-bearing type.";
			Report(globalVariable, message, DiagnosticIds.NativeAbiResourceBearing);
		}
	}

	/// <summary>
	/// Checks whether the return type or any parameter carries a resource-bearing value.
	/// </summary>
	private bool Contains(TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters)
	{
		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, returnType))
			return true;

		return parameters.Any(parameter =>
			NativeAbiSemanticSafety.ContainsResourceBearingValue(context, parameter.Type));
	}

	/// <summary>
	/// Reports a diagnostic against the unit that declared the named type.
	/// </summary>
	private void Report(TypeSymbol type, string message, string id)
	{
		if (!context.SymbolUnits.TryGetValue(type.Name, out var unit))
			return;

		if (!context.FileContexts.TryGetValue(unit, out var fileContext))
			return;

		context.Diagnostics.Report(fileContext, unit.Span, message, id);
	}

	/// <summary>
	/// Reports a diagnostic against the unit that declared the symbol, falling back to name lookup when no unit was recorded.
	/// </summary>
	private void Report(Symbol symbol, string message, string id)
	{
		var unit = symbol.DeclaringUnit;
		if (unit is null)
		{
			context.SymbolUnits.TryGetValue(symbol.Name, out unit);
		}

		if (unit is null)
			return;

		if (!context.FileContexts.TryGetValue(unit, out var fileContext))
			return;

		context.Diagnostics.Report(fileContext, unit.Span, message, id);
	}
}
