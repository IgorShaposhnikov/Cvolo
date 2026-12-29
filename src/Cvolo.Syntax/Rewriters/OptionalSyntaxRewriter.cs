using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Lowers the optional type sugar <c>T?</c> into an explicit <c>Option&lt;T&gt;</c> before binding:
///   - rewrites the type name in every structural position (declarations, parameters, returns, fields),
///   - synthesizes <c>Option&lt;T&gt; { Some: ... }</c> constructions for plain-value initializers and
///     assignments so an implicit value-to-option conversion becomes explicit syntax,
///   - enforces <c>--strict-option</c> (reports an error for any <c>?</c> use) and rejects
///     <c>null</c> initializers on <c>T?</c>-declared variables (safe-code null is forbidden).
/// Interior occurrences (e.g. <c>Option&lt;int?&gt;</c>) and cast/default positions are resolved by
/// <c>BindingContext.ResolveType</c>, which desugars any residual trailing '?' uniformly.
/// </summary>
public sealed class OptionalSyntaxRewriter(bool strictOption, DiagnosticBag diagnostics, CompilationContext fileContext) : AstRewriterBase
{
	/// <summary>
	/// Diagnostic message reported when strict-option mode rejects optional syntax.
	/// </summary>
	private const string OptionalSyntaxDisabledMessage = "Optional syntax '?' is disabled. Use explicit Option<T> type.";

	/// <summary>
	/// Whether optional syntax is rejected instead of lowered.
	/// </summary>
	private readonly bool _strictOption = strictOption;

	/// <summary>
	/// Diagnostic sink for strict-option and invalid optional syntax reports.
	/// </summary>
	private readonly DiagnosticBag _diagnostics = diagnostics;

	/// <summary>
	/// Compilation context attached to reported diagnostics.
	/// </summary>
	private readonly CompilationContext _fileContext = fileContext;

	/// <summary>
	/// Variable name → inner type for in-scope '?'-declared locals (implicit conversions).
	/// </summary>
	private Dictionary<string, string> _optionLocals = [];

	/// <summary>
	/// Variable name → inner type for '?'-declared globals (implicit conversions).
	/// </summary>
	private readonly Dictionary<string, string> _optionGlobals = [];

