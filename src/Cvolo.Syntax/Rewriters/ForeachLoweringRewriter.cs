using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Source-level expansion of array/slice <c>foreach</c> loops into the cached-length index
/// <c>for</c> loop the LLVM emitter would otherwise synthesize (EmitForEachArray /
/// EmitForEachSlice). Runs after binding so the binder-stamped
/// <see cref="ForEachStatementSyntax.EnumeratorTypeName"/> and
/// <see cref="ForEachStatementSyntax.ArraySize"/> fields distinguish arrays/slices from
/// enumerator-based iterators:
/// — static arrays bound the loop with the compile-time element count (a literal);
/// — slices/heap arrays bound it with the cached <c>collection.Length</c>;
/// — enumerator-based foreach is kept as-is (stamps preserved) for the emitter to expand.
/// </summary>
/// <remarks>
/// IMPORTANT: this pass runs POST-binding, so existing expression nodes are never rebuilt —
/// semantic caches are keyed by syntax-node identity. Only statement/declaration containers and the
/// foreach node itself are rebuilt. The small index-loop binary nodes synthesized by this pass are new
/// by definition and are registered through the supplied callback before code generation.
/// </remarks>
public sealed class ForeachLoweringRewriter : AstRewriterBase
{
	/// <summary>
	/// Callback that registers each synthesized index-loop binary node with the semantic layer.
	/// </summary>
	private readonly Action<BinaryExpressionSyntax>? _registerSynthesizedBinary;

	/// <summary>
	/// Callback that transfers callable binding to a rebuilt function declaration.
	/// </summary>
	private readonly Action<FunctionDeclarationSyntax, FunctionDeclarationSyntax>? _transferCallableBinding;

	/// <summary>
	/// Callback that transfers constructor binding to a rebuilt constructor declaration.
	/// </summary>
	private readonly Action<ConstructorDeclarationSyntax, ConstructorDeclarationSyntax>? _transferConstructorBinding;

	/// <summary>
	/// Callback that resolves the executable form of a try statement, when available.
	/// </summary>
	private readonly Func<TryStatementSyntax, BlockStatementSyntax?>? _getExecutableTry;

	/// <summary>
	/// Callback that resolves executable statements for a catch seam statement, when available.
	/// </summary>
	private readonly Func<SyntaxNode, IReadOnlyList<SyntaxNode>?>? _getExecutableCatchStatements;

	/// <summary>
	/// Callback that records a rebuilt declaration's execution origin.
	/// </summary>
	private readonly Action<SyntaxNode, SyntaxNode>? _recordExecutionDeclaration;

	/// <summary>
	/// Counter used to give lowered foreach temporaries unique names.
	/// </summary>
	private int _counter;

	/// <summary>
	/// Creates the post-binding foreach lowering. The optional callback is invoked for every binary
	/// expression synthesized by this pass so the semantic layer can attach a canonical binding before
	/// LLVM emission consumes the rewritten tree.
	/// </summary>
	public ForeachLoweringRewriter(
		Action<BinaryExpressionSyntax>? registerSynthesizedBinary = null,
		Action<FunctionDeclarationSyntax, FunctionDeclarationSyntax>? transferCallableBinding = null,
		Action<ConstructorDeclarationSyntax, ConstructorDeclarationSyntax>? transferConstructorBinding = null,
		Func<TryStatementSyntax, BlockStatementSyntax?>? getExecutableTry = null,
		Func<SyntaxNode, IReadOnlyList<SyntaxNode>?>? getExecutableCatchStatements = null,
		Action<SyntaxNode, SyntaxNode>? recordExecutionDeclaration = null)
	{
		_registerSynthesizedBinary = registerSynthesizedBinary;
		_transferCallableBinding = transferCallableBinding;
		_transferConstructorBinding = transferConstructorBinding;
		_getExecutableTry = getExecutableTry;
		_getExecutableCatchStatements = getExecutableCatchStatements;
		_recordExecutionDeclaration = recordExecutionDeclaration;
	}

