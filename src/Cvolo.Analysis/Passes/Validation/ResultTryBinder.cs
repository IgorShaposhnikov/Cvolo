using Cvolo.Analysis.HIR;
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
			_incomplete = true;
			return null;
		}

		if (actualType is not UnionTypeSymbol { IsDeclaredResult: true, IsUnsafe: false } result)
			return actualType;

		var fields = result.Fields;
		var ok = fields.FirstOrDefault(field => field.Name == "Ok");
		var err = fields.FirstOrDefault(field => field.Name == "Err");
		if (fields.Count != 2 || ok is null || err is null || err.IsVoidVariant)
		{
			_incomplete = true;
			return null;
		}

		HirSignature signature;
		var isDelegate = false;
		if (context.ResolvedCalls.TryGetValue(call, out var selected))
		{
			signature = new HirSignature(context.GetSelectedCallableIdentity(selected), selected.Name, selected.ReturnType.Identity,
				[.. selected.Parameters.Select(parameter => new HirParameter(parameter.Type.Identity, parameter.DefaultArgument))]);
		}
		else if (context.ResolvedDelegateCalls.TryGetValue(call, out var delegateType))
		{
			isDelegate = true;
			signature = new HirSignature(delegateType.Identity, delegateType.Name, delegateType.ReturnType.Identity,
				[.. delegateType.Parameters.Select(parameter => new HirParameter(parameter.Type.Identity, null))]);
		}
		else
		{
			_incomplete = true;
			return null;
		}

		var shape = new HirResultShape(result.Identity,
			new HirResultVariant(Array.IndexOf(fields.ToArray(), ok), ok.Type.Identity),
			new HirResultVariant(Array.IndexOf(fields.ToArray(), err), err.Type.Identity));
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

		_steps.Add(new HirResultStep(_statementOrdinal, Origin(call), signature, isDelegate, call.WrittenArgumentCount,
			[.. context.GetSelectedCallDefaults(call)], shape, disposition, (destination ?? (discard ? null : ok.Type))?.Identity));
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
		return type;
	}

	internal void Complete()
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

		var failed = _incomplete || context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > _errorsBefore;
		context.PublishTryPlan(statement, failed ? null : new HirTryPlan(Origin(statement), [.. _steps], [.. _patterns], [.. _errorOrder], statement.FinallyBody is not null));
	}

	private HirOrigin Origin(SyntaxNode node)
	{
		return new HirOrigin(_file.FilePath, node.Span);
	}

	private void Report(TextSpan span, string message, string id)
	{
		context.Diagnostics.Report(_file, span, message, id);
	}
}
