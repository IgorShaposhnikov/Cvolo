using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Binds an ordinary parameter default once, in its declaration scope, to a canonical typed value.
/// The resulting metadata is safe to copy into a caller because it never retains declaration-local
/// identifiers or a source AST from the declaration unit.
/// </summary>
internal static class DefaultArgumentBinder
{
	public static BoundDefaultArgument? Bind(ParameterSyntax parameter, TypeSymbol targetType, BindingContext context)
	{
		if (parameter.DefaultValue is not { } expression)
			return null;

		var span = expression.Span;
		if (IsRestrictedParameter(parameter.Type, targetType, context))
		{
			Report(context, span, $"Parameter '{parameter.Name}' has a restricted kind and cannot declare a default value.", DiagnosticIds.DefaultParameterKindNotSupported);
			return null;
		}

		if (TryBindEnumVariant(expression, targetType, context, out var enumDefault))
			return enumDefault;

		if (targetType is EnumTypeSymbol)
		{
			Report(context, span, $"Default value for enum parameter '{parameter.Name}' must be a valid enum constant.", DiagnosticIds.DefaultParameterConversionInvalid);
			return null;
		}

		if (expression is DefaultExpressionSyntax defaultExpression)
			return BindDefaultExpression(defaultExpression, targetType, parameter.Name, context);

		if (TryBindLiteral(expression, targetType, context, out var literalDefault))
			return literalDefault;

		if (TryEvaluateIntegerDefault(expression, targetType, context, out var integerDefault))
			return integerDefault;

		Report(context, span, $"Default value for parameter '{parameter.Name}' must be a declaration-scope compile-time constant.", DiagnosticIds.DefaultParameterNotCompileTimeConstant);
		return null;
	}

	public static void ValidateTrailingRun(IReadOnlyList<ParameterSyntax> parameters, BindingContext context)
	{
		var seenDefault = false;
		foreach (var parameter in parameters)
		{
			if (parameter.DefaultValue is null)
			{
				if (seenDefault)
				{
					Report(context, parameter.Span, $"Parameter '{parameter.Name}' follows a default-bearing parameter; defaults must form a trailing run.", DiagnosticIds.DefaultParametersMustBeTrailing);
				}

				continue;
			}

			seenDefault = true;
		}
	}

	private static bool IsRestrictedParameter(string spelledType, TypeSymbol targetType, BindingContext context)
	{
		if (spelledType.StartsWith("ref ", StringComparison.Ordinal) || spelledType.StartsWith("refvar ", StringComparison.Ordinal))
			return true;
		if (targetType is PointerTypeSymbol or RawPointerTypeSymbol)
			return true;
		return new ClassificationAnalyzer(context).Classify(targetType) == CopyKind.ResourceMove;
	}

	private static bool TryBindEnumVariant(
		ExpressionSyntax expression,
		TypeSymbol targetType,
		BindingContext context,
		out BoundDefaultArgument? bound)
	{
		bound = null;
		if (targetType is not EnumTypeSymbol enumType
			|| !TryGetDottedName(expression, out var dottedName))
		{
			return false;
		}

		var dot = dottedName.LastIndexOf('.');
		if (dot <= 0 || dot == dottedName.Length - 1)
			return false;

		var enumName = dottedName[..dot];
		var variantName = dottedName[(dot + 1)..];
		if (context.ResolveType(enumName) is not EnumTypeSymbol resolvedEnum
			|| !resolvedEnum.Equals(enumType)
			|| enumType.FindVariant(variantName) is null)
		{
			return false;
		}

		bound = new BoundDefaultArgument(
			BoundDefaultArgumentKind.EnumValue,
			enumType.Name,
			variantName,
			enumType.Name);
		return true;
	}

	private static BoundDefaultArgument? BindDefaultExpression(
		DefaultExpressionSyntax expression,
		TypeSymbol targetType,
		string parameterName,
		BindingContext context)
	{
		if (expression.TypeName is { } writtenType)
		{
			var resolved = context.ResolveType(writtenType);
			if (resolved is null || !resolved.Equals(targetType))
			{
				Report(context, expression.Span, $"Default expression for parameter '{parameterName}' must have the declared type '{targetType.Name}'.", DiagnosticIds.DefaultParameterConversionInvalid);
				return null;
			}
		}

		var plan = new DefaultabilityAnalyzer().GetDefaultPlan(
			targetType,
			GeneralFormationContext.Instance,
			SafetyTier.Safe,
			isImportedType: null,
			type => new ClassificationAnalyzer(context).Classify(type));
		if (!plan.IsEligible)
		{
			Report(context, expression.Span, $"Type '{targetType.Name}' has no legal default value for parameter '{parameterName}'.", DiagnosticIds.DefaultParameterConversionInvalid);
			return null;
		}

		return new BoundDefaultArgument(BoundDefaultArgumentKind.DefaultValue, targetType.Name, expression.TypeName ?? "default");
	}

