using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax;
using Cvolo.Syntax.Rewriters;
using Cvolo.Syntax.Validation;

namespace Cvolo.Analysis.Execution;

/// <summary>
/// Projects source syntax into the compatibility tree consumed by the
/// existing source emitter after binding has selected all semantics.
/// </summary>
/// <remarks>
/// Selection stays in binding and HIR. This stage only preserves syntax
/// normalization, validates finally rules before defer normalization, and
/// materializes selected plans for the legacy emitter boundary.
/// </remarks>
internal static class ExecutableSourceProjection
{
	/// <summary>
	/// Normalizes source units before binding while leaving all semantic
	/// selection to the binder and HIR producers.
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

			var rewritten = unit;
			if (context.FileContexts.TryGetValue(unit, out var file))
			{
				ValidateFinallyBodies(unit, file, diagnostics);
				rewritten = (CompilationUnitSyntax)new DeferRewriter(diagnostics, file).Rewrite(rewritten);
			}

			rewritten = (CompilationUnitSyntax)new StringInterpolationRewriter(parser).Rewrite(rewritten);
			if (context.FileContexts.TryGetValue(unit, out file))
			{
				rewritten = (CompilationUnitSyntax)new OptionalSyntaxRewriter(strictOption, diagnostics, file).Rewrite(rewritten);
				context.FileContexts[rewritten] = file;
				if (!ReferenceEquals(rewritten, unit))
					context.FileContexts.Remove(unit);
			}

			if (trackedUnits?.Remove(unit) == true)
			{
				trackedUnits.Add(rewritten);
			}

			if (context.PackageTemplateUnits.Remove(unit))
			{
				context.PackageTemplateUnits.Add(rewritten);
			}

			prepared.Add(rewritten);
		}

		return prepared;
	}

	/// <summary>
	/// Materializes post-binding executable projections from already selected
	/// plans, including the loop expansion for bound foreach statements.
	/// </summary>
	internal static List<CompilationUnitSyntax> Lower(
		IReadOnlyList<CompilationUnitSyntax> units,
		BindingContext context,
		ISet<CompilationUnitSyntax>? trackedUnits)
	{
		var rewriter = new ForeachLoweringRewriter(
			binary => context.RegisterCompilerGeneratedBinaryExpression(binary, TypeSymbol.Int, TypeSymbol.Int),
			context.TransferLoweredCallableBinding,
			context.TransferLoweredConstructorBinding,
			context.GetExecutableTry,
			context.GetExecutableCatchStatements,
			context.RecordExecutionDeclaration);

		var lowered = new List<CompilationUnitSyntax>(units.Count);
		foreach (var unit in units)
		{
			if (context.ExternalPackageUnits.Contains(unit))
			{
				lowered.Add(unit);
				continue;
			}

			var expanded = (CompilationUnitSyntax)rewriter.Rewrite(unit);
			if (context.FileContexts.TryGetValue(unit, out var file))
			{
				context.FileContexts[expanded] = file;
			}

			if (trackedUnits?.Remove(unit) == true)
			{
				trackedUnits.Add(expanded);
			}

			if (context.PackageTemplateUnits.Remove(unit))
			{
				context.PackageTemplateUnits.Add(expanded);
			}

			lowered.Add(expanded);
		}

		return lowered;
	}

	/// <summary>
	/// Validates source finally blocks before lexical defer normalization
	/// moves nested defers and turnaround exits. This performs syntax checks
	/// only and does not rewrite or resolve any callable.
	/// </summary>
	private static void ValidateFinallyBodies(CompilationUnitSyntax unit, CompilationContext file, DiagnosticBag diagnostics)
	{
		var pending = new Stack<SyntaxNode>();
		pending.Push(unit);
		while (pending.TryPop(out var node))
		{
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
