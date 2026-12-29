using System.Globalization;
using System.Numerics;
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
	/// <summary>
	/// Binds a parameter's declared default in its declaration scope to a canonical
	/// typed value and reports any invalid or unsupported default on the active unit.
	/// </summary>
	/// <returns>
	/// The canonical bound default, or <see langword="null"/> when the parameter has
	/// no default or the declared default cannot be used.
	/// </returns>
	public static BoundDefaultArgument? Bind(ParameterSyntax parameter, TypeSymbol targetType, BindingContext context, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();

		if (parameter.DefaultValue is not { } expression)
			return null;

		var span = expression.Span;
		if (IsRestrictedParameter(parameter.Type, targetType, context))
		{
			Report(
				context,
				span,
				$"Parameter '{parameter.Name}' has a restricted kind and cannot declare a default value.",
				DiagnosticIds.DefaultParameterKindNotSupported);

			return null;
		}

		if (parameter.ImportedDefault is { } imported && !ValidateImportedDefault(imported, targetType, context, cancellation))
		{
			Report(
				context,
				span,
				$"Imported default for parameter '{parameter.Name}' does not match its declared type or target range.",
				DiagnosticIds.DefaultParameterConversionInvalid);

			return null;
		}

		if (expression is DefaultExpressionSyntax defaultExpression && targetType is not EnumTypeSymbol)
			return BindDefaultExpression(defaultExpression, targetType, parameter.Name, context, cancellation);

		var result = ConstantExpressionEvaluator.EvaluateDefaultArgument(expression, targetType, context, cancellation);
		cancellation.ThrowIfCancellationRequested();

		if (result is ConstantDependent)
		{
			Report(
				context,
				span,
				$"Default value for parameter '{parameter.Name}' requires a concrete generic type.",
				DiagnosticIds.DefaultParameterRequiresConcreteType);

			return null;
		}

		if (BindValue(result, targetType, context, cancellation) is { } bound)
		{
			if (parameter.ImportedDefault is { EnumBits: { } expectedBits })
			{
				if (!string.Equals(bound.EnumBits, expectedBits, StringComparison.OrdinalIgnoreCase))
				{
					Report(
						context,
						span,
						$"Imported enum default for parameter '{parameter.Name}' has a stale variant value.",
						DiagnosticIds.DefaultParameterConversionInvalid);

					return null;
				}
			}

			return bound;
		}

		if (targetType is EnumTypeSymbol)
		{
			Report(
				context,
				span,
				$"Default value for enum parameter '{parameter.Name}' must be a valid enum constant.",
				DiagnosticIds.DefaultParameterConversionInvalid);

			return null;
		}

		if (DependsOnGenericParameter(expression, context))
		{
			Report(
				context,
				span,
				$"Default value for parameter '{parameter.Name}' depends on a generic parameter and requires a concrete specialization.",
				DiagnosticIds.DefaultParameterRequiresConcreteType);

			return null;
		}

		Report(
			context,
			span,
			$"Default value for parameter '{parameter.Name}' must be a declaration-scope compile-time constant.",
			DiagnosticIds.DefaultParameterNotCompileTimeConstant);

		return null;
	}

	/// <summary>
	/// Recognizes an otherwise unsupported default expression that embeds a type
	/// parameter reference instead of the admitted declaration-scope constant form.
	/// </summary>
	private static bool DependsOnGenericParameter(ExpressionSyntax expression, BindingContext context)
	{
		var names = new HashSet<string>(StringComparer.Ordinal);

		if (context.ActiveGenericSubstitution is { } substitution)
		{
			var lexicalArguments = substitution.GetLexicalArguments();
			foreach (var name in lexicalArguments.Keys)
			{
				names.Add(name);
			}
		}

		foreach (var scope in context.GenericParameterScopes)
		{
			foreach (var name in scope.ParameterNames)
			{
				names.Add(name);
			}
		}

		if (names.Count == 0)
			return false;

		var pending = new Stack<SyntaxNode>();
		pending.Push(expression);

		while (pending.TryPop(out var node))
		{
			switch (node)
			{
				case DefaultExpressionSyntax defaultExpression when TypeNameMentions(defaultExpression.TypeName, names):
				case SizeofExpressionSyntax size when TypeNameMentions(size.TypeName, names):
				case AlignofExpressionSyntax alignment when TypeNameMentions(alignment.TypeName, names):
				case OffsetofExpressionSyntax offset when TypeNameMentions(offset.TypeName, names):
				case CallExpressionSyntax call when call.TypeArguments.Any(argument => TypeNameMentions(argument, names)):
					return true;
				case UnaryExpressionSyntax unary when TypeNameMentions(unary.Operator, names):
					return true;
			}

			var children = node.GetChildren();
			foreach (var child in children)
			{
				pending.Push(child);
			}
		}

		return false;
	}

	/// <summary>
	/// Checks type-name tokens without matching a generic parameter name inside a
	/// longer identifier.
	/// </summary>
	private static bool TypeNameMentions(string? typeName, HashSet<string> names)
	{
		if (string.IsNullOrEmpty(typeName))
			return false;

		var start = -1;

		for (var index = 0; index <= typeName.Length; index++)
		{
			var current = index < typeName.Length ? typeName[index] : '\0';
			var identifier = char.IsLetterOrDigit(current) || current == '_';
			if (identifier)
			{
				if (start < 0)
				{
					start = index;
				}

				continue;
			}

			if (start >= 0)
			{
				if (names.Contains(typeName[start..index]))
					return true;

				start = -1;
			}
		}

		return false;
	}

	/// <summary>
	/// Validates that default-bearing parameters form a trailing run in declaration order.
	/// </summary>
	/// <param name="parameters">Parameters in declaration order.</param>
	/// <param name="context">Binding context used to report diagnostics for the current unit.</param>
	public static void ValidateTrailingRun(IReadOnlyList<ParameterSyntax> parameters, BindingContext context)
	{
		var seenDefault = false;

		foreach (var parameter in parameters)
		{
			if (parameter.DefaultValue is null)
			{
				if (seenDefault)
				{
					Report(
						context,
						parameter.Span,
						$"Parameter '{parameter.Name}' follows a default-bearing parameter; defaults must form a trailing run.",
						DiagnosticIds.DefaultParametersMustBeTrailing);
				}

				continue;
			}

			seenDefault = true;
		}
	}

	/// <summary>
	/// Validates producer facts in the resolved declaration environment before
	/// the synthetic literal or cast can narrow an invalid native payload.
	/// Nominal types must resolve to the same declaration, not merely storage.
	/// </summary>
	private static bool ValidateImportedDefault(ImportedDefaultContract imported, TypeSymbol target, BindingContext context, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		var producerType = TypeSymbol.FromName(imported.TypeName) ?? context.ResolveType(imported.TypeName);
		if (producerType is null || !producerType.Equals(target))
			return false;

		if (imported.EnumIdentity is { } expectedIdentity)
		{
			if (target is not EnumTypeSymbol)
				return false;

			if (!target.Identity.TryGetExternalKey(out var actualIdentity))
				return false;

			if (actualIdentity != expectedIdentity)
				return false;
		}

		if (imported.NativeIntegerValue is not { } text)
			return true;

		if (!target.Equals(TypeSymbol.NInt) && !target.Equals(TypeSymbol.NUInt))
			return false;

		if (!BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integerValue))
			return false;

		var width = context.Target.GetIntegerBitWidth(target);

		return IntegerConstantOperations.Normalize(integerValue, width, TypeSymbol.IsSignedIntegerType(target)) == integerValue;
	}

	/// <summary>
	/// Reports whether a parameter kind cannot carry a default value, including
	/// reference-style parameters, pointers, and resource-move values.
	/// </summary>
	private static bool IsRestrictedParameter(string spelledType, TypeSymbol targetType, BindingContext context)
	{
		if (spelledType.StartsWith("ref ", StringComparison.Ordinal))
			return true;

		if (spelledType.StartsWith("refvar ", StringComparison.Ordinal))
			return true;

		if (targetType is PointerTypeSymbol or RawPointerTypeSymbol)
			return true;

		return new ClassificationAnalyzer(context).Classify(targetType) == CopyKind.ResourceMove;
	}

	/// <summary>
	/// Binds an explicit <c>default</c> expression after verifying its written type
	/// and destination defaultability.
	/// </summary>
	private static BoundDefaultArgument? BindDefaultExpression(
		DefaultExpressionSyntax expression,
		TypeSymbol targetType,
		string parameterName,
		BindingContext context,
		CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		if (expression.TypeName is { } writtenType)
		{
			var resolved = context.ResolveType(writtenType);
			if (resolved is null || !resolved.Equals(targetType))
			{
				Report(
					context,
					expression.Span,
					$"Default expression for parameter '{parameterName}' must have the declared type '{targetType.Name}'.",
					DiagnosticIds.DefaultParameterConversionInvalid);

				return null;
			}
		}

		var plan = context.Defaultability.GetDefaultPlan(
			targetType,
			GeneralFormationContext.Instance,
			SafetyTier.Safe,
			isImportedType: null,
			candidate => new ClassificationAnalyzer(context).Classify(candidate));

		cancellation.ThrowIfCancellationRequested();

		if (!plan.IsEligible)
		{
			Report(
				context,
				expression.Span,
				$"Type '{targetType.Name}' has no legal default value for parameter '{parameterName}'.",
				DiagnosticIds.DefaultParameterConversionInvalid);

			return null;
		}

		var display = expression.TypeName is null ? "default" : targetType.Name;

		return new BoundDefaultArgument(BoundDefaultArgumentKind.DefaultValue, targetType.Name, display);
	}

	/// <summary>
	/// Applies the destination conversion to an already evaluated value.
	/// No expression is reinterpreted for serialization or exactness proof.
	/// </summary>
	private static BoundDefaultArgument? BindValue(ConstantResult result, TypeSymbol target, BindingContext context, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		switch (result)
		{
			case EnumConstant variant when target.Identity.Equals(variant.Type):
				// Serialized default metadata carries producer package identities only. A
				// stable source token is not comparable with the import-time package key.
				var enumIdentity = variant.Type.DeclarationKey is not null
					&& variant.Type.TryGetExternalKey(out var identity) ? identity : null;

				return new BoundDefaultArgument(
					BoundDefaultArgumentKind.EnumValue,
					variant.TypeName,
					variant.Variant,
					variant.TypeName)
				{
					EnumIdentity = enumIdentity,
					EnumBits = unchecked((ulong)variant.Value).ToString("X16", CultureInfo.InvariantCulture),
				};

			case BooleanConstant boolean when target.Equals(TypeSymbol.Bool):
				return new BoundDefaultArgument(BoundDefaultArgumentKind.Boolean, target.Name, boolean.Value ? "true" : "false");

			case CharacterConstant character when target.Equals(TypeSymbol.Char):
				return new BoundDefaultArgument(
					BoundDefaultArgumentKind.Character,
					target.Name,
					character.Value.ToString(CultureInfo.InvariantCulture));

			case StringConstant text when target.Equals(TypeSymbol.String):
				return new BoundDefaultArgument(BoundDefaultArgumentKind.String, target.Name, text.Value);

			case FloatingConstant floating when TypeSymbol.IsFloatingPointType(target)
				&& NumericConversionSemantics.IsImplicitConversionAllowed(target, floating.Type):
				return BindFloating(FloatingConstant.FromDouble(floating.Value, target));

			case IntegerConstant integer when TypeSymbol.IsFloatingPointType(target):
				if (integer.Type.Equals(TypeSymbol.NInt) || integer.Type.Equals(TypeSymbol.NUInt))
					return null;

				if (!NumericConversionSemantics.IsExactlyRepresentable(integer.Value, target))
					return null;

				return BindFloating(FloatingConstant.FromInteger(integer.Value, target));

			case CharacterConstant character when target.Equals(TypeSymbol.NChar)
				&& character.Value is >= 0 and <= 255:
				return new BoundDefaultArgument(
					BoundDefaultArgumentKind.Integer,
					target.Name,
					character.Value.ToString(CultureInfo.InvariantCulture));

			case IntegerConstant integer when TypeSymbol.IsArithmeticIntegerType(target)
				&& NumericConversionSemantics.IsImplicitConversionAllowed(target, integer.Type):
				var normalizedValue = ConstantExpressionEvaluator.Normalize(integer.Value, target, context);

				return new BoundDefaultArgument(
					BoundDefaultArgumentKind.Integer,
					target.Name,
					normalizedValue.ToString(CultureInfo.InvariantCulture));

			default:
				return null;
		}
	}

	/// <summary>
	/// Keeps human-readable metadata while preserving the exact destination bits
	/// as the authoritative floating payload.
	/// </summary>
	private static BoundDefaultArgument BindFloating(FloatingConstant floating)
	{
		var format = floating.Type.Equals(TypeSymbol.Float) ? "X8" : "X16";

		return new BoundDefaultArgument(
			BoundDefaultArgumentKind.Floating,
			floating.Type.Name,
			floating.Value.ToString("R", CultureInfo.InvariantCulture))
		{
			FloatingBits = floating.Bits.ToString(format, CultureInfo.InvariantCulture),
		};
	}

	/// <summary>
	/// Reports a default-argument diagnostic on the active compilation unit when one
	/// is available.
	/// </summary>
	private static void Report(BindingContext context, TextSpan span, string message, string diagnosticId)
	{
		if (context.CurrentUnit is not null)
		{
			context.Diagnostics.Report(context.CurrentUnit.Context, span, message, diagnosticId);
		}
	}
}
