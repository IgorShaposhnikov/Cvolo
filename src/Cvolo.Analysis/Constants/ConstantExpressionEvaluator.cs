using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using System.Numerics;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Static consumer policies preserve the previously admitted default and
/// conversion subsets while allowing runtime edge proofs over bound operations.
/// </summary>
internal enum IntegerConstantPolicy
{
	DefaultArgument,
	NumericProbe,
	EdgeOperand,
	CheckedExtent,
	EnumInitializer,
	GlobalInitializer
}

/// <summary>
/// Canonical static scalar evaluator. Ordinary numeric operations use selected
/// bindings; the checked extent policy preserves the established size language.
/// All consumers share primitive arithmetic and receive explicit result cases.
/// </summary>
internal static class ConstantExpressionEvaluator
{
	/// <summary>
	/// Projects the checked extent policy to the legacy array resolver.
	/// </summary>
	public static bool TryEvaluateInteger(ExpressionSyntax expression, BindingContext context, out long value)
	{
		if (Evaluate(expression, context, IntegerConstantPolicy.CheckedExtent) is IntegerConstant integer)
		{
			value = (long)integer.Value;
			return true;
		}

		value = 0;
		return false;
	}

	/// <summary>
	/// Compatibility projection for integer-only consumers. The result model
	/// remains authoritative, including failure and resource-limit outcomes.
	/// </summary>
	public static bool TryEvaluateTypedInteger(ExpressionSyntax expression, BindingContext? context, out BigInteger value, out TypeSymbol type, IntegerConstantPolicy policy = IntegerConstantPolicy.DefaultArgument)
	{
		if (Evaluate(expression, context, policy) is IntegerConstant integer)
		{
			value = integer.Value;
			type = integer.Type;
			return true;
		}

		value = BigInteger.Zero;
		type = TypeSymbol.Int;
		return false;
	}

	/// <summary>
	/// Compatibility projection for floating-only consumers.
	/// </summary>
	internal static bool TryEvaluateFloating(ExpressionSyntax expression, BindingContext? context, out FloatingConstant value)
	{
		if (Evaluate(expression, context, IntegerConstantPolicy.NumericProbe) is FloatingConstant floating)
		{
			value = floating;
			return true;
		}

		value = default;
		return false;
	}

	/// <summary>
	/// Evaluates the existing static expression subset in one traversal, using
	/// the ordinary selected operation except for the checked extent policy.
	/// A request owns its budget; no evaluation state survives the request.
	/// </summary>
	internal static ConstantResult Evaluate(ExpressionSyntax expression, BindingContext? context, IntegerConstantPolicy policy, CancellationToken cancellation = default, bool requirePublishedBinaryBindings = false)
	{
		try
		{
			return EvaluateCore(expression, context, policy, new EvaluationBudget(cancellation, requirePublishedBinaryBindings: requirePublishedBinaryBindings), 0);
		}
		catch (QueryBudgetExceededException exception)
		{
			return new ConstantResourceLimit(exception.Message);
		}
		catch (QueryCycleException exception)
		{
			return new ConstantInvalid($"Cyclic constant dependency: {exception.Message}");
		}
	}

	/// <summary>
	/// Evaluates the admitted ordinary parameter default forms. Scalar literal
	/// categories share the typed result model; arbitrary floating arithmetic
	/// and string concatenation are not added to the existing default grammar.
	/// </summary>
	internal static ConstantResult EvaluateDefaultArgument(ExpressionSyntax expression, TypeSymbol target, BindingContext context)
	{
		if (target is EnumTypeSymbol enumeration)
		{
			if (TryGetDottedName(expression, out var dottedName))
			{
				var dot = dottedName.LastIndexOf('.');
				if (dot > 0 && context.ResolveType(dottedName[..dot]) is EnumTypeSymbol resolved
					&& resolved.Equals(enumeration) && enumeration.FindVariant(dottedName[(dot + 1)..]) is { } variant)
				{
					return new EnumConstant(enumeration.Identity, enumeration.Name, variant.Name, variant.Value);
				}
			}

			return new ConstantInvalid("Default must denote a variant of the declared enum.", DiagnosticIds.DefaultParameterConversionInvalid);
		}

		return expression switch
		{
			BooleanLiteralExpressionSyntax boolean => new BooleanConstant(boolean.Value),
			CharacterLiteralExpressionSyntax character => new CharacterConstant(character.Value),
			StringLiteralExpressionSyntax text => new StringConstant(text.Value),
			DoubleLiteralExpressionSyntax => Evaluate(expression, context, IntegerConstantPolicy.NumericProbe),
			_ => Evaluate(expression, context, IntegerConstantPolicy.DefaultArgument)
		};
	}

