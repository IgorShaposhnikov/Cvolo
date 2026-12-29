using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// Optional chaining expression <c>receiver?.member</c> or <c>receiver?.Method(args)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The receiver must be an <c>Option&lt;T&gt;</c>. When it is <c>Some</c> the member is projected
/// through the payload; when it is <c>None</c> the whole expression collapses to the absence value
/// (or to a no-op when the member returns <c>void</c>). The member and its arguments are resolved
/// against the payload type <c>T</c> at compile time but are only evaluated on the
/// <c>Some</c> path.
/// </para>
/// <para>
/// Result lifting adds exactly one synthetic <c>Option</c> layer: a member returning <c>U</c>
/// yields <c>Option&lt;U&gt;</c>, including when <c>U</c> is itself an Option.
/// A member returning <c>void</c> yields <c>void</c>.
/// </para>
/// <para>
/// <see cref="Arguments"/> is <see langword="null"/> for field access and a (possibly empty) list for
/// a method or delegate invocation. The node is deliberately not an lvalue: conditional writeback
/// (<c>x?.field = v</c>) is rejected.
/// </para>
/// </remarks>
public sealed class OptionalChainExpressionSyntax(
	TextSpan span,
	ExpressionSyntax receiver,
	string memberName,
	IReadOnlyList<ExpressionSyntax>? arguments) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an optional chain expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.OptionalChainExpression;

	/// <summary>
	/// The receiver expression whose chain is evaluated conditionally.
	/// </summary>
	public ExpressionSyntax Receiver { get; } = receiver;

	/// <summary>
	/// The accessed member name.
	/// </summary>
	public string MemberName { get; } = memberName;

	/// <summary>
	/// The invocation arguments, or null for field access.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax>? Arguments { get; } = arguments;

	/// <summary>
	/// True when the optional chain invokes a method rather than reading a field.
	/// </summary>
	public bool IsInvocation => Arguments is not null;

	/// <summary>
	/// Returns the receiver and invocation arguments as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Receiver;

		if (Arguments is not null)
		{
			foreach (var argument in Arguments)
			{
				yield return argument;
			}
		}
	}
}
