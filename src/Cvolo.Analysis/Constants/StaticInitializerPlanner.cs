using System.Collections.Immutable;
using System.Numerics;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Authoritative typed formation planner for global storage. Scalar leaves
/// are evaluated once by the shared typed evaluator and converted to the
/// destination representation; aggregates, arrays, tagged options and function
/// relocations are formed here from those scalar leaves. Omitted or explicit
/// defaults consult the authoritative defaultability and imported-certificate
/// rules before a recipe is produced. No second AST arithmetic is performed,
/// and this planner forms finite static storage rather than a compile-time heap.
/// </summary>
internal sealed class StaticInitializerPlanner(BindingContext context, CancellationToken cancellation = default)
{
	/// <summary>
	/// Builds the static storage recipe for a global initializer, covering implicit
	/// defaults, explicit defaults, null, aggregate initializers, and scalar values.
	/// </summary>
	/// <returns>
	/// The storage recipe, or <see langword="null"/> after reporting an unsupported or
	/// invalid initializer.
	/// </returns>
	internal StaticInitializerPlan? Build(TypeSymbol target, ExpressionSyntax? expression)
	{
		cancellation.ThrowIfCancellationRequested();

		if (expression is null)
			return BuildImplicitStorageDefault(target, default);

		if (expression is DefaultExpressionSyntax defaultExpression)
			return BuildExplicitDefault(target, defaultExpression.Span, GeneralFormationContext.Instance);

		if (expression is NullLiteralExpressionSyntax)
			return BuildNullStorage(target, expression.Span);

		if (expression is StructInitializationExpressionSyntax initializer && target is StructTypeSymbol structure)
			return BuildAggregate(structure, initializer);

		if (target.Equals(TypeSymbol.String))
		{
			var message = "String global storage requires runtime slice formation and is not a static scalar recipe.";
			Report(expression.Span, message, DiagnosticIds.GlobalInitializerNotConstant);

			return null;
		}

		var result = ConstantExpressionEvaluator.Evaluate(
			expression,
			context,
			IntegerConstantPolicy.GlobalInitializer,
			cancellation,
			requirePublishedBinaryBindings: true);

		return BuildScalar(target, result, expression.Span);
	}

	/// <summary>
	/// Builds a scalar destination recipe from the shared typed result. Every
	/// supported scalar category has an explicit destination policy; unsupported
	/// or mismatched categories produce a diagnostic instead of a zero fallback.
	/// </summary>
	private StaticInitializerPlan? BuildScalar(
		TypeSymbol target,
		ConstantResult result,
		TextSpan span)
	{
		if (target.Equals(TypeSymbol.Bool))
		{
			if (result is BooleanConstant boolean)
				return new StaticIntegerInitializer(boolean.Value ? 1UL : 0UL);

			return ReportScalarFailure(result, span);
		}

		if (target.Equals(TypeSymbol.Char))
		{
			if (result is IntegerConstant characterInteger)
				return BuildInteger(target, characterInteger.Value);

			if (result is CharacterConstant character)
				return BuildInteger(target, new BigInteger(character.Value));

			return ReportScalarFailure(result, span);
		}

		if (target is EnumTypeSymbol enumeration)
		{
			if (result is EnumConstant enumConstant && enumConstant.Type.Equals(enumeration.Identity))
				return BuildInteger(enumeration.StorageType, new BigInteger(enumConstant.Value));

			if (result is IntegerConstant enumInteger)
				return BuildInteger(enumeration.StorageType, enumInteger.Value);

			return ReportScalarFailure(result, span);
		}

		if (TypeSymbol.IsNumericIntegerType(target) || TypeSymbol.IsIntegerType(target))
		{
			if (result is IntegerConstant integer)
				return BuildInteger(target, integer.Value);

			if (result is CharacterConstant character)
				return BuildInteger(target, new BigInteger(character.Value));

			return ReportScalarFailure(result, span);
		}

		if (TypeSymbol.IsFloatingPointType(target))
		{
			if (result is IntegerConstant integer)
				return BuildFloating(FloatingConstant.FromInteger(integer.Value, target));

			if (result is FloatingConstant floating)
				return BuildFloating(FloatingConstant.FromDouble(floating.Value, target));

			return ReportScalarFailure(result, span);
		}

		return ReportScalarFailure(result, span);
	}

	/// <summary>
	/// Resolves explicit semantic default formation through the authoritative
	/// defaultability and imported-certificate path before building its recipe.
	/// </summary>
	private StaticInitializerPlan? BuildExplicitDefault(TypeSymbol type, TextSpan span, IFormationContext formation)
	{
		if (!ValidateExplicitDefault(type, span, formation))
			return null;

		return BuildDefaultRecipe(type);
	}