	/// <summary>
	/// Evaluates only the established enum declaration grammar. Earlier
	/// variants are supplied by the declaring enum, not lexical name lookup.
	/// Every discriminant is checked in the selected enum storage domain.
	/// </summary>
	internal static ConstantResult EvaluateEnumInitializer(ExpressionSyntax expression, TypeSymbol storage, Func<string, BigInteger?> variantLookup)
	{
		return EvaluateCore(expression, null, IntegerConstantPolicy.EnumInitializer, new EvaluationBudget(default, variantLookup, storage), 0);
	}

	/// <summary>
	/// Selects and evaluates a single syntax node after charging its request.
	/// Non-value results propagate unchanged through enclosing operations.
	/// </summary>
	private static ConstantResult EvaluateCore(ExpressionSyntax expression, BindingContext? context, IntegerConstantPolicy policy, EvaluationBudget budget, int depth)
	{
		if (!budget.TryEnter(depth))
			return new ConstantResourceLimit("Constant expression evaluation limit exceeded.");

		var extent = policy == IntegerConstantPolicy.CheckedExtent;
		var enumInitializer = policy == IntegerConstantPolicy.EnumInitializer;
		switch (expression)
		{
			case IntegerLiteralExpressionSyntax literal:
				if (extent)
					return IntegerConstantOperations.FormExtent(literal.Value);

				if (enumInitializer)
					return IntegerConstantOperations.FormEnumInteger(literal.Value, budget.EnumStorage!);

				var type = literal.LiteralType switch
				{
					"nint" => TypeSymbol.NInt,
					"nuint" => TypeSymbol.NUInt,
					_ => TypeSymbol.IntegerLiteralType(literal.Value, literal.LiteralType)
				};

				return FormInteger(literal.Value, type, context);

			case DoubleLiteralExpressionSyntax literal:
				if (policy is IntegerConstantPolicy.DefaultArgument or IntegerConstantPolicy.CheckedExtent or IntegerConstantPolicy.EnumInitializer)
					return new ConstantUnsupported("Floating operands are not admitted by this integer policy.");

				return FloatingConstant.FromDouble(literal.Value, literal.IsFloat ? TypeSymbol.Float : TypeSymbol.Double);

			case BooleanLiteralExpressionSyntax boolean when policy == IntegerConstantPolicy.GlobalInitializer:
				return new BooleanConstant(boolean.Value);

			case CharacterLiteralExpressionSyntax character when policy == IntegerConstantPolicy.GlobalInitializer:
				return FormInteger(character.Value, TypeSymbol.Char, context);

			case SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax:
				if (context is null)
					return new ConstantUnsupported("Layout evaluation requires a binding context.");

				var layout = EvaluateLayout(expression, context, budget.Cancellation);
				if (extent && layout is IntegerConstant size)
					return IntegerConstantOperations.FormExtent(size.Value);

				return layout;

			case MemberAccessExpressionSyntax member:
				if (policy is not (IntegerConstantPolicy.NumericProbe or IntegerConstantPolicy.GlobalInitializer or IntegerConstantPolicy.EnumInitializer) && context is not null)
					return EvaluateEnumMetadata(member, context, policy, budget.Cancellation);

				return new ConstantNotConstant("Member is not admitted static enum metadata.");

			case UnaryExpressionSyntax unary:
				if (enumInitializer && unary.Operator != "-")
					return new ConstantUnsupported("Only unary minus is admitted in enum initializers.");

				// Check a negative literal as a mathematical value before forming
				// its storage, including the signed minimum's unsigned magnitude.
				if (enumInitializer && unary is { Operator: "-", Operand: IntegerLiteralExpressionSyntax enumMagnitude })
					return IntegerConstantOperations.FormEnumInteger(-new BigInteger(enumMagnitude.Value), budget.EnumStorage!);

				// The signed minimum has a magnitude beyond long.MaxValue.
				if (extent && unary is { Operator: "-", Operand: IntegerLiteralExpressionSyntax magnitude })
					return IntegerConstantOperations.FormExtent(-new BigInteger(magnitude.Value));

				var operand = EvaluateCore(unary.Operand, context, policy, budget, depth + 1);
				if (enumInitializer && operand is IntegerConstant enumOperand)
					return IntegerConstantOperations.FormEnumInteger(-enumOperand.Value, budget.EnumStorage!);

				return EvaluateUnary(unary, operand, context, policy);

			case BinaryExpressionSyntax binary:
				if (!AdmitsBinary(binary.Operator, policy))
					return new ConstantUnsupported("Binary operation is not admitted by this constant policy.");

				var left = EvaluateCore(binary.Left, context, policy, budget, depth + 1);
				if (left is not (IntegerConstant or FloatingConstant or BooleanConstant))
					return left;

				var right = EvaluateCore(binary.Right, context, policy, budget, depth + 1);
				if (right is not (IntegerConstant or FloatingConstant or BooleanConstant))
					return right;

				return EvaluateBinary(binary, left, right, context, policy, budget.RequirePublishedBinaryBindings);

			case IdentifierExpressionSyntax identifier:
				if (enumInitializer && budget.VariantLookup?.Invoke(identifier.Name) is { } variant)
					return IntegerConstantOperations.FormEnumInteger(variant, budget.EnumStorage!);

				return new ConstantNotConstant("Identifier is not a permitted static value.");

			default:
				return new ConstantUnsupported("Expression is outside the supported constant subset.");
		}
	}

