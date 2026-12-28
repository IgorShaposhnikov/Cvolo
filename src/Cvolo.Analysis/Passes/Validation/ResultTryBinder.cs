using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Captures the selected Result semantics while the ordinary statement
/// validator binds each direct step in source order. This service does not
/// discover candidates, resolve an overload or evaluate a default expression.
/// </summary>
/// <param name="context">
/// The active binding context used to resolve types, facts, and diagnostics.
/// </param>
/// <param name="statement">
/// The try statement whose body steps and catch clauses are captured.
/// </param>
internal sealed class ResultTryBinder(BindingContext context, TryStatementSyntax statement)
{
	private readonly CompilationContext _file = context.FileContexts[context.CurrentUnit!];
	private readonly int _errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
	private readonly List<HirResultStep> _steps = [];
	private readonly List<HirCatchPattern> _patterns = [];
	private readonly Dictionary<TypeIdentity, (TypeSymbol Type, TextSpan Span)> _errors = [];
	private readonly List<TypeIdentity> _errorOrder = [];
	private readonly HashSet<TypeIdentity> _covered = [];
	private readonly HashSet<TypeIdentity> _coveredByType = [];
	private readonly HashSet<(TypeIdentity Type, int Variant)> _variants = [];
	private bool _bare;
	private bool _incomplete;
	private int _statementOrdinal = -1;

	/// <summary>
	/// Advances the statement ordinal before binding the next direct try-body step.
	/// </summary>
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
			if (context.Facts.FormattingOperations.ContainsKey(call))
				return TypeSymbol.Void;

			if (context.Facts.FormatterInterpolations.ContainsKey(call))
				return TypeSymbol.Void;

			if (context.Facts.IsLiveQueries.ContainsKey(call))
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

		var selection = context.GetCallSelection(call);
		if (selection is null || !selection.Signature.ReturnType.Equals(result.Identity))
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
			{
				_errorOrder.Add(err.Type.Identity);
			}

