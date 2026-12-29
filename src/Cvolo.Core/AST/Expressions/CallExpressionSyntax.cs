using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A call expression with its function name, type arguments, and written arguments.
/// </summary>
public sealed class CallExpressionSyntax : ExpressionSyntax
{
	/// <summary>
	/// Stores the call arguments as a read-only snapshot of the source list.
	/// </summary>
	private readonly IReadOnlyList<ExpressionSyntax> _arguments;

	/// <summary>
	/// Stores the span of the call argument list reported by the source syntax.
	/// </summary>
	private readonly TextSpan _argumentListSpan;

	/// <summary>
	/// Creates a call expression while preserving the written argument count and argument-list span.
	/// </summary>
	public CallExpressionSyntax(
		TextSpan span,
		string functionName,
		IReadOnlyList<string> typeArguments,
		IReadOnlyList<ExpressionSyntax> arguments,
		TextSpan? argumentListSpan = null,
		int? writtenArgumentCount = null)
		: base(span)
	{
		FunctionName = functionName;
		TypeArguments = Array.AsReadOnly(typeArguments.ToArray());
		_argumentListSpan = argumentListSpan ?? span;
		_arguments = Array.AsReadOnly(arguments.ToArray());
		WrittenArgumentCount = Math.Clamp(writtenArgumentCount ?? _arguments.Count, 0, _arguments.Count);
	}

	/// <summary>
	/// The syntax kind of a call expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.CallExpression;

	/// <summary>
	/// The called function name as written in source.
	/// </summary>
	public string FunctionName { get; }

	/// <summary>
	/// The explicit type arguments passed to the call.
	/// </summary>
	public IReadOnlyList<string> TypeArguments { get; }

	/// <summary>
	/// The argument expressions in source order.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax> Arguments
	{
		get => _arguments;
	}

	/// <summary>
	/// Number of arguments written at the source call site. Source calls contain only these
	/// arguments; the explicit count also supports private reconstructed analysis nodes.
	/// </summary>
	public int WrittenArgumentCount { get; }

	/// <summary>
	/// Span of the call's argument list (the parentheses and everything between them), for
	/// diagnostics that should highlight the arguments rather than the whole call. Falls back to
	/// the whole call span.
	/// </summary>
	public TextSpan ArgumentListSpan
	{
		get => _argumentListSpan;
	}

	/// <summary>
	/// Returns the argument expressions as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Arguments;
	}
}
