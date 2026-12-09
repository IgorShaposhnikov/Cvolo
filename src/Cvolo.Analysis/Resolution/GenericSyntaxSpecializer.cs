using System.Text.RegularExpressions;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Materializes compatibility syntax for the current validation and emission pipeline.
/// The bound substitution owns the arguments; rendering never defines instance identity.
/// </summary>
internal sealed class GenericSyntaxSpecializer(IReadOnlyDictionary<string, TypeSymbol> arguments, bool legacyDispatch = false) : AstRewriterBase
{
	/// <summary>
	/// Renders scalar parameters simultaneously, so a replacement name cannot be captured
	/// by another parameter. The legacy dispatch path still composes scalar and constructed
	/// contract annotations in its established order until dispatch consumes selected evidence.
	/// </summary>
	private string Render(string text)
	{
		if (arguments.Count == 0)
			return text;

		if (legacyDispatch)
		{
			foreach (var (key, argument) in arguments)
			{
				text = key.Contains('<') ? text.Replace(key, argument.Name) : Regex.Replace(text, $@"\b{Regex.Escape(key)}\b", argument.Name);
			}

			return text;
		}

		return RenderType(text, arguments);
	}

	/// <summary>
	/// Renders written type slots simultaneously without capturing a qualified
	/// name component or a name introduced by an earlier substitution.
	/// </summary>
	internal static string RenderType(string text, IReadOnlyDictionary<string, TypeSymbol> arguments)
	{
		if (arguments.Count == 0)
			return text;

		var pattern = string.Join("|", arguments.Keys.OrderByDescending(key => key.Length).Select(key => $@"(?<![\w.]){Regex.Escape(key)}(?![\w.])"));
		return Regex.Replace(text, pattern, match => arguments[match.Value].Name);
	}

	internal BlockStatementSyntax RewriteBlock(BlockStatementSyntax block)
	{
		return (BlockStatementSyntax)Rewrite(block);
	}

