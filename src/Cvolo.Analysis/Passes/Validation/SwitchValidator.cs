using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.VisibilityChecks;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Validates enum and union switch semantics during the single validation traversal.
/// </summary>
/// <remarks>
/// This validator owns target classification, case promotion, exhaustiveness, non-exhaustive enum
/// consumer rules, switch-depth tracking, and payload visibility checks. Case bodies are delegated
/// back to the shared statement traversal, so extracting this service does not introduce another
/// AST pass.
/// </remarks>
/// <param name="context">
/// Compilation-wide semantic state and diagnostics.
/// </param>
/// <param name="validation">
/// Mutable state shared by the single validation traversal.
/// </param>
/// <param name="validateExpression">
/// Validates the switch target through the shared expression validator.
/// </param>
/// <param name="getExpressionType">
/// Returns the semantic type of the switch target expression.
/// </param>
/// <param name="validateBlock">
/// Validates one case body through the shared statement traversal.
/// </param>
internal sealed class SwitchValidator(
	BindingContext context,
	ValidationContext validation,
	Action<ExpressionSyntax, SymbolTable> validateExpression,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> getExpressionType,
	Action<BlockStatementSyntax?, SymbolTable, FunctionDeclarationSyntax> validateBlock)
{
	/// <summary>
	/// Validates an enum or union switch, including promoted case bindings and exhaustiveness rules.
	/// </summary>
	/// <param name="statement">
	/// Switch statement being validated.
	/// </param>
	/// <param name="scope">
	/// Lexical scope visible at the switch site.
	/// </param>
	/// <param name="currentFunction">
	/// Function whose body owns the switch.
	/// </param>
	public void Validate(SwitchStatementSyntax statement, SymbolTable scope, FunctionDeclarationSyntax currentFunction)
	{
		context.FactsWriter.SwitchSubjects.Remove(statement);

		foreach (var arm in statement.Cases)
		{
			context.FactsWriter.SwitchCases.Remove(arm);
		}

		validateExpression(statement.Expression, scope);
		var expressionType = getExpressionType(statement.Expression, scope);
		if (expressionType is null)
			return;

		var sourceType = expressionType;

		if (expressionType is PointerTypeSymbol pointer)
		{
			expressionType = pointer.ReferencedType;
		}

		if (expressionType is EnumTypeSymbol enumType)
		{
			context.FactsWriter.SwitchSubjects[statement] = (enumType, sourceType);
			ValidateEnumSwitch(statement, enumType, scope, currentFunction);

			return;
		}

		if (expressionType is not UnionTypeSymbol unionType)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Switch statement target must be a union type.";
			context.Diagnostics.Report(
				currentFileContext,
				statement.Expression.Span,
				message,
				DiagnosticIds.SwitchStatementTargetMustBeAUnionType);

			return;
		}

		context.FactsWriter.SwitchSubjects[statement] = (unionType, sourceType);
		ValidateUnionSwitch(statement, unionType, scope, currentFunction);
	}

	/// <summary>
	/// Validates union cases, promoted payload bindings, payload visibility, and exhaustive coverage.
	/// </summary>
	private void ValidateUnionSwitch(SwitchStatementSyntax statement, UnionTypeSymbol unionType, SymbolTable scope, FunctionDeclarationSyntax currentFunction)
	{
		if (unionType.IsUnsafe)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Cannot switch on raw 'unsafe union' '{unionType.Name}'; it has no tag and cannot be pattern-matched over variants.";
			context.Diagnostics.Report(
				currentFileContext,
				statement.Expression.Span,
				message,
				DiagnosticIds.UnsafeUnionTaggedOperation);
			validateExpression(statement.Expression, scope);

			return;
		}

		var matchedVariants = new HashSet<string>();
		var hasDefault = false;

		validation.SwitchDepth++;

		try
		{
			foreach (var @case in statement.Cases)
			{
				if (@case.IsDefault || @case.VariantName == "_")
				{
					hasDefault = true;
					context.FactsWriter.SwitchCases[@case] = (unionType.Identity, null, null);
					validateBlock(new BlockStatementSyntax(@case.Span, @case.Body), new SymbolTable(scope), currentFunction);

					continue;
				}

				matchedVariants.Add(@case.VariantName);
				var variant = unionType.FindField(@case.VariantName);
				if (variant is null)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Union '{unionType.Name}' does not contain variant '{@case.VariantName}'";
					context.Diagnostics.Report(
						currentFileContext,
						@case.Span,
						message,
						DiagnosticIds.UnionDoesNotContainVariant);

					continue;
				}

				if (!context.LegacyVisibility && @case.VariableName is not null)
				{
					if (!VisibilityChecker.IsAccessible(variant.Visibility, context.CurrentUnit, GetDeclaringUnit(unionType)))
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						var message = $"Pattern matching binding failed for type '{unionType.Name}'. Payload variant field '{variant.Name}' is obscured by visibility constraints.";
						context.Diagnostics.Report(
							currentFileContext,
							@case.Span,
							message,
							DiagnosticIds.HiddenPayloadMatch);
					}
				}

				var caseScope = new SymbolTable(scope);
				TypeSymbol? bindingType = null;

				if (@case.VariableName is not null)
				{
					if (variant.IsVoidVariant)
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						var message = $"Void variant '{@case.VariantName}' cannot carry a promoted variable.";
						context.Diagnostics.Report(
							currentFileContext,
							@case.Span,
							message,
							DiagnosticIds.VoidVariantCannotCarryAPromotedVariable);

						continue;
					}

					TypeSymbol promotedType;

					if (unionType.IsNpoEligible)
					{
						if (variant.Type is not PointerTypeSymbol)
						{
							promotedType = variant.Type;
						}
						else if (getExpressionType(statement.Expression, scope) is not PointerTypeSymbol)
						{
							var currentFileContext = context.FileContexts[context.CurrentUnit!];
							var message = $"Cannot pattern-match '{@case.VariantName} {@case.VariableName}' by value on a nullable reference option; switch on 'ref'/'refvar' to extract the reference safely.";
							context.Diagnostics.Report(
								currentFileContext,
								@case.Span,
								message,
								DiagnosticIds.CannotPatternMatchByValueOnANullableReferenceOptionSwitchOnR);

							continue;
						}
						else
						{
							promotedType = variant.Type;
						}
					}
					else if (getExpressionType(statement.Expression, scope) is PointerTypeSymbol targetPointer)
					{
						promotedType = context.GetReferenceType(variant.Type, targetPointer.IsMutable);
					}
					else
					{
						promotedType = variant.Type;
					}

					caseScope.Declare(new VariableSymbol(@case.VariableName, promotedType, isMutable: false) { IsInitialized = true });
					bindingType = promotedType;
				}

				context.FactsWriter.SwitchCases[@case] = (unionType.Identity, Array.IndexOf(unionType.Fields.ToArray(), variant), bindingType);
				validateBlock(new BlockStatementSyntax(@case.Span, @case.Body), caseScope, currentFunction);
			}
		}
		finally
		{
			validation.SwitchDepth--;
		}

		if (!hasDefault)
		{
			foreach (var variant in unionType.Fields)
			{
				if (!matchedVariants.Contains(variant.Name))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Switch statement is not exhaustive. Missing case for variant '{variant.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						statement.Span,
						message,
						DiagnosticIds.SwitchStatementIsNotExhaustiveMissingCaseForVariant);
				}
			}
		}
	}

	/// <summary>
	/// Validates enum cases, flags/non-exhaustive coverage rules, and terminal default behavior.
	/// </summary>
	private void ValidateEnumSwitch(SwitchStatementSyntax statement, EnumTypeSymbol enumType, SymbolTable scope, FunctionDeclarationSyntax currentFunction)
	{
		var matchedVariants = new HashSet<string>();
		var hasDefault = false;

		validation.SwitchDepth++;

		try
		{
			foreach (var @case in statement.Cases)
			{
				if (@case.IsDefault || @case.VariantName == "_")
				{
					hasDefault = true;
					context.FactsWriter.SwitchCases[@case] = (enumType.Identity, null, null);
					validateBlock(new BlockStatementSyntax(@case.Span, @case.Body), new SymbolTable(scope), currentFunction);

					continue;
				}

				if (@case.VariableName is not null)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = "Enum variants cannot carry a promoted variable.";
					context.Diagnostics.Report(
						currentFileContext,
						@case.Span,
						message,
						DiagnosticIds.EnumVariantsCannotCarryAPromotedVariable);

					continue;
				}

				matchedVariants.Add(@case.VariantName);
				var variant = enumType.FindVariant(@case.VariantName);
				if (variant is null)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Enum '{enumType.Name}' does not contain variant '{@case.VariantName}'";
					context.Diagnostics.Report(
						currentFileContext,
						@case.Span,
						message,
						DiagnosticIds.EnumDoesNotContainVariant);

					continue;
				}

				context.FactsWriter.SwitchCases[@case] = (enumType.Identity, Array.IndexOf(enumType.Variants.ToArray(), variant), null);
				validateBlock(new BlockStatementSyntax(@case.Span, @case.Body), new SymbolTable(scope), currentFunction);
			}
		}
		finally
		{
			validation.SwitchDepth--;
		}

		var isExternalConsumer = IsExternalNonExhaustiveConsumer(enumType);
		if (!hasDefault && !enumType.IsFlags && !isExternalConsumer)
		{
			foreach (var variant in enumType.Variants)
			{
				if (!matchedVariants.Contains(variant.Name))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Switch statement is not exhaustive. Missing case for variant '{variant.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						statement.Span,
						message,
						DiagnosticIds.SwitchStatementIsNotExhaustiveMissingCaseForVariant);
				}
			}
		}

		if (isExternalConsumer && !hasDefault)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"[NonExhaustive] enum '{enumType.Name}' is consumed from another unit and requires an explicit 'default' or 'case _' branch.";
			context.Diagnostics.Report(
				currentFileContext,
				statement.Span,
				message,
				DiagnosticIds.NonExhaustiveEnumIsConsumedFromAnotherUnitAndRequiresAnExpli);
		}

		if (IsTerminalNonExhaustiveSwitch(enumType, currentFunction, statement, hasDefault))
		{
			var defaultCase = statement.Cases.First(@case => @case.IsDefault || @case.VariantName == "_");
			if (!EndsWithDivergingStatement(defaultCase.Body))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"The 'default' branch of a switch over [NonExhaustive] enum '{enumType.Name}' must terminate with a 'return' but ends in non-terminating statement(s).";
				context.Diagnostics.Report(
					currentFileContext,
					defaultCase.Span,
					message,
					DiagnosticIds.TheDefaultBranchOfASwitchOverNonExhaustiveEnumMustTerminateW);
			}
		}
	}

	/// <summary>
	/// Returns whether a non-exhaustive enum is declared outside the current compilation unit
	/// and therefore requires an explicit default branch.
	/// </summary>
	private bool IsExternalNonExhaustiveConsumer(EnumTypeSymbol enumType)
	{
		if (!enumType.IsNonExhaustive)
			return false;

		if (!context.SymbolUnits.TryGetValue(enumType.Name, out var declaringUnit))
			return false;

		return !ReferenceEquals(declaringUnit, context.CurrentUnit);
	}

	/// <summary>
	/// Returns whether the switch is a terminal non-void enum switch that is subject to the
	/// non-exhaustive default-branch termination rule.
	/// </summary>
	private static bool IsTerminalNonExhaustiveSwitch(
		EnumTypeSymbol enumType,
		FunctionDeclarationSyntax currentFunction,
		SwitchStatementSyntax statement,
		bool hasDefault)
	{
		if (!enumType.IsNonExhaustive)
			return false;

		if (currentFunction.ReturnType == "void")
			return false;

		if (!hasDefault)
			return false;

		if (currentFunction.Body is not BlockStatementSyntax functionBody)
			return false;

		if (functionBody.Statements.Count == 0)
			return false;

		return ReferenceEquals(functionBody.Statements[^1], statement);
	}

	/// <summary>
	/// Returns whether a case body ends in a return or one of the existing diverging calls accepted
	/// by non-void non-exhaustive enum validation.
	/// </summary>
	private static bool EndsWithDivergingStatement(IReadOnlyList<SyntaxNode> body)
	{
		if (body.Count == 0)
			return false;

		return body[^1] switch
		{
			ReturnStatementSyntax => true,
			ExpressionStatementSyntax { Expression: CallExpressionSyntax call } when call.FunctionName == "exit" || call.FunctionName == "panic" => true,
			_ => false
		};
	}

	/// <summary>
	/// Resolves the compilation unit that declared a semantic type, falling back from a concrete
	/// generic instantiation name to its template name when necessary.
	/// </summary>
	private CompilationUnitSyntax? GetDeclaringUnit(TypeSymbol type)
	{
		foreach (var name in ExpandTemplateNames(type))
		{
			if (context.SymbolUnits.TryGetValue(name, out var unit))
				return unit;
		}

		return null;
	}

	/// <summary>
	/// Enumerates the concrete semantic type name and, for generic instances, the unspecialized
	/// template name used by declaration-unit lookup.
	/// </summary>
	private static IEnumerable<string> ExpandTemplateNames(TypeSymbol type)
	{
		yield return type.Name;
		var name = type.Name;
		var openBracket = name.IndexOf('<');
		if (openBracket > 0)
		{
			yield return name[..openBracket];
		}
	}
}
