using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Core.AST.Base;

/// <summary>
/// Provides the default recursive rewrite traversal for every concrete syntax node.
/// </summary>
public abstract class AstRewriterBase
{
	/// <summary>
	/// Rewrites a syntax node and rebuilds its changed children while preserving source facts.
	/// </summary>
	public virtual SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is CompilationUnitSyntax compilationUnit)
		{
			var rewrittenMembers = compilationUnit.Members
				.Select(Rewrite)
				.ToList();
			var rewrittenNamespace = compilationUnit.NamespaceDeclaration != null
				? (NamespaceDeclarationSyntax)Rewrite(compilationUnit.NamespaceDeclaration)
				: null;

			return new CompilationUnitSyntax(
				compilationUnit.Span,
				compilationUnit.Context,
				compilationUnit.Usings,
				rewrittenNamespace,
				rewrittenMembers);
		}

		if (node is NamespaceDeclarationSyntax namespaceDeclaration)
		{
			var rewrittenMembers = namespaceDeclaration.Members
				.Select(Rewrite)
				.ToList();

			return new NamespaceDeclarationSyntax(namespaceDeclaration.Span, namespaceDeclaration.Name, namespaceDeclaration.Usings, rewrittenMembers);
		}

		if (node is ExtensionDeclarationSyntax extensionDeclaration)
		{
			var rewrittenMethods = extensionDeclaration.Methods
				.Select(Rewrite)
				.Cast<FunctionDeclarationSyntax>()
				.ToList();
			var rewrittenDestructors = extensionDeclaration.Destructors
				.Select(Rewrite)
				.Cast<DestructorDeclarationSyntax>()
				.ToList();
			var rewrittenConstructors = extensionDeclaration.Constructors
				.Select(Rewrite)
				.Cast<ConstructorDeclarationSyntax>()
				.ToList();
			var rewrittenOperators = extensionDeclaration.Operators
				.Select(Rewrite)
				.Cast<OperatorDeclarationSyntax>()
				.ToList();

			return new ExtensionDeclarationSyntax(extensionDeclaration.Span, extensionDeclaration.ExtendedTypeName, rewrittenMethods, rewrittenDestructors, rewrittenConstructors, extensionDeclaration.GenericParameters, extensionDeclaration.ConformsTo, extensionDeclaration.Visibility, extensionDeclaration.GenericParameterDefaults, nameSpan: extensionDeclaration.NameSpan, conformsToSpan: extensionDeclaration.ConformsToSpan, operators: rewrittenOperators, genericParameterConstraints: extensionDeclaration.GenericParameterConstraints);
		}

		if (node is OperatorDeclarationSyntax operatorDeclaration)
		{
			var rewrittenBody = operatorDeclaration.Body is not null
				? (BlockStatementSyntax)Rewrite(operatorDeclaration.Body)
				: null;

			return new OperatorDeclarationSyntax(operatorDeclaration.Span, operatorDeclaration.ReturnType, operatorDeclaration.Operator, operatorDeclaration.OperatorToken, operatorDeclaration.IsUnary, operatorDeclaration.Parameters, rewrittenBody!, operatorDeclaration.Attributes, operatorDeclaration.SyntacticVisibility, operatorDeclaration.OperatorSpan, operatorDeclaration.ReturnTypeSpan)
			{
				HasSyntaxError = operatorDeclaration.HasSyntaxError
			};
		}

		if (node is InterfaceDeclarationSyntax interfaceDeclaration)
		{
			var rewrittenMembers = interfaceDeclaration.Members
				.Select(Rewrite)
				.Cast<InterfaceMethodDeclarationSyntax>()
				.ToList();

			return new InterfaceDeclarationSyntax(interfaceDeclaration.Span, interfaceDeclaration.Name, interfaceDeclaration.GenericParameters, rewrittenMembers, interfaceDeclaration.Bases, interfaceDeclaration.Constraint, interfaceDeclaration.Attributes, interfaceDeclaration.Visibility);
		}

		if (node is InterfaceMethodDeclarationSyntax interfaceMember)
		{
			var rewrittenParameters = interfaceMember.Parameters
				.Select(RewriteParameter)
				.ToList();

			return new InterfaceMethodDeclarationSyntax(interfaceMember.Span, interfaceMember.ReturnType, interfaceMember.Name, rewrittenParameters);
		}

		if (node is ProtocolDeclarationSyntax protocolDeclaration)
		{
			var rewrittenMembers = protocolDeclaration.Members
				.Select(Rewrite)
				.Cast<ProtocolMethodDeclarationSyntax>()
				.ToList();

			return new ProtocolDeclarationSyntax(protocolDeclaration.Span, protocolDeclaration.Name, protocolDeclaration.GenericParameters, rewrittenMembers, protocolDeclaration.Bases, protocolDeclaration.Constraint, protocolDeclaration.Attributes, protocolDeclaration.Visibility);
		}

		if (node is ProtocolMethodDeclarationSyntax protocolMember)
		{
			var rewrittenParameters = protocolMember.Parameters
				.Select(RewriteParameter)
				.ToList();

			return new ProtocolMethodDeclarationSyntax(protocolMember.Span, protocolMember.ReturnType, protocolMember.Name, rewrittenParameters);
		}

		if (node is FunctionDeclarationSyntax functionDeclaration)
		{
			var rewrittenBody = functionDeclaration.Body != null
				? (BlockStatementSyntax)Rewrite(functionDeclaration.Body)
				: null;
			var rewrittenParameters = functionDeclaration.Parameters
				.Select(RewriteParameter)
				.ToList();

			return new FunctionDeclarationSyntax(functionDeclaration.Span, functionDeclaration.ReturnType, functionDeclaration.Name, functionDeclaration.GenericParameters, rewrittenParameters, rewrittenBody, functionDeclaration.Attributes, functionDeclaration.Modifier, functionDeclaration.Receiver, functionDeclaration.Visibility, callingConvention: functionDeclaration.CallingConvention, bindingKind: functionDeclaration.BindingKind, genericParameterConstraints: functionDeclaration.GenericParameterConstraints, genericParameterDefaults: functionDeclaration.GenericParameterDefaults)
			{
				IsBuiltin = functionDeclaration.IsBuiltin,
				BuiltinSpan = functionDeclaration.BuiltinSpan
			};
		}

		if (node is DelegateBlockDeclarationSyntax delegateBlock)
		{
			var rewrittenDelegates = delegateBlock.Delegates
				.Select(Rewrite)
				.Cast<DelegateDeclarationSyntax>()
				.ToList();

			return new DelegateBlockDeclarationSyntax(delegateBlock.Span, delegateBlock.CallingConvention, rewrittenDelegates);
		}

		if (node is DelegateDeclarationSyntax delegateDeclaration)
		{
			var rewrittenParameters = delegateDeclaration.Parameters
				.Select(RewriteParameter)
				.ToList();

			return new DelegateDeclarationSyntax(delegateDeclaration.Span, delegateDeclaration.ReturnType, delegateDeclaration.Name, delegateDeclaration.GenericParameters, rewrittenParameters, delegateDeclaration.SyntacticVisibility, delegateDeclaration.IsNative, delegateDeclaration.CallingConvention);
		}

		if (node is LambdaExpressionSyntax lambdaExpression)
		{
			var rewrittenParameters = lambdaExpression.Parameters
				.Select(parameter => new LambdaParameterSyntax(parameter.Span, parameter.Name, parameter.ExplicitType))
				.ToList();
			var rewrittenExpressionBody = lambdaExpression.ExpressionBody != null
				? (ExpressionSyntax)Rewrite(lambdaExpression.ExpressionBody)
				: null;
			var rewrittenBlockBody = lambdaExpression.BlockBody != null
				? (BlockStatementSyntax)Rewrite(lambdaExpression.BlockBody)
				: null;

			return new LambdaExpressionSyntax(lambdaExpression.Span, lambdaExpression.CaptureMode, rewrittenParameters, lambdaExpression.BodyKind, rewrittenExpressionBody, rewrittenBlockBody);
		}

		if (node is DestructorDeclarationSyntax destructorDeclaration)
		{
			var rewrittenDestructorBody = (BlockStatementSyntax)Rewrite(destructorDeclaration.Body);

			return new DestructorDeclarationSyntax(destructorDeclaration.Span, destructorDeclaration.StructName, rewrittenDestructorBody, destructorDeclaration.Attributes, destructorDeclaration.Visibility)
			{
				IsBuiltin = destructorDeclaration.IsBuiltin,
				IsDeclarationOnly = destructorDeclaration.IsDeclarationOnly,
				BuiltinSpan = destructorDeclaration.BuiltinSpan
			};
		}

		if (node is GlobalVariableDeclarationSyntax globalDeclaration)
		{
			var rewrittenInitializer = globalDeclaration.Initializer != null
				? (ExpressionSyntax)Rewrite(globalDeclaration.Initializer)
				: null;

			return new GlobalVariableDeclarationSyntax(globalDeclaration.Span, globalDeclaration.Type, globalDeclaration.Name, rewrittenInitializer, globalDeclaration.IsMutable, globalDeclaration.Visibility, globalDeclaration.Attributes, globalDeclaration.IsForeign, globalDeclaration.CallingConvention);
		}

		if (node is ConstructorDeclarationSyntax constructorDeclaration)
		{
			var rewrittenParameters = constructorDeclaration.Parameters
				.Select(RewriteParameter)
				.ToList();
			var rewrittenConstructorBody = (BlockStatementSyntax)Rewrite(constructorDeclaration.Body);

			IReadOnlyList<ExpressionSyntax>? rewrittenArguments = null;

			if (constructorDeclaration.ConstructorArguments is not null)
			{
				rewrittenArguments = constructorDeclaration.ConstructorArguments
					.Select(argument => (ExpressionSyntax)Rewrite(argument))
					.ToList();
			}

			return new ConstructorDeclarationSyntax(
				constructorDeclaration.Span,
				constructorDeclaration.StructName,
				rewrittenParameters,
				rewrittenConstructorBody,
				constructorArguments: rewrittenArguments,
				constructorInitializerSpan: constructorDeclaration.ConstructorInitializerSpan,
				attributes: constructorDeclaration.Attributes,
				visibility: constructorDeclaration.SyntacticVisibility,
				writtenConstructorArgumentCount: constructorDeclaration.WrittenConstructorArgumentCount)
			{
				IsBuiltin = constructorDeclaration.IsBuiltin,
				IsDeclarationOnly = constructorDeclaration.IsDeclarationOnly,
				BuiltinSpan = constructorDeclaration.BuiltinSpan
			};
		}

		if (node is BlockStatementSyntax block)
		{
			var rewrittenStatements = block.Statements
				.Select(Rewrite)
				.ToList();

			return new BlockStatementSyntax(block.Span, rewrittenStatements)
			{
				DeferredAction = block.DeferredAction,
				IsDeferRegistration = block.IsDeferRegistration,
				IsFinallyExitCopy = block.IsFinallyExitCopy,
				CleanupExit = block.CleanupExit,
				StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
			};
		}

		if (node is LabeledBlockStatementSyntax labeledBlock)
		{
			var rewrittenBody = (BlockStatementSyntax)Rewrite(labeledBlock.Body);

			return new LabeledBlockStatementSyntax(labeledBlock.Span, labeledBlock.Label, rewrittenBody);
		}

		if (node is TryStatementSyntax tryStatement)
		{
			var rewrittenBody = (BlockStatementSyntax)Rewrite(tryStatement.Body);
			var rewrittenClauses = tryStatement.CatchClauses
				.Select(catchClause => new CatchClauseSyntax(catchClause.Span, catchClause.ErrorTypeName, catchClause.VariantName, catchClause.BindingName, catchClause.IsBare, (BlockStatementSyntax)Rewrite(catchClause.Body)))
				.ToList();
			var rewrittenFinally = tryStatement.FinallyBody is { } finallyBody
				? (BlockStatementSyntax)Rewrite(finallyBody)
				: null;
			var exitCleanups = tryStatement.ErrorExitCleanups.ToDictionary(pair => pair.Key, pair => (BlockStatementSyntax)Rewrite(pair.Value));

			return new TryStatementSyntax(tryStatement.Span, rewrittenBody, rewrittenClauses, rewrittenFinally, exitCleanups);
		}

		if (node is CatchExpressionSyntax catchExpression)
		{
			var operand = (ExpressionSyntax)Rewrite(catchExpression.Operand);
			var fallback = catchExpression.Fallback != null
				? (ExpressionSyntax)Rewrite(catchExpression.Fallback)
				: null;
			var lambda = catchExpression.Lambda != null
				? new CatchLambdaExpressionSyntax(catchExpression.Lambda.Span, catchExpression.Lambda.ErrorName, (BlockStatementSyntax)Rewrite(catchExpression.Lambda.Body))
				: null;

			return new CatchExpressionSyntax(catchExpression.Span, operand, fallback, lambda);
		}

		if (node is ExpressionStatementSyntax expressionStatement)
		{
			var rewrittenExpression = (ExpressionSyntax)Rewrite(expressionStatement.Expression);

			return new ExpressionStatementSyntax(expressionStatement.Span, rewrittenExpression);
		}

		if (node is ReturnStatementSyntax returnStatement)
		{
			var rewrittenExpression = returnStatement.Expression != null
				? (ExpressionSyntax)Rewrite(returnStatement.Expression)
				: null;

			return new ReturnStatementSyntax(returnStatement.Span, rewrittenExpression) { CleanupOrigin = returnStatement.CleanupOrigin };
		}

		if (node is BreakStatementSyntax breakStatement)
		{
			return breakStatement;
		}

		if (node is ContinueStatementSyntax continueStatement)
		{
			return continueStatement;
		}

		if (node is IfStatementSyntax ifStatement)
		{
			var condition = (ExpressionSyntax)Rewrite(ifStatement.Condition);
			var thenStatement = Rewrite(ifStatement.ThenStatement);
			var elseClause = ifStatement.ElseClause != null
				? new ElseClauseSyntax(ifStatement.ElseClause.Span, (BlockStatementSyntax)Rewrite(ifStatement.ElseClause.Body))
				: null;

			return new IfStatementSyntax(ifStatement.Span, condition, thenStatement, elseClause);
		}

		if (node is WhileStatementSyntax whileStatement)
		{
			var condition = (ExpressionSyntax)Rewrite(whileStatement.Condition);
			var body = Rewrite(whileStatement.Body);

			return new WhileStatementSyntax(whileStatement.Span, condition, body, whileStatement.Label);
		}

		if (node is ForStatementSyntax forStatement)
		{
			var initializer = (VariableDeclarationSyntax)Rewrite(forStatement.Initializer);
			var condition = (ExpressionSyntax)Rewrite(forStatement.Condition);
			var increment = (ExpressionSyntax)Rewrite(forStatement.Increment);
			var body = Rewrite(forStatement.Body);

			return new ForStatementSyntax(forStatement.Span, initializer, condition, increment, body, forStatement.Label);
		}

		if (node is ForEachStatementSyntax forEachStatement)
		{
			var collection = (ExpressionSyntax)Rewrite(forEachStatement.Collection);
			var body = (BlockStatementSyntax)Rewrite(forEachStatement.Body);

			return new ForEachStatementSyntax(forEachStatement.Span, forEachStatement.BindingKind, forEachStatement.ExplicitItemType, forEachStatement.ItemName, collection, body, forEachStatement.Label);
		}

		if (node is VariableDeclarationSyntax variableDeclaration)
		{
			var initializer = variableDeclaration.Initializer != null
				? (ExpressionSyntax)Rewrite(variableDeclaration.Initializer)
				: null;

			// Preserve the source-level `val` qualifier across every AST rewrite.
			// Dropping it makes nested-field writes through `val` invisible to validation.
			return new VariableDeclarationSyntax(variableDeclaration.Span, variableDeclaration.IsMutable, variableDeclaration.Type,
				variableDeclaration.Name, initializer, variableDeclaration.IsExplicitVal)
			{
				CleanupOrigin = variableDeclaration.CleanupOrigin,
				IsBareTyped = variableDeclaration.IsBareTyped
			};
		}

		if (node is CallExpressionSyntax callExpression)
		{
			var rewrittenArguments = callExpression.Arguments
				.Select(Rewrite)
				.Cast<ExpressionSyntax>()
				.ToList();

			return new CallExpressionSyntax(
				callExpression.Span,
				callExpression.FunctionName,
				callExpression.TypeArguments,
				rewrittenArguments,
				callExpression.ArgumentListSpan,
				callExpression.WrittenArgumentCount);
		}

		if (node is BinaryExpressionSyntax binaryExpression)
		{
			var left = (ExpressionSyntax)Rewrite(binaryExpression.Left);
			var right = (ExpressionSyntax)Rewrite(binaryExpression.Right);

			return new BinaryExpressionSyntax(binaryExpression.Span, left, binaryExpression.Operator, right);
		}

		if (node is UnaryExpressionSyntax unaryExpression)
		{
			var operand = (ExpressionSyntax)Rewrite(unaryExpression.Operand);

			return new UnaryExpressionSyntax(unaryExpression.Span, unaryExpression.Operator, operand);
		}

		if (node is IsPatternExpressionSyntax isPattern)
		{
			var operand = (ExpressionSyntax)Rewrite(isPattern.Operand);

			return new IsPatternExpressionSyntax(isPattern.Span, operand, isPattern.VariantName, isPattern.BoundName);
		}

		if (node is TernaryExpressionSyntax ternaryExpression)
		{
			var condition = (ExpressionSyntax)Rewrite(ternaryExpression.Condition);
			var thenExpression = (ExpressionSyntax)Rewrite(ternaryExpression.ThenExpression);
			var elseExpression = (ExpressionSyntax)Rewrite(ternaryExpression.ElseExpression);

			return new TernaryExpressionSyntax(ternaryExpression.Span, condition, thenExpression, elseExpression);
		}

		if (node is CoalesceExpressionSyntax coalesceExpression)
		{
			var left = (ExpressionSyntax)Rewrite(coalesceExpression.Left);
			var right = (ExpressionSyntax)Rewrite(coalesceExpression.Right);

			return new CoalesceExpressionSyntax(coalesceExpression.Span, left, right);
		}

		if (node is OptionalChainExpressionSyntax optionalChain)
		{
			var receiver = (ExpressionSyntax)Rewrite(optionalChain.Receiver);
			IReadOnlyList<ExpressionSyntax>? arguments = null;

			if (optionalChain.Arguments is not null)
			{
				arguments = optionalChain.Arguments
					.Select(argument => (ExpressionSyntax)Rewrite(argument))
					.ToArray();
			}

			return new OptionalChainExpressionSyntax(optionalChain.Span, receiver, optionalChain.MemberName, arguments);
		}

		if (node is UnsafeBlockStatementSyntax unsafeBlock)
		{
			var rewrittenBody = (BlockStatementSyntax)Rewrite(unsafeBlock.Body);

			return new UnsafeBlockStatementSyntax(unsafeBlock.Span, rewrittenBody);
		}

		if (node is UnionDeclarationSyntax unionDeclaration)
		{
			var rewrittenFields = unionDeclaration.Fields
				.Select(Rewrite)
				.Cast<UnionFieldSyntax>()
				.ToList();

			return new UnionDeclarationSyntax(unionDeclaration.Span, unionDeclaration.Name, unionDeclaration.GenericParameters, rewrittenFields, unionDeclaration.Attributes, unionDeclaration.Visibility, unionDeclaration.GenericParameterDefaults, isUnsafe: unionDeclaration.IsUnsafe, genericParameterConstraints: unionDeclaration.GenericParameterConstraints)
			{
				IsBuiltin = unionDeclaration.IsBuiltin,
				BuiltinSpan = unionDeclaration.BuiltinSpan
			};
		}

		if (node is UnionFieldSyntax unionField)
		{
			return new UnionFieldSyntax(unionField.Span, unionField.Type, unionField.Name, unionField.SyntacticVisibility);
		}

		if (node is EnumDeclarationSyntax enumDeclaration)
		{
			var rewrittenVariants = enumDeclaration.Variants
				.Select(Rewrite)
				.Cast<EnumVariantDeclarationSyntax>()
				.ToList();

			return new EnumDeclarationSyntax(enumDeclaration.Span, enumDeclaration.Name, enumDeclaration.StorageType, rewrittenVariants, enumDeclaration.Attributes, enumDeclaration.Visibility)
			{
				IsBuiltin = enumDeclaration.IsBuiltin,
				BuiltinSpan = enumDeclaration.BuiltinSpan
			};
		}

		if (node is EnumVariantDeclarationSyntax enumVariant)
		{
			var rewrittenValue = enumVariant.Value != null
				? (ExpressionSyntax)Rewrite(enumVariant.Value)
				: null;

			return new EnumVariantDeclarationSyntax(enumVariant.Span, enumVariant.Name, rewrittenValue);
		}

		if (node is SwitchStatementSyntax switchStatement)
		{
			var condition = (ExpressionSyntax)Rewrite(switchStatement.Expression);
			var rewrittenCases = switchStatement.Cases
				.Select(switchCase => new SwitchCaseSyntax(
					switchCase.Span,
					switchCase.VariantName,
					switchCase.VariableName,
					switchCase.IsDefault,
					switchCase.Body
						.Select(Rewrite)
						.ToList()))
				.ToList();

			return new SwitchStatementSyntax(switchStatement.Span, condition, rewrittenCases);
		}

		return node;
	}

	/// <summary>
	/// Rewrites a parameter declaration while preserving its imported default contract.
	/// </summary>
	private ParameterSyntax RewriteParameter(ParameterSyntax parameter)
	{
		var rewrittenDefault = parameter.DefaultValue is { } defaultValue
			? (ExpressionSyntax)Rewrite(defaultValue)
			: null;

		return new ParameterSyntax(parameter.Span, parameter.Type, parameter.Name, parameter.Attributes, rewrittenDefault)
		{
			ImportedDefault = parameter.ImportedDefault
		};
	}
}