	internal ExpressionSyntax RewriteExpression(ExpressionSyntax expression)
	{
		return (ExpressionSyntax)Rewrite(expression);
	}

	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		switch (node)
		{
			// Even leaf expressions can acquire contextual type, constant or place facts.
			// Different concrete bodies cannot share the same mutable semantic key.
			case IdentifierExpressionSyntax identifier:
				return new IdentifierExpressionSyntax(identifier.Span, identifier.Name);

			case IntegerLiteralExpressionSyntax integer:
				return new IntegerLiteralExpressionSyntax(integer.Span, integer.Value, integer.LiteralType);

			case DoubleLiteralExpressionSyntax floating:
				return new DoubleLiteralExpressionSyntax(floating.Span, floating.Value, floating.IsFloat);

			case StringLiteralExpressionSyntax text:
				return new StringLiteralExpressionSyntax(text.Span, text.Value);

			case CharacterLiteralExpressionSyntax character:
				return new CharacterLiteralExpressionSyntax(character.Span, character.Value);

			case BooleanLiteralExpressionSyntax boolean:
				return new BooleanLiteralExpressionSyntax(boolean.Span, boolean.Value);

			case NullLiteralExpressionSyntax nil:
				return new NullLiteralExpressionSyntax(nil.Span);

			case VoidLiteralExpressionSyntax empty:
				return new VoidLiteralExpressionSyntax(empty.Span);

			case TypeofExpressionSyntax type:
				return new TypeofExpressionSyntax(type.Span, Render(type.TypeName));

			case NameofExpressionSyntax name:
				return new NameofExpressionSyntax(name.Span, RewriteExpression(name.Argument));

			case ArrayReplicationExpressionSyntax replication:
				return new ArrayReplicationExpressionSyntax(replication.Span, RewriteExpression(replication.Value), RewriteExpression(replication.Count));

			case HeapArrayAllocationExpressionSyntax heapArray:
				return new HeapArrayAllocationExpressionSyntax(heapArray.Span, Render(heapArray.ElementTypeName), RewriteExpression(heapArray.CountExpression));

			case ParenthesizedStructInitializerExpressionSyntax contextual:
				return new ParenthesizedStructInitializerExpressionSyntax(contextual.Span,
					contextual.Initializers.Select(member => new MemberInitializerSyntax(member.Span, member.MemberName, RewriteExpression(member.Expression))).ToList());

			case VariableDeclarationSyntax variable:
				return new VariableDeclarationSyntax(variable.Span, variable.IsMutable, variable.Type is null ? null : Render(variable.Type), variable.Name,
					variable.Initializer is null ? null : RewriteExpression(variable.Initializer), variable.IsExplicitVal);

			case ForEachStatementSyntax loop:
				return new ForEachStatementSyntax(loop.Span, loop.BindingKind, loop.ExplicitItemType is null ? null : Render(loop.ExplicitItemType),
					loop.ItemName, RewriteExpression(loop.Collection), RewriteBlock(loop.Body), loop.Label);

			case UnaryExpressionSyntax unary:
				var operation = unary.Operator.StartsWith('(') && unary.Operator.EndsWith(')') ? Render(unary.Operator) : unary.Operator;
				return new UnaryExpressionSyntax(unary.Span, operation, RewriteExpression(unary.Operand));

			case CallExpressionSyntax call:
				return new CallExpressionSyntax(call.Span, call.FunctionName, call.TypeArguments.Select(Render).ToList(),
					call.Arguments.Select(RewriteExpression).ToList(), call.ArgumentListSpan, call.WrittenArgumentCount);

			case StructInitializationExpressionSyntax initialization:
				return new StructInitializationExpressionSyntax(initialization.Span, Render(initialization.StructTypeName),
					initialization.Initializers.Select(member => new MemberInitializerSyntax(member.Span, member.MemberName, RewriteExpression(member.Expression))).ToList());

			case MemberAccessExpressionSyntax member:
				return new MemberAccessExpressionSyntax(member.Span, RewriteExpression(member.Expression), member.MemberName);

			case IndexExpressionSyntax index:
				return new IndexExpressionSyntax(index.Span, RewriteExpression(index.Left), RewriteExpression(index.Index));

			case BorrowExpressionSyntax borrow:
				return new BorrowExpressionSyntax(borrow.Span, RewriteExpression(borrow.Expression), borrow.IsMutable);

			case HeapAllocationExpressionSyntax allocation:
				return new HeapAllocationExpressionSyntax(allocation.Span, RewriteExpression(allocation.Expression));

			case ArrayInitializationExpressionSyntax array:
				return new ArrayInitializationExpressionSyntax(array.Span, array.Elements.Select(RewriteExpression).ToList());

			case DefaultExpressionSyntax value:
				return new DefaultExpressionSyntax(value.Span, value.TypeName is null ? null : Render(value.TypeName));

			case SizeofExpressionSyntax size:
				return new SizeofExpressionSyntax(size.Span, Render(size.TypeName));

			case AlignofExpressionSyntax alignment:
				return new AlignofExpressionSyntax(alignment.Span, Render(alignment.TypeName));

			case OffsetofExpressionSyntax offset:
				return new OffsetofExpressionSyntax(offset.Span, Render(offset.TypeName), offset.Members);

			case LambdaExpressionSyntax lambda:
				var parameters = lambda.Parameters.Select(parameter => new LambdaParameterSyntax(parameter.Span, parameter.Name,
					parameter.ExplicitType is null ? null : Render(parameter.ExplicitType))).ToList();
				return new LambdaExpressionSyntax(lambda.Span, lambda.CaptureMode, parameters, lambda.BodyKind,
					lambda.ExpressionBody is null ? null : RewriteExpression(lambda.ExpressionBody),
					lambda.BlockBody is null ? null : RewriteBlock(lambda.BlockBody));

			default:
				return base.Rewrite(node);
		}
	}
}