			if (!discard && ok.IsVoidVariant)
			{
				var message = "A Result with a void Ok variant cannot initialize a value.";
				Report(call.Span, message, DiagnosticIds.VoidVariableType);

				return null;
			}
		}

		var cleanup = raw ? ImmutableArray<HirOrigin>.Empty : ErrorCleanupBefore(_statementOrdinal);
		_steps.Add(new HirResultStep(
			_statementOrdinal,
			Origin(call),
			selection,
			shape,
			disposition,
			(destination ?? (discard ? null : ok.Type))?.Identity,
			cleanup));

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
				var duplicateMessage = "Duplicate `catch` block clause detected for a bare catch.";
				Report(clause.Span, duplicateMessage, DiagnosticIds.DuplicateCatchClause);
				var unreachableMessage = "This `catch` clause is unreachable.";
				Report(clause.Span, unreachableMessage, DiagnosticIds.CatchUnreachableClause);
			}

			_bare = true;
			_patterns.Add(new HirCatchPattern(Origin(clause), null, null, null));

			return null;
		}

		var written = clause.ErrorTypeName;
		var variantName = clause.VariantName;
		var type = written is null ? null : context.ResolveType(written);
		if (type is null && variantName is null && clause.BindingName is null)
		{
			if (written is not null)
			{
				var dot = written.LastIndexOf('.');
				if (dot > 0)
				{
					type = context.ResolveType(written[..dot]);
					variantName = written[(dot + 1)..];
				}
			}
		}

		if (type is null)
		{
			var message = $"Cannot resolve catch error type '{written}'.";
			Report(clause.Span, message, DiagnosticIds.CannotResolveType);

			return null;
		}

		if (!type.IsDeclaredError)
		{
			var message = $"`catch` pattern references type `{type.Name}` which is not marked `[Error]`.";
			Report(clause.Span, message, DiagnosticIds.CatchPatternNotErrorAttribute);
		}

		int? variantOrdinal = null;

		if (variantName is not null)
		{
			if (type is not EnumTypeSymbol enumeration)
			{
				var message = $"Value-pattern `catch ({type.Name}.{variantName})` requires `{type.Name}` to be an `enum`.";
				Report(clause.Span, message, DiagnosticIds.CatchValuePatternOnNonEnum);

				return type;
			}

			var variant = enumeration.FindVariant(variantName);
			if (variant is null)
			{
				var message = $"Enum '{type.Name}' does not contain variant '{variantName}'.";
				Report(clause.Span, message, DiagnosticIds.EnumDoesNotContainVariant);

				return type;
			}

			variantOrdinal = Array.IndexOf(enumeration.Variants.ToArray(), variant);
		}

		var unreachable = _bare || _coveredByType.Contains(type.Identity);
		var duplicate = false;

		if (variantOrdinal is int ordinal)
		{
			duplicate = !_variants.Add((type.Identity, ordinal));
		}
		else
		{
			duplicate = !_coveredByType.Add(type.Identity);
		}

		if (duplicate)
		{
			var message = "Duplicate `catch` block clause detected for this pattern.";
			Report(clause.Span, message, DiagnosticIds.DuplicateCatchClause);
		}

		if (unreachable)
		{
			var message = "This `catch` clause is unreachable: an earlier clause already covers it.";
			Report(clause.Span, message, DiagnosticIds.CatchUnreachableClause);
		}

		_covered.Add(type.Identity);
		_patterns.Add(new HirCatchPattern(Origin(clause), type.Identity, variantOrdinal, clause.BindingName));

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
		{
			return union.Fields.All(field => field.IsVoidVariant || IsWholeResourceOrCopyable(field.Type, context));
		}

		return IsWholeResourceOrCopyable(type, context);
	}

	/// <summary>
	/// Returns whether an error payload that needs destruction is a whole resource copyable as a
	/// complete value without partial field masking.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the type needs no destruction or is a whole user-destructor
	/// resource with only copyable fields; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsWholeResourceOrCopyable(TypeSymbol type, BindingContext context)
	{
		if (!OwnershipTypeFacts.NeedsDestruction(type, context))
			return true;

		if (type is not StructTypeSymbol resource)
			return false;

		if (!OwnershipTypeFacts.HasUserDestructor(resource, context))
			return false;

		return resource.Fields.All(field => !OwnershipTypeFacts.NeedsDestruction(field.Type, context));
	}

	/// <summary>
	/// Finalizes catch coverage and incomplete-binding diagnostics and publishes the try plan.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when no errors were introduced while binding the try statement;
	/// otherwise <see langword="false"/>.
	/// </returns>
	internal bool Complete()
	{
		if (!_bare)
		{
			foreach (var identity in _errorOrder)
			{
				if (!_covered.Contains(identity))
				{
					var alternative = _errors[identity];
					var message = $"Error type `{alternative.Type.Name}` emitted inside this `try` block has no matching `catch` clause.";
					Report(alternative.Span, message, DiagnosticIds.CatchUnhandledErrorType);
				}
			}
		}

		if (IsIncompleteTryDiagnosticDue())
		{
			var message = "The `try` statement has an incomplete selected Result binding.";
			Report(statement.Span, message, DiagnosticIds.CatchRequiresResult);
		}

		var failed = _incomplete || HasNewErrorsSinceStart();
		HirTryPlan? plan = null;

		if (!failed)
		{
			plan = new HirTryPlan(
				Origin(statement),
				[.. _steps],
				[.. _patterns],
				[.. _errorOrder],
				statement.FinallyBody is not null);
		}

		context.PublishTryPlan(statement, plan);

		return !failed;
	}

	/// <summary>
	/// Returns whether the incomplete Result-binding diagnostic should be reported for this try.
	/// </summary>
	private bool IsIncompleteTryDiagnosticDue()
	{
		if (!_incomplete)
			return false;

		if (!context.EnableBoundTryExecution)
			return false;

		return context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) == _errorsBefore;
	}

	/// <summary>
	/// Returns whether binding this try statement introduced at least one new error diagnostic.
	/// </summary>
	private bool HasNewErrorsSinceStart()
	{
		return context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > _errorsBefore;
	}

	/// <summary>
	/// Captures the already registered source defers of the try body in LIFO
	/// order. Targeted registrations belong to their enclosing activation and
	/// nested scopes own their own cleanup, so only direct untargeted defer
	/// statements participate in a checked failure edge.
	/// </summary>
	private ImmutableArray<HirOrigin> ErrorCleanupBefore(int statementOrdinal)
	{
		if (statementOrdinal <= 0 || statementOrdinal >= statement.Body.Statements.Count)
			return [];

		var cleanupOrigins = statement.Body.Statements
			.Take(statementOrdinal)
			.OfType<DeferStatementSyntax>()
			.Where(defer => defer.TargetLabel is null)
			.Reverse()
			.Select(defer => Origin(defer.Body));

		return [.. cleanupOrigins];
	}

	/// <summary>
	/// Creates the written origin for a syntax node within the try statement's file.
	/// </summary>
	private HirOrigin Origin(SyntaxNode node)
	{
		return context.WrittenOrigin(_file.FilePath, node.Span);
	}

	/// <summary>
	/// Reports a diagnostic against the try statement's file context.
	/// </summary>
	private void Report(TextSpan span, string message, string id)
	{
		context.Diagnostics.Report(_file, span, message, id);
	}
}