	private static bool TryBindLiteral(
		ExpressionSyntax expression,
		TypeSymbol targetType,
		BindingContext context,
		out BoundDefaultArgument? bound)
	{
		bound = null;
		switch (expression)
		{
			case BooleanLiteralExpressionSyntax boolean when targetType.Equals(TypeSymbol.Bool):
				bound = new BoundDefaultArgument(BoundDefaultArgumentKind.Boolean, targetType.Name, boolean.Value ? "true" : "false");
				return true;

			case CharacterLiteralExpressionSyntax character when targetType.Equals(TypeSymbol.Char):
				bound = new BoundDefaultArgument(BoundDefaultArgumentKind.Character, targetType.Name, character.Value.ToString());
				return true;

			case StringLiteralExpressionSyntax text when targetType.Equals(TypeSymbol.String):
				bound = new BoundDefaultArgument(BoundDefaultArgumentKind.String, targetType.Name, text.Value);
				return true;

			case DoubleLiteralExpressionSyntax number when IsFloatingTarget(targetType, number, context):
				bound = new BoundDefaultArgument(
					BoundDefaultArgumentKind.Floating,
					targetType.Name,
					number.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
				return true;

			default:
				return false;
		}
	}

	private static bool IsFloatingTarget(TypeSymbol targetType, DoubleLiteralExpressionSyntax number, BindingContext context)
	{
		if (!TypeSymbol.IsFloatingPointType(targetType))
			return false;

		var source = number.IsFloat ? TypeSymbol.Float : TypeSymbol.Double;
		return NumericConversionSemantics.IsImplicitConversionAllowed(targetType, source, number, context);
	}

	private static bool TryEvaluateIntegerDefault(
		ExpressionSyntax expression,
		TypeSymbol targetType,
		BindingContext context,
		out BoundDefaultArgument? bound)
	{
		bound = null;
		if (!TypeSymbol.IsIntegerType(targetType) && !TypeSymbol.IsFloatingPointType(targetType))
			return false;
		if (!ConstantExpressionEvaluator.TryEvaluateInteger(expression, context, out var value))
			return false;

		var source = InferSourceType(expression);
		if (source is not null && !NumericConversionSemantics.IsImplicitConversionAllowed(targetType, source, expression, context))
			return false;

		bound = new BoundDefaultArgument(
			TypeSymbol.IsFloatingPointType(targetType) ? BoundDefaultArgumentKind.Floating : BoundDefaultArgumentKind.Integer,
			targetType.Name,
			value.ToString(System.Globalization.CultureInfo.InvariantCulture));
		return true;
	}

	private static TypeSymbol? InferSourceType(ExpressionSyntax expression)
		=> expression switch
		{
			IntegerLiteralExpressionSyntax literal => TypeSymbol.FromName(literal.LiteralType)
				?? (literal.Value > int.MaxValue ? TypeSymbol.ULong : TypeSymbol.Int),
			SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax => TypeSymbol.Int,
			UnaryExpressionSyntax or BinaryExpressionSyntax => TypeSymbol.Int,
			MemberAccessExpressionSyntax => TypeSymbol.Int,
			_ => null,
		};

	private static bool TryGetDottedName(ExpressionSyntax expression, out string name)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				name = identifier.Name;
				return true;
			case MemberAccessExpressionSyntax memberAccess when TryGetDottedName(memberAccess.Expression, out var inner):
				name = $"{inner}.{memberAccess.MemberName}";
				return true;
			default:
				name = string.Empty;
				return false;
		}
	}

	private static void Report(BindingContext context, TextSpan span, string message, string id)
	{
		if (context.CurrentUnit is not null)
			context.Diagnostics.Report(context.CurrentUnit.Context, span, message, id);
	}
}
