using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

public sealed class CallExpressionSyntax : ExpressionSyntax
{
	private readonly List<ExpressionSyntax> _arguments;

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
		TypeArguments = typeArguments;
		_argumentListSpan = argumentListSpan ?? span;
		_arguments = [.. arguments];
		WrittenArgumentCount = Math.Clamp(writtenArgumentCount ?? _arguments.Count, 0, _arguments.Count);
	}

	public override SyntaxKind Kind => SyntaxKind.CallExpression;

	public string FunctionName { get; }
	public IReadOnlyList<string> TypeArguments { get; }
	public IReadOnlyList<ExpressionSyntax> Arguments => _arguments;

	/// <summary>
	/// Number of arguments written at the source call site. Trailing defaults appended after overload
	/// selection are visible through <see cref="Arguments"/> but are excluded from this count.
	/// </summary>
	public int WrittenArgumentCount { get; private set; }

	private readonly TextSpan _argumentListSpan;

	/// <summary>
	/// Span of the call's argument list (the parentheses and everything between them), for
	/// diagnostics that should highlight the arguments rather than the whole call. Falls back to
	/// the whole call span.
	/// </summary>
	public TextSpan ArgumentListSpan => _argumentListSpan;

	/// <summary>
	/// Materializes canonical defaults into the selected call after overload selection. Every
	/// downstream consumer reads the full argument list, so explicit arguments stay in their
	/// original order and are evaluated exactly once.
	/// </summary>
	public void AppendDefaultArguments(IEnumerable<ExpressionSyntax> defaults)
	{
		foreach (var argument in defaults)
		{
			_arguments.Add(argument);
		}
	}

	public override IEnumerable<SyntaxNode> GetChildren() => Arguments;
}
