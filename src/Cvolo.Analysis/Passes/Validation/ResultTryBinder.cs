using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Rewriters;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Captures the selected Result semantics while the ordinary statement
/// validator binds each direct step in source order. This service does not
/// discover candidates, resolve an overload or evaluate a default expression.
/// </summary>
internal sealed class ResultTryBinder(BindingContext context, TryStatementSyntax statement)
{
	private readonly CompilationContext _file = context.FileContexts[context.CurrentUnit!];
	private readonly int _errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
	private readonly List<HirResultStep> _steps = [];
	private readonly List<HirCatchPattern> _patterns = [];
	private readonly Dictionary<CallExpressionSyntax, SelectedTryStep> _loweringSteps = new(ReferenceEqualityComparer.Instance);
	private readonly List<SelectedTryCatch> _loweringCatches = [];
	private readonly Dictionary<TypeIdentity, string> _loweringErrorKeys = [];
	private readonly Dictionary<string, string> _loweringErrorTypes = new(StringComparer.Ordinal);
	private readonly Dictionary<TypeIdentity, (TypeSymbol Type, TextSpan Span)> _errors = [];
	private readonly List<TypeIdentity> _errorOrder = [];
	private readonly HashSet<TypeIdentity> _covered = [];
	private readonly HashSet<TypeIdentity> _coveredByType = [];
	private readonly HashSet<(TypeIdentity Type, int Variant)> _variants = [];
	private bool _bare;
	private bool _incomplete;
	private int _statementOrdinal = -1;

	internal void BeginStatement()
	{
		_statementOrdinal++;
	}

	/// <summary>
	/// Classifies only a successfully selected invocation. The returned type is
	/// the type consumed by the statement, never a replacement for the call's
	/// own full Result type. An exact full-type destination implements P03.
	/// </summary>
	internal TypeSymbol? Project(CallExpressionSyntax call, TypeSymbol? actualType, TypeSymbol? destination, bool discard, out bool isChecked)
	{
		isChecked = false;
		if (actualType is null)
		{
			if (context.ResolvedFormattingOperations.ContainsKey(call) || context.ResolvedFormatterInterpolations.ContainsKey(call))
				return TypeSymbol.Void;

			if (context.ResolvedIsLiveQueries.ContainsKey(call))
				return TypeSymbol.Bool;

			_incomplete = true;
			return null;
		}

		if (actualType is not UnionTypeSymbol { IsDeclaredResult: true, IsUnsafe: false } result)
			return actualType;

		var fields = result.Fields;
		var ok = fields.FirstOrDefault(field => field.Name == "Ok");
		var err = fields.FirstOrDefault(field => field.Name == "Err");
		var shape = HirResultShape.Capture(result);
		if (shape is null || ok is null || err is null)
		{
			_incomplete = true;
			return null;
		}

		if (context.GetCallSelection(call) is not { } selection || !selection.Signature.ReturnType.Equals(result.Identity))
		{
			_incomplete = true;
			return null;
		}

		var raw = destination is not null && destination.Equals(result);
		var disposition = raw ? HirResultDisposition.Raw : discard ? HirResultDisposition.CheckedDiscard : HirResultDisposition.CheckedValue;
		isChecked = !raw;
		if (isChecked)
		{
			if (_errors.TryAdd(err.Type.Identity, (err.Type, call.Span)))
				_errorOrder.Add(err.Type.Identity);

			if (!discard && ok.IsVoidVariant)
			{
				Report(call.Span, "A Result with a void Ok variant cannot initialize a value.", DiagnosticIds.VoidVariableType);
				return null;
			}
		}

		var cleanup = raw ? null : statement.ErrorExitCleanups.GetValueOrDefault(_statementOrdinal);
		_steps.Add(new HirResultStep(_statementOrdinal, Origin(call), selection, shape, disposition,
			(destination ?? (discard ? null : ok.Type))?.Identity, cleanup is null ? [] : [.. cleanup.Statements.Select(Origin)]));
		_loweringSteps.Add(call, new SelectedTryStep(ok.Type.Name, ErrorKey(err.Type), raw, cleanup)
		{
			DiscardOwnedResult = disposition == HirResultDisposition.CheckedDiscard && OwnershipTypeFacts.NeedsDestruction(result, context),
			ConsumeOwnedSuccess = disposition == HirResultDisposition.CheckedValue
				&& ok.Type is StructTypeSymbol resource && OwnershipTypeFacts.HasUserDestructor(resource, context)
				&& resource.Fields.All(field => !OwnershipTypeFacts.NeedsDestruction(field.Type, context))
				&& IsWholeErrorPayload(err.Type, context),
			ConsumeOwnedError = !raw && OwnershipTypeFacts.NeedsDestruction(err.Type, context) && IsWholeErrorPayload(err.Type, context)
		});
		return raw ? result : ok.Type;
	}

