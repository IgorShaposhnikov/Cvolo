using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Validates tracked struct values returned by value when their reference fields may target
/// stack-local storage, preserving cycle-safe traversal of recursive struct types.
/// </summary>
internal sealed class StructReturnLifetimeValidator(
	BindingContext context,
	Dictionary<string, HashSet<string>> structRefTargets,
	Func<string, SymbolTable, bool> isDanglingTarget)
{
	private readonly Dictionary<string, HashSet<string>> _structRefTargets = structRefTargets;
	private readonly Func<string, SymbolTable, bool> _isDanglingTarget = isDanglingTarget;

	/// <summary>
	/// Verifies that a struct being returned by value does not have reference fields pointing
	/// to local-origin variables (§3C). Uses cycle detection to handle self-referential structs.
	/// </summary>
	public void VerifyStructByValueReturn(StructTypeSymbol structType, string variableName, TextSpan span, SymbolTable scope)
	{
		VerifyStructByValueReturnCore(structType, variableName, span, [], scope);
	}

	/// <summary>
	/// Recursively checks reference-bearing fields of a returned struct while cutting type cycles.
	/// </summary>
	private void VerifyStructByValueReturnCore(
		StructTypeSymbol structType,
		string variableName,
		TextSpan span,
		HashSet<string> visited,
		SymbolTable scope)
	{
		// Stop recursion when this struct type was already visited, cutting reference cycles.
		if (!visited.Add(structType.Name))
			return;

		// <summary>
		// Finds the first tracked reference target of the returned variable that dangles.
		// </summary>
		string? FindDanglingTarget()
		{
			if (!_structRefTargets.TryGetValue(variableName, out var targets))
				return null;

			return targets.FirstOrDefault(target => _isDanglingTarget(target, scope));
		}

		foreach (var field in structType.Fields)
		{
			if (field.IsCycleCut)
				continue;

			string? danglingTarget = null;

			if (AggregateReturnLifetimeValidator.TypeTransitivelyHasRefs(field.Type))
			{
				danglingTarget = FindDanglingTarget();
			}

			if (danglingTarget is not null)
			{
				var message = $"Cannot return '{variableName}' by value: reference field '{field.Name}' targets local variable '{danglingTarget}' (dangling reference)";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					span,
					message,
					DiagnosticIds.CannotReturnByValueReferenceFieldTargetsLocalVariableDanglin);

				return;
			}

			if (field.Type is PointerTypeSymbol { ReferencedType: StructTypeSymbol innerStruct })
			{
				VerifyStructByValueReturnCore(innerStruct, variableName, span, visited, scope);
			}
			else if (field.Type is StructTypeSymbol nestedStruct)
			{
				VerifyStructByValueReturnCore(nestedStruct, variableName, span, visited, scope);
			}
			else if (field.Type is UnionTypeSymbol union)
			{
				foreach (var variant in union.Fields)
				{
					if (variant is { IsVoidVariant: false, Type: StructTypeSymbol variantStruct })
					{
						VerifyStructByValueReturnCore(variantStruct, variableName, span, visited, scope);
					}
				}
			}
		}
	}
}
