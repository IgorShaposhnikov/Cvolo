using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// How the selected optional-chain member is invoked.
/// </summary>
public enum OptionalChainMemberKind
{
	/// <summary>
	/// A field or variant read projected through the payload.
	/// </summary>
	Field,

	/// <summary>
	/// A method projected through the payload and called with the written arguments.
	/// </summary>
	Method,

	/// <summary>
	/// The compiler-owned synthesized <c>Delegate.Invoke</c> semantic member.
	/// </summary>
	DelegateInvoke
}

/// <summary>
/// Classifies why an optional-chain expression could not be bound.
/// </summary>
public enum OptionalChainBindingErrorKind
{
	/// <summary>
	/// The receiver or an operand is not typed yet; binding is incomplete.
	/// </summary>
	UnresolvedOperand,

	/// <summary>
	/// The receiver is not an <c>Option&lt;T&gt;</c>.
	/// </summary>
	ReceiverNotOption,

	/// <summary>
	/// The member does not exist on the payload type.
	/// </summary>
	MemberNotFound,

	/// <summary>
	/// Multiple equal-ranked overloads apply to the member invocation.
	/// </summary>
	AmbiguousMember
}

/// <summary>
/// The resolved meaning of one <c>receiver?.member</c> or <c>receiver?.Method(args)</c> expression.
/// </summary>
/// <remarks>
/// Validation, tooling and code generation all consume this descriptor instead of re-deriving the
/// semantics from the syntax tree. In particular <see cref="PayloadType"/> is the type the member is
/// resolved against (the Option payload, never the Option itself) and <see cref="ResultType"/> is
/// already the lifted result, so the emitter never has to decide lifting again.
/// </remarks>
public sealed class ResolvedOptionalChainExpression
{
	/// <summary>
	/// Creates a descriptor from the resolved optional-chain binding facts.
	/// </summary>
	private ResolvedOptionalChainExpression(
		OptionalChainExpressionSyntax syntax,
		UnionTypeSymbol? optionType,
		TypeSymbol? receiverType,
		TypeSymbol? payloadType,
		TypeSymbol? memberType,
		TypeSymbol? resultType,
		OptionalChainMemberKind memberKind,
		FunctionSymbol? method,
		DelegateTypeSymbol? delegateType,
		bool lifts,
		OptionalChainBindingErrorKind errorKind)
	{
		Syntax = syntax;
		OptionType = optionType;
		ReceiverType = receiverType;
		PayloadType = payloadType;
		MemberType = memberType;
		ResultType = resultType;
		MemberKind = memberKind;
		Method = method;
		DelegateType = delegateType;
		Lifts = lifts;
		ErrorKind = errorKind;
	}

	/// <summary>
	/// The optional-chain expression this descriptor was resolved from.
	/// </summary>
	public OptionalChainExpressionSyntax Syntax { get; }

	/// <summary>
	/// The receiver's Option type, or <see langword="null"/> when binding failed.
	/// </summary>
	public UnionTypeSymbol? OptionType { get; }

	/// <summary>
	/// The resolved receiver type before lifting, or <see langword="null"/> when unknown.
	/// </summary>
	public TypeSymbol? ReceiverType { get; }

	/// <summary>
	/// The Option payload the member is resolved against.
	/// </summary>
	public TypeSymbol? PayloadType { get; }

	/// <summary>
	/// The declared result type of the selected member, before lifting.
	/// </summary>
	public TypeSymbol? MemberType { get; }

	/// <summary>
	/// The expression result type, after lifting exactly one Option layer.
	/// </summary>
	public TypeSymbol? ResultType { get; }

	/// <summary>
	/// The kind of member selected on the Option payload.
	/// </summary>
	public OptionalChainMemberKind MemberKind { get; }

	/// <summary>
	/// The selected method symbol when the member is a method call.
	/// </summary>
	public FunctionSymbol? Method { get; }

	/// <summary>
	/// The delegate type when the member is a synthesized delegate invocation.
	/// </summary>
	public DelegateTypeSymbol? DelegateType { get; }

	/// <summary>
	/// False when the member returns <c>void</c>: the expression then produces no value and no
	/// <c>Option&lt;void&gt;</c> is synthesized.
	/// </summary>
	public bool Lifts { get; }