	/// <summary>
	/// Validates explicit default formation through imported certificates and the
	/// authoritative defaultability plan.
	/// </summary>
	private bool ValidateExplicitDefault(
		TypeSymbol type,
		TextSpan span,
		IFormationContext formation)
	{
		if (ImportedDefaultCertificateResolver.TryResolve(
			context,
			type,
			out var eligible,
			out var certificateReason,
			out var fingerprintMatches))
		{
			if (!fingerprintMatches)
			{
				Report(
					span,
					$"Type '{type.Name}' has no verified defaultability proof for this build; the producer certificate does not match the imported type layout.",
					DiagnosticIds.ImportedDefaultProofUnavailable);

				return false;
			}

			if (!eligible)
			{
				Report(
					span,
					$"Type '{type.Name}' cannot be default-initialized: {certificateReason ?? "the producing package marked it ineligible"}",
					DiagnosticIds.DefaultNotAllowedForType);

				return false;
			}

			var localRoot = type;
			var certifiedPlan = context.Defaultability.GetDefaultPlan(
				type,
				formation,
				SafetyTier.Safe,
				candidate => !ReferenceEquals(candidate, localRoot) && ImportedDefaultCertificateResolver.IsImported(context, candidate));
			if (certifiedPlan.IsEligible)
				return true;

			return ReportDefaultFailure(type, certifiedPlan, span);
		}

		var plan = context.Defaultability.GetDefaultPlan(
			type,
			formation,
			SafetyTier.Safe,
			candidate => ImportedDefaultCertificateResolver.IsImported(context, candidate));

		return plan.IsEligible || ReportDefaultFailure(type, plan, span);
	}

	/// <summary>
	/// Reports a failed defaultability plan and selects the diagnostic for unavailable
	/// proof, raw-pointer storage, or disallowed default initialization.
	/// </summary>
	private bool ReportDefaultFailure(TypeSymbol type, DefaultPlan plan, TextSpan span)
	{
		var diagnosticId = DiagnosticIds.DefaultNotAllowedForType;
		if (plan.State == DefaultabilityState.Unverified)
		{
			diagnosticId = DiagnosticIds.ImportedDefaultProofUnavailable;
		}
		else if (type is RawPointerTypeSymbol)
		{
			diagnosticId = DiagnosticIds.RawPointerDefaultRequiresUnsafeOrEmbedded;
		}

		Report(span, $"Type '{type.Name}' cannot be default-initialized: {plan.Reason}", diagnosticId);

		return false;
	}

	/// <summary>
	/// Implicit global storage is not default(T): only active safe delegate
	/// storage is forbidden, while canonical Option still selects None.
	/// </summary>
	private StaticInitializerPlan? BuildImplicitStorageDefault(TypeSymbol type, TextSpan span)
	{
		if (context.Defaultability.GetImplicitGlobalStorageFailure(type) is { } reason)
		{
			Report(
				span,
				$"Type '{type.Name}' cannot be implicitly initialized in global storage: {reason}",
				DiagnosticIds.DefaultNotAllowedForType);

			return null;
		}

		return BuildDefaultRecipe(type);
	}

	/// <summary>
	/// Builds null storage for valid null-initializable destinations while rejecting
	/// active non-native delegate storage.
	/// </summary>
	private StaticInitializerPlan? BuildNullStorage(TypeSymbol target, TextSpan span)
	{
		if (target is DelegateTypeSymbol { IsNative: false })
		{
			Report(
				span,
				"Cannot initialize delegate storage with 'null'; delegates are non-null values.",
				DiagnosticIds.NullLiteralForDelegate);

			return null;
		}

		return new StaticZeroInitializer();
	}

	/// <summary>
	/// Builds the storage recipe after default or implicit-storage formation
	/// has been validated. Tagged options still require their empty tag.
	/// </summary>
	private StaticInitializerPlan BuildDefaultRecipe(TypeSymbol type)
	{
		if (type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: false, NoneVariant: { } none } option)
			return new StaticTaggedInitializer(option.Identity, none.Name);

		if (type is ArrayTypeSymbol array)
		{
			var element = BuildDefaultRecipe(array.ElementType);
			if (element is not StaticZeroInitializer)
				return new StaticArrayInitializer(array.Identity, element);
		}
		else if (type is StructTypeSymbol structure)
		{
			var fields = structure.StorageFields.ToImmutableDictionary(
				field => field.Name,
				field => BuildDefaultRecipe(field.Type),
				StringComparer.Ordinal);
			if (fields.Values.Any(field => field is not StaticZeroInitializer))
				return new StaticAggregateInitializer(structure.Identity, fields);
		}