	/// <summary>
	/// Lowers eligible foreach loops and rewrites containers while preserving bound
	/// expression identities and notifying semantic callbacks for rebuilt nodes.
	/// </summary>
	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is ForEachStatementSyntax forEach && forEach.EnumeratorTypeName is null)
		{
			return LowerForeach(forEach);
		}

		switch (node)
		{
			case TryStatementSyntax attempt:
				return RewriteTryStatement(attempt);
			case CompilationUnitSyntax compilationUnit:
				return RewriteCompilationUnit(compilationUnit);
			case NamespaceDeclarationSyntax namespaceDeclaration:
				return RewriteNamespaceDeclaration(namespaceDeclaration);
			case ExtensionDeclarationSyntax extension:
				return RewriteExtensionDeclaration(extension);
			case OperatorDeclarationSyntax operatorDeclaration:
				return RewriteOperatorDeclaration(operatorDeclaration);
			case FunctionDeclarationSyntax function:
				return RewriteFunctionDeclaration(function);
			case DestructorDeclarationSyntax destructor:
				return RewriteDestructorDeclaration(destructor);
			case ConstructorDeclarationSyntax constructor:
				return RewriteConstructorDeclaration(constructor);
			case BlockStatementSyntax block:
				return RewriteBlock(block);
			case LabeledBlockStatementSyntax labeledBlock:
				return RewriteLabeledBlock(labeledBlock);
			case ForEachStatementSyntax forEachStatement:
				return RewriteForEachStatement(forEachStatement);
			case IfStatementSyntax ifStatement:
				return RewriteIfStatement(ifStatement);
			case WhileStatementSyntax whileStatement:
				return RewriteWhileStatement(whileStatement);
			case ForStatementSyntax forStatement:
				return RewriteForStatement(forStatement);
			case UnsafeBlockStatementSyntax unsafeBlock:
				return RewriteUnsafeBlock(unsafeBlock);
			case SwitchStatementSyntax switchStatement:
				return RewriteSwitchStatement(switchStatement);
			default:
				return node;
		}
	}

	/// <summary>
	/// Rewrites a try statement, using the executable try form when the semantic callback provides one.
	/// </summary>
	private SyntaxNode RewriteTryStatement(TryStatementSyntax attempt)
	{
		if (_getExecutableTry is not null)
		{
			var executable = _getExecutableTry(attempt);
			if (executable is not null)
			{
				return Rewrite(executable);
			}
		}

		var body = (BlockStatementSyntax)Rewrite(attempt.Body);
		var catches = attempt.CatchClauses
			.Select(RewriteCatchClause)
			.ToList();
		var finallyBody = attempt.FinallyBody is { } finallyBlock
			? (BlockStatementSyntax)Rewrite(finallyBlock)
			: null;
		var cleanups = attempt.ErrorExitCleanups
			.ToDictionary(
				entry => entry.Key,
				entry => (BlockStatementSyntax)Rewrite(entry.Value));

		return new TryStatementSyntax(attempt.Span, body, catches, finallyBody, cleanups);
	}

	/// <summary>
	/// Rewrites a catch clause while preserving its header metadata.
	/// </summary>
	private CatchClauseSyntax RewriteCatchClause(CatchClauseSyntax clause)
	{
		return new CatchClauseSyntax(
			clause.Span,
			clause.ErrorTypeName,
			clause.VariantName,
			clause.BindingName,
			clause.IsBare,
			(BlockStatementSyntax)Rewrite(clause.Body));
	}

	/// <summary>
	/// Rewrites a compilation unit and its optional namespace declaration.
	/// </summary>
	private SyntaxNode RewriteCompilationUnit(CompilationUnitSyntax compilationUnit)
	{
		var members = compilationUnit.Members
			.Select(Rewrite)
			.ToList();
		var namespaceDeclaration = compilationUnit.NamespaceDeclaration is not null
			? (NamespaceDeclarationSyntax)Rewrite(compilationUnit.NamespaceDeclaration)
			: null;

		return new CompilationUnitSyntax(
			compilationUnit.Span,
			compilationUnit.Context,
			compilationUnit.Usings,
			namespaceDeclaration,
			members);
	}

	/// <summary>
	/// Rewrites the members of a namespace declaration.
	/// </summary>
	private SyntaxNode RewriteNamespaceDeclaration(NamespaceDeclarationSyntax namespaceDeclaration)
	{
		var members = namespaceDeclaration.Members
			.Select(Rewrite)
			.ToList();

		return new NamespaceDeclarationSyntax(namespaceDeclaration.Span, namespaceDeclaration.Name, namespaceDeclaration.Usings, members);
	}

	/// <summary>
	/// Rewrites every member of an extension declaration.
	/// </summary>
	private SyntaxNode RewriteExtensionDeclaration(ExtensionDeclarationSyntax extension)
	{
		var methods = extension.Methods
			.Select(Rewrite)
			.Cast<FunctionDeclarationSyntax>()
			.ToList();
		var destructors = extension.Destructors
			.Select(Rewrite)
			.Cast<DestructorDeclarationSyntax>()
			.ToList();
		var constructors = extension.Constructors
			.Select(Rewrite)
			.Cast<ConstructorDeclarationSyntax>()
			.ToList();
		var operators = extension.Operators
			.Select(Rewrite)
			.Cast<OperatorDeclarationSyntax>()
			.ToList();

		return new ExtensionDeclarationSyntax(
			extension.Span,
			extension.ExtendedTypeName,
			methods,
			destructors,
			constructors,
			extension.GenericParameters,
			extension.ConformsTo,
			extension.Visibility,
			extension.GenericParameterDefaults,
			nameSpan: extension.NameSpan,
			conformsToSpan: extension.ConformsToSpan,
			operators: operators,
			genericParameterConstraints: extension.GenericParameterConstraints);
	}

	/// <summary>
	/// Rewrites an operator declaration and records its rebuilt execution origin.
	/// </summary>
	private SyntaxNode RewriteOperatorDeclaration(OperatorDeclarationSyntax operatorDeclaration)
	{
		var body = (BlockStatementSyntax)Rewrite(operatorDeclaration.Body!);
		var rewritten = new OperatorDeclarationSyntax(
			operatorDeclaration.Span,
			operatorDeclaration.ReturnType,
			operatorDeclaration.Operator,
			operatorDeclaration.OperatorToken,
			operatorDeclaration.IsUnary,
			operatorDeclaration.Parameters,
			body,
			operatorDeclaration.Attributes,
			operatorDeclaration.SyntacticVisibility,
			operatorDeclaration.OperatorSpan,
			operatorDeclaration.ReturnTypeSpan)
		{
			HasSyntaxError = operatorDeclaration.HasSyntaxError
		};
		_recordExecutionDeclaration?.Invoke(operatorDeclaration, rewritten);

		return rewritten;
	}

	/// <summary>
	/// Rewrites a function declaration, applying the defer pass first when its body
	/// contains defers, and transfers callable and execution metadata to the rebuilt node.
	/// </summary>
	private SyntaxNode RewriteFunctionDeclaration(FunctionDeclarationSyntax function)
	{
		var source = function;

		if (function.Body is not null && ContainsDefer(function.Body))
		{
			var deferred = (FunctionDeclarationSyntax)new DeferRewriter(new DiagnosticBag(), new CompilationContext(string.Empty, string.Empty)).Rewrite(function);
			function = new FunctionDeclarationSyntax(
				function.Span,
				function.ReturnType,
				function.Name,
				function.GenericParameters,
				function.Parameters,
				deferred.Body ?? function.Body,
				function.Attributes,
				function.Modifier,
				function.Receiver,
				function.Visibility,
				function.NameSpan,
				function.ReturnTypeSpan,
				callingConvention: function.CallingConvention,
				bindingKind: function.BindingKind,
				genericParameterConstraints: function.GenericParameterConstraints,
				genericParameterDefaults: function.GenericParameterDefaults)
			{
				IsBuiltin = function.IsBuiltin,
				BuiltinSpan = function.BuiltinSpan
			};
		}

		var body = function.Body is not null ? (BlockStatementSyntax)Rewrite(function.Body) : null;
		var rewritten = new FunctionDeclarationSyntax(
			source.Span,
			source.ReturnType,
			source.Name,
			source.GenericParameters,
			source.Parameters,
			body!,
			source.Attributes,
			source.Modifier,
			source.Receiver,
			source.Visibility,
			source.NameSpan,
			source.ReturnTypeSpan,
			callingConvention: source.CallingConvention,
			bindingKind: source.BindingKind,
			genericParameterConstraints: source.GenericParameterConstraints,
			genericParameterDefaults: source.GenericParameterDefaults)
		{
			IsBuiltin = source.IsBuiltin,
			BuiltinSpan = source.BuiltinSpan
		};
		_transferCallableBinding?.Invoke(source, rewritten);
		_recordExecutionDeclaration?.Invoke(source, rewritten);

		return rewritten;
	}

	/// <summary>
	/// Rewrites a destructor declaration and records its rebuilt execution origin.
	/// </summary>
	private SyntaxNode RewriteDestructorDeclaration(DestructorDeclarationSyntax destructor)
	{
		var body = (BlockStatementSyntax)Rewrite(destructor.Body);
		var rewritten = new DestructorDeclarationSyntax(
			destructor.Span,
			destructor.StructName,
			body,
			destructor.Attributes,
			destructor.Visibility)
		{
			IsBuiltin = destructor.IsBuiltin,
			IsDeclarationOnly = destructor.IsDeclarationOnly,
			BuiltinSpan = destructor.BuiltinSpan
		};
		_recordExecutionDeclaration?.Invoke(destructor, rewritten);

		return rewritten;
	}

	/// <summary>
	/// Rewrites a constructor declaration and transfers constructor and execution metadata.
	/// </summary>
	private SyntaxNode RewriteConstructorDeclaration(ConstructorDeclarationSyntax constructor)
	{
		var body = (BlockStatementSyntax)Rewrite(constructor.Body);
		var rewritten = new ConstructorDeclarationSyntax(
			constructor.Span,
			constructor.StructName,
			constructor.Parameters,
			body,
			constructor.ConstructorArguments,
			constructor.ConstructorInitializerSpan,
			constructor.Attributes,
			constructor.SyntacticVisibility,
			writtenConstructorArgumentCount: constructor.WrittenConstructorArgumentCount)
		{
			IsBuiltin = constructor.IsBuiltin,
			IsDeclarationOnly = constructor.IsDeclarationOnly,
			BuiltinSpan = constructor.BuiltinSpan
		};
		_transferConstructorBinding?.Invoke(constructor, rewritten);
		_recordExecutionDeclaration?.Invoke(constructor, rewritten);

		return rewritten;
	}

	/// <summary>
	/// Rewrites block statements, expanding executable catch statements when the callback provides them.
	/// </summary>
	private SyntaxNode RewriteBlock(BlockStatementSyntax block)
	{
		var statements = block.Statements
			.SelectMany(RewriteBlockStatement)
			.ToList();

		return new BlockStatementSyntax(block.Span, statements)
		{
			DeferredAction = block.DeferredAction,
			IsDeferRegistration = block.IsDeferRegistration,
			IsFinallyExitCopy = block.IsFinallyExitCopy,
			CleanupExit = block.CleanupExit,
			StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
		};
	}

	/// <summary>
	/// Yields the rewritten statements that replace one block statement, using the
	/// executable catch statement list when the semantic callback supplies one.
	/// </summary>
	private IEnumerable<SyntaxNode> RewriteBlockStatement(SyntaxNode statement)
	{
		if (_getExecutableCatchStatements is not null)
		{
			var executableStatements = _getExecutableCatchStatements(statement);
			if (executableStatements is not null)
			{
				foreach (var executableStatement in executableStatements)
				{
					yield return Rewrite(executableStatement);
				}

				yield break;
			}
		}

		yield return Rewrite(statement);
	}

	/// <summary>
	/// Rewrites a labeled block's body.
	/// </summary>
	private SyntaxNode RewriteLabeledBlock(LabeledBlockStatementSyntax labeledBlock)
	{
		var body = (BlockStatementSyntax)Rewrite(labeledBlock.Body);

		return new LabeledBlockStatementSyntax(labeledBlock.Span, labeledBlock.Label, body);
	}

	/// <summary>
	/// Rebuilds an enumerator-based foreach statement while preserving its bound enumerator metadata.
	/// </summary>
	private SyntaxNode RewriteForEachStatement(ForEachStatementSyntax forEach)
	{
		var body = (BlockStatementSyntax)Rewrite(forEach.Body);

		return new ForEachStatementSyntax(
			forEach.Span,
			forEach.BindingKind,
			forEach.ExplicitItemType,
			forEach.ItemName,
			forEach.Collection,
			body,
			forEach.Label)
		{
			ItemTypeName = forEach.ItemTypeName,
			ItemBindingTypeName = forEach.ItemBindingTypeName,
			IsReferenceBinding = forEach.IsReferenceBinding,
			CurrentReturnsReference = forEach.CurrentReturnsReference,
			GetEnumeratorFunctionName = forEach.GetEnumeratorFunctionName,
			MoveNextFunctionName = forEach.MoveNextFunctionName,
			CurrentFunctionName = forEach.CurrentFunctionName,
			EnumeratorTypeName = forEach.EnumeratorTypeName,
			ArraySize = forEach.ArraySize,
			ExecutionOrigin = forEach.ExecutionOrigin ?? forEach
		};
	}

	/// <summary>
	/// Rewrites an if statement's branches, keeping the condition expression unchanged.
	/// </summary>
	private SyntaxNode RewriteIfStatement(IfStatementSyntax ifStatement)
	{
		var elseClause = ifStatement.ElseClause is not null
			? new ElseClauseSyntax(ifStatement.ElseClause.Span, (BlockStatementSyntax)Rewrite(ifStatement.ElseClause.Body))
			: null;

		return new IfStatementSyntax(
			ifStatement.Span,
			ifStatement.Condition,
			Rewrite(ifStatement.ThenStatement),
			elseClause);
	}

	/// <summary>
	/// Rewrites a while statement's body and condition.
	/// </summary>
	private SyntaxNode RewriteWhileStatement(WhileStatementSyntax whileStatement)
	{
		var body = Rewrite(whileStatement.Body);

		return new WhileStatementSyntax(whileStatement.Span, whileStatement.Condition, body, whileStatement.Label);
	}

	/// <summary>
	/// Rewrites a for statement's body and header expressions.
	/// </summary>
	private SyntaxNode RewriteForStatement(ForStatementSyntax forStatement)
	{
		var body = Rewrite(forStatement.Body);

		return new ForStatementSyntax(
			forStatement.Span,
			forStatement.Initializer,
			forStatement.Condition,
			forStatement.Increment,
			body,
			forStatement.Label);
	}

	/// <summary>
	/// Rewrites an unsafe block's body.
	/// </summary>
	private SyntaxNode RewriteUnsafeBlock(UnsafeBlockStatementSyntax unsafeBlock)
	{
		var body = (BlockStatementSyntax)Rewrite(unsafeBlock.Body);

		return new UnsafeBlockStatementSyntax(unsafeBlock.Span, body);
	}

	/// <summary>
	/// Rewrites every switch case of a switch statement.
	/// </summary>
	private SyntaxNode RewriteSwitchStatement(SwitchStatementSyntax switchStatement)
	{
		var cases = switchStatement.Cases
			.Select(RewriteSwitchCase)
			.ToList();

		return new SwitchStatementSyntax(switchStatement.Span, switchStatement.Expression, cases);
	}

	/// <summary>
	/// Rewrites one switch case body as a statement list.
	/// </summary>
	private SwitchCaseSyntax RewriteSwitchCase(SwitchCaseSyntax switchCase)
	{
		var body = switchCase.Body
			.Select(Rewrite)
			.ToList();

		return new SwitchCaseSyntax(switchCase.Span, switchCase.VariantName, switchCase.VariableName, switchCase.IsDefault, body);
	}

	/// <summary>
	/// Checks whether a syntax subtree contains a defer statement.
	/// </summary>
	private static bool ContainsDefer(SyntaxNode node)
	{
		if (node is DeferStatementSyntax)
		{
			return true;
		}

		foreach (var child in node.GetChildren())
		{
			if (ContainsDefer(child))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Expands an array/slice foreach into a cached-length index loop, preserving
	/// the loop binding mode and synthesized-binary registration.
	/// </summary>
	private SyntaxNode LowerForeach(ForEachStatementSyntax forEach)
	{
		var span = forEach.Span;
		var indexName = $"__fe_i{_counter}";
		var lengthName = $"__fe_len{_counter}";
		_counter++;

		var indexId = new IdentifierExpressionSyntax(span, indexName);
		var lengthId = new IdentifierExpressionSyntax(span, lengthName);
		var zero = new IntegerLiteralExpressionSyntax(span, 0);
		var one = new IntegerLiteralExpressionSyntax(span, 1);

		var indexedElement = new IndexExpressionSyntax(span, forEach.Collection, indexId);

		var isRefBinding = forEach.BindingKind == ForEachVariableKind.RefVar;
		var itemDecl = new VariableDeclarationSyntax(
			span,
			isMutable: forEach.BindingKind == ForEachVariableKind.Var,
			type: isRefBinding ? "refvar" : forEach.ExplicitItemType,
			name: forEach.ItemName,
			initializer: isRefBinding
				? new BorrowExpressionSyntax(span, indexedElement, isMutable: true)
				: indexedElement);

		var bodyStatements = new List<SyntaxNode> { itemDecl };
		bodyStatements.AddRange(forEach.Body.Statements.Select(Rewrite));

		ExpressionSyntax lengthExpr = forEach.ArraySize is int arraySize
			? new IntegerLiteralExpressionSyntax(span, (ulong)arraySize)
			: new MemberAccessExpressionSyntax(span, forEach.Collection, "Length");

		var lengthDecl = new VariableDeclarationSyntax(span, isMutable: false, "int", lengthName, lengthExpr);
		var condition = SynthesizeBinary(span, indexId, "<", lengthId);
		var incrementValue = SynthesizeBinary(span, indexId, "+", one);
		var increment = SynthesizeBinary(span, indexId, "=", incrementValue);
		var forLoop = new ForStatementSyntax(
			span,
			new VariableDeclarationSyntax(span, isMutable: true, "int", indexName, zero),
			condition,
			increment,
			new BlockStatementSyntax(span, bodyStatements),
			forEach.Label);

		return new BlockStatementSyntax(span, new List<SyntaxNode> { lengthDecl, forLoop });
	}

	/// <summary>
	/// Creates a synthesized binary expression and notifies the semantic registration callback.
	/// </summary>
	private BinaryExpressionSyntax SynthesizeBinary(TextSpan span, ExpressionSyntax left, string @operator, ExpressionSyntax right)
	{
		var binary = new BinaryExpressionSyntax(span, left, @operator, right);
		_registerSynthesizedBinary?.Invoke(binary);

		return binary;
	}
}
