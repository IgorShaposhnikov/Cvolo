using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

public sealed class CallExpressionSyntax : ExpressionSyntax
{
	private readonly IReadOnlyList<ExpressionSyntax> _arguments;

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

	public override SyntaxKind Kind => SyntaxKind.CallExpression;

	public string FunctionName { get; }
	public IReadOnlyList<string> TypeArguments { get; }
	public IReadOnlyList<ExpressionSyntax> Arguments => _arguments;

	/// <summary>
	/// Number of arguments written at the source call site. Source calls contain only these
	/// arguments; the explicit count also supports private reconstructed analysis nodes.
	/// </summary>
	public int WrittenArgumentCount { get; }

	private readonly TextSpan _argumentListSpan;

	/// <summary>
	/// Span of the call's argument list (the parentheses and everything between them), for
	/// diagnostics that should highlight the arguments rather than the whole call. Falls back to
	/// the whole call span.
	/// </summary>
	public TextSpan ArgumentListSpan => _argumentListSpan;

	public override IEnumerable<SyntaxNode> GetChildren() => Arguments;
}
