using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns per-function provenance for struct ref fields, including nested initializer targets and
/// conservative reference targets inferred from resolved call arguments.
/// </summary>
internal sealed class StructReferenceProvenanceTracker(
	BindingContext context,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> resolveExpressionType,
	Func<ExpressionSyntax, string?> getBaseIdentifierName)
{
	private readonly Dictionary<string, HashSet<string>> _structRefTargets = [];
	private readonly Func<ExpressionSyntax, SymbolTable, TypeSymbol?> _resolveExpressionType = resolveExpressionType;
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;

	/// <summary>
	/// Exposes the shared target map consumed by return-time lifetime validation.
	/// </summary>
	internal Dictionary<string, HashSet<string>> Targets
	{
		get => _structRefTargets;
	}

	/// <summary>
	/// Clears all per-function struct reference-field provenance.
	/// </summary>
	public void Reset()
	{
		_structRefTargets.Clear();
	}

	/// <summary>
	/// Removes struct reference-field provenance for a variable leaving lexical scope.
	/// </summary>
	public void RemoveVariable(string name)
	{
		_structRefTargets.Remove(name);
	}

	/// <summary>
	/// Scans a struct initializer or call result and records the tracked reference targets
	/// for each reference-bearing field of the assigned struct variable.
	/// </summary>
	public void TrackStructRefTargets(string variableName, ExpressionSyntax initializer, SymbolTable scope)
	{
		var type = _resolveExpressionType(initializer, scope);
		if (type is not StructTypeSymbol structType)
			return;

		var refTargets = new HashSet<string>();
		CollectRefTargets(structType, initializer, scope, refTargets, []);

		if (refTargets.Count > 0)
		{
			_structRefTargets[variableName] = refTargets;
		}
	}

	/// <summary>
	/// Collects tracked reference targets from a struct initializer or a resolved call result.
	/// </summary>
	private void CollectRefTargets(
		StructTypeSymbol structType,
		ExpressionSyntax expression,
		SymbolTable scope,
		HashSet<string> targets,
		HashSet<string> visited)
	{
		// Stop recursion when the struct type has already been visited, cutting reference cycles.
		if (!visited.Add(structType.Name))
			return;

		if (expression is StructInitializationExpressionSyntax structInitialization)
		{
			foreach (var memberInitializer in structInitialization.Initializers)
			{
				var field = structType.FindField(memberInitializer.MemberName);
				if (field is null)
					continue;

				if (field.Type is PointerTypeSymbol pointerType)
				{
					var fieldExpression = memberInitializer.Expression;
					var borrowedName = _getBaseIdentifierName(fieldExpression);
					if (borrowedName is not null)
					{
						targets.Add(borrowedName);
					}

					// Recurses into nested struct fields so their reference targets are tracked too.
					if (pointerType.ReferencedType is StructTypeSymbol innerStructType)
					{
						if (fieldExpression is StructInitializationExpressionSyntax innerInitialization)
						{
							CollectRefTargets(
								innerStructType,
								innerInitialization,
								scope,
								targets,
								visited);
						}
					}
				}
				else if (AggregateReturnLifetimeValidator.TypeTransitivelyHasRefs(field.Type))
				{
					// Option<ref T> and other value aggregates can carry a borrow one or more fields
					// deep. Track their payload bases too, otherwise returning the holder variable
					// bypasses the inline-aggregate lifetime check.
					AggregateReturnLifetimeValidator.CollectReferenceBases(
						memberInitializer.Expression,
						field.Type,
						_getBaseIdentifierName,
						targets,
						visited);
				}
			}
		}
		else if (expression is CallExpressionSyntax callExpression)
		{
			if (context.Facts.Calls.TryGetValue(callExpression, out var callee))
			{
				// Function calls returning a struct cannot be tracked per field without
				// interprocedural analysis, so parameters are conservatively recorded as targets.
				var arguments = context.GetEffectiveCallArguments(callExpression);

				for (var i = 0; i < arguments.Count && i < callee.Parameters.Count; i++)
				{
					if (callee.Parameters[i].Type is PointerTypeSymbol)
					{
						var argumentName = _getBaseIdentifierName(arguments[i]);
						if (argumentName is not null)
						{
							targets.Add(argumentName);
						}
					}
				}
			}
		}
	}
}
