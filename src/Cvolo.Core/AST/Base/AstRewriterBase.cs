using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Core.AST.Base;

public abstract class AstRewriterBase
{
	public virtual SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is CompilationUnitSyntax compilationUnit)
		{
			var rewrittenMembers = compilationUnit.Members.Select(Rewrite).ToList();
			return new CompilationUnitSyntax(
				compilationUnit.Span,
				compilationUnit.Context,
				compilationUnit.Usings,
				compilationUnit.NamespaceDeclaration != null ? (NamespaceDeclarationSyntax)Rewrite(compilationUnit.NamespaceDeclaration) : null,
				rewrittenMembers
			);
		}

		if (node is NamespaceDeclarationSyntax ns)
		{
			var rewrittenMembers = ns.Members.Select(Rewrite).ToList();
			return new NamespaceDeclarationSyntax(ns.Span, ns.Name, ns.Usings, rewrittenMembers);
		}

		if (node is ExtensionDeclarationSyntax extDecl)
		{
			var rewrittenMethods = extDecl.Methods.Select(Rewrite).Cast<FunctionDeclarationSyntax>().ToList();
			var rewrittenDestructors = extDecl.Destructors.Select(Rewrite).Cast<DestructorDeclarationSyntax>().ToList();
			var rewrittenConstructors = extDecl.Constructors.Select(Rewrite).Cast<ConstructorDeclarationSyntax>().ToList();
			var rewrittenOperators = extDecl.Operators.Select(Rewrite).Cast<OperatorDeclarationSyntax>().ToList();
			return new ExtensionDeclarationSyntax(extDecl.Span, extDecl.ExtendedTypeName, rewrittenMethods, rewrittenDestructors, rewrittenConstructors, extDecl.GenericParameters, extDecl.ConformsTo, extDecl.Visibility, extDecl.GenericParameterDefaults, nameSpan: extDecl.NameSpan, conformsToSpan: extDecl.ConformsToSpan, operators: rewrittenOperators, genericParameterConstraints: extDecl.GenericParameterConstraints);
		}

		if (node is OperatorDeclarationSyntax op)
		{
			var rewrittenBody = op.Body is not null ? (BlockStatementSyntax)Rewrite(op.Body) : null;
			return new OperatorDeclarationSyntax(op.Span, op.ReturnType, op.Operator, op.OperatorToken, op.IsUnary, op.Parameters, rewrittenBody!, op.Attributes, op.SyntacticVisibility, op.OperatorSpan, op.ReturnTypeSpan)
			{
				HasSyntaxError = op.HasSyntaxError
			};
		}

		if (node is InterfaceDeclarationSyntax interfaceDecl)
		{
			var rewrittenMembers = interfaceDecl.Members.Select(Rewrite).Cast<InterfaceMethodDeclarationSyntax>().ToList();
			return new InterfaceDeclarationSyntax(interfaceDecl.Span, interfaceDecl.Name, interfaceDecl.GenericParameters, rewrittenMembers, interfaceDecl.Bases, interfaceDecl.Constraint, interfaceDecl.Attributes, interfaceDecl.Visibility);
		}

		if (node is InterfaceMethodDeclarationSyntax interfaceMember)
		{
			var rewrittenParams = interfaceMember.Parameters.Select(RewriteParameter).ToList();
			return new InterfaceMethodDeclarationSyntax(interfaceMember.Span, interfaceMember.ReturnType, interfaceMember.Name, rewrittenParams);
		}

		if (node is ProtocolDeclarationSyntax protocolDecl)
		{
			var rewrittenMembers = protocolDecl.Members.Select(Rewrite).Cast<ProtocolMethodDeclarationSyntax>().ToList();
			return new ProtocolDeclarationSyntax(protocolDecl.Span, protocolDecl.Name, protocolDecl.GenericParameters, rewrittenMembers, protocolDecl.Bases, protocolDecl.Constraint, protocolDecl.Attributes, protocolDecl.Visibility);
		}

		if (node is ProtocolMethodDeclarationSyntax protocolMember)
		{
			var rewrittenParams = protocolMember.Parameters.Select(RewriteParameter).ToList();
			return new ProtocolMethodDeclarationSyntax(protocolMember.Span, protocolMember.ReturnType, protocolMember.Name, rewrittenParams);
		}

		if (node is FunctionDeclarationSyntax func)
		{
			var rewrittenBody = func.Body != null ? (BlockStatementSyntax)Rewrite(func.Body) : null;
			var rewrittenParams = func.Parameters.Select(RewriteParameter).ToList();
			return new FunctionDeclarationSyntax(func.Span, func.ReturnType, func.Name, func.GenericParameters, rewrittenParams, rewrittenBody, func.Attributes, func.Modifier, func.Receiver, func.Visibility, callingConvention: func.CallingConvention, bindingKind: func.BindingKind, genericParameterConstraints: func.GenericParameterConstraints, genericParameterDefaults: func.GenericParameterDefaults)
			{
				IsBuiltin = func.IsBuiltin,
				BuiltinSpan = func.BuiltinSpan
			};
		}

		if (node is DelegateBlockDeclarationSyntax delegateBlock)
		{
			var rewrittenDelegates = delegateBlock.Delegates.Select(Rewrite).Cast<DelegateDeclarationSyntax>().ToList();
			return new DelegateBlockDeclarationSyntax(delegateBlock.Span, delegateBlock.CallingConvention, rewrittenDelegates);
		}

		if (node is DelegateDeclarationSyntax delegateDecl)
		{
			var rewrittenParams = delegateDecl.Parameters.Select(RewriteParameter).ToList();
			return new DelegateDeclarationSyntax(delegateDecl.Span, delegateDecl.ReturnType, delegateDecl.Name, delegateDecl.GenericParameters, rewrittenParams, delegateDecl.SyntacticVisibility, delegateDecl.IsNative, delegateDecl.CallingConvention);
		}

		if (node is LambdaExpressionSyntax lam)
		{
			var rewrittenParams = lam.Parameters.Select(p => new LambdaParameterSyntax(p.Span, p.Name, p.ExplicitType)).ToList();
			var rewrittenExprBody = lam.ExpressionBody != null ? (ExpressionSyntax)Rewrite(lam.ExpressionBody) : null;
			var rewrittenBlockBody = lam.BlockBody != null ? (BlockStatementSyntax)Rewrite(lam.BlockBody) : null;
			return new LambdaExpressionSyntax(lam.Span, lam.CaptureMode, rewrittenParams, lam.BodyKind, rewrittenExprBody, rewrittenBlockBody);
		}

		if (node is DestructorDeclarationSyntax dtor)
		{
			var rewrittenDtorBody = (BlockStatementSyntax)Rewrite(dtor.Body);
			return new DestructorDeclarationSyntax(dtor.Span, dtor.StructName, rewrittenDtorBody, dtor.Attributes, dtor.Visibility)
			{
				IsBuiltin = dtor.IsBuiltin,
				IsDeclarationOnly = dtor.IsDeclarationOnly,
				BuiltinSpan = dtor.BuiltinSpan
			};
		}

		if (node is GlobalVariableDeclarationSyntax globalDecl)
		{
			var rewrittenInit = globalDecl.Initializer != null ? (ExpressionSyntax)Rewrite(globalDecl.Initializer) : null;
			return new GlobalVariableDeclarationSyntax(globalDecl.Span, globalDecl.Type, globalDecl.Name, rewrittenInit, globalDecl.IsMutable, globalDecl.Visibility, globalDecl.Attributes, globalDecl.IsForeign, globalDecl.CallingConvention);
		}

		if (node is ConstructorDeclarationSyntax ctor)
		{
			var rewrittenCtorParams = ctor.Parameters.Select(RewriteParameter).ToList();
			var rewrittenCtorBody = (BlockStatementSyntax)Rewrite(ctor.Body);

			IReadOnlyList<ExpressionSyntax>? rewrittenCtorArgs = null;
			if (ctor.ConstructorArguments is not null)
			{
				rewrittenCtorArgs = ctor.ConstructorArguments.Select(a => (ExpressionSyntax)Rewrite(a)).ToList();
			}

			return new ConstructorDeclarationSyntax(
				ctor.Span,
				ctor.StructName,
				rewrittenCtorParams,
				rewrittenCtorBody,
				constructorArguments: rewrittenCtorArgs,
				constructorInitializerSpan: ctor.ConstructorInitializerSpan,
				attributes: ctor.Attributes,
				visibility: ctor.SyntacticVisibility,
				writtenConstructorArgumentCount: ctor.WrittenConstructorArgumentCount)
			{
				IsBuiltin = ctor.IsBuiltin,
				IsDeclarationOnly = ctor.IsDeclarationOnly,
				BuiltinSpan = ctor.BuiltinSpan
			};
		}

		if (node is BlockStatementSyntax block)
		{
			var rewrittenStatements = block.Statements.Select(Rewrite).ToList();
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

		if (node is TryStatementSyntax tryStmt)
		{
			var rewrittenBody = (BlockStatementSyntax)Rewrite(tryStmt.Body);
			var rewrittenClauses = tryStmt.CatchClauses.Select(c => new CatchClauseSyntax(c.Span, c.ErrorTypeName, c.VariantName, c.BindingName, c.IsBare, (BlockStatementSyntax)Rewrite(c.Body))).ToList();
			var rewrittenFinally = tryStmt.FinallyBody is { } finallyBody ? (BlockStatementSyntax)Rewrite(finallyBody) : null;
			var cleanups = tryStmt.ErrorExitCleanups.ToDictionary(pair => pair.Key, pair => (BlockStatementSyntax)Rewrite(pair.Value));
			return new TryStatementSyntax(tryStmt.Span, rewrittenBody, rewrittenClauses, rewrittenFinally, cleanups);
		}

		if (node is CatchExpressionSyntax catchExpr)
		{
			var operand = (ExpressionSyntax)Rewrite(catchExpr.Operand);
			var fallback = catchExpr.Fallback != null ? (ExpressionSyntax)Rewrite(catchExpr.Fallback) : null;
			var lambda = catchExpr.Lambda != null
				? new CatchLambdaExpressionSyntax(catchExpr.Lambda.Span, catchExpr.Lambda.ErrorName, (BlockStatementSyntax)Rewrite(catchExpr.Lambda.Body))
				: null;
			return new CatchExpressionSyntax(catchExpr.Span, operand, fallback, lambda);
		}

		if (node is ExpressionStatementSyntax exprStmt)
		{
			var rewrittenExpr = (ExpressionSyntax)Rewrite(exprStmt.Expression);
			return new ExpressionStatementSyntax(exprStmt.Span, rewrittenExpr);
		}

		if (node is ReturnStatementSyntax ret)
		{
			var rewrittenExpr = ret.Expression != null ? (ExpressionSyntax)Rewrite(ret.Expression) : null;
			return new ReturnStatementSyntax(ret.Span, rewrittenExpr) { CleanupOrigin = ret.CleanupOrigin };
		}

		if (node is BreakStatementSyntax brk)
			return brk;

		if (node is ContinueStatementSyntax cont)
			return cont;

		if (node is IfStatementSyntax ifStmt)
		{
			var cond = (ExpressionSyntax)Rewrite(ifStmt.Condition);
			var then = Rewrite(ifStmt.ThenStatement);
			var elseClause = ifStmt.ElseClause != null ? new ElseClauseSyntax(ifStmt.ElseClause.Span, (BlockStatementSyntax)Rewrite(ifStmt.ElseClause.Body)) : null;
			return new IfStatementSyntax(ifStmt.Span, cond, then, elseClause);
		}

		if (node is WhileStatementSyntax whileStmt)
		{
			var cond = (ExpressionSyntax)Rewrite(whileStmt.Condition);
			var body = Rewrite(whileStmt.Body);
			return new WhileStatementSyntax(whileStmt.Span, cond, body, whileStmt.Label);
		}

		if (node is ForStatementSyntax forStmt)
		{
			var init = (VariableDeclarationSyntax)Rewrite(forStmt.Initializer);
			var cond = (ExpressionSyntax)Rewrite(forStmt.Condition);
			var inc = (ExpressionSyntax)Rewrite(forStmt.Increment);
			var body = Rewrite(forStmt.Body);
			return new ForStatementSyntax(forStmt.Span, init, cond, inc, body, forStmt.Label);
		}

		if (node is ForEachStatementSyntax forEach)
		{
			var collection = (ExpressionSyntax)Rewrite(forEach.Collection);
			var body = (BlockStatementSyntax)Rewrite(forEach.Body);
			return new ForEachStatementSyntax(forEach.Span, forEach.BindingKind, forEach.ExplicitItemType, forEach.ItemName, collection, body, forEach.Label);
		}

		if (node is VariableDeclarationSyntax varDecl)
		{
			var init = varDecl.Initializer != null ? (ExpressionSyntax)Rewrite(varDecl.Initializer) : null;
			// Preserve the source-level `val` qualifier across every AST rewrite.
			// Dropping it makes nested-field writes through `val` invisible to validation.
			return new VariableDeclarationSyntax(varDecl.Span, varDecl.IsMutable, varDecl.Type,
				varDecl.Name, init, varDecl.IsExplicitVal)
			{
				CleanupOrigin = varDecl.CleanupOrigin,
				IsBareTyped = varDecl.IsBareTyped
			};
		}

		if (node is CallExpressionSyntax call)
		{
			var rewrittenArgs = call.Arguments.Select(Rewrite).Cast<ExpressionSyntax>().ToList();
			return new CallExpressionSyntax(
				call.Span,
				call.FunctionName,
				call.TypeArguments,
				rewrittenArgs,
				call.ArgumentListSpan,
				call.WrittenArgumentCount);
		}

		if (node is BinaryExpressionSyntax bin)
		{
			var left = (ExpressionSyntax)Rewrite(bin.Left);
			var right = (ExpressionSyntax)Rewrite(bin.Right);
			return new BinaryExpressionSyntax(bin.Span, left, bin.Operator, right);
		}

		if (node is UnaryExpressionSyntax unary)
		{
			var operand = (ExpressionSyntax)Rewrite(unary.Operand);
			return new UnaryExpressionSyntax(unary.Span, unary.Operator, operand);
		}

		if (node is IsPatternExpressionSyntax isPat)
		{
			var operand = (ExpressionSyntax)Rewrite(isPat.Operand);
			return new IsPatternExpressionSyntax(isPat.Span, operand, isPat.VariantName, isPat.BoundName);
		}

		if (node is TernaryExpressionSyntax ternary)
		{
			var cond = (ExpressionSyntax)Rewrite(ternary.Condition);
			var then = (ExpressionSyntax)Rewrite(ternary.ThenExpression);
			var elseExpr = (ExpressionSyntax)Rewrite(ternary.ElseExpression);
			return new TernaryExpressionSyntax(ternary.Span, cond, then, elseExpr);
		}

		if (node is CoalesceExpressionSyntax coalesce)
		{
			var left = (ExpressionSyntax)Rewrite(coalesce.Left);
			var right = (ExpressionSyntax)Rewrite(coalesce.Right);
			return new CoalesceExpressionSyntax(coalesce.Span, left, right);
		}

		if (node is OptionalChainExpressionSyntax chain)
		{
			var receiver = (ExpressionSyntax)Rewrite(chain.Receiver);
			IReadOnlyList<ExpressionSyntax>? arguments = chain.Arguments is null
				? null
				: chain.Arguments.Select(argument => (ExpressionSyntax)Rewrite(argument)).ToArray();
			return new OptionalChainExpressionSyntax(chain.Span, receiver, chain.MemberName, arguments);
		}

		if (node is UnsafeBlockStatementSyntax unsafeBlock)
		{
			var rewrittenBody = (BlockStatementSyntax)Rewrite(unsafeBlock.Body);
			return new UnsafeBlockStatementSyntax(unsafeBlock.Span, rewrittenBody);
		}

		if (node is UnionDeclarationSyntax unionDecl)
		{
			var rewrittenFields = unionDecl.Fields.Select(Rewrite).Cast<UnionFieldSyntax>().ToList();
			return new UnionDeclarationSyntax(unionDecl.Span, unionDecl.Name, unionDecl.GenericParameters, rewrittenFields, unionDecl.Attributes, unionDecl.Visibility, unionDecl.GenericParameterDefaults, isUnsafe: unionDecl.IsUnsafe, genericParameterConstraints: unionDecl.GenericParameterConstraints)
			{
				IsBuiltin = unionDecl.IsBuiltin,
				BuiltinSpan = unionDecl.BuiltinSpan
			};
		}

		if (node is UnionFieldSyntax unionField)
		{
			return new UnionFieldSyntax(unionField.Span, unionField.Type, unionField.Name, unionField.SyntacticVisibility);
		}

		if (node is EnumDeclarationSyntax enumDecl)
		{
			var rewrittenVariants = enumDecl.Variants.Select(Rewrite).Cast<EnumVariantDeclarationSyntax>().ToList();
			return new EnumDeclarationSyntax(enumDecl.Span, enumDecl.Name, enumDecl.StorageType, rewrittenVariants, enumDecl.Attributes, enumDecl.Visibility)
			{
				IsBuiltin = enumDecl.IsBuiltin,
				BuiltinSpan = enumDecl.BuiltinSpan
			};
		}

		if (node is EnumVariantDeclarationSyntax enumVariant)
		{
			var rewrittenValue = enumVariant.Value != null ? (ExpressionSyntax)Rewrite(enumVariant.Value) : null;
			return new EnumVariantDeclarationSyntax(enumVariant.Span, enumVariant.Name, rewrittenValue);
		}

		if (node is SwitchStatementSyntax sw)
		{
			var cond = (ExpressionSyntax)Rewrite(sw.Expression);
			var rewrittenCases = sw.Cases.Select(c => new SwitchCaseSyntax(c.Span, c.VariantName, c.VariableName, c.IsDefault, c.Body.Select(Rewrite).ToList())).ToList();
			return new SwitchStatementSyntax(sw.Span, cond, rewrittenCases);
		}

		return node;
	}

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
