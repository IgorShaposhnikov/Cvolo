using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax;
using Cvolo.Syntax.Normalization;
using Cvolo.Syntax.Validation;

namespace Cvolo.Analysis.Execution;

/// <summary>
/// Preserves source syntax before binding with only syntax-level checks and
/// interpolation normalization. All semantic choices are made by validation,
/// HIR, and MIR; no synthetic executable AST is materialized here.
/// </summary>
internal static class ExecutableSourceProjection
{
	/// <summary>
	/// Normalizes source units before binding while leaving all semantic
	/// selection to the binder and typed HIR/MIR producers.
	/// </summary>
	internal static List<CompilationUnitSyntax> Prepare(
		IReadOnlyList<CompilationUnitSyntax> units,
		ISyntaxParser parser,
		bool strictOption,
		BindingContext context,
		ISet<CompilationUnitSyntax>? trackedUnits)
	{
		var diagnostics = context.Diagnostics;
		var prepared = new List<CompilationUnitSyntax>(units.Count);

		foreach (var unit in units)
		{
			if (context.ExternalPackageUnits.Contains(unit))
			{
				prepared.Add(unit);

				continue;
			}

			if (context.FileContexts.TryGetValue(unit, out var file))
			{
				ValidateFinallyBodies(unit, file, diagnostics);
			}

			var rewritten = (CompilationUnitSyntax)new InterpolatedStringSyntaxNormalizer(parser).Rewrite(unit);

			if (context.FileContexts.TryGetValue(unit, out file))
			{
				context.FileContexts[rewritten] = file;

				if (!ReferenceEquals(rewritten, unit))
				{
					context.FileContexts.Remove(unit);
				}
			}

			if (trackedUnits is not null)
			{
				var isTrackedUnitRemoved = trackedUnits.Remove(unit);
				if (isTrackedUnitRemoved)
				{
					trackedUnits.Add(rewritten);
				}
			}

			var isPackageTemplateUnitRemoved = context.PackageTemplateUnits.Remove(unit);
			if (isPackageTemplateUnitRemoved)
			{
				context.PackageTemplateUnits.Add(rewritten);
			}

			prepared.Add(rewritten);
		}

		return prepared;
	}

	/// <summary>
	/// Returns the bound source units unchanged. Executable lowering is
	/// represented only by typed HIR and MIR operations, never by a rewritten
	/// source tree.
	/// </summary>
	internal static List<CompilationUnitSyntax> Lower(
		IReadOnlyList<CompilationUnitSyntax> units,
		BindingContext context,
		ISet<CompilationUnitSyntax>? trackedUnits)
	{
		return MIR.ExecutableSyntaxProjection.Lower(units, context, trackedUnits);
	}

	/// <summary>
	/// Validates source finally blocks without rewriting or resolving any
	/// callable. Control-flow and nested-defer restrictions are pure syntax
	/// checks performed before binding.
	/// </summary>
	private static void ValidateFinallyBodies(
		CompilationUnitSyntax unit,
		CompilationContext file,
		DiagnosticBag diagnostics)
	{
		var pending = new Stack<SyntaxNode>();
		pending.Push(unit);

		while (pending.Count > 0)
		{
			var node = pending.Pop();
			if (node is TryStatementSyntax { FinallyBody: { } finallyBody })
			{
				FinallyBodyValidator.Validate(finallyBody, diagnostics, file);
			}

			foreach (var child in node.GetChildren())
			{
				pending.Push(child);
			}
		}
	}
}
