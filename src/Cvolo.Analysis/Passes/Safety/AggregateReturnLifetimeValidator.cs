using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Validates inline pointer-bearing aggregate return values by collecting every reachable
/// reference payload and checking it against the caller-visible lifetime boundary.
/// </summary>
internal sealed class AggregateReturnLifetimeValidator(
	BindingContext context,
	Func<ExpressionSyntax, string?> getBaseIdentifierName,
	Func<string, SymbolTable, bool> isDanglingTarget,
	Func<string, SymbolTable, string?> resolveUltimateTarget)
{
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;
	private readonly Func<string, SymbolTable, bool> _isDanglingTarget = isDanglingTarget;
	private readonly Func<string, SymbolTable, string?> _resolveUltimateTarget = resolveUltimateTarget;

	/// <summary>
	/// Returns whether a type contains reference-bearing storage directly or through value aggregates.
	/// </summary>
	internal static bool TypeTransitivelyHasRefs(TypeSymbol type)
	{
		return type switch
		{
			PointerTypeSymbol => true,
			StructTypeSymbol structType => structType.Fields.Any(field => TypeTransitivelyHasRefs(field.Type)),
			UnionTypeSymbol unionType => unionType.Fields.Any(field =>
				!field.IsVoidVariant && TypeTransitivelyHasRefs(field.Type)),
			ArrayTypeSymbol arrayType => TypeTransitivelyHasRefs(arrayType.ElementType),
			SliceTypeSymbol sliceType => TypeTransitivelyHasRefs(sliceType.ElementType),
			_ => false
		};
	}

	/// <summary>
	/// Verifies a pointer-bearing value returned by value: every reachable reference payload must not
	/// dangle. Collects the base identifiers of all reference payloads in the expression, then checks
	/// each one against heap/global/parameter provenance.
	/// </summary>
	public void VerifyHeapRelativeReturn(ExpressionSyntax returnExpression, TypeSymbol returnType, TextSpan span, SymbolTable scope)
	{
		var targets = new HashSet<string>();
		CollectPointerPayloadBases(returnExpression, returnType, scope, targets, []);

		foreach (var target in targets)
		{
			if (_isDanglingTarget(target, scope))
			{
				var message = $"Cannot return value: reference '{target}' targets local variable '{_resolveUltimateTarget(target, scope)}' (dangling reference)";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					span,
					message,
					DiagnosticIds.CannotReturnValueReferenceTargetsLocalVariableDanglingRefere);

				return;
			}
		}
	}

	/// <summary>
	/// Collects base identifiers for reference payloads reachable from an expression of the supplied type.
	/// Shared with struct provenance tracking so a reference nested in a union/Option field is
	/// visible to both inline-return and variable-return lifetime checks.
	/// </summary>
	internal static void CollectReferenceBases(
		ExpressionSyntax expression,
		TypeSymbol type,
		Func<ExpressionSyntax, string?> getBaseIdentifierName,
		HashSet<string> targets,
		HashSet<string> visited)
	{
		if (type is PointerTypeSymbol)
		{
			var baseIdentifier = getBaseIdentifierName(expression);
			if (baseIdentifier is not null)
			{
				targets.Add(baseIdentifier);
			}

			return;
		}

		if (expression is StructInitializationExpressionSyntax structInitialization)
		{
			if (type is StructTypeSymbol structType)
			{
				if (!visited.Add("S:" + structType.Name))
					return;

				foreach (var memberInitializer in structInitialization.Initializers)
				{
					var field = structType.FindField(memberInitializer.MemberName);
					if (field is null)
						continue;

					CollectReferenceBases(
						memberInitializer.Expression,
						field.Type,
						getBaseIdentifierName,
						targets,
						visited);
				}
			}
			else if (type is UnionTypeSymbol unionType && structInitialization.Initializers.Count == 1)
			{
				var variant = unionType.FindField(structInitialization.Initializers[0].MemberName);
				if (variant is null || variant.IsVoidVariant)
					return;

				CollectReferenceBases(
					structInitialization.Initializers[0].Expression,
					variant.Type,
					getBaseIdentifierName,
					targets,
					visited);
			}

			return;
		}

		// For a non-literal pointer-bearing expression (reference-field member access,
		// graph-handle call, or a reference/option variable), fall back to the base
		// identifier; chains resolve through reference provenance.
		var fallbackBaseIdentifier = getBaseIdentifierName(expression);
		if (fallbackBaseIdentifier is not null)
		{
			targets.Add(fallbackBaseIdentifier);
		}
	}

	/// <summary>
	/// Instance wrapper that uses this validator's base-identifier resolver for payload collection.
	/// </summary>
	private void CollectPointerPayloadBases(
		ExpressionSyntax expression,
		TypeSymbol type,
		SymbolTable scope,
		HashSet<string> targets,
		HashSet<string> visited)
	{
		CollectReferenceBases(expression, type, _getBaseIdentifierName, targets, visited);
	}
}
