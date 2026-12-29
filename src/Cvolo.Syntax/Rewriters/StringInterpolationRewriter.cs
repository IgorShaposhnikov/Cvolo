using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Normalizes interpolated string expressions and lowers syntactically
/// recognized console interpolation statements into ordered write calls.
/// </summary>
public sealed class StringInterpolationRewriter(ISyntaxParser parser) : AstRewriterBase
{
	/// <summary>
	/// Populates interpolation segments and lowers recognized console
	/// interpolation statements before delegating the remaining tree to the base rewriter.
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
			return LowerInterpolatedConsoleCall(target.Call, target.Argument);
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
	/// Parses every segment of an interpolated string and stores the parsed expressions on the node.
	/// Runs for every interpolated string the rewriter encounters (not only Console calls) so the
	/// semantic layer can bind formatter-directed interpolation without maintaining a second parser.
	/// </summary>
	private void PopulateSegments(InterpolatedStringExpressionSyntax interpolated)
	{
		foreach (var (text, isExpression, offset) in ParseInterpolatedString(interpolated.RawText))
		{
			interpolated.Segments.Add(new InterpolatedStringSegment(
				text,
				isExpression,
				isExpression ? ParseExpressionSegment(text, interpolated.Span.Start + offset) : null));
		}
	}

	/// <summary>
	/// Lowers a console interpolation call into one write call per segment and
	/// keeps the final segment on WriteLine when the original target was WriteLine.
	/// </summary>
	private SyntaxNode LowerInterpolatedConsoleCall(CallExpressionSyntax originalCall, InterpolatedStringExpressionSyntax interpolated)
	{
		if (interpolated.Segments.Count == 0)
		{
			PopulateSegments(interpolated);
		}

		var segments = interpolated.Segments;
		var statementList = new List<SyntaxNode>();
		var isWriteLine = originalCall.FunctionName.EndsWith("WriteLine");

		var writeTarget = originalCall.FunctionName.Replace("WriteLine", "Write");
		var writeLineTarget = originalCall.FunctionName;

		for (var i = 0; i < segments.Count; i++)
		{
			var segment = segments[i];
			var elementExpr = segment.IsExpression
				? segment.Expression ?? throw new InvalidOperationException("Missing parsed interpolation expression.")
				: new StringLiteralExpressionSyntax(originalCall.Span, segment.Text);

			var targetFunc = (i == segments.Count - 1 && isWriteLine) ? writeLineTarget : writeTarget;
			var callNode = new CallExpressionSyntax(originalCall.Span, targetFunc, [], [elementExpr]);

			statementList.Add(new ExpressionStatementSyntax(originalCall.Span, callNode));
		}

		return new BlockStatementSyntax(originalCall.Span, statementList)
		{
			StreamInterpolationSegmentCount = segments.Count
		};
	}

	/// <summary>
	/// Splits raw interpolated string text into text and expression segments
	/// while tracking each segment's source offset.
	/// </summary>
	private List<(string Text, bool IsExpression, int Offset)> ParseInterpolatedString(string raw)
	{
		var isRaw = raw.StartsWith("@$\"") || raw.StartsWith("$@\"");
		var prefixLength = isRaw ? 3 : 2;
		var content = raw.Substring(prefixLength, raw.Length - prefixLength - 1);
		var segments = new List<(string Text, bool IsExpression, int Offset)>();

		var i = 0;
		var start = 0;

		while (i < content.Length)
		{
			if (content[i] == '{')
			{
				if (i + 1 < content.Length && content[i + 1] == '{')
				{
					i += 2;

					continue;
				}

				if (i > start)
				{
					segments.Add((NormalizeText(content.Substring(start, i - start), isRaw), false, prefixLength + start));
				}

				var depth = 1;
				var exprStart = i + 1;
				i++;

				while (i < content.Length && depth > 0)
				{
					if (content[i] == '{')
					{
						depth++;
					}
					else if (content[i] == '}')
					{
						depth--;
					}

					i++;
				}

				var exprText = content.Substring(exprStart, i - exprStart - 1);
				segments.Add((exprText, true, prefixLength + exprStart));
				start = i;
			}
			else if (content[i] == '}')
			{
				if (i + 1 < content.Length && content[i + 1] == '}')
				{
					i += 2;

					continue;
				}

				i++;
			}
			else
			{
				i++;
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
		return isRaw ? text.Replace("\"\"", "\"") : text;
	}

	/// <summary>
	/// Parses one interpolation hole as an expression while preserving its
	/// absolute source offsets in the original compilation unit.
	/// </summary>
	private ExpressionSyntax ParseExpressionSegment(string source, int sourceStart)
	{
		// Pad the wrapper so every parsed token keeps its absolute source offset
		// in the original unit instead of a synthetic segment-local position.
		const string wrapper = "int f(){";
		var padding = Math.Max(0, sourceStart - wrapper.Length);
		var dummySource = new string(' ', padding) + wrapper + source + ";}";
		var segmentContext = new CompilationContext(dummySource, "interpolated_segment");

		var unit = parser.Parse(segmentContext);
		if (unit == null)
		{
			var details = string.Join("; ", parser.Diagnostics.Diagnostics.Select(d => d.Message));
			var message = $"Invalid expression in interpolated string: '{{{source}}}'. {details}";

			throw new InvalidOperationException(message);
		}

		// Unpack: compilationUnit -> declaration (FunctionDeclaration) -> body -> statement (ExpressionStatement) -> expression
		var func = unit.Members[0] as FunctionDeclarationSyntax;
		var stmt = func?.Body?.Statements[0] as ExpressionStatementSyntax;

		// Recursively rewrite the parsed expression so nested interpolation is fully supported
		return (ExpressionSyntax)Rewrite(stmt!.Expression);
	}
}