	/// <summary>
	/// Rewrites structural optional types and implicit value-to-option conversions
	/// while tracking in-scope optional locals across blocks.
	/// </summary>
	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is VariableDeclarationSyntax variableDeclaration)
		{
			return RewriteVariableDeclaration(variableDeclaration);
		}

		if (node is GlobalVariableDeclarationSyntax globalDeclaration)
		{
			return RewriteGlobalDeclaration(globalDeclaration);
		}

		if (node is ParameterSyntax parameter)
		{
			return RewriteParameter(parameter);
		}

		if (node is FunctionDeclarationSyntax function)
		{
			return RewriteFunction(function);
		}

		if (node is ConstructorDeclarationSyntax constructor)
		{
			return RewriteConstructor(constructor);
		}

		if (node is StructDeclarationSyntax structDeclaration)
		{
			return RewriteStruct(structDeclaration);
		}

		if (node is UnionFieldSyntax unionField)
		{
			return RewriteUnionField(unionField);
		}

		if (node is ExtensionDeclarationSyntax extension)
		{
			return RewriteExtension(extension);
		}

		if (node is InterfaceMethodDeclarationSyntax interfaceMethod)
		{
			return RewriteInterfaceMethod(interfaceMethod);
		}

		if (node is ProtocolMethodDeclarationSyntax protocolMethod)
		{
			return RewriteProtocolMethod(protocolMethod);
		}

		if (node is BinaryExpressionSyntax binaryExpression)
		{
			return RewriteBinaryExpression(binaryExpression);
		}

		if (node is BlockStatementSyntax block)
		{
			return RewriteBlock(block);
		}

		return base.Rewrite(node);
	}

	/// <summary>
	/// Rewrites a local declaration's type, optional initializer, and local option mapping.
	/// </summary>
	private SyntaxNode RewriteVariableDeclaration(VariableDeclarationSyntax declaration)
	{
		var rewrittenType = RewriteType(declaration.Type, declaration.Span);
		var rewrittenInitializer = RewriteOptionalInitializer(declaration.Initializer, declaration.Type, rewrittenType);

		TrackLocal(declaration.Name, declaration.Type);

		return new VariableDeclarationSyntax(
			declaration.Span,
			declaration.IsMutable,
			rewrittenType,
			declaration.Name,
			rewrittenInitializer,
			declaration.IsExplicitVal)
		{
			CleanupOrigin = declaration.CleanupOrigin,
			IsBareTyped = declaration.IsBareTyped
		};
	}

	/// <summary>
	/// Rewrites a global declaration's type, optional initializer, and option mapping.
	/// </summary>
	private SyntaxNode RewriteGlobalDeclaration(GlobalVariableDeclarationSyntax declaration)
	{
		var rewrittenType = RewriteType(declaration.Type, declaration.Span);
		var rewrittenInitializer = RewriteOptionalInitializer(declaration.Initializer, declaration.Type, rewrittenType);

		TrackLocal(declaration.Name, declaration.Type);

		return new GlobalVariableDeclarationSyntax(
			declaration.Span,
			rewrittenType,
			declaration.Name,
			rewrittenInitializer,
			declaration.IsMutable,
			declaration.Visibility,
			declaration.Attributes,
			declaration.IsForeign,
			declaration.CallingConvention);
	}

	/// <summary>
	/// Lowers bare defaults and optional root initializers, then recursively rewrites the result.
	/// </summary>
	private ExpressionSyntax? RewriteOptionalInitializer(
		ExpressionSyntax? initializer,
		string? originalType,
		string? rewrittenType)
	{
		var rewrittenInitializer = initializer;

		// Bare 'default' in a typed declaration: 'int x = default;' / 'int? x = default;'
		// lower to the declared type, so 'int? x = default;' becomes default(Option<int>) (None).
		if (rewrittenInitializer is DefaultExpressionSyntax { TypeName: null } bareDefault && rewrittenType is not null)
		{
			rewrittenInitializer = new DefaultExpressionSyntax(bareDefault.Span, rewrittenType);
		}

		if (originalType is { } sourceType && rewrittenType is { } targetType
			&& IsOptionRoot(sourceType) && rewrittenInitializer is not null)
		{
			// A bare `null` initializer is left in the tree for SafetyPass to reject
			// (CVL1104); `int? x = null` must NOT be silently lowered to None.
			if (IsOptionNoneExpression(rewrittenInitializer))
			{
				rewrittenInitializer = BuildNone(targetType, rewrittenInitializer.Span);
			}
			else if (IsWrapCandidate(rewrittenInitializer, sourceType[..^1]))
			{
				rewrittenInitializer = BuildSome(rewrittenInitializer, targetType);
			}
		}

		if (rewrittenInitializer is not null)
		{
			rewrittenInitializer = (ExpressionSyntax)Rewrite(rewrittenInitializer);
		}

		return rewrittenInitializer;
	}

	/// <summary>
	/// Rewrites a parameter type and its default value.
	/// </summary>
	private SyntaxNode RewriteParameter(ParameterSyntax parameter)
	{
		var rewrittenDefault = parameter.DefaultValue is { } defaultValue
			? (ExpressionSyntax)Rewrite(defaultValue)
			: null;

		return new ParameterSyntax(
			parameter.Span,
			RewriteType(parameter.Type, parameter.Span),
			parameter.Name,
			parameter.Attributes,
			rewrittenDefault);
	}

	/// <summary>
	/// Rewrites a function's parameter types, return type, and body.
	/// </summary>
	private SyntaxNode RewriteFunction(FunctionDeclarationSyntax function)
	{
		var rewrittenParameters = function.Parameters
			.Select(parameter => (ParameterSyntax)Rewrite(parameter))
			.ToList();
		var rewrittenBody = function.Body is not null ? (BlockStatementSyntax)Rewrite(function.Body) : null;

		return new FunctionDeclarationSyntax(
			function.Span,
			RewriteType(function.ReturnType, function.Span),
			function.Name,
			function.GenericParameters,
			rewrittenParameters,
			rewrittenBody!,
			function.Attributes,
			function.Modifier,
			function.Receiver,
			function.Visibility,
			callingConvention: function.CallingConvention,
			bindingKind: function.BindingKind,
			genericParameterConstraints: function.GenericParameterConstraints,
			genericParameterDefaults: function.GenericParameterDefaults)
		{
			IsBuiltin = function.IsBuiltin,
			BuiltinSpan = function.BuiltinSpan
		};
	}

	/// <summary>
	/// Rewrites a constructor's parameter types, body, and preserved metadata.
	/// </summary>
	private SyntaxNode RewriteConstructor(ConstructorDeclarationSyntax constructor)
	{
		var rewrittenParameters = constructor.Parameters
			.Select(parameter => (ParameterSyntax)Rewrite(parameter))
			.ToList();
		var rewrittenBody = (BlockStatementSyntax)Rewrite(constructor.Body);

		return new ConstructorDeclarationSyntax(
			constructor.Span,
			constructor.StructName,
			rewrittenParameters,
			rewrittenBody,
			constructor.ConstructorArguments,
			constructor.ConstructorInitializerSpan,
			constructor.Attributes,
			constructor.Visibility,
			writtenConstructorArgumentCount: constructor.WrittenConstructorArgumentCount)
		{
			IsBuiltin = constructor.IsBuiltin,
			IsDeclarationOnly = constructor.IsDeclarationOnly,
			BuiltinSpan = constructor.BuiltinSpan
		};
	}

	/// <summary>
	/// Rewrites a struct's field types and preserves its declaration metadata.
	/// </summary>
	private SyntaxNode RewriteStruct(StructDeclarationSyntax structDeclaration)
	{
		var rewrittenFields = structDeclaration.Fields
			.Select(field => new StructFieldSyntax(field.Span, RewriteType(field.Type, field.Span), field.Name, field.Visibility))
			.ToList();

		return new StructDeclarationSyntax(
			structDeclaration.Span,
			structDeclaration.Name,
			structDeclaration.GenericParameters,
			rewrittenFields,
			structDeclaration.EmbeddedType,
			structDeclaration.Attributes,
			structDeclaration.Visibility,
			structDeclaration.GenericParameterDefaults,
			structDeclaration.GenericParameterConstraints)
		{
			IsBuiltin = structDeclaration.IsBuiltin,
			BuiltinSpan = structDeclaration.BuiltinSpan
		};
	}

	/// <summary>
	/// Rewrites a union field's type.
	/// </summary>
	private SyntaxNode RewriteUnionField(UnionFieldSyntax unionField)
	{
		return new UnionFieldSyntax(
			unionField.Span,
			RewriteType(unionField.Type, unionField.Span),
			unionField.Name,
			unionField.SyntacticVisibility);
	}

	/// <summary>
	/// Rewrites an extension declaration's extended type and all contained members.
	/// </summary>
	private SyntaxNode RewriteExtension(ExtensionDeclarationSyntax extension)
	{
		var rewrittenMethods = extension.Methods
			.Select(method => (FunctionDeclarationSyntax)Rewrite(method))
			.ToList();
		var rewrittenDestructors = extension.Destructors
			.Select(destructor => (DestructorDeclarationSyntax)Rewrite(destructor))
			.ToList();
		var rewrittenConstructors = extension.Constructors
			.Select(constructor => (ConstructorDeclarationSyntax)Rewrite(constructor))
			.ToList();
		var rewrittenOperators = extension.Operators
			.Select(RewriteOperator)
			.ToList();

		return new ExtensionDeclarationSyntax(
			extension.Span,
			RewriteType(extension.ExtendedTypeName, extension.Span),
			rewrittenMethods,
			rewrittenDestructors,
			rewrittenConstructors,
			extension.GenericParameters,
			extension.ConformsTo,
			extension.Visibility,
			extension.GenericParameterDefaults,
			nameSpan: extension.NameSpan,
			conformsToSpan: extension.ConformsToSpan,
			operators: rewrittenOperators,
			genericParameterConstraints: extension.GenericParameterConstraints);
	}

	/// <summary>
	/// Rewrites an interface method's return type and parameter types.
	/// </summary>
	private SyntaxNode RewriteInterfaceMethod(InterfaceMethodDeclarationSyntax interfaceMethod)
	{
		var rewrittenParameters = interfaceMethod.Parameters
			.Select(parameter => (ParameterSyntax)Rewrite(parameter))
			.ToList();

		return new InterfaceMethodDeclarationSyntax(
			interfaceMethod.Span,
			RewriteType(interfaceMethod.ReturnType, interfaceMethod.Span),
			interfaceMethod.Name,
			rewrittenParameters);
	}

	/// <summary>
	/// Rewrites a protocol method's return type and parameter types.
	/// </summary>
	private SyntaxNode RewriteProtocolMethod(ProtocolMethodDeclarationSyntax protocolMethod)
	{
		var rewrittenParameters = protocolMethod.Parameters
			.Select(parameter => (ParameterSyntax)Rewrite(parameter))
			.ToList();

		return new ProtocolMethodDeclarationSyntax(
			protocolMethod.Span,
			RewriteType(protocolMethod.ReturnType, protocolMethod.Span),
			protocolMethod.Name,
			rewrittenParameters);
	}

	/// <summary>
	/// Lowers implicit option conversions on assignments to tracked optional variables.
	/// </summary>
	private SyntaxNode RewriteBinaryExpression(BinaryExpressionSyntax binaryExpression)
	{
		// Implicit conversion on plain assignments:  x = <value>  →  x = Option<T> { Some: <value> }
		if (binaryExpression.Operator != "=")
		{
			return base.Rewrite(binaryExpression);
		}

		if (binaryExpression.Left is not IdentifierExpressionSyntax target)
		{
			return base.Rewrite(binaryExpression);
		}

		var inner = ResolveOptionInnerType(target.Name);
		if (inner is null)
		{
			return base.Rewrite(binaryExpression);
		}

		// A `= null` assignment is left for SafetyPass to reject (CVL1104).
		if (IsOptionNoneExpression(binaryExpression.Right))
		{
			var rewrittenNone = BuildNone($"Option<{inner}>", binaryExpression.Right.Span);

			return new BinaryExpressionSyntax(binaryExpression.Span, binaryExpression.Left, "=", rewrittenNone);
		}

		if (IsWrapCandidate(binaryExpression.Right, inner))
		{
			var rewrittenRight = (ExpressionSyntax)Rewrite(binaryExpression.Right);

			return new BinaryExpressionSyntax(binaryExpression.Span, binaryExpression.Left, "=", BuildSome(rewrittenRight, $"Option<{inner}>"));
		}

		return base.Rewrite(binaryExpression);
	}

	/// <summary>
	/// Resolves the inner option type for a tracked local or global variable name.
	/// </summary>
	private string? ResolveOptionInnerType(string name)
	{
		if (_optionLocals.TryGetValue(name, out var localInner))
		{
			return localInner;
		}

		if (_optionGlobals.TryGetValue(name, out var globalInner))
		{
			return globalInner;
		}

		return null;
	}

	/// <summary>
	/// Rewrites a block while isolating its optional-local scope from the enclosing block.
	/// </summary>
	private SyntaxNode RewriteBlock(BlockStatementSyntax block)
	{
		// Block scope tracking so shadowed locals restore the outer '?' mapping
		var snapshot = _optionLocals;
		_optionLocals = new Dictionary<string, string>(snapshot);
		var rewritten = (BlockStatementSyntax)base.Rewrite(block);
		_optionLocals = snapshot;

		return rewritten;
	}

	/// <summary>
	/// Rewrites a structural type string, desugaring a trailing '?' into an explicit Option&lt;T&gt;.
	/// Value types (and refs) become a '?'-wrapped option: 'int?' → 'Option&lt;int&gt;', and a reference
	/// root becomes a flat NPO option: 'ref Node?' → 'Option&lt;ref Node&gt;' ('refvar' likewise).
	/// 'void?' is left untouched so the resolver reports it (CVL1102).
	/// </summary>
	private string RewriteType(string? type, TextSpan reportSpan)
	{
		if (string.IsNullOrEmpty(type) || !type.EndsWith('?'))
		{
			return type!;
		}

		if (_strictOption)
		{
			Report(reportSpan, DiagnosticIds.OptionalSyntaxDisabled, OptionalSyntaxDisabledMessage);
		}

		var inner = type[..^1];
		if (inner == "void")
		{
			return type;
		}

		if (IsReferenceInnerType(inner))
		{
			return "Option<" + inner + ">";
		}

		return "Option<" + RewriteType(inner, reportSpan) + ">";
	}

	/// <summary>
	/// Operator declarations need no rewrite-specific form of their own: the return type and the
	/// operand types are rewritten exactly as they are for an ordinary method.
	/// </summary>
	private OperatorDeclarationSyntax RewriteOperator(OperatorDeclarationSyntax operatorDeclaration)
	{
		var rewrittenParameters = operatorDeclaration.Parameters
			.Select(parameter => (ParameterSyntax)Rewrite(parameter))
			.ToList();

		return new OperatorDeclarationSyntax(
			operatorDeclaration.Span,
			RewriteType(operatorDeclaration.ReturnType, operatorDeclaration.ReturnTypeSpan),
			operatorDeclaration.Operator,
			operatorDeclaration.OperatorToken,
			operatorDeclaration.IsUnary,
			rewrittenParameters,
			(BlockStatementSyntax)Rewrite(operatorDeclaration.Body!),
			operatorDeclaration.Attributes,
			operatorDeclaration.SyntacticVisibility,
			operatorDeclaration.OperatorSpan,
			operatorDeclaration.ReturnTypeSpan)
		{
			HasSyntaxError = operatorDeclaration.HasSyntaxError
		};
	}

	/// <summary>
	/// Checks whether '?' applies to the outermost type (a true T? root). Reference roots
	/// ('ref T?', 'refvar T?') are included - they lower to the flat NPO 'Option&lt;ref T&gt;'.
	/// </summary>
	private static bool IsOptionRoot(string? type)
	{
		if (type is null)
		{
			return false;
		}

		if (!type.EndsWith('?'))
		{
			return false;
		}

		return type.Length > 1;
	}

	/// <summary>
	/// Checks whether an inner type names a reference root ('ref T' or 'refvar T').
	/// </summary>
	private static bool IsReferenceInnerType(string inner)
	{
		if (inner.StartsWith("ref ", StringComparison.Ordinal))
		{
			return true;
		}

		return inner.StartsWith("refvar ", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether an expression is the <c>Option.None</c> none-state initializer.
	/// </summary>
	private static bool IsOptionNoneExpression(ExpressionSyntax? expr)
	{
		if (expr is not MemberAccessExpressionSyntax memberAccess)
		{
			return false;
		}

		if (memberAccess.MemberName != "None")
		{
			return false;
		}

		if (memberAccess.Expression is not IdentifierExpressionSyntax identifier)
		{
			return false;
		}

		return identifier.Name == "Option";
	}

	/// <summary>
	/// Builds <c>Option&lt;T&gt; { None: void }</c> as an explicit none-state construction.
	/// </summary>
	private static StructInitializationExpressionSyntax BuildNone(string optionTypeName, TextSpan span)
	{
		return new StructInitializationExpressionSyntax(
			span,
			optionTypeName,
			[new MemberInitializerSyntax(span, "None", new VoidLiteralExpressionSyntax(span))]);
	}

	/// <summary>
	/// Checks whether an RHS can be wrapped in 'Option&lt;T&gt; { Some: ... }' without risk of double
	/// wrapping. For '?'-declared reference roots ('ref T?', 'refvar T?') a borrow expression is also
	/// eligible — it can never be an option itself.
	/// </summary>
	private static bool IsWrapCandidate(ExpressionSyntax? expr, string inner)
	{
		if (IsPlainValue(expr))
		{
			return true;
		}

		if (!IsReferenceInnerType(inner))
		{
			return false;
		}

		return expr is BorrowExpressionSyntax;
	}

	/// <summary>
	/// Syntactic heuristic for RHS expressions that can never be an Option themselves, so wrapping
	/// them in 'Option&lt;T&gt; { Some: ... }' can never double-wrap: literals, struct initializers and
	/// default(...). Identifiers, calls, member accesses etc. are left for the binder to check.
	/// </summary>
	private static bool IsPlainValue(ExpressionSyntax? expr)
	{
		return expr switch
		{
			IntegerLiteralExpressionSyntax
				or DoubleLiteralExpressionSyntax
				or StringLiteralExpressionSyntax
				or CharacterLiteralExpressionSyntax
				or BooleanLiteralExpressionSyntax
				or ArrayInitializationExpressionSyntax
				or ArrayReplicationExpressionSyntax => true,
			StructInitializationExpressionSyntax structInitialization => !IsExplicitOptionType(structInitialization.StructTypeName),
			DefaultExpressionSyntax defaultExpression => IsNamedNonOptionType(defaultExpression.TypeName),
			_ => false,
		};
	}

	/// <summary>
	/// Checks whether a default type name is present and does not already name an option or optional type.
	/// </summary>
	private static bool IsNamedNonOptionType(string? typeName)
	{
		if (typeName is null)
		{
			return false;
		}

		if (IsExplicitOptionType(typeName))
		{
			return false;
		}

		return !typeName.EndsWith('?');
	}

	/// <summary>
	/// Checks whether a type name refers to an explicit Option&lt;...&gt; (i.e. the value is already an option and must not be wrapped again inside a 'T?' local).
	/// </summary>
	private static bool IsExplicitOptionType(string? typeName)
	{
		if (typeName == "Option")
		{
			return true;
		}

		return typeName?.StartsWith("Option<", StringComparison.Ordinal) ?? false;
	}

	/// <summary>
	/// Builds <c>Option&lt;T&gt; { Some: value }</c> as an explicit tagged-union construction.
	/// </summary>
	private static StructInitializationExpressionSyntax BuildSome(ExpressionSyntax value, string optionTypeName)
	{
		return new StructInitializationExpressionSyntax(
			value.Span,
			optionTypeName,
			[new MemberInitializerSyntax(value.Span, "Some", value)]);
	}

	/// <summary>
	/// Records or clears the optional inner type mapping for a declared local or global name.
	/// </summary>
	private void TrackLocal(string name, string? originalType)
	{
		if (!IsOptionRoot(originalType))
		{
			_optionLocals.Remove(name);

			return;
		}

		var inner = originalType![..^1];
		if (inner.Equals("void", StringComparison.Ordinal))
		{
			_optionLocals.Remove(name);

			return;
		}

		_optionLocals[name] = inner;
	}

	/// <summary>
	/// Reports a diagnostic through the shared sink with the file context attached.
	/// </summary>
	private void Report(TextSpan span, string diagnosticId, string message)
	{
		_diagnostics.Report(_fileContext, span, message, diagnosticId);
	}
}