	/// <summary>
	/// Preserves the admitted operator sets of the existing consumers.
	/// </summary>
	private static bool AdmitsBinary(string op, IntegerConstantPolicy policy)
	{
		if (policy == IntegerConstantPolicy.EnumInitializer)
			return op is "|" or "&" or "^";

		return op is "+" or "-" or "*" or "/" or "%"
			|| (policy == IntegerConstantPolicy.EdgeOperand && op is ("&" or "|" or "^" or "<<" or ">>" or ">>>"))
			|| (policy == IntegerConstantPolicy.GlobalInitializer && op is ("==" or "!=" or "<" or "<=" or ">" or ">="));
	}

	/// <summary>
	/// Applies unary arithmetic and explicit conversions to a selected value.
	/// Required integer defaults retain their existing integer-only policy.
	/// </summary>
	private static ConstantResult EvaluateUnary(UnaryExpressionSyntax unary, ConstantResult operand, BindingContext? context, IntegerConstantPolicy policy)
	{
		if (operand is BooleanConstant)
			return new ConstantUnsupported("Unary numeric operations do not consume a boolean.");

		if (operand is not (IntegerConstant or FloatingConstant))
			return operand;

		var type = GetNumericType(operand);
		if (policy != IntegerConstantPolicy.CheckedExtent && context?.FindOperatorOverload(unary.Operator, type) is not null)
			return new ConstantUnsupported("User-defined operators are not static primitive operations.");

		if (NumericConversionSemantics.TryParseCastOperator(unary.Operator, out var castName))
		{
			if (policy == IntegerConstantPolicy.CheckedExtent || context?.ResolveType(castName) is not { } target)
				return new ConstantUnsupported("Explicit cast is not admitted by this constant policy.");

			if (TypeSymbol.IsNumericIntegerType(target) || (policy == IntegerConstantPolicy.GlobalInitializer && target.Equals(TypeSymbol.Char)))
			{
				if (operand is IntegerConstant integer)
					return FormInteger(integer.Value, target, context);

				if (operand is FloatingConstant floating)
					return ConvertFloatingToInteger(floating, target, context);
			}

			if (TypeSymbol.IsFloatingPointType(target) && policy != IntegerConstantPolicy.DefaultArgument)
				return ConvertToFloating(operand, target);

			return new ConstantUnsupported("Explicit cast is outside the admitted scalar conversions.");
		}

		if (operand is FloatingConstant number)
		{
			return unary.Operator switch
			{
				"+" => number,
				"-" => FloatingConstant.FromDouble(-number.Value, number.Type),
				_ => new ConstantUnsupported("Unary operation is not floating arithmetic.")
			};
		}

		if (operand is IntegerConstant value && (unary.Operator is "+" or "-"
			|| (unary.Operator == "~" && policy != IntegerConstantPolicy.NumericProbe)))
		{
			var result = unary.Operator switch
			{
				"-" => -value.Value,
				"~" => ~value.Value,
				_ => value.Value
			};

			if (policy == IntegerConstantPolicy.CheckedExtent)
				return IntegerConstantOperations.FormExtent(result);

			return FormInteger(result, value.Type, context);
		}

		return new ConstantUnsupported("Unary operation is not admitted by this constant policy.");
	}

