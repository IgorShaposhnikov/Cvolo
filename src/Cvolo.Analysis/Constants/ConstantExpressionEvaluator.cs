using System.Numerics;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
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
	public static bool TryEvaluateInteger(ExpressionSyntax expression, BindingContext context, out long value, CancellationToken cancellation = default)
	{
		if (Evaluate(expression, context, IntegerConstantPolicy.CheckedExtent, cancellation) is IntegerConstant integer)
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
	public static bool TryEvaluateTypedInteger(ExpressionSyntax expression, BindingContext? context, out BigInteger value, out TypeSymbol type,
		IntegerConstantPolicy policy = IntegerConstantPolicy.DefaultArgument, CancellationToken cancellation = default)
	{
		if (Evaluate(expression, context, policy, cancellation) is IntegerConstant integer)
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
	internal static bool TryEvaluateFloating(ExpressionSyntax expression, BindingContext? context, out FloatingConstant value, CancellationToken cancellation = default)
	{
		if (Evaluate(expression, context, IntegerConstantPolicy.NumericProbe, cancellation) is FloatingConstant floating)
		{
			value = floating;
			return true;
		}

		value = default;
		return false;
	}

	/// <summary>
	/// Binds the admitted static expression before executing its selected
	/// operations. The bound tree is request-local and is never retained in
	/// a query key or published as an ordinary expression binding.
	/// </summary>
	internal static ConstantResult Evaluate(ExpressionSyntax expression, BindingContext? context, IntegerConstantPolicy policy, CancellationToken cancellation = default, bool requirePublishedBinaryBindings = false)
	{
		try
		{
			var bound = BindConstant(expression, context, policy, cancellation, requirePublishedBinaryBindings);
			return EvaluateBoundConstant(bound, context, cancellation);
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
	internal static ConstantResult EvaluateDefaultArgument(ExpressionSyntax expression, TypeSymbol target, BindingContext context, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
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
			DoubleLiteralExpressionSyntax => Evaluate(expression, context, IntegerConstantPolicy.NumericProbe, cancellation),
			_ when IsSignedFloatingLiteral(expression) => Evaluate(expression, context, IntegerConstantPolicy.NumericProbe, cancellation),
			_ => Evaluate(expression, context, IntegerConstantPolicy.DefaultArgument, cancellation)
		};
	}

	private static bool IsSignedFloatingLiteral(ExpressionSyntax expression)
	{
		while (expression is UnaryExpressionSyntax unary && unary.Operator is "-" or "+")
		{
			expression = unary.Operand;
		}

		return expression is DoubleLiteralExpressionSyntax;
	}

	/// <summary>
	/// Evaluates only the established enum declaration grammar. Earlier
	/// variants are supplied by the declaring enum, not lexical name lookup.
	/// Every discriminant is checked in the selected enum storage domain.
	/// </summary>
	internal static ConstantResult EvaluateEnumInitializer(ExpressionSyntax expression, TypeSymbol storage, Func<string, BigInteger?> variantLookup, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
		var bound = new BoundConstantRequest(BindCore(expression, null, IntegerConstantPolicy.EnumInitializer, new EvaluationBudget(cancellation, variantLookup, storage), 0), null);
		return EvaluateBoundConstant(bound, null, cancellation);
	}

	/// <summary>
	/// Binds in the current lexical environment. Only selected types, operations,
	/// concrete leaf facts and explicit failure results survive into execution.
	/// The result belongs to this request and the same target/binding context.
	/// </summary>
	internal static BoundConstantRequest BindConstant(ExpressionSyntax expression, BindingContext? context, IntegerConstantPolicy policy, CancellationToken cancellation = default, bool requirePublishedBinaryBindings = false)
	{
		var root = BindCore(expression, context, policy, new EvaluationBudget(cancellation, requirePublishedBinaryBindings: requirePublishedBinaryBindings), 0);
		return new BoundConstantRequest(root, context);
	}

	/// <summary>
	/// Resolves admitted leaves and selects operation descriptors without
	/// executing compound arithmetic or publishing provisional bindings.
	/// </summary>
	private static BoundConstantExpression BindCore(ExpressionSyntax expression, BindingContext? context, IntegerConstantPolicy policy, EvaluationBudget budget, int depth)
	{
		if (!budget.TryEnter(depth))
			return new BoundValue(new ConstantResourceLimit("Constant expression evaluation limit exceeded."));

		var extent = policy == IntegerConstantPolicy.CheckedExtent;
		var enumInitializer = policy == IntegerConstantPolicy.EnumInitializer;
		switch (expression)
		{
			case IntegerLiteralExpressionSyntax literal:
				if (extent)
					return new BoundValue(IntegerConstantOperations.FormExtent(literal.Value));

				if (enumInitializer)
					return new BoundValue(IntegerConstantOperations.FormEnumInteger(literal.Value, budget.EnumStorage!));

				var type = literal.LiteralType switch
				{
					"nint" => TypeSymbol.NInt,
					"nuint" => TypeSymbol.NUInt,
					_ => TypeSymbol.IntegerLiteralType(literal.Value, literal.LiteralType)
				};

				return new BoundValue(ConstantOperationEvaluator.FormInteger(literal.Value, type, context?.Target));

			case DoubleLiteralExpressionSyntax literal:
				if (policy is IntegerConstantPolicy.DefaultArgument or IntegerConstantPolicy.CheckedExtent or IntegerConstantPolicy.EnumInitializer)
					return new BoundValue(new ConstantUnsupported("Floating operands are not admitted by this integer policy."));

				return new BoundValue(FloatingConstant.FromDouble(literal.Value, literal.IsFloat ? TypeSymbol.Float : TypeSymbol.Double));

			case BooleanLiteralExpressionSyntax boolean when policy == IntegerConstantPolicy.GlobalInitializer:
				return new BoundValue(new BooleanConstant(boolean.Value));

			case CharacterLiteralExpressionSyntax character when policy == IntegerConstantPolicy.GlobalInitializer:
				return new BoundValue(ConstantOperationEvaluator.FormInteger(character.Value, TypeSymbol.Char, context?.Target));

			case SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax:
				if (context is null)
					return new BoundValue(new ConstantUnsupported("Layout evaluation requires a binding context."));

				var layout = EvaluateLayout(expression, context, budget.Cancellation);
				if (extent && layout is IntegerConstant size)
					return new BoundValue(IntegerConstantOperations.FormExtent(size.Value));

				return new BoundValue(layout);

			case MemberAccessExpressionSyntax member:
				if (policy == IntegerConstantPolicy.GlobalInitializer && context is not null)
					return BindEnumVariant(member, context);

				if (policy is not (IntegerConstantPolicy.NumericProbe or IntegerConstantPolicy.EnumInitializer) && context is not null)
					return new BoundValue(EvaluateEnumMetadata(member, context, policy, budget.Cancellation));

				return new BoundValue(new ConstantNotConstant("Member is not admitted static enum metadata."));

			case UnaryExpressionSyntax unary:
				if (enumInitializer && unary.Operator != "-")
					return new BoundValue(new ConstantUnsupported("Only unary minus is admitted in enum initializers."));

				// Check negative literal magnitudes before forming their storage.
				if (enumInitializer && unary is { Operator: "-", Operand: IntegerLiteralExpressionSyntax enumMagnitude })
					return new BoundValue(IntegerConstantOperations.FormEnumInteger(-new BigInteger(enumMagnitude.Value), budget.EnumStorage!));

				if (extent && unary is { Operator: "-", Operand: IntegerLiteralExpressionSyntax magnitude })
					return new BoundValue(IntegerConstantOperations.FormExtent(-new BigInteger(magnitude.Value)));

				var operand = BindCore(unary.Operand, context, policy, budget, depth + 1);
				if (operand.ResultType is null)
					return operand;

				if (enumInitializer)
					return new BoundEnumNegation(operand, budget.EnumStorage!);

				return BindUnary(unary, operand, context, policy);

			case BinaryExpressionSyntax binary:
				if (!AdmitsBinary(binary.Operator, policy))
					return new BoundValue(new ConstantUnsupported("Binary operation is not admitted by this constant policy."));

				var left = BindCore(binary.Left, context, policy, budget, depth + 1);
				if (left.ResultType is null)
					return left;

				var right = BindCore(binary.Right, context, policy, budget, depth + 1);
				if (right.ResultType is null)
					return new BoundRejected(left, right, new ConstantUnsupported("Right operand has no concrete scalar type."));

				return BindBinary(binary, left, right, context, policy, budget.RequirePublishedBinaryBindings);

			case IdentifierExpressionSyntax identifier:
				if (enumInitializer && budget.VariantLookup?.Invoke(identifier.Name) is { } variant)
					return new BoundValue(IntegerConstantOperations.FormEnumInteger(variant, budget.EnumStorage!));

				return new BoundValue(new ConstantNotConstant("Identifier is not a permitted static value."));

			default:
				return new BoundValue(new ConstantUnsupported("Expression is outside the supported constant subset."));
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
	/// Selects a unary operation with its resolved source and destination
	/// types. Rejected operations still preserve operand failure order.
	/// </summary>
	private static BoundConstantExpression BindUnary(UnaryExpressionSyntax unary, BoundConstantExpression operand, BindingContext? context, IntegerConstantPolicy policy)
	{
		var type = operand.ResultType!;
		if (type.Equals(TypeSymbol.Bool))
			return new BoundRejected(operand, null, new ConstantUnsupported("Unary numeric operations do not consume a boolean."));

		if (policy != IntegerConstantPolicy.CheckedExtent && context?.FindOperatorOverload(unary.Operator, type) is not null)
			return new BoundRejected(operand, null, new ConstantUnsupported("User-defined operators are not static primitive operations."));

		BoundConstantUnaryOperation operation;
		if (NumericConversionSemantics.TryParseCastOperator(unary.Operator, out var castName))
		{
			if (policy == IntegerConstantPolicy.CheckedExtent || context?.ResolveType(castName) is not { } target)
				return new BoundRejected(operand, null, new ConstantUnsupported("Explicit cast is not admitted by this constant policy."));

			if (TypeSymbol.IsNumericIntegerType(target) || (policy == IntegerConstantPolicy.GlobalInitializer && target.Equals(TypeSymbol.Char)))
			{
				operation = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertInteger, type, target);
			}
			else if (policy == IntegerConstantPolicy.GlobalInitializer && target is EnumTypeSymbol enumeration)
			{
				operation = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertInteger, type, enumeration.StorageType);
			}
			else if (TypeSymbol.IsFloatingPointType(target) && policy != IntegerConstantPolicy.DefaultArgument)
			{
				operation = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertFloating, type, target);
			}
			else
			{
				return new BoundRejected(operand, null, new ConstantUnsupported("Explicit cast is outside the admitted scalar conversions."));
			}
		}
		else
		{
			var kind = unary.Operator switch
			{
				"+" => ConstantUnaryOperationKind.Identity,
				"-" => ConstantUnaryOperationKind.Negate,
				"~" when TypeSymbol.IsIntegerType(type) && policy != IntegerConstantPolicy.NumericProbe => ConstantUnaryOperationKind.Complement,
				_ => (ConstantUnaryOperationKind?)null
			};

			if (kind is null)
			{
				var reason = TypeSymbol.IsFloatingPointType(type) ? "Unary operation is not floating arithmetic." : "Unary operation is not admitted by this constant policy.";
				return new BoundRejected(operand, null, new ConstantUnsupported(reason));
			}

			operation = new BoundConstantUnaryOperation(kind.Value, type, type, policy == IntegerConstantPolicy.CheckedExtent);
		}

		return new BoundUnary(operation, operand);
	}

	/// <summary>
	/// Selects the ordinary binary descriptor once, or the explicit checked
	/// extent operation where the existing context uses that domain.
	/// </summary>
	private static BoundConstantExpression BindBinary(BinaryExpressionSyntax binary, BoundConstantExpression left, BoundConstantExpression right, BindingContext? context, IntegerConstantPolicy policy, bool requirePublishedBinaryBindings)
	{
		if (policy == IntegerConstantPolicy.CheckedExtent)
		{
			if (TypeSymbol.IsIntegerType(left.ResultType!) && TypeSymbol.IsIntegerType(right.ResultType!))
				return new BoundExtentBinary(binary.Operator, left, right);

			return new BoundRejected(left, right, new ConstantUnsupported("Extent arithmetic requires integer operands."));
		}

		var binding = BindNumericOperation(binary, context, left.ResultType!, right.ResultType!, requirePublishedBinaryBindings);
		if (binding is not { IsSuccess: true, IsUserDefined: false, OperationType: not null, ResultType: not null })
			return new BoundRejected(left, right, new ConstantUnsupported("No admitted builtin numeric operation was selected."));

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.FloatingArithmetic && policy == IntegerConstantPolicy.DefaultArgument)
			return new BoundRejected(left, right, new ConstantUnsupported("Floating arithmetic is not admitted by the integer default policy."));

		return new BoundBinary(binding, left, right);
	}

	/// <summary>
	/// Executes the request-local bound tree in operand order. The context
	/// supplies only target facts and selected-operation query publication;
	/// no syntax traversal, name resolution or overload search occurs here.
	/// </summary>
	internal static ConstantResult EvaluateBoundConstant(BoundConstantRequest request, BindingContext? context, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();

		if (!ReferenceEquals(request.Owner, context))
			throw new InvalidOperationException("A bound constant request must execute in its original binding context.");

		return EvaluateBoundCore(request.Root, context, cancellation);
	}

	/// <summary>
	/// Executes child nodes only after the request owner has been verified.
	/// </summary>
	private static ConstantResult EvaluateBoundCore(BoundConstantExpression expression, BindingContext? context, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		switch (expression)
		{
			case BoundValue value:
				return value.Value;

			case BoundEnumValue enumValue:
				return enumValue.Value;

			case BoundUnary unary:
				var operand = EvaluateBoundCore(unary.Operand, context, cancellation);
				if (operand is EnumConstant)
					return new ConstantUnsupported("Enum values do not participate in scalar unary operations.");

				if (operand is not (IntegerConstant or FloatingConstant or BooleanConstant))
					return operand;

				return ConstantOperationQueries.EvaluateUnary(unary.Operation, operand, context, cancellation);

			case BoundEnumNegation negation:
				var enumOperand = EvaluateBoundCore(negation.Operand, context, cancellation);
				if (enumOperand is IntegerConstant integer)
					return IntegerConstantOperations.FormEnumInteger(-integer.Value, negation.Storage);

				return enumOperand;

			case BoundBinary binary:
				var left = EvaluateBoundCore(binary.Left, context, cancellation);
				if (left is EnumConstant)
					return new ConstantUnsupported("Enum values do not participate in scalar binary operations.");

				if (left is not (IntegerConstant or FloatingConstant or BooleanConstant))
					return left;

				var right = EvaluateBoundCore(binary.Right, context, cancellation);
				if (right is EnumConstant)
					return new ConstantUnsupported("Enum values do not participate in scalar binary operations.");

				if (right is not (IntegerConstant or FloatingConstant or BooleanConstant))
					return right;

				return ConstantOperationQueries.EvaluateBinary(binary.Operation, left, right, context, cancellation);

			case BoundExtentBinary extent:
				var extentLeft = EvaluateBoundCore(extent.Left, context, cancellation);
				if (extentLeft is not IntegerConstant leftInteger)
					return extentLeft;

				var extentRight = EvaluateBoundCore(extent.Right, context, cancellation);
				if (extentRight is not IntegerConstant rightInteger)
					return extentRight;

				return IntegerConstantOperations.EvaluateCheckedExtent(extent.Operator, (long)leftInteger.Value, (long)rightInteger.Value);

			case BoundRejected rejected:
				var first = EvaluateBoundCore(rejected.Left, context, cancellation);
				if (first is EnumConstant)
					return rejected.Failure;

				if (first is not (IntegerConstant or FloatingConstant or BooleanConstant))
					return first;

				if (rejected.Right is { } secondOperand)
				{
					var second = EvaluateBoundCore(secondOperand, context, cancellation);
					if (second is EnumConstant)
						return rejected.Failure;

					if (second is not (IntegerConstant or FloatingConstant or BooleanConstant))
						return second;
				}

				return rejected.Failure;

			default:
				throw new InvalidOperationException("Unknown bound constant expression.");
		}
	}

	/// <summary>
	/// Owns a completed bound tree in its original declaration environment.
	/// A new binding context, even with the same target, requires a new bind.
	/// </summary>
	internal sealed record BoundConstantRequest(BoundConstantExpression Root, BindingContext? Owner)
	{
		internal TypeSymbol? ResultType => Root.ResultType;
	}

	/// <summary>
	/// Request-local typed expression. A missing result type denotes a known
	/// rejection or a non-value leaf, never a fabricated numeric type.
	/// </summary>
	internal abstract record BoundConstantExpression(TypeSymbol? ResultType);

	private sealed record BoundValue(ConstantResult Value) : BoundConstantExpression(Value switch
	{
		IntegerConstant integer => integer.Type,
		FloatingConstant floating => floating.Type,
		BooleanConstant => TypeSymbol.Bool,
		_ => null
	});

	private sealed record BoundEnumValue(EnumTypeSymbol Enumeration, EnumConstant Value) : BoundConstantExpression(Enumeration);

	private sealed record BoundUnary(BoundConstantUnaryOperation Operation, BoundConstantExpression Operand) : BoundConstantExpression(Operation.ResultType);
	private sealed record BoundBinary(ResolvedBinaryExpression Operation, BoundConstantExpression Left, BoundConstantExpression Right) : BoundConstantExpression(Operation.ResultType);
	private sealed record BoundEnumNegation(BoundConstantExpression Operand, TypeSymbol Storage) : BoundConstantExpression(Storage);
	private sealed record BoundExtentBinary(string Operator, BoundConstantExpression Left, BoundConstantExpression Right) : BoundConstantExpression(TypeSymbol.Long);

	/// <summary>
	/// Keeps the selected rejection after operands so an earlier invalid
	/// operation remains the primary result, even when a later form is unsupported.
	/// </summary>
	private sealed record BoundRejected(BoundConstantExpression Left, BoundConstantExpression? Right, ConstantResult Failure) : BoundConstantExpression((TypeSymbol?)null);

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
	internal static bool TryEvaluateLayout(ExpressionSyntax expression, BindingContext context, out long value, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
		if (EvaluateLayout(expression, context, default, cancellation) is IntegerConstant integer && integer.Value <= long.MaxValue)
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
	private static BoundConstantExpression BindEnumVariant(MemberAccessExpressionSyntax memberAccess, BindingContext context)
	{
		if (!TryGetDottedName(memberAccess, out var dottedName))
			return new BoundValue(new ConstantNotConstant("Member is not admitted static enum metadata."));

		var dot = dottedName.LastIndexOf('.');
		if (dot <= 0 || dot == dottedName.Length - 1 || context.ResolveType(dottedName[..dot]) is not EnumTypeSymbol enumeration)
			return new BoundValue(new ConstantNotConstant("Member is not admitted static enum metadata."));

		var variantName = dottedName[(dot + 1)..];
		if (enumeration.FindVariant(variantName) is not { } variant)
		{
			return new BoundValue(new ConstantInvalid(
				$"Enum '{enumeration.Name}' does not contain variant '{variantName}'.",
				DiagnosticIds.EnumDoesNotContainVariant));
		}

		return new BoundEnumValue(enumeration, new EnumConstant(enumeration.Identity, enumeration.Name, variant.Name, variant.Value));
	}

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

		var width = context.Target.GetIntegerBitWidth(enumeration.StorageType);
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
		catch (QueryCycleException exception)
		{
			return new ConstantInvalid($"Cyclic enum dependency: {exception.Message}");
		}

		cancellation.ThrowIfCancellationRequested();
		if (result is not { } constant)
			return new ConstantInvalid("Enum metadata is not available under the selected constant policy.");

		if (policy == IntegerConstantPolicy.CheckedExtent)
			return IntegerConstantOperations.FormExtent(constant);

		return ConstantOperationEvaluator.FormInteger(constant, TypeSymbol.Int, context.Target);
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
