using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Result of binding a lambda expression against an expected delegate type.
/// Carries everything the safety pass and code generator need: target delegate,
/// capture mode, resolved parameter types and the body return type.
/// </summary>
public sealed class LambdaBindingInfo
{
	/// <summary>
	/// The target delegate type the lambda is bound against.
	/// </summary>
	public DelegateTypeSymbol Delegate { get; init; } = null!;

	/// <summary>
	/// How the lambda captures its surrounding variables.
	/// </summary>
	public LambdaCaptureMode CaptureMode { get; init; }

	/// <summary>
	/// The resolved parameter types of the lambda in declared order.
	/// </summary>
	public IReadOnlyList<TypeSymbol> ParameterTypes { get; init; } = Array.Empty<TypeSymbol>();

	/// <summary>
	/// The resolved return type of the lambda body.
	/// </summary>
	public TypeSymbol ReturnType { get; init; } = TypeSymbol.Void;

	/// <summary>
	/// True when the lambda body is a value expression rather than a statement block.
	/// </summary>
	public bool BodyIsValueExpression { get; init; }

	/// <summary>
	/// Ordered outer variables selected by the ordinary identifier binder.
	/// This is current-revision input, not the frozen closure environment.
	/// </summary>
	internal IReadOnlyList<LambdaCaptureSource> CaptureSources { get; set; } = [];
}

/// <summary>
/// Names one captured outer variable and its resolved type.
/// </summary>
internal sealed record LambdaCaptureSource(IdentifierExpressionSyntax Origin, TypeSymbol Type);