	/// <summary>
	/// Selects the ordinary operation once and delegates its primitive
	/// arithmetic to the common kernel. Extent arithmetic has a separate
	/// checked policy, not separate mathematical operators.
	/// </summary>
	private static ConstantResult EvaluateBinary(BinaryExpressionSyntax binary, ConstantResult left, ConstantResult right, BindingContext? context, IntegerConstantPolicy policy, bool requirePublishedBinaryBindings)
	{
		if (policy == IntegerConstantPolicy.CheckedExtent)
		{
			if (left is IntegerConstant extentLeft && right is IntegerConstant extentRight)
				return IntegerConstantOperations.EvaluateCheckedExtent(binary.Operator, (long)extentLeft.Value, (long)extentRight.Value);

			return new ConstantUnsupported("Extent arithmetic requires integer operands.");
		}

		var binding = BindNumericOperation(binary, context, GetNumericType(left), GetNumericType(right), requirePublishedBinaryBindings);
		if (binding is not { IsSuccess: true, IsUserDefined: false, OperationType: { } type })
			return new ConstantUnsupported("No admitted builtin numeric operation was selected.");

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.BooleanComparison
			&& left is BooleanConstant leftBoolean && right is BooleanConstant rightBoolean)
		{
			return new BooleanConstant(binary.Operator == "==" ? leftBoolean.Value == rightBoolean.Value : leftBoolean.Value != rightBoolean.Value);
		}

