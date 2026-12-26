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
	private readonly Action<BinaryExpressionSyntax>? _registerSynthesizedBinary;
	private readonly Action<FunctionDeclarationSyntax, FunctionDeclarationSyntax>? _transferCallableBinding;
	private readonly Action<ConstructorDeclarationSyntax, ConstructorDeclarationSyntax>? _transferConstructorBinding;
	private readonly Func<TryStatementSyntax, BlockStatementSyntax?>? _getExecutableTry;
	private readonly Func<SyntaxNode, IReadOnlyList<SyntaxNode>?>? _getExecutableCatchStatements;
	private readonly Action<SyntaxNode, SyntaxNode>? _recordExecutionDeclaration;
	private int _counter;

	/// <summary>
	/// Creates the post-binding foreach lowering. The optional callback is invoked for every binary
	/// expression synthesized by this pass so the semantic layer can attach a canonical binding before
	/// LLVM emission consumes the rewritten tree.
	/// </summary>
	public ForeachLoweringRewriter(Action<BinaryExpressionSyntax>? registerSynthesizedBinary = null, Action<FunctionDeclarationSyntax, FunctionDeclarationSyntax>? transferCallableBinding = null, Action<ConstructorDeclarationSyntax, ConstructorDeclarationSyntax>? transferConstructorBinding = null, Func<TryStatementSyntax, BlockStatementSyntax?>? getExecutableTry = null, Func<SyntaxNode, IReadOnlyList<SyntaxNode>?>? getExecutableCatchStatements = null, Action<SyntaxNode, SyntaxNode>? recordExecutionDeclaration = null)
	{
		_registerSynthesizedBinary = registerSynthesizedBinary;
		_transferCallableBinding = transferCallableBinding;
		_transferConstructorBinding = transferConstructorBinding;
		_getExecutableTry = getExecutableTry;
		_getExecutableCatchStatements = getExecutableCatchStatements;
		_recordExecutionDeclaration = recordExecutionDeclaration;
	}

	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is ForEachStatementSyntax forEach && forEach.EnumeratorTypeName is null)
		{
			return LowerForeach(forEach);
		}

		switch (node)
		{
			case TryStatementSyntax attempt when _getExecutableTry is not null && _getExecutableTry(attempt) is { } executable:
				return Rewrite(executable);

			case TryStatementSyntax attempt:
				{
					var body = (BlockStatementSyntax)Rewrite(attempt.Body);
					var catches = attempt.CatchClauses.Select(clause =>
						new CatchClauseSyntax(clause.Span, clause.ErrorTypeName, clause.VariantName, clause.BindingName, clause.IsBare,
							(BlockStatementSyntax)Rewrite(clause.Body))).ToList();
					var finallyBody = attempt.FinallyBody is { } finallyBlock ? (BlockStatementSyntax)Rewrite(finallyBlock) : null;
					var cleanups = attempt.ErrorExitCleanups.ToDictionary(pair => pair.Key,
						pair => (BlockStatementSyntax)Rewrite(pair.Value));
					return new TryStatementSyntax(attempt.Span, body, catches, finallyBody, cleanups);
				}

			case CompilationUnitSyntax compilationUnit:
				{
					var members = compilationUnit.Members.Select(Rewrite).ToList();
					var ns = compilationUnit.NamespaceDeclaration != null
						? (NamespaceDeclarationSyntax)Rewrite(compilationUnit.NamespaceDeclaration)
						: null;
					return new CompilationUnitSyntax(compilationUnit.Span, compilationUnit.Context, compilationUnit.Usings, ns, members);
				}

			case NamespaceDeclarationSyntax ns:
				{
					var members = ns.Members.Select(Rewrite).ToList();
					return new NamespaceDeclarationSyntax(ns.Span, ns.Name, ns.Usings, members);
				}

			case ExtensionDeclarationSyntax ext:
				{
					var methods = ext.Methods.Select(Rewrite).Cast<FunctionDeclarationSyntax>().ToList();
					var destructors = ext.Destructors.Select(Rewrite).Cast<DestructorDeclarationSyntax>().ToList();
					var constructors = ext.Constructors.Select(Rewrite).Cast<ConstructorDeclarationSyntax>().ToList();
					var operators = ext.Operators.Select(Rewrite).Cast<OperatorDeclarationSyntax>().ToList();
					return new ExtensionDeclarationSyntax(ext.Span, ext.ExtendedTypeName, methods, destructors, constructors, ext.GenericParameters, ext.ConformsTo, ext.Visibility, ext.GenericParameterDefaults, nameSpan: ext.NameSpan, conformsToSpan: ext.ConformsToSpan, operators: operators, genericParameterConstraints: ext.GenericParameterConstraints);
				}

			case OperatorDeclarationSyntax op:
				{
					var body = (BlockStatementSyntax)Rewrite(op.Body!);
					var rewritten = new OperatorDeclarationSyntax(op.Span, op.ReturnType, op.Operator, op.OperatorToken, op.IsUnary, op.Parameters, body, op.Attributes, op.SyntacticVisibility, op.OperatorSpan, op.ReturnTypeSpan)
					{
						HasSyntaxError = op.HasSyntaxError
					};
					_recordExecutionDeclaration?.Invoke(op, rewritten);
					return rewritten;
				}

			case FunctionDeclarationSyntax func:
				{
					var source = func;
					if (func.Body is not null && ContainsDefer(func.Body))
					{
						var deferred = (FunctionDeclarationSyntax)new DeferRewriter(new DiagnosticBag(), new CompilationContext(string.Empty, string.Empty)).Rewrite(func);
						func = new FunctionDeclarationSyntax(func.Span, func.ReturnType, func.Name, func.GenericParameters, func.Parameters, deferred.Body ?? func.Body, func.Attributes, func.Modifier, func.Receiver, func.Visibility, func.NameSpan, func.ReturnTypeSpan, callingConvention: func.CallingConvention, bindingKind: func.BindingKind, genericParameterConstraints: func.GenericParameterConstraints, genericParameterDefaults: func.GenericParameterDefaults)
						{
							IsBuiltin = func.IsBuiltin,
							BuiltinSpan = func.BuiltinSpan
						};
					}

					var body = func.Body != null ? (BlockStatementSyntax)Rewrite(func.Body) : null;
					var rewritten = new FunctionDeclarationSyntax(source.Span, source.ReturnType, source.Name, source.GenericParameters, source.Parameters, body!, source.Attributes, source.Modifier, source.Receiver, source.Visibility, source.NameSpan, source.ReturnTypeSpan, callingConvention: source.CallingConvention, bindingKind: source.BindingKind, genericParameterConstraints: source.GenericParameterConstraints, genericParameterDefaults: source.GenericParameterDefaults)
					{
						IsBuiltin = source.IsBuiltin,
						BuiltinSpan = source.BuiltinSpan
					};
					_transferCallableBinding?.Invoke(source, rewritten);
					_recordExecutionDeclaration?.Invoke(source, rewritten);
					return rewritten;
				}

			case DestructorDeclarationSyntax dtor:
				{
					var body = (BlockStatementSyntax)Rewrite(dtor.Body);
					var rewritten = new DestructorDeclarationSyntax(dtor.Span, dtor.StructName, body, dtor.Attributes, dtor.Visibility)
					{
						IsBuiltin = dtor.IsBuiltin,
						IsDeclarationOnly = dtor.IsDeclarationOnly,
						BuiltinSpan = dtor.BuiltinSpan
					};
					_recordExecutionDeclaration?.Invoke(dtor, rewritten);
					return rewritten;
				}

			case ConstructorDeclarationSyntax ctor:
				{
					var body = (BlockStatementSyntax)Rewrite(ctor.Body);
					var rewritten = new ConstructorDeclarationSyntax(ctor.Span, ctor.StructName, ctor.Parameters, body, ctor.ConstructorArguments, ctor.ConstructorInitializerSpan, ctor.Attributes, ctor.SyntacticVisibility, writtenConstructorArgumentCount: ctor.WrittenConstructorArgumentCount)
					{
						IsBuiltin = ctor.IsBuiltin,
						IsDeclarationOnly = ctor.IsDeclarationOnly,
						BuiltinSpan = ctor.BuiltinSpan
					};
					_transferConstructorBinding?.Invoke(ctor, rewritten);
					_recordExecutionDeclaration?.Invoke(ctor, rewritten);
					return rewritten;
				}

			case BlockStatementSyntax block:
				{
					var statements = block.Statements.SelectMany(statement => (_getExecutableCatchStatements?.Invoke(statement) ?? [statement]).Select(Rewrite)).ToList();
					return new BlockStatementSyntax(block.Span, statements)
					{
						DeferredAction = block.DeferredAction,
						IsDeferRegistration = block.IsDeferRegistration,
						IsFinallyExitCopy = block.IsFinallyExitCopy,
						CleanupExit = block.CleanupExit,
						StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
					};
				}

			case LabeledBlockStatementSyntax labeled:
				{
					var body = (BlockStatementSyntax)Rewrite(labeled.Body);
					return new LabeledBlockStatementSyntax(labeled.Span, labeled.Label, body);
				}

			case ForEachStatementSyntax fe:
				{
					var body = (BlockStatementSyntax)Rewrite(fe.Body);
					var rebuilt = new ForEachStatementSyntax(fe.Span, fe.BindingKind, fe.ExplicitItemType, fe.ItemName, fe.Collection, body, fe.Label)
					{
						ItemTypeName = fe.ItemTypeName,
						ItemBindingTypeName = fe.ItemBindingTypeName,
						IsReferenceBinding = fe.IsReferenceBinding,
						CurrentReturnsReference = fe.CurrentReturnsReference,
						GetEnumeratorFunctionName = fe.GetEnumeratorFunctionName,
						MoveNextFunctionName = fe.MoveNextFunctionName,
						CurrentFunctionName = fe.CurrentFunctionName,
						EnumeratorTypeName = fe.EnumeratorTypeName,
						ArraySize = fe.ArraySize,
						ExecutionOrigin = fe.ExecutionOrigin ?? fe
					};
					return rebuilt;
				}

			case IfStatementSyntax ifStmt:
				{
					var elseClause = ifStmt.ElseClause != null
						? new ElseClauseSyntax(ifStmt.ElseClause.Span, (BlockStatementSyntax)Rewrite(ifStmt.ElseClause.Body))
						: null;
					return new IfStatementSyntax(ifStmt.Span, ifStmt.Condition, Rewrite(ifStmt.ThenStatement), elseClause);
				}

			case WhileStatementSyntax whileStmt:
				{
					var body = Rewrite(whileStmt.Body);
					return new WhileStatementSyntax(whileStmt.Span, whileStmt.Condition, body, whileStmt.Label);
				}

			case ForStatementSyntax forStmt:
				{
					var body = Rewrite(forStmt.Body);
					return new ForStatementSyntax(forStmt.Span, forStmt.Initializer, forStmt.Condition, forStmt.Increment, body, forStmt.Label);
				}

			case UnsafeBlockStatementSyntax unsafeBlock:
				{
					var body = (BlockStatementSyntax)Rewrite(unsafeBlock.Body);
					return new UnsafeBlockStatementSyntax(unsafeBlock.Span, body);
				}

			case SwitchStatementSyntax sw:
				{
					var cases = sw.Cases
						.Select(c => new SwitchCaseSyntax(c.Span, c.VariantName, c.VariableName, c.IsDefault, c.Body.Select(Rewrite).ToList()))
						.ToList();
					return new SwitchStatementSyntax(sw.Span, sw.Expression, cases);
				}

			default:
				return node;
		}
	}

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

	private BinaryExpressionSyntax SynthesizeBinary(TextSpan span, ExpressionSyntax left, string @operator, ExpressionSyntax right)
	{
		var binary = new BinaryExpressionSyntax(span, left, @operator, right);
		_registerSynthesizedBinary?.Invoke(binary);
		return binary;
	}
}
