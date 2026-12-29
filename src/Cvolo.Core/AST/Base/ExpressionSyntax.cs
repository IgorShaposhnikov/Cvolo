using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Base;

/// <summary>
/// The common base for all expression syntax nodes.
/// </summary>
public abstract class ExpressionSyntax(TextSpan span) : SyntaxNode(span);
