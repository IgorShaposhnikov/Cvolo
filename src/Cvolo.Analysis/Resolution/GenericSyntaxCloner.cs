using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Clones source syntax for one concrete generic instance while preserving every written
/// type name. Semantic binding uses the structured substitution context recorded for the
/// generated declaration; this rewriter never decides type identity or display replacement.
/// </summary>
internal sealed class GenericSyntaxCloner : AstRewriterBase
{
	/// <summary>
	/// Clones a block with fresh syntax nodes so semantic facts stay instance-local.
	/// </summary>
	internal BlockStatementSyntax RewriteBlock(BlockStatementSyntax block)
	{
		return (BlockStatementSyntax)Rewrite(block);
	}

	/// <summary>
	/// Clones an expression with fresh syntax nodes while keeping its written type names.
	/// </summary>
	internal ExpressionSyntax RewriteExpression(ExpressionSyntax expression)
	{
		return (ExpressionSyntax)Rewrite(expression);
	}

	/// <summary>
	/// Recreates every supported node, including leaves, because mutable semantic facts may
	/// attach to any concrete body instance.
	/// </summary>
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
				return new TypeofExpressionSyntax(type.Span, type.TypeName);

			case NameofExpressionSyntax name:
				return new NameofExpressionSyntax(name.Span, RewriteExpression(name.Argument));

			case ArrayReplicationExpressionSyntax replication:
				return new ArrayReplicationExpressionSyntax(replication.Span, RewriteExpression(replication.Value), RewriteExpression(replication.Count));

			case HeapArrayAllocationExpressionSyntax heapArray:
				return new HeapArrayAllocationExpressionSyntax(heapArray.Span, heapArray.ElementTypeName, RewriteExpression(heapArray.CountExpression));

			case ParenthesizedStructInitializerExpressionSyntax contextual:
				return new ParenthesizedStructInitializerExpressionSyntax(contextual.Span,
					contextual.Initializers.Select(member => new MemberInitializerSyntax(member.Span, member.MemberName, RewriteExpression(member.Expression))).ToList());

			case VariableDeclarationSyntax variable:
				return new VariableDeclarationSyntax(variable.Span, variable.IsMutable, variable.Type, variable.Name,
					variable.Initializer is null ? null : RewriteExpression(variable.Initializer), variable.IsExplicitVal)
				{
					IsBareTyped = variable.IsBareTyped
				};

			case ForEachStatementSyntax loop:
				return new ForEachStatementSyntax(loop.Span, loop.BindingKind, loop.ExplicitItemType,
					loop.ItemName, RewriteExpression(loop.Collection), RewriteBlock(loop.Body), loop.Label);

			case UnaryExpressionSyntax unary:
				return new UnaryExpressionSyntax(unary.Span, unary.Operator, RewriteExpression(unary.Operand));

			case CallExpressionSyntax call:
				return new CallExpressionSyntax(call.Span, call.FunctionName, call.TypeArguments.ToList(),
					call.Arguments.Select(RewriteExpression).ToList(), call.ArgumentListSpan, call.WrittenArgumentCount);

			case StructInitializationExpressionSyntax initialization:
				return new StructInitializationExpressionSyntax(initialization.Span, initialization.StructTypeName,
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
				return new DefaultExpressionSyntax(value.Span, value.TypeName);

			case SizeofExpressionSyntax size:
				return new SizeofExpressionSyntax(size.Span, size.TypeName);

			case AlignofExpressionSyntax alignment:
				return new AlignofExpressionSyntax(alignment.Span, alignment.TypeName);

			case OffsetofExpressionSyntax offset:
				return new OffsetofExpressionSyntax(offset.Span, offset.TypeName, offset.Members);

			case LambdaExpressionSyntax lambda:
				var parameters = lambda.Parameters.Select(parameter => new LambdaParameterSyntax(parameter.Span, parameter.Name,
					parameter.ExplicitType)).ToList();
				return new LambdaExpressionSyntax(lambda.Span, lambda.CaptureMode, parameters, lambda.BodyKind,
					lambda.ExpressionBody is null ? null : RewriteExpression(lambda.ExpressionBody),
					lambda.BlockBody is null ? null : RewriteBlock(lambda.BlockBody));

			default:
				return base.Rewrite(node);
		}
	}
}
