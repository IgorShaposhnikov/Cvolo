using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Normalization;

/// <summary>
/// Performs syntax-only normalization of interpolated strings before binding.
/// It parses interpolation segment text and splits syntactically recognized
/// console interpolation statements into ordered syntactic calls; all types,
/// overloads, formatting selections, and legality decisions remain in binding.
/// </summary>
public sealed class InterpolatedStringSyntaxNormalizer(ISyntaxParser parser) : AstRewriterBase
{
	/// <summary>
	/// Normalizes interpolated strings in the supplied syntax tree without
	/// resolving types or selecting callables.
	/// </summary>
	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is InterpolatedStringExpressionSyntax interpolated && interpolated.Segments.Count == 0)
		{
			PopulateSegments(interpolated);
			return interpolated;
		}

		if (node is ExpressionStatementSyntax statement
			&& statement.Expression is CallExpressionSyntax call
			&& IsConsoleTarget(call.FunctionName)
			&& call.Arguments.Count == 1
			&& call.Arguments[0] is InterpolatedStringExpressionSyntax argument)
		{
			return SplitConsoleCall(call, argument);
		}

		return base.Rewrite(node);
	}

	private static bool IsConsoleTarget(string name)
	{
		return name is "Console.WriteLine" or "Console.Write" or "System.Console.WriteLine" or "System.Console.Write";
	}

	private void PopulateSegments(InterpolatedStringExpressionSyntax interpolated)
	{
		foreach (var (text, isExpression, offset) in ParseInterpolatedString(interpolated.RawText))
		{
			var expression = isExpression ? ParseExpressionSegment(text, interpolated.Span.Start + offset) : null;
			interpolated.Segments.Add(new InterpolatedStringSegment(text, isExpression, expression));
		}
	}

	private SyntaxNode SplitConsoleCall(CallExpressionSyntax originalCall, InterpolatedStringExpressionSyntax interpolated)
	{
		if (interpolated.Segments.Count == 0)
		{
			PopulateSegments(interpolated);
		}

		var segments = interpolated.Segments;
		var statements = new List<SyntaxNode>(segments.Count);
		var writeLine = originalCall.FunctionName.EndsWith("WriteLine", StringComparison.Ordinal);
		var writeTarget = originalCall.FunctionName.Replace("WriteLine", "Write", StringComparison.Ordinal);
		var writeLineTarget = originalCall.FunctionName;
		for (var index = 0; index < segments.Count; index++)
		{
			var segment = segments[index];
			var element = segment.IsExpression
				? segment.Expression ?? throw new InvalidOperationException("Missing parsed interpolation expression.")
				: new StringLiteralExpressionSyntax(originalCall.Span, segment.Text);
			var target = index == segments.Count - 1 && writeLine ? writeLineTarget : writeTarget;
			var call = new CallExpressionSyntax(originalCall.Span, target, [], [element]);
			statements.Add(new ExpressionStatementSyntax(originalCall.Span, call));
		}

		return new BlockStatementSyntax(originalCall.Span, statements)
		{
			StreamInterpolationSegmentCount = segments.Count
		};
	}

	private static List<(string Text, bool IsExpression, int Offset)> ParseInterpolatedString(string raw)
	{
		var isRaw = raw.StartsWith("@$\"", StringComparison.Ordinal) || raw.StartsWith("$@\"", StringComparison.Ordinal);
		var prefixLength = isRaw ? 3 : 2;
		var content = raw.Substring(prefixLength, raw.Length - prefixLength - 1);
		var segments = new List<(string Text, bool IsExpression, int Offset)>();
		var index = 0;
		var start = 0;
		while (index < content.Length)
		{
			if (content[index] == '{')
			{
				if (index + 1 < content.Length && content[index + 1] == '{')
				{
					index += 2;
					continue;
				}

				if (index > start)
				{
					segments.Add((NormalizeText(content.Substring(start, index - start), isRaw), false, prefixLength + start));
				}

				var depth = 1;
				var expressionStart = index + 1;
				index++;
				while (index < content.Length && depth > 0)
				{
					if (content[index] == '{')
					{
						depth++;
					}
					else if (content[index] == '}')
					{
						depth--;
					}

					index++;
				}

				var expressionText = content.Substring(expressionStart, index - expressionStart - 1);
				segments.Add((expressionText, true, prefixLength + expressionStart));
				start = index;
			}
			else if (content[index] == '}')
			{
				if (index + 1 < content.Length && content[index + 1] == '}')
				{
					index += 2;
					continue;
				}

				index++;
			}
			else
			{
				index++;
			}
		}

		if (start < content.Length)
		{
			segments.Add((NormalizeText(content.Substring(start), isRaw), false, prefixLength + start));
		}

		return segments;
	}

	private static string NormalizeText(string text, bool isRaw)
	{
		return isRaw ? text.Replace("\"\"", "\"", StringComparison.Ordinal) : text;
	}

	private ExpressionSyntax ParseExpressionSegment(string source, int sourceStart)
	{
		const string wrapper = "int f(){";
		var padding = Math.Max(0, sourceStart - wrapper.Length);
		var dummySource = new string(' ', padding) + wrapper + source + ";}";
		var segmentContext = new CompilationContext(dummySource, "interpolated_segment");
		var unit = parser.Parse(segmentContext);
		if (unit == null)
		{
			var details = string.Join("; ", parser.Diagnostics.Diagnostics.Select(diagnostic => diagnostic.Message));
			throw new InvalidOperationException($"Invalid expression in interpolated string: '{{{source}}}'. {details}");
		}

		if (unit.Members.Count == 0 || unit.Members[0] is not FunctionDeclarationSyntax function
			|| function.Body?.Statements.Count is not > 0
			|| function.Body.Statements[0] is not ExpressionStatementSyntax expression)
		{
			throw new InvalidOperationException($"Invalid expression in interpolated string: '{{{source}}}'.");
		}

		return (ExpressionSyntax)Rewrite(expression.Expression);
	}
}
