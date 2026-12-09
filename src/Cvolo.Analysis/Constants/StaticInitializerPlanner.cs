using System.Collections.Immutable;
using System.Numerics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Produces the static storage plan in the declaring lexical environment,
/// after ordinary binary operation binding is complete. Aggregate formation
/// and destination conversion are policy, not a second expression interpreter.
/// </summary>
internal sealed class StaticInitializerPlanner(BindingContext context)
{
	internal StaticInitializerPlan? Build(TypeSymbol target, ExpressionSyntax? expression)
	{
		if (expression is null or DefaultExpressionSyntax)
			return BuildDefault(target);

		if (expression is NullLiteralExpressionSyntax)
			return new StaticZeroInitializer();

		if (expression is StructInitializationExpressionSyntax initializer && target is StructTypeSymbol structure)
			return BuildAggregate(structure, initializer);

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true);
		if (result is BooleanConstant boolean && target.Equals(TypeSymbol.Bool))
			return new StaticInitializerPlan(new StaticIntegerInitializer(boolean.Value ? 1UL : 0UL));

		if (result is IntegerConstant integer)
		{
			if (TypeSymbol.IsIntegerType(target))
				return BuildInteger(target, integer.Value);

			if (TypeSymbol.IsFloatingPointType(target))
				return BuildFloating(FloatingConstant.FromInteger(integer.Value, target));
		}

		if (result is FloatingConstant floating && TypeSymbol.IsFloatingPointType(target))
			return BuildFloating(FloatingConstant.FromDouble(floating.Value, target));

		var reason = result switch
		{
			ConstantInvalid invalid => invalid.Reason,
			ConstantResourceLimit limit => limit.Reason,
			ConstantDependent dependent => dependent.Obligation,
			ConstantNotConstant notConstant => notConstant.Reason,
			ConstantUnsupported unsupported => unsupported.Reason,
			IntegerConstant or FloatingConstant or BooleanConstant or CharacterConstant or StringConstant or EnumConstant or null => "The selected value cannot form the destination storage."
		};

		context.Diagnostics.Report(context.CurrentUnit!.Context, expression.Span, reason, DiagnosticIds.GlobalInitializerNotConstant);
		return null;
	}

	/// <summary>
	/// Builds the initial storage recipe after the consumer's formation
	/// policy is validated. An implicit storage reservation is not a
	/// semantic default(T). Tagged options still require their empty tag.
	/// </summary>
	private StaticInitializerPlan BuildDefault(TypeSymbol type)
	{
		if (type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: false, NoneVariant: { } none } option)
			return new StaticTaggedInitializer(option.Identity, none.Name);

		if (type is ArrayTypeSymbol array)
		{
			var element = BuildDefault(array.ElementType);
			if (element is not StaticZeroInitializer)
				return new StaticArrayInitializer(array.Identity, element);
		}
		else if (type is StructTypeSymbol structure)
		{
			var fields = structure.StorageFields.ToImmutableDictionary(field => field.Name, field => BuildDefault(field.Type), StringComparer.Ordinal);
			if (fields.Values.Any(field => field is not StaticZeroInitializer))
				return new StaticAggregateInitializer(structure.Identity, fields);
		}

		return new StaticZeroInitializer();
	}

	/// <summary>
	/// Captures every physical input field, including omitted fields whose
	/// existing global formation policy supplies initial storage. No field lookup in
	/// the source initializer is needed by code generation.
	/// </summary>
	private StaticInitializerPlan? BuildAggregate(StructTypeSymbol structure, StructInitializationExpressionSyntax initializer)
	{
		var fields = ImmutableDictionary.CreateBuilder<string, StaticInitializerPlan>(StringComparer.Ordinal);
		foreach (var field in structure.StorageFields)
		{
			var member = initializer.Initializers.FirstOrDefault(candidate => candidate.MemberName == field.Name);
			if (Build(field.Type, member?.Expression) is not { } fieldPlan)
				return null;

			fields.Add(field.Name, fieldPlan);
		}

		return new StaticInitializerPlan(new StaticAggregateInitializer(structure.Identity, fields.ToImmutable()));
	}

	/// <summary>
	/// Applies the already admitted destination integer conversion.
	/// </summary>
	private StaticInitializerPlan BuildInteger(TypeSymbol target, BigInteger value)
	{
		var width = context.Target.GetIntegerBitWidth(target);
		var bits = IntegerConstantOperations.Normalize(value, width, false);
		return new StaticIntegerInitializer((ulong)bits);
	}

	/// <summary>
	/// Preserves the exact selected destination floating representation.
	/// </summary>
	private static StaticInitializerPlan BuildFloating(FloatingConstant value)
	{
		return new StaticFloatingInitializer(value.Bits, value.Type.Equals(TypeSymbol.Float));
	}
}