	/// <summary>
	/// Logical field slot selected by validation for a struct payload.
	/// Union variant access requires a different projection contract.
	/// </summary>
	internal int? FieldOrdinal { get; init; }

	/// <summary>
	/// True only when all written invocation arguments were typed and matched
	/// the selected method or delegate parameters by identity, without a recovery type.
	/// </summary>
	internal bool HasExactMethodArguments { get; init; }

	/// <summary>
	/// Canonical omitted defaults for the selected method invocation in declared order.
	/// Empty when every written argument is present or the member is not a method.
	/// </summary>
	internal IReadOnlyList<BoundDefaultArgument> MethodDefaults { get; init; } = [];

	/// <summary>
	/// The binding failure classification, or unresolved operand when the binding succeeded.
	/// </summary>
	public OptionalChainBindingErrorKind ErrorKind { get; }

	/// <summary>
	/// True when the member resolved with an operands-unresolved classification and a result type.
	/// </summary>
	public bool IsSuccess => ErrorKind == OptionalChainBindingErrorKind.UnresolvedOperand && ResultType is not null;

	/// <summary>
	/// True when the receiver uses the flat-pointer (NPO) representation.
	/// </summary>
	public bool UsesNpoRepresentation => OptionType?.IsNpoEligible == true;

	/// <summary>
	/// Creates the descriptor for a <c>void</c> member, which produces no value and therefore no
	/// <c>Option&lt;void&gt;</c>. The selected member kind is retained so the emitter still lowers the
	/// underlying field read, method call, or delegate invocation.
	/// </summary>
	public static ResolvedOptionalChainExpression Void(
		OptionalChainExpressionSyntax syntax,
		UnionTypeSymbol? optionType,
		TypeSymbol? receiverType,
		TypeSymbol? payloadType,
		OptionalChainMemberKind memberKind,
		FunctionSymbol? method,
		DelegateTypeSymbol? delegateType,
		bool hasExactMethodArguments = false,
		IReadOnlyList<BoundDefaultArgument>? methodDefaults = null)
	{
		return new ResolvedOptionalChainExpression(
			syntax,
			optionType,
			receiverType,
			payloadType,
			TypeSymbol.Void,
			TypeSymbol.Void,
			memberKind,
			method,
			delegateType,
			lifts: false,
			OptionalChainBindingErrorKind.UnresolvedOperand)
		{
			HasExactMethodArguments = hasExactMethodArguments,
			MethodDefaults = methodDefaults ?? []
		};
	}

	/// <summary>
	/// Creates the descriptor for a successful optional-chain member resolution.
	/// </summary>
	public static ResolvedOptionalChainExpression Success(
		OptionalChainExpressionSyntax syntax,
		UnionTypeSymbol optionType,
		TypeSymbol receiverType,
		TypeSymbol payloadType,
		TypeSymbol memberType,
		UnionTypeSymbol resultOptionType,
		OptionalChainMemberKind memberKind,
		FunctionSymbol? method,
		DelegateTypeSymbol? delegateType,
		bool lifts,
		int? fieldOrdinal = null,
		bool hasExactMethodArguments = false,
		IReadOnlyList<BoundDefaultArgument>? methodDefaults = null)
	{
		return new ResolvedOptionalChainExpression(
			syntax,
			optionType,
			receiverType,
			payloadType,
			memberType,
			resultOptionType,
			memberKind,
			method,
			delegateType,
			lifts,
			OptionalChainBindingErrorKind.UnresolvedOperand)
		{
			FieldOrdinal = fieldOrdinal,
			HasExactMethodArguments = hasExactMethodArguments,
			MethodDefaults = methodDefaults ?? []
		};
	}

	/// <summary>
	/// Creates the descriptor for an optional-chain expression that could not be bound.
	/// </summary>
	public static ResolvedOptionalChainExpression Error(
		OptionalChainExpressionSyntax syntax,
		OptionalChainBindingErrorKind errorKind,
		TypeSymbol? receiverType,
		TypeSymbol? payloadType)
	{
		return new ResolvedOptionalChainExpression(
			syntax,
			null,
			receiverType,
			payloadType,
			null,
			null,
			OptionalChainMemberKind.Field,
			null,
			null,
			lifts: false,
			errorKind);
	}
}