		if (left is BooleanConstant || right is BooleanConstant)
			return new ConstantUnsupported("Selected operation does not consume boolean operands.");

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.FloatingComparison)
			return FloatingConstant.EvaluateComparison(binding, ConvertToFloating(left, type), ConvertToFloating(right, type));

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.IntegerComparison
			&& left is IntegerConstant comparisonLeft && right is IntegerConstant comparisonRight)
		{
			return IntegerConstantOperations.EvaluateComparison(binding, comparisonLeft.Value, comparisonRight.Value, context?.Target);
		}

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.FloatingArithmetic)
		{
			if (policy == IntegerConstantPolicy.DefaultArgument)
				return new ConstantUnsupported("Floating arithmetic is not admitted by the integer default policy.");

			return FloatingConstant.EvaluateArithmetic(binding, ConvertToFloating(left, type), ConvertToFloating(right, type));
		}

		if (left is IntegerConstant integerLeft && right is IntegerConstant integerRight)
			return IntegerConstantOperations.EvaluateArithmetic(binding, integerLeft.Value, integerRight.Value, context?.Target);

		return new ConstantUnsupported("Selected operation cannot consume these scalar operands.");
	}

	/// <summary>
	/// Retrieves the semantic type of an already proven numeric value.
	/// </summary>
	private static TypeSymbol GetNumericType(ConstantResult result)
	{
		return result switch
		{
			IntegerConstant integer => integer.Type,
			FloatingConstant floating => floating.Type,
			BooleanConstant => TypeSymbol.Bool,
			CharacterConstant or StringConstant or EnumConstant or ConstantDependent or ConstantNotConstant or ConstantInvalid or ConstantUnsupported or ConstantResourceLimit or null
				=> throw new InvalidOperationException("Expected a concrete numeric constant.")
		};
	}

	/// <summary>
	/// Applies the selected floating conversion without intermediate rounding.
	/// </summary>
	private static FloatingConstant ConvertToFloating(ConstantResult result, TypeSymbol target)
	{
		return result switch
		{
			IntegerConstant integer => FloatingConstant.FromInteger(integer.Value, target),
			FloatingConstant floating => FloatingConstant.FromDouble(floating.Value, target),
			BooleanConstant or CharacterConstant or StringConstant or EnumConstant or ConstantDependent or ConstantNotConstant or ConstantInvalid or ConstantUnsupported or ConstantResourceLimit or null
				=> throw new InvalidOperationException("Expected a concrete numeric constant.")
		};
	}

	/// <summary>
	/// Truncates a finite floating value toward zero and checks the exact integer
	/// range, including the target width of native integers. No host saturation.
	/// </summary>
	private static ConstantResult ConvertFloatingToInteger(FloatingConstant source, TypeSymbol target, BindingContext? context)
	{
		var width = IntegerConstantOperations.GetWidth(target, context?.Target);
		if (width == 0)
			return new ConstantDependent("Integer conversion requires the target width.", target.Identity);

		if (!double.IsFinite(source.Value))
			return new ConstantInvalid("A non-finite floating value cannot convert to an integer.", DiagnosticIds.FloatingToIntegerConstantOutOfRange);

		var integer = new BigInteger(source.Value);
		var signed = TypeSymbol.IsSignedIntegerType(target);
		var magnitude = BigInteger.One << (signed ? width - 1 : width);
		var minimum = signed ? -magnitude : BigInteger.Zero;
		if (integer < minimum || integer >= magnitude)
			return new ConstantInvalid("Truncated floating value is outside the destination integer range.", DiagnosticIds.FloatingToIntegerConstantOutOfRange);

		return new IntegerConstant(target, integer, width);
	}

	/// <summary>
	/// Request-local bounds prevent deep syntax and excessive work from
	/// overflowing the host stack. Cancellation never becomes a result case.
	/// </summary>
	private sealed class EvaluationBudget(CancellationToken cancellation, Func<string, BigInteger?>? variantLookup = null, TypeSymbol? enumStorage = null, bool requirePublishedBinaryBindings = false)
	{
		private const int MaxDepth = 256;
		private const int MaxNodes = 16384;
		private int _remaining = MaxNodes;

		internal CancellationToken Cancellation { get; } = cancellation;
		internal Func<string, BigInteger?>? VariantLookup { get; } = variantLookup;
		internal TypeSymbol? EnumStorage { get; } = enumStorage;
		internal bool RequirePublishedBinaryBindings { get; } = requirePublishedBinaryBindings;

		internal bool TryEnter(int depth)
		{
			Cancellation.ThrowIfCancellationRequested();
			return depth <= MaxDepth && _remaining-- > 0;
		}
	}

	/// <summary>
	/// Use published bindings when available. Declaration-side binding consumes
	/// already typed operands and does not publish a speculative binding.
	/// Final static storage planning requires a published operation and cannot
	/// perform another overload search if validation did not supply one.
	/// </summary>
	private static ResolvedBinaryExpression? BindNumericOperation(BinaryExpressionSyntax binary, BindingContext? context, TypeSymbol left, TypeSymbol right, bool requirePublishedBinaryBindings)
	{
		if (context is not null && context.ResolvedBinaryExpressions.TryGetValue(binary, out var binding))
			return binding;

		if (requirePublishedBinaryBindings)
			return null;

		if (context is null)
			return left.Equals(right) ? BinaryExpressionBinder.BindScalarBuiltin(binary, left) : BinaryExpressionBinder.BindNumericBuiltin(binary, left, right);

		return BinaryExpressionBinder.Bind(context, binary, left, right);
	}

	/// <summary>
	/// Forms a normalized integer at its selected width. A missing native
	/// target is dependent rather than a fabricated host-sized value.
	/// </summary>
	private static ConstantResult FormInteger(BigInteger value, TypeSymbol type, BindingContext? context)
	{
		var width = IntegerConstantOperations.GetWidth(type, context?.Target);
		if (width == 0)
			return new ConstantDependent("Integer constant requires the target width.", type.Identity);

		return new IntegerConstant(type, IntegerConstantOperations.Normalize(value, width, TypeSymbol.IsSignedIntegerType(type)), width);
	}

	/// <summary>
	/// Canonical signed or unsigned value after the existing wrapping conversion.
	/// </summary>
	public static BigInteger Normalize(BigInteger value, TypeSymbol type, BindingContext context)
	{
		return IntegerConstantOperations.Normalize(value, context.Target.GetIntegerBitWidth(type), TypeSymbol.IsSignedIntegerType(type));
	}

	/// <summary>
	/// Projects a concrete layout value to the legacy layout callers.
	/// Offset zero is a successful value, not a missing-value marker.
	/// </summary>
	internal static bool TryEvaluateLayout(ExpressionSyntax expression, BindingContext context, out long value)
	{
		if (EvaluateLayout(expression, context, default) is IntegerConstant integer && integer.Value <= long.MaxValue)
		{
			value = (long)integer.Value;
			return true;
		}

		value = 0;
		return false;
	}

	/// <summary>
	/// Captures the current declaration environment and requires the layout
	/// authority. Open types yield obligations instead of zero or an error.
	/// </summary>
	private static ConstantResult EvaluateLayout(ExpressionSyntax expression, BindingContext context, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();
		var typeName = expression switch
		{
			SizeofExpressionSyntax size => size.TypeName,
			AlignofExpressionSyntax alignment => alignment.TypeName,
			OffsetofExpressionSyntax offset => offset.TypeName,
			_ => null
		};

		if (typeName is null)
			return new ConstantUnsupported("Expression is not a layout operator.");

		var type = context.ResolveType(typeName);
		if (type is null)
			return new ConstantInvalid("Layout operand does not name a valid storage type.");

		return EvaluateLayout(expression, context, type, cancellation);
	}

	/// <summary>
	/// Consumes the declaration type already selected by ordinary validation.
	/// Both required constants and executable layout operators use this path.
	/// </summary>
	internal static ConstantResult EvaluateLayout(ExpressionSyntax expression, BindingContext context, TypeSymbol type, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
		if (type.Equals(TypeSymbol.Void) || type is ProtocolTypeSymbol or InterfaceTypeSymbol)
			return new ConstantInvalid("Layout operand does not name a valid storage type.");

		if (Passes.Validation.ExpressionValidator.ContainsTypeParameter(type))
			return new ConstantDependent("Layout requires a concrete substituted type.", type.Identity);

		long? value;
		try
		{
			if (expression is OffsetofExpressionSyntax offsetExpression)
			{
				var path = offsetExpression.Members.Select(member => member.Name).ToArray();
				value = context.LayoutService.TryGetFieldOffset(type, path, cancellation);
			}
			else
			{
				var key = new StorageConstantKey(context.LayoutService.CaptureStorageQuery(type), expression is AlignofExpressionSyntax);
				value = context.SemanticQueries.Get(StorageConstant, key, cancellation);
			}
		}
		catch (QueryBudgetExceededException exception)
		{
			return new ConstantResourceLimit(exception.Message);
		}
		catch (QueryCycleException exception)
		{
			return new ConstantInvalid($"Cyclic layout dependency: {exception.Message}");
		}

		cancellation.ThrowIfCancellationRequested();
		if (value is not { } constant || constant < 0)
			return new ConstantInvalid("No concrete layout value exists for the selected type or field path.");

		var width = context.Target.GetIntegerBitWidth(TypeSymbol.NUInt);
		if (new BigInteger(constant) >= (BigInteger.One << width))
			return new ConstantInvalid("Layout value exceeds the target native unsigned range.");

		return new IntegerConstant(TypeSymbol.NUInt, constant, width);
	}

	private sealed record StorageConstantKey(TypeLayoutService.StorageQueryKey Storage, bool Alignment);

	private static readonly QueryDefinition<StorageConstantKey, long?> StorageConstant = new("constant.storage", (query, key) =>
	{
		var storage = query.Require(TypeLayoutService.ConcreteStorage, key.Storage);
		return storage is { } value ? key.Alignment ? value.Alignment : value.Size : null;
	}, revisionIndependent: true);

	/// <summary>
	/// Selects the enum declaration in the current lexical environment before
	/// requesting its immutable metadata facts.
	/// </summary>
	private static ConstantResult EvaluateEnumMetadata(MemberAccessExpressionSyntax memberAccess, BindingContext context, IntegerConstantPolicy policy, CancellationToken cancellation)
	{
		if (!TryGetDottedName(memberAccess, out var dottedName))
			return new ConstantNotConstant("Member is not admitted static enum metadata.");

		var dot = dottedName.LastIndexOf('.');
		if (dot <= 0 || dot == dottedName.Length - 1 || context.ResolveType(dottedName[..dot]) is not EnumTypeSymbol enumeration)
			return new ConstantNotConstant("Member is not admitted static enum metadata.");

		return EvaluateEnumMetadata(enumeration, dottedName[(dot + 1)..], context, policy, cancellation);
	}

	/// <summary>
	/// Shares the exact enum metadata calculation between static consumers
	/// and executable expressions. Preserve the established int result type
	/// for ordinary expressions and the separate checked extent domain.
	/// </summary>
	internal static ConstantResult EvaluateEnumMetadata(EnumTypeSymbol enumeration, string member, BindingContext context, IntegerConstantPolicy policy, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();

		var width = TypeSymbol.IntegerBitWidth(enumeration.StorageType);
		var signed = TypeSymbol.IsSignedIntegerType(enumeration.StorageType);
		var values = new EnumValues(enumeration.Variants.Select(variant => IntegerConstantOperations.Normalize(variant.Value, width, signed)));
		var requireNonnegative = policy is IntegerConstantPolicy.CheckedExtent or IntegerConstantPolicy.DefaultArgument or IntegerConstantPolicy.EdgeOperand;
		var key = new EnumMetadataKey(member, enumeration.IsFlags, requireNonnegative, values);
		BigInteger? result;
		try
		{
			result = context.SemanticQueries.Get(EnumMetadata, key, cancellation);
		}
		catch (QueryBudgetExceededException exception)
		{
			return new ConstantResourceLimit(exception.Message);
		}

		if (result is not { } constant)
			return new ConstantInvalid("Enum metadata is not available under the selected constant policy.");

		if (policy == IntegerConstantPolicy.CheckedExtent)
			return IntegerConstantOperations.FormExtent(constant);

		return FormInteger(constant, TypeSymbol.Int, context);
	}

	/// <summary>
	/// Query keys retain mathematical discriminants, including unsigned high
	/// bits, and the flags/consumer policy instead of mutable enum symbols.
	/// </summary>
	private static readonly QueryDefinition<EnumMetadataKey, BigInteger?> EnumMetadata = new("constant.enum.metadata", (query, key) =>
	{
		var values = key.Values.Items;
		if (values.Count == 0)
			return null;

		var allowsBounds = !key.RequireNonnegative || values.All(value => value >= 0);
		return key.Member switch
		{
			"Min" when allowsBounds => values.Min(),
			"Max" when allowsBounds => values.Max(),
			"Count" when key.IsFlags => new BigInteger(values.Count(value => value > 0 && (value & (value - 1)) == 0)),
			"Count" => new BigInteger(values.Count),
			_ => null
		};
	}, revisionIndependent: true);

	private sealed record EnumMetadataKey(string Member, bool IsFlags, bool RequireNonnegative, EnumValues Values);

	private sealed class EnumValues(IEnumerable<BigInteger> values) : IEquatable<EnumValues>
	{
		public IReadOnlyList<BigInteger> Items { get; } = Array.AsReadOnly(values.ToArray());

		public bool Equals(EnumValues? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		public override bool Equals(object? obj)
		{
			return obj is EnumValues other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var value in Items)
				hash.Add(value);

			return hash.ToHashCode();
		}
	}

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
}
