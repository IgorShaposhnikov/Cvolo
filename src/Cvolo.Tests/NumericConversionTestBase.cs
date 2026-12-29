using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public abstract class NumericConversionTestBase : CompilerTestBase
{
	protected const string Category = "NumericConversions";

	protected static ExpressionSyntax DeepUnary(int depth)
	{
		ExpressionSyntax expression = new IntegerLiteralExpressionSyntax(default, 1);
		for (var i = 0; i < depth; i++)
		{
			expression = new UnaryExpressionSyntax(default, "+", expression);
		}

		return expression;
	}

}