	/// <summary>
	/// Binds a catch in source order, using the declared error type and variant
	/// identity. Type coverage does not imply exhaustive enum value coverage.
	/// </summary>
	internal TypeSymbol? BindCatch(CatchClauseSyntax clause)
	{
		if (clause.IsBare)
		{
			if (_bare)
			{
				Report(clause.Span, "Duplicate `catch` block clause detected for a bare catch.", DiagnosticIds.DuplicateCatchClause);
				Report(clause.Span, "This `catch` clause is unreachable.", DiagnosticIds.CatchUnreachableClause);
			}

			_bare = true;
			_patterns.Add(new HirCatchPattern(Origin(clause), null, null, null));
			_loweringCatches.Add(new SelectedTryCatch(clause, null, null));
			return null;
		}

		var written = clause.ErrorTypeName;
		var variantName = clause.VariantName;
		var type = written is null ? null : context.ResolveType(written);
		if (type is null && variantName is null && clause.BindingName is null && written is not null)
		{
			var dot = written.LastIndexOf('.');
			if (dot > 0)
			{
				type = context.ResolveType(written[..dot]);
				variantName = written[(dot + 1)..];
			}
		}

		if (type is null)
		{
			Report(clause.Span, $"Cannot resolve catch error type '{written}'.", DiagnosticIds.CannotResolveType);
			return null;
		}

		if (!type.IsDeclaredError)
		{
			Report(clause.Span, $"`catch` pattern references type `{type.Name}` which is not marked `[Error]`.", DiagnosticIds.CatchPatternNotErrorAttribute);
		}

		int? variantOrdinal = null;
		if (variantName is not null)
		{
			if (type is not EnumTypeSymbol enumeration)
			{
				Report(clause.Span, $"Value-pattern `catch ({type.Name}.{variantName})` requires `{type.Name}` to be an `enum`.", DiagnosticIds.CatchValuePatternOnNonEnum);
				return type;
			}

			var variant = enumeration.FindVariant(variantName);
			if (variant is null)
			{
				Report(clause.Span, $"Enum '{type.Name}' does not contain variant '{variantName}'.", DiagnosticIds.EnumDoesNotContainVariant);
				return type;
			}

			variantOrdinal = Array.IndexOf(enumeration.Variants.ToArray(), variant);
		}

		var unreachable = _bare || _coveredByType.Contains(type.Identity);
		var duplicate = variantOrdinal is int ordinal
			? !_variants.Add((type.Identity, ordinal))
			: !_coveredByType.Add(type.Identity);

		if (duplicate)
			Report(clause.Span, "Duplicate `catch` block clause detected for this pattern.", DiagnosticIds.DuplicateCatchClause);

		if (unreachable)
			Report(clause.Span, "This `catch` clause is unreachable: an earlier clause already covers it.", DiagnosticIds.CatchUnreachableClause);

		_covered.Add(type.Identity);
		_patterns.Add(new HirCatchPattern(Origin(clause), type.Identity, variantOrdinal, clause.BindingName));
		// Use the same closed-enum exhaustiveness rule as the existing switch
		// flow solver. Non-exhaustive and flags enums retain the unmatched edge.
		var coversError = variantOrdinal is null;
		if (!coversError && type is EnumTypeSymbol { IsNonExhaustive: false, IsFlags: false } closed)
		{
			var coveredVariants = closed.Variants.Where((_, index) => _variants.Contains((type.Identity, index))).Select(variant => variant.Name);
			coversError = BodyFlowTypeQueries.IsExhaustive(context.SemanticQueries, closed, coveredVariants);
		}

		_loweringCatches.Add(new SelectedTryCatch(clause, ErrorKey(type), variantName, coversError)
		{
			ConsumeOwnedBinding = clause.BindingName is not null && OwnershipTypeFacts.NeedsDestruction(type, context)
				&& IsWholeErrorPayload(type, context)
		});
		return type;
	}