		return new StaticZeroInitializer();
	}

	/// <summary>
	/// Captures every physical input field. Duplicate and unknown member names
	/// are rejected deterministically; omitted fields use validated implicit
	/// storage, and explicit field defaults use embedded defaultability. No
	/// single field lookup can silently drop an initializer or invent a zero.
	/// </summary>
	private StaticInitializerPlan? BuildAggregate(
		StructTypeSymbol structure,
		StructInitializationExpressionSyntax initializer)
	{
		cancellation.ThrowIfCancellationRequested();

		var storageFields = structure.StorageFields.ToArray();
		var members = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var rejected = false;

		foreach (var member in initializer.Initializers)
		{
			var memberSpan = member.Expression.Span;
			if (!seen.Add(member.MemberName))
			{
				Report(
					memberSpan,
					$"Duplicate initializer for field '{member.MemberName}'",
					DiagnosticIds.DuplicateInitializerForField);
				rejected = true;

				continue;
			}

			if (!storageFields.Any(field => field.Name == member.MemberName))
			{
				Report(
					memberSpan,
					$"Struct '{structure.Name}' does not contain field '{member.MemberName}'",
					DiagnosticIds.StructDoesNotContainField);
				rejected = true;

				continue;
			}

			members.Add(member.MemberName, member.Expression);
		}

		if (rejected)
			return null;

		var fields = ImmutableDictionary.CreateBuilder<string, StaticInitializerPlan>(StringComparer.Ordinal);

		foreach (var field in storageFields)
		{
			StaticInitializerPlan? fieldPlan;
			if (members.TryGetValue(field.Name, out var expression))
			{
				var fieldFormation = new EmbeddedFormationContext($"{structure.Name}.{field.Name}");
				if (expression is DefaultExpressionSyntax)
				{
					fieldPlan = BuildExplicitDefault(field.Type, expression.Span, fieldFormation);
				}
				else if (expression is NullLiteralExpressionSyntax)
				{
					fieldPlan = BuildNullStorage(field.Type, expression.Span);
				}
				else if (expression is StructInitializationExpressionSyntax nested && field.Type is StructTypeSymbol nestedStructure)
				{
					fieldPlan = BuildAggregate(nestedStructure, nested);
				}
				else
				{
					fieldPlan = BuildNestedValue(field.Type, expression);
				}
			}
			else
			{
				fieldPlan = BuildImplicitStorageDefault(field.Type, initializer.Span);
			}

			if (fieldPlan is not { } resolvedFieldPlan)
				return null;

			fields.Add(field.Name, resolvedFieldPlan);
		}

		return new StaticInitializerPlan(new StaticAggregateInitializer(structure.Identity, fields.ToImmutable()));
	}

	/// <summary>
	/// Evaluates and converts a nested field value after verifying that string
	/// storage is not requested for a static scalar recipe.
	/// </summary>
	private StaticInitializerPlan? BuildNestedValue(TypeSymbol target, ExpressionSyntax expression)
	{
		if (target.Equals(TypeSymbol.String))
		{
			Report(
				expression.Span,
				"String global storage requires runtime slice formation and is not a static scalar recipe.",
				DiagnosticIds.GlobalInitializerNotConstant);

			return null;
		}

		var result = ConstantExpressionEvaluator.Evaluate(
			expression,
			context,
			IntegerConstantPolicy.GlobalInitializer,
			cancellation,
			requirePublishedBinaryBindings: true);

		return BuildScalar(target, result, expression.Span);
	}

	/// <summary>
	/// Reports why a constant result cannot form the requested destination scalar and
	/// preserves an explicit diagnostic identifier when the evaluator supplied one.
	/// </summary>
	private StaticInitializerPlan? ReportScalarFailure(ConstantResult result, TextSpan span)
	{
		var reason = result switch
		{
			ConstantInvalid invalid => invalid.Reason,
			ConstantResourceLimit limit => limit.Reason,
			ConstantDependent dependent => dependent.Obligation,
			ConstantNotConstant notConstant => notConstant.Reason,
			ConstantUnsupported unsupported => unsupported.Reason,
			IntegerConstant or FloatingConstant or BooleanConstant or CharacterConstant or StringConstant or EnumConstant or null => "The selected value cannot form the destination storage.",
		};
		var diagnosticId = result is ConstantInvalid { DiagnosticId: not null } diagnostic
			? diagnostic.DiagnosticId!
			: DiagnosticIds.GlobalInitializerNotConstant;

		Report(span, reason, diagnosticId);

		return null;
	}

	/// <summary>
	/// Reports a planner diagnostic on the active compilation-unit context, falling back
	/// to the first available file context when the current unit is unavailable.
	/// </summary>
	private void Report(TextSpan span, string message, string diagnosticId)
	{
		CompilationContext? fileContext = null;
		if (context.CurrentUnit is { } unit && context.FileContexts.TryGetValue(unit, out var current))
		{
			fileContext = current;
		}
		else
		{
			fileContext = context.FileContexts.Values.FirstOrDefault();
		}

		if (fileContext is not null)
		{
			context.Diagnostics.Report(fileContext, span, message, diagnosticId);
		}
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
	private static StaticInitializerPlan BuildFloating(FloatingConstant floatingValue)
	{
		return new StaticFloatingInitializer(floatingValue.Bits, floatingValue.Type.Equals(TypeSymbol.Float));
	}
}
