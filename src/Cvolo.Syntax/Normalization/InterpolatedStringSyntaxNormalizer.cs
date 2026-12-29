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

		var consoleCall = ResolveConsoleInterpolationCall(node);
		if (consoleCall is { } target)
		{
			return SplitConsoleCall(target.Call, target.Argument);
		}

		return base.Rewrite(node);
	}

	/// <summary>
	/// Checks whether a call target names one of the recognized console write methods.
	/// </summary>
	private static bool IsConsoleTarget(string name)
	{
		return name is "Console.WriteLine" or "Console.Write" or "System.Console.WriteLine" or "System.Console.Write";
	}

	/// <summary>
	/// Resolves the console call shape whose single argument is an interpolated string.
	/// Isolating the shape check keeps the rewriter entry free of a multiline pattern chain.
	/// </summary>
	private static (CallExpressionSyntax Call, InterpolatedStringExpressionSyntax Argument)? ResolveConsoleInterpolationCall(SyntaxNode node)
	{
		if (node is not ExpressionStatementSyntax statement)
		{
			return null;
		}

		if (statement.Expression is not CallExpressionSyntax call)
		{
			return null;
		}

		if (!IsConsoleTarget(call.FunctionName))
		{
			return null;
		}

		if (call.Arguments.Count != 1)
		{
			return null;
		}

		if (call.Arguments[0] is not InterpolatedStringExpressionSyntax argument)
		{
			return null;
		}

		return (call, argument);
	}

	/// <summary>
	/// Parses every segment of an interpolated string and stores the parsed
	/// expressions on the node so later passes can bind interpolation holes.
	/// </summary>
	private void PopulateSegments(InterpolatedStringExpressionSyntax interpolated)
	{
		foreach (var (text, isExpression, offset) in ParseInterpolatedString(interpolated.RawText))
		{
			var expression = isExpression ? ParseExpressionSegment(text, interpolated.Span.Start + offset) : null;
			interpolated.Segments.Add(new InterpolatedStringSegment(text, isExpression, expression));
		}
	}

	/// <summary>
	/// Splits a console interpolation call into one ordered syntactic call per
	/// segment, using the write target for all but the final WriteLine segment.
	/// </summary>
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

	/// <summary>
	/// Splits raw interpolated string text into text and expression segments
	/// while tracking each segment's source offset.
	/// </summary>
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

	/// <summary>
	/// Unescapes doubled quotes in raw interpolated string text.
	/// </summary>
	private static string NormalizeText(string text, bool isRaw)
	{
		return isRaw ? text.Replace("\"\"", "\"", StringComparison.Ordinal) : text;
	}

	/// <summary>
	/// Parses one interpolation hole as an expression while preserving its
	/// absolute source offsets in the original compilation unit.
	/// </summary>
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
			var message = $"Invalid expression in interpolated string: '{{{source}}}'. {details}";

			throw new InvalidOperationException(message);
		}

		var segmentMessage = $"Invalid expression in interpolated string: '{{{source}}}'.";

		if (unit.Members.Count == 0)
		{
			throw new InvalidOperationException(segmentMessage);
		}

		if (unit.Members[0] is not FunctionDeclarationSyntax function)
		{
			throw new InvalidOperationException(segmentMessage);
		}

		if (function.Body is null)
		{
			throw new InvalidOperationException(segmentMessage);
		}

		if (function.Body.Statements.Count == 0)
		{
			throw new InvalidOperationException(segmentMessage);
		}

		if (function.Body.Statements[0] is not ExpressionStatementSyntax expression)
		{
			throw new InvalidOperationException(segmentMessage);
		}

		return (ExpressionSyntax)Rewrite(expression.Expression);
	}
}