	/// <summary>
	/// Error transport admits whole resources and safe tagged errors with
	/// whole resource payloads. Partial array or struct masks are not
	/// carried by the current Result payload ABI.
	/// </summary>
	internal static bool IsWholeErrorPayload(TypeSymbol type, BindingContext context)
	{
		if (!OwnershipTypeFacts.NeedsDestruction(type, context))
			return true;

		if (type is UnionTypeSymbol { IsUnsafe: false, IsNpoEligible: false } union)
			return union.Fields.All(field => field.IsVoidVariant || IsWholeResourceOrCopyable(field.Type, context));

		return IsWholeResourceOrCopyable(type, context);
	}

	private static bool IsWholeResourceOrCopyable(TypeSymbol type, BindingContext context)
	{
		return !OwnershipTypeFacts.NeedsDestruction(type, context)
			|| type is StructTypeSymbol resource && OwnershipTypeFacts.HasUserDestructor(resource, context)
				&& resource.Fields.All(field => !OwnershipTypeFacts.NeedsDestruction(field.Type, context));
	}

	internal SelectedTryLowering? Complete()
	{
		if (!_bare)
		{
			foreach (var identity in _errorOrder)
			{
				var alternative = _errors[identity];
				if (!_covered.Contains(identity))
				{
					Report(alternative.Span, $"Error type `{alternative.Type.Name}` emitted inside this `try` block has no matching `catch` clause.", DiagnosticIds.CatchUnhandledErrorType);
				}
			}
		}

		if (_incomplete && context.EnableBoundTryExecution
			&& context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) == _errorsBefore)
		{
			Report(statement.Span, "The `try` statement has an incomplete selected Result binding.", DiagnosticIds.CatchRequiresResult);
		}

		var failed = _incomplete || context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > _errorsBefore;
		context.PublishTryPlan(statement, failed ? null : new HirTryPlan(Origin(statement), [.. _steps], [.. _patterns], [.. _errorOrder], statement.FinallyBody is not null));
		return failed ? null : new SelectedTryLowering(statement.Span.Start, _loweringSteps, _loweringCatches, _loweringErrorTypes);
	}

	/// <summary>
	/// Slot identity comes from the bound nominal type, never its display name.
	/// The spelling is only an input to the remaining legacy syntax adapter.
	/// </summary>
	private string ErrorKey(TypeSymbol type)
	{
		if (_loweringErrorKeys.TryGetValue(type.Identity, out var key))
			return key;

		key = _loweringErrorKeys.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
		_loweringErrorKeys.Add(type.Identity, key);
		_loweringErrorTypes.Add(key, type.Name);
		return key;
	}

	private HirOrigin Origin(SyntaxNode node)
	{
		return context.WrittenOrigin(_file.FilePath, node.Span);
	}

	private void Report(TextSpan span, string message, string id)
	{
		context.Diagnostics.Report(_file, span, message, id);
	}
}
