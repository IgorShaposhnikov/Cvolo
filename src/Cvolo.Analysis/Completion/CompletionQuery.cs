using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.VisibilityChecks;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Completion;

/// <summary>
/// Identifies the syntactic context that determines which completion candidates are offered at
/// a cursor position.
/// </summary>
public enum CompletionQueryContext
{
	/// <summary>
	/// A declaration header or top-level declaration context.
	/// </summary>
	Declaration,
	/// <summary>
	/// A statement position inside a function body.
	/// </summary>
	Statement,
	/// <summary>
	/// An expression position that can reference values, callables, types, and namespaces.
	/// </summary>
	Expression,
	/// <summary>
	/// A member-access position after a receiver and dot.
	/// </summary>
	Member,
	/// <summary>
	/// An aggregate literal field-initializer position.
	/// </summary>
	Initializer,
	/// <summary>
	/// A position where a new declaration name is written.
	/// </summary>
	DeclarationName,
	/// <summary>
	/// A position that yields no completion, such as inside a literal.
	/// </summary>
	None,
}

/// <summary>
/// Classifies a completion candidate for presentation and filtering.
/// </summary>
public enum CompletionKind
{
	/// <summary>
	/// A local variable or foreach item in scope.
	/// </summary>
	Local,
	/// <summary>
	/// A function or extension parameter, including an implicit extension receiver.
	/// </summary>
	Parameter,
	/// <summary>
	/// A declared global value.
	/// </summary>
	Global,
	/// <summary>
	/// A free function or generic function template.
	/// </summary>
	Function,
	/// <summary>
	/// An extension or associated method callable.
	/// </summary>
	Method,
	/// <summary>
	/// A named type or type alias.
	/// </summary>
	Type,
	/// <summary>
	/// A namespace prefix or namespace alias.
	/// </summary>
	Namespace,
	/// <summary>
	/// A struct instance field.
	/// </summary>
	StructField,
	/// <summary>
	/// A union field variant.
	/// </summary>
	UnionVariant,
	/// <summary>
	/// A declared enum variant.
	/// </summary>
	EnumVariant,
	/// <summary>
	/// Compiler-provided enum metadata such as Min, Max, Count, or Values.
	/// </summary>
	EnumMetadata,
	/// <summary>
	/// The Length member of an array or slice value.
	/// </summary>
	ArrayLength,
}

/// <summary>
/// Represents one completion candidate offered at the cursor.
/// </summary>
/// <param name="Label">
/// The identifier text displayed and used for filtering.
/// </param>
/// <param name="InsertText">
/// The text applied when the candidate is accepted, including any field initializer suffix.
/// </param>
/// <param name="Kind">
/// The semantic category used for presentation and filtering.
/// </param>
/// <param name="CallableGroupKey">
/// The optional compiler overload-group key shared by callables in one logical group.
/// </param>
/// <param name="Detail">
/// The optional signature detail displayed with the candidate.
/// </param>
public sealed record CompletionCandidate(
	string Label,
	string InsertText,
	CompletionKind Kind,
	string? CallableGroupKey = null,
	string? Detail = null);

/// <summary>
/// Represents the classified completion context and ordered candidates for a position.
/// </summary>
/// <param name="Context">
/// The context that selected the candidate enumeration path.
/// </param>
/// <param name="Candidates">
/// The ordered completion candidates produced for the position.
/// </param>
public sealed record CompletionQueryResult(CompletionQueryContext Context, IReadOnlyList<CompletionCandidate> Candidates);

/// <summary>
/// Computes completion candidates and resolves semantic symbols from the compiler's analyzed
/// binding state.
/// </summary>
public static class CompletionQuery
{
	/// <summary>
	/// Computes the completion context and candidate list at a cursor position in a compilation
	/// unit.
	/// </summary>
	/// <param name="position">
	/// Zero-based character offset within the compilation unit.
	/// </param>
	/// <param name="inAggregateInitializerValue">
	/// <see langword="true"/> when the cursor is inside an aggregate initializer field value
	/// rather than its field-name position.
	/// </param>
	/// <returns>
	/// The classified context and ordered completion candidates.
	/// </returns>
	public static CompletionQueryResult Compute(
		BindingContext context,
		CompilationUnitSyntax unit,
		int position,
		bool inAggregateInitializerValue = false)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(unit);
		ArgumentOutOfRangeException.ThrowIfNegative(position);

		using var resolution = context.EnterResolutionEnvironment(unit);
		var genericScopeDepth = EnterEnclosingGenericScope(context, unit, position);

		try
		{
			var state = new QueryState(context, unit, position);
			var contextKind = Classify(unit, position, out var memberNode);

			if (contextKind == CompletionQueryContext.None)
				return new CompletionQueryResult(CompletionQueryContext.None, []);

			if (contextKind == CompletionQueryContext.Member && memberNode is not null)
			{
				var visible = BuildVisibleScopeMap(state);

				return new CompletionQueryResult(CompletionQueryContext.Member, EnumerateMemberCandidates(memberNode, visible, state));
			}

			// A cursor inside an aggregate literal (`Window { g|`) is a field-initializer position.
			// Offer only the resolved aggregate's own instance fields, never the ambient globals
			// and functions that an expression position would surface (for example `getchar`).
			if (!inAggregateInitializerValue && FindEnclosingInitializer(unit, position) is { } initializer)
			{
				return new CompletionQueryResult(
					CompletionQueryContext.Initializer,
					EnumerateInitializerCandidates(initializer, state));
			}

			var visibleMap = BuildVisibleScopeMap(state);

			return new CompletionQueryResult(contextKind, EnumerateIdentifierCandidates(state, visibleMap));
		}
		finally
		{
			ExitEnclosingGenericScope(context, genericScopeDepth);
		}
	}

	/// <summary>
	/// Resolves the semantic symbol bound at <paramref name="position"/> using the same binding
	/// state as completion.
	/// </summary>
	/// <returns>
	/// The resolved symbol, or <see langword="null"/> when no trustworthy symbol is resolved.
	/// </returns>
	public static ResolvedSymbol? ResolveSymbol(BindingContext context, CompilationUnitSyntax unit, int position)
	{
		return ResolveSymbol(context, unit, position, includeDocumentationAndType: true);
	}

	/// <summary>
	/// Resolves the semantic symbol bound at <paramref name="position"/> using the same binding
	/// state as completion. Callers that only need the symbol's identity and kind (for example
	/// semantic-token classification) can pass <paramref name="includeDocumentationAndType"/> as
	/// <see langword="false"/> to skip the documentation scan and declared-type resolution that
	/// hover-grade results require.
	/// </summary>
	/// <returns>
	/// The resolved symbol, or <see langword="null"/> when no trustworthy symbol is resolved.
	/// </returns>
	public static ResolvedSymbol? ResolveSymbol(
		BindingContext context,
		CompilationUnitSyntax unit,
		int position,
		bool includeDocumentationAndType)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(unit);
		ArgumentOutOfRangeException.ThrowIfNegative(position);

		using var resolution = context.EnterResolutionEnvironment(unit);
		var genericScopeDepth = EnterEnclosingGenericScope(context, unit, position);

		try
		{
			var state = new QueryState(context, unit, position);
			var visible = BuildVisibleScopeMap(state);

			return SymbolResolver.Resolve(context, unit, position, visible, includeDocumentationAndType);
		}
		finally
		{
			ExitEnclosingGenericScope(context, genericScopeDepth);
		}
	}

	/// <summary>
	/// Binds the type parameters of the generic declaration the position sits inside, for the
	/// duration of one query. The compiler pushes that scope while it declares the template, so the
	/// parameter names already exist as symbols; a query runs long after declaration and would
	/// otherwise see an uninstantiated template body with its own parameters unresolved, which is
	/// what left <c>default(A)</c> and <c>allocator.Alloc</c> untyped.
	/// </summary>
	/// <returns>
	/// The generic-scope depth before the enclosing declarations were pushed.
	/// </returns>
	private static int EnterEnclosingGenericScope(BindingContext context, CompilationUnitSyntax unit, int position)
	{
		var depth = context.GenericParameterScopes.Count;

		foreach (var declaration in EnclosingGenericDeclarations(unit, position))
		{
			context.PushGenericScope(
				OwnerKind(declaration),
				OwnerName(declaration),
				GenericParametersOf(declaration),
				declaration);
		}

		return depth;
	}

	/// <summary>
	/// Pops generic parameter scopes until the generic-scope depth returns to the saved value.
	/// </summary>
	private static void ExitEnclosingGenericScope(BindingContext context, int depth)
	{
		while (context.GenericParameterScopes.Count > depth)
		{
			context.PopGenericScope();
		}
	}

	/// <summary>
	/// The generic declarations enclosing <paramref name="position"/>, outermost first, so they are
	/// entered and left as a stack.
	/// </summary>
	private static IEnumerable<SyntaxNode> EnclosingGenericDeclarations(CompilationUnitSyntax unit, int position)
	{
		var enclosing = new List<SyntaxNode>();

		foreach (var member in TopLevelMembers(unit))
		{
			if (!StrictContains(member.Span, position))
				continue;

			if (GenericParametersOf(member).Count > 0)
			{
				enclosing.Add(member);
			}

			foreach (var nested in NestedGenericDeclarations(member, position))
			{
				enclosing.Add(nested);
			}

			break;
		}

		return enclosing;
	}

	/// <summary>
	/// Enumerates top-level members of a compilation unit, including members nested in its
	/// namespace declaration when present.
	/// </summary>
	private static IEnumerable<SyntaxNode> TopLevelMembers(CompilationUnitSyntax unit)
	{
		return unit.NamespaceDeclaration is { } declaration
			? declaration.Members.Cast<SyntaxNode>()
			: unit.Members.Cast<SyntaxNode>();
	}

	/// <summary>
	/// Yields generic methods nested inside an extension declaration that enclose the query
	/// position.
	/// </summary>
	private static IEnumerable<SyntaxNode> NestedGenericDeclarations(SyntaxNode member, int position)
	{
		if (member is not ExtensionDeclarationSyntax extension)
			yield break;

		foreach (var nested in extension.Methods)
		{
			if (StrictContains(nested.Span, position) && GenericParametersOf(nested).Count > 0)
			{
				yield return nested;
			}
		}
	}

	/// <summary>
	/// Returns the declared generic parameter names for a declaration node.
	/// </summary>
	private static IReadOnlyList<string> GenericParametersOf(SyntaxNode declaration)
	{
		return declaration switch
		{
			StructDeclarationSyntax structDeclaration => structDeclaration.GenericParameters,
			UnionDeclarationSyntax unionDeclaration => unionDeclaration.GenericParameters,
			ExtensionDeclarationSyntax extension => extension.GenericParameters,
			FunctionDeclarationSyntax function => function.GenericParameters,
			ProtocolDeclarationSyntax protocol => protocol.GenericParameters,
			InterfaceDeclarationSyntax interfaceDeclaration => interfaceDeclaration.GenericParameters,
			DelegateDeclarationSyntax delegateDeclaration => delegateDeclaration.GenericParameters,
			TypeAliasDeclarationSyntax typeAlias => typeAlias.GenericParameters,
			_ => [],
		};
	}

	/// <summary>
	/// Returns the owner-kind label pushed for a declaration's generic parameter scope.
	/// </summary>
	private static string OwnerKind(SyntaxNode declaration)
	{
		return declaration switch
		{
			StructDeclarationSyntax => "struct",
			UnionDeclarationSyntax => "union",
			ExtensionDeclarationSyntax => "extension",
			FunctionDeclarationSyntax => "function",
			ProtocolDeclarationSyntax => "protocol",
			InterfaceDeclarationSyntax => "interface",
			DelegateDeclarationSyntax => "delegate",
			TypeAliasDeclarationSyntax => "alias",
			_ => "declaration",
		};
	}

	/// <summary>
	/// Returns the source name pushed for a declaration's generic parameter scope.
	/// </summary>
	private static string OwnerName(SyntaxNode declaration)
	{
		return declaration switch
		{
			StructDeclarationSyntax structDeclaration => structDeclaration.Name,
			UnionDeclarationSyntax unionDeclaration => unionDeclaration.Name,
			ExtensionDeclarationSyntax extension => extension.ExtendedTypeName,
			FunctionDeclarationSyntax function => function.Name,
			ProtocolDeclarationSyntax protocol => protocol.Name,
			InterfaceDeclarationSyntax interfaceDeclaration => interfaceDeclaration.Name,
			DelegateDeclarationSyntax delegateDeclaration => delegateDeclaration.Name,
			TypeAliasDeclarationSyntax typeAlias => typeAlias.Name,
			_ => "",
		};
	}

	/// <summary>
	/// Returns a compiler-owned display string for a declaration node, used by the tooling
	/// document-symbol outline. The node must come from the same compiler analysis.
	/// </summary>
	public static string DescribeDeclaration(SyntaxNode declaration, string fallback = "")
	{
		return SymbolResolver.Describe(declaration, fallback);
	}

	/// <summary>
	/// Classifies the syntactic context at the query position and reports the enclosing member
	/// access when the cursor is positioned to complete one.
	/// </summary>
	private static CompletionQueryContext Classify(CompilationUnitSyntax unit, int position, out MemberAccessExpressionSyntax? member)
	{
		member = null;
		var path = new List<SyntaxNode>();
		SyntaxNode? current = unit;

		while (current is not null)
		{
			path.Add(current);

			if (current is MemberAccessExpressionSyntax memberAccess && IsMemberAccessAtPosition(memberAccess, position))
			{
				member = memberAccess;
				return CompletionQueryContext.Member;
			}

			// A receiver written with explicit type arguments followed by a dot (Option<int>.) is
			// recovered by the parser as a call whose callee text ends in '.'. Treat it as a member
			// access so the written type is resolved instead of a call that binds to nothing.
			if (current is CallExpressionSyntax trailingCall && IsTrailingDotCall(trailingCall, position))
			{
				member = SyntheticMemberAccess(trailingCall);
				return CompletionQueryContext.Member;
			}

			if (StrictContains(current.Span, position) && IsLiteralNode(current))
				return CompletionQueryContext.None;

			SyntaxNode? nextChild = null;
			foreach (var child in current.GetChildren())
			{
				if (child is MemberAccessExpressionSyntax childMember && IsMemberAccessAtPosition(childMember, position))
				{
					member = childMember;
					return CompletionQueryContext.Member;
				}

				// The cursor sits exactly at the end of a type-qualified receiver whose callee text
				// ends in '.', so the recovered call is not strictly contained - detect it here.
				if (child is CallExpressionSyntax trailingChild && IsTrailingDotCall(trailingChild, position))
				{
					member = SyntheticMemberAccess(trailingChild);
					return CompletionQueryContext.Member;
				}

				if (StrictContains(child.Span, position))
				{
					nextChild = child;
				}
			}

			if (nextChild is null)
			{
				foreach (var child in current.GetChildren())
				{
					if (FindTrailingDotCall(child, position) is { } recovered)
					{
						member = SyntheticMemberAccess(recovered);
						return CompletionQueryContext.Member;
					}
				}
			}

			current = nextChild;
		}

		for (var index = path.Count - 1; index >= 0; index--)
		{
			var node = path[index];
			if (node is ExpressionSyntax)
				return CompletionQueryContext.Expression;

			if (node is FunctionDeclarationSyntax function && IsFunctionBodyAtPosition(function, position))
				return CompletionQueryContext.Statement;
		}

		return CompletionQueryContext.Declaration;
	}

	/// <summary>
	/// Reports whether the query position falls within the member-access span from the receiver
	/// end through the trailing dot.
	/// </summary>
	private static bool IsMemberAccessAtPosition(MemberAccessExpressionSyntax memberAccess, int position)
	{
		return position >= memberAccess.Expression.Span.End && position <= memberAccess.Span.End;
	}

	/// <summary>
	/// Reports whether a call recovered from a type-qualified receiver ends with a trailing dot
	/// at the query position.
	/// </summary>
	private static bool IsTrailingDotCall(CallExpressionSyntax call, int position)
	{
		if (!call.FunctionName.EndsWith('.'))
			return false;

		if (position < call.Span.End - 1)
			return false;

		return position <= call.Span.End;
	}

	/// <summary>
	/// Reports whether the query position touches the body of a function declaration.
	/// </summary>
	private static bool IsFunctionBodyAtPosition(FunctionDeclarationSyntax function, int position)
	{
		if (function.Body is null)
			return false;

		return Touching(function.Body.Span, position);
	}

	/// <summary>
	/// Rebuilds a member access from a call the parser recovered from a type-qualified receiver with
	/// explicit type arguments (<c>Option&lt;int&gt;.</c>). The receiver text is the callee name up to
	/// the trailing dot; it is resolved as a written type by the member-candidate path.
	/// </summary>
	private static MemberAccessExpressionSyntax SyntheticMemberAccess(CallExpressionSyntax call)
	{
		var receiverName = call.FunctionName[..^1];
		var receiverSpan = new TextSpan(call.Span.Start, receiverName.Length);

		return new MemberAccessExpressionSyntax(
			call.Span,
			new IdentifierExpressionSyntax(receiverSpan, receiverName),
			string.Empty);
	}

	/// <summary>
	/// Finds a recovered type-qualified receiver - a call whose callee text ends in '.' - anywhere
	/// under <paramref name="node"/> whose span ends at the cursor. The cursor often lands exactly on
	/// the end of such a node, which the strict containment walk cannot select, so this searches the
	/// subtree instead.
	/// </summary>
	private static CallExpressionSyntax? FindTrailingDotCall(SyntaxNode node, int position)
	{
		if (position < node.Span.Start || position > node.Span.End)
			return null;

		if (node is CallExpressionSyntax call && IsTrailingDotCall(call, position))
			return call;

		foreach (var child in node.GetChildren())
		{
			if (FindTrailingDotCall(child, position) is { } found)
				return found;
		}

		return null;
	}

	/// <summary>
	/// Identifies literal expression nodes, which produce no completion candidates.
	/// </summary>
	private static bool IsLiteralNode(SyntaxNode node)
	{
		return node is
			StringLiteralExpressionSyntax or
			InterpolatedStringExpressionSyntax or
			CharacterLiteralExpressionSyntax or
			IntegerLiteralExpressionSyntax or
			DoubleLiteralExpressionSyntax or
			BooleanLiteralExpressionSyntax or
			NullLiteralExpressionSyntax;
	}

	/// <summary>
	/// Builds the stack of completion-visible local scopes and returns the flattened lookup with
	/// inner frames shadowing outer ones.
	/// </summary>
	private static Dictionary<string, ScopedVariable> BuildVisibleScopeMap(QueryState state)
	{
		var frames = new List<List<ScopedVariable>>();
		var root = new List<ScopedVariable>();
		frames.Add(root);

		var function = FindEnclosingFunction(state.Unit, state.Position);
		if (function is not null)
		{
			// Extension bodies resolve fields of the extended aggregate as implicit receiver
			// members (`field`, not only `this.field`). Mirror that compiler rule in the
			// completion-only scope so an unqualified field can itself become the receiver
			// of a chained member query such as `converter.`. Locals and parameters are
			// added afterwards and therefore retain the language's normal shadowing rules.
			AddExtensionReceiverMembers(state, root);

			foreach (var parameter in function.Parameters)
			{
				if (parameter.Type is not null)
				{
					root.Add(new ScopedVariable(parameter.Name, OriginKind.Parameter, ResolveTypeOrNull(state, parameter.Type), parameter));
				}
			}

			if (function.Body is not null)
			{
				ProcessStatements(function.Body.Statements, root, state, frames);
			}
		}

		var visible = new Dictionary<string, ScopedVariable>(StringComparer.Ordinal);

		foreach (var frame in frames)
		{
			foreach (var variable in frame)
			{
				visible[variable.Name] = variable;
			}
		}

		return visible;
	}

	/// <summary>
	/// Adds the implicit receiver fields and <c>this</c> binding that an extension body can query
	/// before locals and parameters are inserted into the root frame.
	/// </summary>
	private static void AddExtensionReceiverMembers(QueryState state, List<ScopedVariable> root)
	{
		if (FindEnclosingExtension(state.Unit, state.Position) is not { } extension)
			return;

		if (ResolveTypeOrNull(state, extension.ExtendedTypeName) is not { } receiverType)
			return;

		switch (receiverType)
		{
			case StructTypeSymbol structType:
				foreach (var field in structType.Fields)
				{
					if (IsFieldVisible(state, structType, field.Visibility))
					{
						root.Add(new ScopedVariable(field.Name, field.Origin, field.Type, extension));
					}
				}

				break;

			case UnionTypeSymbol unionType:
				foreach (var field in unionType.Fields)
				{
					if (IsFieldVisible(state, unionType, field.Visibility))
					{
						root.Add(new ScopedVariable(field.Name, OriginKind.Local, field.Type, extension));
					}
				}

				break;
		}

		root.Add(new ScopedVariable(
			"this",
			OriginKind.Parameter,
			new PointerTypeSymbol(receiverType, isMutable: true),
			extension));
	}

	/// <summary>
	/// Finds the extension declaration whose span touches the query position.
	/// </summary>
	private static ExtensionDeclarationSyntax? FindEnclosingExtension(SyntaxNode node, int position)
	{
		if (node is ExtensionDeclarationSyntax extension && Touching(extension.Span, position))
			return extension;

		foreach (var child in node.GetChildren())
		{
			if (!Touching(child.Span, position))
				continue;

			if (FindEnclosingExtension(child, position) is { } nested)
				return nested;
		}

		return null;
	}

	/// <summary>
	/// Finds the function declaration whose body touches the query position, including recovered
	/// constructor and destructor declarations.
	/// </summary>
	private static FunctionDeclarationSyntax? FindEnclosingFunction(SyntaxNode? node, int position)
	{
		// Parser recovery can leave missing children in an incomplete editor buffer.
		if (node is null)
			return null;

		foreach (var child in node.GetChildren())
		{
			if (FindEnclosingFunction(child, position) is { } nested)
				return nested;
		}

		if (node is FunctionDeclarationSyntax function && IsFunctionBodyAtPosition(function, position))
			return function;

		if (node is ConstructorDeclarationSyntax constructor && Touching(constructor.Body.Span, position))
			return constructor.ToFunctionDeclaration();

		if (node is DestructorDeclarationSyntax destructor && Touching(destructor.Body.Span, position))
			return destructor.ToFunctionDeclaration();

		return null;
	}

	/// <summary>
	/// Walks statements in source order, declaring completed locals and descending into the
	/// statement that contains the query position.
	/// </summary>
	private static void ProcessStatements(
		IReadOnlyList<SyntaxNode> statements,
		List<ScopedVariable> frame,
		QueryState state,
		List<List<ScopedVariable>> frames)
	{
		foreach (var statement in statements)
		{
			if (statement.Span.End < state.Position)
			{
				DeclareFromStatement(statement, frame, state);
			}
			else if (Touching(statement.Span, state.Position))
			{
				EnterStatement(statement, frame, state, frames);
				return;
			}
			else if (statement.Span.Start > state.Position)
			{
				return;
			}
		}
	}

	/// <summary>
	/// Adds a completed variable declaration from a statement to the current scope frame.
	/// </summary>
	private static void DeclareFromStatement(SyntaxNode statement, List<ScopedVariable> frame, QueryState state)
	{
		if (statement is VariableDeclarationSyntax variable && variable.Span.End <= state.Position)
		{
			frame.Add(new ScopedVariable(
				variable.Name,
				OriginKind.Local,
				ResolveVariableType(state, variable, frame),
				variable));
		}
	}

	/// <summary>
	/// Enters the statement containing the query position, pushing a child scope frame where the
	/// statement introduces one.
	/// </summary>
	private static void EnterStatement(
		SyntaxNode statement,
		List<ScopedVariable> frame,
		QueryState state,
		List<List<ScopedVariable>> frames)
	{
		switch (statement)
		{
			case VariableDeclarationSyntax variable:
				if (variable.Span.End <= state.Position)
				{
					frame.Add(new ScopedVariable(
						variable.Name,
						OriginKind.Local,
						ResolveVariableType(state, variable, frame),
						variable));
				}

				break;

			case BlockStatementSyntax block:
				{
					var child = new List<ScopedVariable>();
					frames.Add(child);
					ProcessStatements(block.Statements, child, state, frames);

					break;
				}

			case LabeledBlockStatementSyntax labeled:
				{
					var child = new List<ScopedVariable>();
					frames.Add(child);
					ProcessStatements(labeled.Body.Statements, child, state, frames);

					break;
				}

			case UnsafeBlockStatementSyntax unsafeBlock:
				{
					var child = new List<ScopedVariable>();
					frames.Add(child);
					ProcessStatements(unsafeBlock.Body.Statements, child, state, frames);

					break;
				}

			case ForStatementSyntax forStatement:
				{
					var child = new List<ScopedVariable>();
					frames.Add(child);

					if (forStatement.Initializer is not null && forStatement.Initializer.Span.End <= state.Position)
					{
						child.Add(new ScopedVariable(
							forStatement.Initializer.Name,
							OriginKind.Local,
							ResolveVariableType(state, forStatement.Initializer, frame),
							forStatement.Initializer));
					}

					WalkBody(forStatement.Condition, child, state, frames);
					WalkBody(forStatement.Increment, child, state, frames);
					WalkBody(forStatement.Body, child, state, frames);

					break;
				}

			case ForEachStatementSyntax forEach:
				{
					var child = new List<ScopedVariable>();
					frames.Add(child);

					if (forEach.Collection.Span.End <= state.Position && state.Position >= forEach.Body.Span.Start)
					{
						var itemType = ResolveTypeOrNull(state, forEach.ItemTypeName ?? forEach.ExplicitItemType);
						child.Add(new ScopedVariable(forEach.ItemName, OriginKind.Local, itemType, forEach));
					}

					WalkBody(forEach.Body, child, state, frames);

					break;
				}

			case IfStatementSyntax ifStatement:
				WalkBody(ifStatement.ThenStatement, frame, state, frames);

				if (ifStatement.ElseClause is not null)
				{
					WalkBody(ifStatement.ElseClause.Body, frame, state, frames);
				}

				break;

			case WhileStatementSyntax whileStatement:
				WalkBody(whileStatement.Body, frame, state, frames);

				break;

			case SwitchStatementSyntax switchStatement:
				foreach (var caseSyntax in switchStatement.Cases)
				{
					if (!Touching(caseSyntax.Span, state.Position))
						continue;

					var child = new List<ScopedVariable>();
					frames.Add(child);

					if (!caseSyntax.IsDefault && caseSyntax.VariableName is not null)
					{
						child.Add(new ScopedVariable(caseSyntax.VariableName, OriginKind.Local, null, caseSyntax));
					}

					ProcessStatements(caseSyntax.Body, child, state, frames);

					break;
				}

				break;

			case TryStatementSyntax tryStatement:
				WalkBody(tryStatement.Body, frame, state, frames);

				foreach (var clause in tryStatement.CatchClauses)
				{
					if (!Touching(clause.Span, state.Position))
						continue;

					var child = new List<ScopedVariable>();
					frames.Add(child);

					if (clause.BindingName is not null)
					{
						child.Add(new ScopedVariable(clause.BindingName, OriginKind.Local, ResolveTypeOrNull(state, clause.ErrorTypeName), clause));
					}

					ProcessStatements(clause.Body.Statements, child, state, frames);

					break;
				}

				if (tryStatement.FinallyBody is { } finallyBody)
				{
					WalkBody(finallyBody, frame, state, frames);
				}

				break;

			case DeferStatementSyntax deferStatement:
				WalkBody(deferStatement.Body, frame, state, frames);

				break;
		}
	}

	/// <summary>
	/// Walks a nested body node, declaring completed content or descending when the query position
	/// touches it.
	/// </summary>
	private static void WalkBody(
		SyntaxNode? node,
		List<ScopedVariable> frame,
		QueryState state,
		List<List<ScopedVariable>> frames)
	{
		if (node is null)
			return;

		if (node.Span.End < state.Position)
		{
			DeclareFromStatement(node, frame, state);
		}
		else if (Touching(node.Span, state.Position))
		{
			EnterStatement(node, frame, state, frames);
		}
	}

	/// <summary>
	/// Enumerates visible locals, parameters, globals, free functions, types, and namespaces as
	/// unqualified identifier candidates.
	/// </summary>
	private static List<CompletionCandidate> EnumerateIdentifierCandidates(QueryState state, Dictionary<string, ScopedVariable> visible)
	{
		var candidates = new List<CompletionCandidate>();
		var seen = new HashSet<(string Label, CompletionKind Kind)>();

		foreach (var name in visible.Keys.OrderBy(key => key, StringComparer.Ordinal))
		{
			var variable = visible[name];
			var kind = variable.Origin == OriginKind.Parameter ? CompletionKind.Parameter : CompletionKind.Local;
			AddCandidate(candidates, seen, name, kind);
		}

		foreach (var shortName in state.Context.GlobalsByShortName.Keys.OrderBy(key => key, StringComparer.Ordinal))
		{
			if (visible.ContainsKey(shortName))
				continue;

			var global = state.Context.ResolveGlobalReference(shortName, out _);
			if (global is null || !IsVisible(state, global.Visibility, global.DeclaringUnit))
				continue;

			AddCandidate(candidates, seen, shortName, CompletionKind.Global);
		}

		foreach (var entry in state.Context.OverloadedFunctions.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		{
			if (!IsReachableNamespace(state, entry.Key))
				continue;

			// Constructors and extension methods share OverloadedFunctions with ordinary free
			// functions. Compiler-generated receiver-backed callables carry the synthetic first
			// parameter named "this"; a free-function label survives when any reachable overload
			// is not receiver-backed and is visible. Never let declaration order choose visibility.
			if (!HasVisibleFreeFunction(state, entry.Value))
				continue;

			AddCandidate(candidates, seen, Leaf(entry.Key), CompletionKind.Function, entry.Key);
		}

		// Generic function templates are callable declarations - DeclarationPass stores their
		// syntax in GenericFunctionTemplates and ValidationPass resolves calls through that table.
		// They are functions, not types, and type-only narrowing happens in CompletionService.
		foreach (var (key, template) in state.Context.GenericFunctionTemplates.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		{
			if (!IsReachableNamespace(state, key))
				continue;

			var declaringUnit = state.Context.SymbolUnits.TryGetValue(key, out var unit) ? unit : null;
			if (!IsVisible(state, template.Visibility, declaringUnit))
				continue;

			AddCandidate(candidates, seen, template.Name, CompletionKind.Function);
		}

		AddTypeCandidates(state, candidates, seen);
		AddNamespaceCandidates(state, candidates, seen);

		return candidates;
	}

	/// <summary>
	/// Reports whether any overload can stand for a free-function label at the query position;
	/// receiver-backed and associated callables do not expose their mangled group name.
	/// </summary>
	private static bool HasVisibleFreeFunction(QueryState state, IEnumerable<FunctionSymbol> overloads)
	{
		foreach (var overload in overloads)
		{
			if (IsReceiverBacked(overload))
				continue;

			if (overload.IsAssociated)
				continue;

			if (IsVisible(state, overload.Visibility, overload.DeclaringUnit))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Adds visible struct, union, enum, interface, protocol, delegate, and alias type names
	/// reachable from the current unit.
	/// </summary>
	private static void AddTypeCandidates(
		QueryState state,
		List<CompletionCandidate> candidates,
		HashSet<(string Label, CompletionKind Kind)> seen)
	{
		var types = new List<(TypeSymbol Symbol, string Key)>();

		foreach (var (key, symbol) in state.Context.StructTypes)
		{
			if (!key.Contains('<'))
			{
				types.Add((symbol, key));
			}
		}

		foreach (var (key, symbol) in state.Context.UnionTypes)
		{
			if (!key.Contains('<'))
			{
				types.Add((symbol, key));
			}
		}

		foreach (var (key, symbol) in state.Context.EnumTypes)
		{
			if (!key.Contains('<'))
			{
				types.Add((symbol, key));
			}
		}

		foreach (var (key, symbol) in state.Context.InterfaceTypes)
		{
			// Closed specializations are valid conformance/dispatch targets, not just open templates.
			types.Add((symbol, key));
		}

		foreach (var (key, symbol) in state.Context.ProtocolTypes)
		{
			if (!key.Contains('<'))
			{
				types.Add((symbol, key));
			}
		}

		foreach (var (key, symbol) in state.Context.DelegateTypes)
		{
			if (!key.Contains('<'))
			{
				types.Add((symbol, key));
			}
		}

		// Generic struct/union templates already have placeholder TypeSymbols in StructTypes /
		// UnionTypes with the declaration visibility attached. Keeping one authoritative path
		// avoids bypassing VisibilityChecker and also deduplicates generic template labels.
		foreach (var (key, _) in state.Context.TypeAliases.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		{
			if (IsReachableNamespace(state, key))
			{
				AddCandidate(candidates, seen, Leaf(key), CompletionKind.Type);
			}
		}

		foreach (var (symbol, key) in types.OrderBy(typeEntry => typeEntry.Symbol.Name, StringComparer.Ordinal))
		{
			if (!IsReachableNamespace(state, key))
				continue;

			var label = Leaf(symbol.Name);
			if (IsTypeAccessible(state, symbol))
			{
				AddCandidate(candidates, seen, label, CompletionKind.Type);
			}
		}
	}

	/// <summary>
	/// Reports whether a type is accessible from the current query unit, preserving the legacy
	/// visibility bypass used by older tooling.
	/// </summary>
	private static bool IsTypeAccessible(QueryState state, TypeSymbol symbol)
	{
		if (state.Context.LegacyVisibility)
			return true;

		return VisibilityChecker.IsAccessible(symbol.Visibility, state.Context.CurrentUnit, GetDeclaringUnit(state, symbol));
	}

	/// <summary>
	/// Adds namespace aliases, declared namespace paths, relative next segments, and active
	/// using-prefixed names as namespace candidates.
	/// </summary>
	private static void AddNamespaceCandidates(
		QueryState state,
		List<CompletionCandidate> candidates,
		HashSet<(string Label, CompletionKind Kind)> seen)
	{
		var labels = new SortedSet<string>(StringComparer.Ordinal);
		var currentNamespace = state.Context.CurrentNamespace;
		var activeUsings = state.Context.GetActiveUsings(state.Unit);

		// A namespace alias declared with `using Alias = Namespace;` is itself usable as the
		// prefix of a qualified name (`Alias.Member`), so it is offered alongside declared
		// namespaces. GetActiveUsings intentionally excludes aliases, hence the separate source.
		foreach (var alias in state.Context.GetNamespaceAliases(state.Unit).Keys)
		{
			labels.Add(alias);
		}

		foreach (var declared in state.Context.DeclaredNamespaces)
		{
			if (string.IsNullOrEmpty(declared))
				continue;

			// A fully-qualified path can always start at its root segment.
			AddFirstNamespaceSegment(labels, declared);

			// ResolveType/ResolveQualifiedGlobal also allow names relative to the current namespace
			// and active usings. Offer only the next segment from those same prefixes instead of
			// leaking an unrelated nested leaf that would not resolve on its own.
			var canResolveRelative = !string.IsNullOrEmpty(currentNamespace);
			if (canResolveRelative && TryGetRelativeNamespace(declared, currentNamespace!, out var localRelative))
			{
				AddFirstNamespaceSegment(labels, localRelative);
			}

			foreach (var usingNamespace in activeUsings)
			{
				if (TryGetRelativeNamespace(declared, usingNamespace, out var importedRelative))
				{
					AddFirstNamespaceSegment(labels, importedRelative);
				}
			}
		}

		foreach (var label in labels)
		{
			AddCandidate(candidates, seen, label, CompletionKind.Namespace);
		}
	}

	/// <summary>
	/// Extracts the relative suffix of <paramref name="declared"/> directly beneath
	/// <paramref name="prefix"/>, or returns false when the path is not deeper inside it.
	/// </summary>
	/// <returns>
	/// True when <paramref name="declared"/> starts with <paramref name="prefix"/> followed by a
	/// dot; otherwise false.
	/// </returns>
	private static bool TryGetRelativeNamespace(string declared, string prefix, out string relative)
	{
		relative = string.Empty;

		if (declared.Length <= prefix.Length)
			return false;

		if (!declared.StartsWith(prefix, StringComparison.Ordinal))
			return false;

		if (declared[prefix.Length] != '.')
			return false;

		relative = declared[(prefix.Length + 1)..];

		return true;
	}

	/// <summary>
	/// Adds the first dot-separated segment of a namespace path to the candidate label set.
	/// </summary>
	private static void AddFirstNamespaceSegment(SortedSet<string> labels, string path)
	{
		if (string.IsNullOrEmpty(path))
			return;

		var firstDotIndex = path.IndexOf('.');
		labels.Add(firstDotIndex < 0 ? path : path[..firstDotIndex]);
	}

	/// <summary>
	/// Enumerates member candidates for a receiver, including fields, variants, associated
	/// functions, extensions, and array or slice length.
	/// </summary>
	private static IReadOnlyList<CompletionCandidate> EnumerateMemberCandidates(
		MemberAccessExpressionSyntax memberNode,
		Dictionary<string, ScopedVariable> visible,
		QueryState state)
	{
		var candidates = new List<CompletionCandidate>();
		var receiver = memberNode.Expression;
		TypeSymbol? type = null;
		var isEnumTypeNameReceiver = false;
		var isTypeNameReceiver = false;
		string? dotted = null;

		if (ExpressionTypeResolver.GetDottedName(receiver) is { } dottedName)
		{
			dotted = dottedName;
			var dotIndex = dottedName.LastIndexOf('.');

			if (dotIndex >= 0)
			{
				type = state.Context.ResolveQualifiedGlobal(
					dottedName[..dotIndex],
					dottedName[(dotIndex + 1)..])?.Type;
			}
			else
			{
				type = state.Context.ResolveGlobalReference(dottedName, out _)?.Type;
			}

			// A receiver written as a written type name - including one with explicit generic
			// arguments such as Option<int>. - resolves through the same written-type path the
			// binder uses. A value that shadows the name is never re-read as a type.
			if (type is null && !IsValueName(dottedName, visible, state))
			{
				var writtenType = ResolveWrittenType(state, dottedName);
				if (writtenType is StructTypeSymbol or UnionTypeSymbol or EnumTypeSymbol)
				{
					type = writtenType;
					isEnumTypeNameReceiver = writtenType is EnumTypeSymbol;
					isTypeNameReceiver = !isEnumTypeNameReceiver;
				}
			}

			// A receiver written as a type name (Layout. / System.Memory.Layout.) selects the
			// associated callables of that owner. A receiver that resolves to a value is never
			// re-read as a type name, so a local that shadows a type name stays a value receiver.
			// The owner is resolved semantically by walking the receiver's own prefixes, so a
			// qualified owner works even when the type was already found above by a bare lookup.
			if (!isEnumTypeNameReceiver && !IsValueName(dottedName, visible, state))
			{
				if (TryResolveOwnerType(state, dottedName, out var ownerType))
				{
					type = ownerType;
					isTypeNameReceiver = true;
				}
			}
		}

		// A namespace receiver completes to the namespace's own declarations (free functions,
		// types, nested namespaces) using the compiler's namespace/using semantics. An
		// unresolved namespace yields no members - never a global/keyword fallback.
		if (type is null && !isEnumTypeNameReceiver && dotted is not null)
		{
			var isNamespace = TryResolveNamespace(state, dotted, visible, out var namespaceName);
			if (isNamespace)
				return EnumerateNamespaceMembers(namespaceName, state);
		}

		type ??= ExpressionTypeResolver.Resolve(state.Context, visible, receiver);

		if (type is PointerTypeSymbol pointer)
		{
			type = pointer.ReferencedType;
		}

		if (type is null)
			return candidates;

		switch (type)
		{
			case EnumTypeSymbol enumType when isEnumTypeNameReceiver:
				{
					var seen = new HashSet<string>(StringComparer.Ordinal);
					foreach (var variant in enumType.Variants)
					{
						AddCandidate(candidates, seen, variant.Name, variant.Name, CompletionKind.EnumVariant);
					}

					var enumMetadataNames = new[] { "Min", "Max", "Count", "Values" };
					foreach (var metadataName in enumMetadataNames)
					{
						AddCandidate(candidates, seen, metadataName, metadataName, CompletionKind.EnumMetadata);
					}

					break;
				}

			case EnumTypeSymbol:
				if (!isTypeNameReceiver)
				{
					AddExtensionMethods(candidates, type, state);
				}

				break;

			case UnionTypeSymbol unionType:
				foreach (var field in unionType.Fields)
				{
					if (!IsFieldVisible(state, unionType, field.Visibility))
						continue;

					AddCandidate(candidates, field.Name, field.Name, CompletionKind.UnionVariant);
				}

				if (isTypeNameReceiver)
				{
					AddAssociatedFunctions(candidates, type, state);
				}
				else
				{
					AddExtensionMethods(candidates, type, state);
				}

				break;

			case StructTypeSymbol structType:
				if (!isTypeNameReceiver)
				{
					foreach (var field in structType.Fields)
					{
						if (!IsFieldVisible(state, structType, field.Visibility))
							continue;

						AddCandidate(candidates, field.Name, field.Name, CompletionKind.StructField);
					}
				}

				if (isTypeNameReceiver)
				{
					AddAssociatedFunctions(candidates, type, state);
				}
				else
				{
					AddExtensionMethods(candidates, type, state);
				}

				break;

			default:
				if (type is SliceTypeSymbol or ArrayTypeSymbol)
				{
					AddCandidate(candidates, "Length", "Length", CompletionKind.ArrayLength);
				}
				else if (type.Name.EndsWith("[]"))
				{
					AddCandidate(candidates, "Length", "Length", CompletionKind.ArrayLength);
				}

				break;
		}

		return candidates;
	}

	/// <summary>
	/// Whether a written receiver name denotes a value (completion-visible local/parameter or a
	/// declared global) rather than a type name. Value receivers never gain associated callables.
	/// </summary>
	private static bool IsValueName(string dottedName, Dictionary<string, ScopedVariable> visible, QueryState state)
	{
		var leaf = dottedName[(dottedName.LastIndexOf('.') + 1)..];
		if (visible.ContainsKey(leaf))
			return true;

		return state.Context.ResolveGlobalReference(leaf, out _) is not null;
	}

	/// <summary>
	/// Resolves the longest written prefix of a dotted receiver that names a struct, union, or
	/// enum type, using the compiler's own type lookup (current namespace, then active usings).
	/// The whole receiver is tried first because at <c>Owner.</c> the owner is the entire written
	/// name - a bare owner has no member separator, and a generic owner
	/// (<c>Result&lt;int, MyError&gt;.</c>) has none outside its argument list.
	/// </summary>
	private static bool TryResolveOwnerType(QueryState state, string dottedName, out TypeSymbol ownerType)
	{
		ownerType = null!;

		var dot = LastTopLevelDotIndex(dottedName);
		var end = dot < 0 ? dottedName.Length : dot;

		while (end > 0)
		{
			if (state.Context.TryResolveTypeByLookupName(dottedName[..end], state.Unit, out var resolved))
			{
				if (resolved is StructTypeSymbol or UnionTypeSymbol or EnumTypeSymbol)
				{
					ownerType = resolved;
					return true;
				}
			}

			dot = LastTopLevelDotIndex(dottedName[..end]);
			if (dot < 0)
				return false;

			end = dot;
		}

		return false;
	}

	/// <summary>
	/// Index of the last '.' that is not inside a generic argument list, or -1 when there is none.
	/// A qualified owner may itself contain dots (<c>System.Memory.Layout</c>, and the qualified
	/// names inside <c>Result&lt;int, MyError&gt;</c>), so only a top-level dot separates owner from
	/// member.
	/// </summary>
	private static int LastTopLevelDotIndex(string name)
	{
		var depth = 0;
		var lastDotIndex = -1;

		for (var index = 0; index < name.Length; index++)
		{
			switch (name[index])
			{
				case '<':
					depth++;

					break;

				case '>':
					if (depth > 0)
					{
						depth--;
					}

					break;

				case '.' when depth == 0:
					lastDotIndex = index;

					break;
			}
		}

		return lastDotIndex;
	}

	/// <summary>
	/// Resolves a (possibly dotted) receiver name to a declared namespace, first as written, then
	/// through the current unit's namespace aliases, then through its active <c>using</c> namespaces.
	/// Returns false when the name does not denote a namespace.
	/// </summary>
	private static bool TryResolveNamespace(
		QueryState state,
		string dotted,
		Dictionary<string, ScopedVariable> visible,
		out string namespaceName)
	{
		if (IsNamespace(state, dotted))
		{
			namespaceName = dotted;

			return true;
		}

		// 'using Alias = Namespace.Path;' makes Alias a namespace prefix and nothing more, so it
		// completes to the target's members - never to the alias' own scope. A local that already
		// owns the spelling keeps the value path, matching the compiler's resolution order.
		if (!IsValueName(dotted, visible, state))
		{
			var aliases = state.Context.GetNamespaceAliases(state.Unit);
			if (aliases.TryGetValue(dotted, out var alias) && IsNamespace(state, alias.NamespaceName))
			{
				namespaceName = alias.NamespaceName;

				return true;
			}
		}

		foreach (var active in state.Context.GetActiveUsings(state.Unit))
		{
			var candidate = active + "." + dotted;
			if (IsNamespace(state, candidate))
			{
				namespaceName = candidate;

				return true;
			}
		}

		namespaceName = string.Empty;

		return false;
	}

	/// <summary>
	/// Whether <paramref name="candidate"/> denotes a namespace: it is declared, or it is the
	/// dotted prefix of a declared global/function-template/type. Uses the compiler's own tables.
	/// </summary>
	private static bool IsNamespace(QueryState state, string candidate)
	{
		if (state.Context.DeclaredNamespaces.Contains(candidate))
			return true;

		var prefix = candidate + ".";
		if (HasKeyStartingWith(state.Context.OverloadedFunctions.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.AssociatedFunctions.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.GenericFunctionTemplates.Keys, prefix))
			return true;

		if (HasGenericExtensionTemplateStartingWith(state, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.InterfaceFunctionTemplates.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.ProtocolFunctionTemplates.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.StructTypes.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.UnionTypes.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.EnumTypes.Keys, prefix))
			return true;

		if (HasKeyStartingWith(state.Context.InterfaceTypes.Keys, prefix))
			return true;

		return HasKeyStartingWith(state.Context.ProtocolTypes.Keys, prefix);
	}

	/// <summary>
	/// Reports whether any namespace-scoped key starts with the candidate prefix.
	/// </summary>
	private static bool HasKeyStartingWith(IEnumerable<string> keys, string prefix)
	{
		foreach (var key in keys)
		{
			if (key.StartsWith(prefix, StringComparison.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Reports whether any generic extension template lookup name starts with the namespace
	/// prefix.
	/// </summary>
	private static bool HasGenericExtensionTemplateStartingWith(QueryState state, string prefix)
	{
		foreach (var (Owner, LookupName) in state.Context.GenericExtensionMethodTemplates.Keys)
		{
			if (LookupName.StartsWith(prefix, StringComparison.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Enumerates the declarations directly inside a namespace: free functions, function
	/// templates, named types and nested namespaces. Uses the compiler's own symbol tables and
	/// visibility rules; no name is hardcoded.
	/// </summary>
	/// <summary>
	/// Enumerates the declarations directly inside a namespace: free functions, function
	/// templates, named types and nested namespaces. Uses the compiler's own symbol tables and
	/// visibility rules; no name is hardcoded.
	/// </summary>
	private static IReadOnlyList<CompletionCandidate> EnumerateNamespaceMembers(string namespaceName, QueryState state)
	{
		var candidates = new List<CompletionCandidate>();
		var seen = new HashSet<(string Label, CompletionKind Kind)>();
		var prefix = namespaceName + ".";

		foreach (var (key, overloads) in state.Context.OverloadedFunctions)
		{
			if (!IsDirectNamespaceChild(key, prefix))
				continue;

			if (!overloads.Any(overload => IsVisible(state, overload.Visibility, overload.DeclaringUnit)))
				continue;

			AddCandidate(candidates, seen, key[prefix.Length..], CompletionKind.Function, key);
		}

		foreach (var (key, declaration) in state.Context.GenericFunctionTemplates)
		{
			AddNamespaceFunctionTemplate(candidates, seen, key, prefix, declaration, state);
		}

		foreach (var (key, declaration) in state.Context.InterfaceFunctionTemplates)
		{
			AddNamespaceFunctionTemplate(candidates, seen, key, prefix, declaration, state);
		}

		foreach (var (key, declaration) in state.Context.ProtocolFunctionTemplates)
		{
			AddNamespaceFunctionTemplate(candidates, seen, key, prefix, declaration, state);
		}

		AddNamespaceTypeCandidates(candidates, seen, prefix, state.Context.StructTypes, state);
		AddNamespaceTypeCandidates(candidates, seen, prefix, state.Context.UnionTypes, state);
		AddNamespaceTypeCandidates(candidates, seen, prefix, state.Context.EnumTypes, state);
		AddNamespaceTypeCandidates(candidates, seen, prefix, state.Context.InterfaceTypes, state);
		AddNamespaceTypeCandidates(candidates, seen, prefix, state.Context.ProtocolTypes, state);

		foreach (var declared in state.Context.DeclaredNamespaces)
		{
			if (IsDirectNamespaceChild(declared, prefix))
			{
				AddCandidate(candidates, seen, declared[prefix.Length..], CompletionKind.Namespace);
			}
		}

		return candidates;
	}

	/// <summary>
	/// Adds a namespace function-template candidate when its key is a visible direct child of the
	/// namespace.
	/// </summary>
	private static void AddNamespaceFunctionTemplate(
		List<CompletionCandidate> candidates,
		HashSet<(string Label, CompletionKind Kind)> seen,
		string key,
		string prefix,
		FunctionDeclarationSyntax declaration,
		QueryState state)
	{
		if (!IsDirectNamespaceChild(key, prefix))
			return;

		var declaringUnit = state.Context.SymbolUnits.TryGetValue(key, out var unit) ? unit : null;
		if (!IsVisible(state, declaration.Visibility, declaringUnit))
			return;

		AddCandidate(candidates, seen, key[prefix.Length..], CompletionKind.Function, key);
	}

	/// <summary>
	/// Adds visible types from one symbol table that are direct children of the namespace.
	/// </summary>
	private static void AddNamespaceTypeCandidates<T>(
		List<CompletionCandidate> candidates,
		HashSet<(string Label, CompletionKind Kind)> seen,
		string prefix,
		IReadOnlyDictionary<string, T> types,
		QueryState state)
		where T : TypeSymbol
	{
		foreach (var (key, symbol) in types)
		{
			if (!IsDirectNamespaceChild(key, prefix))
				continue;

			if (!IsVisible(state, symbol.Visibility, GetDeclaringUnit(state, symbol)))
				continue;

			AddCandidate(candidates, seen, key[prefix.Length..], CompletionKind.Type);
		}
	}

	/// <summary>
	/// Reports whether a mangled symbol name is a direct child of the namespace prefix.
	/// </summary>
	private static bool IsDirectNamespaceChild(string mangledName, string prefix)
	{
		if (!mangledName.StartsWith(prefix, StringComparison.Ordinal))
			return false;

		return mangledName.IndexOf('.', prefix.Length) < 0;
	}

	/// <summary>
	/// Adds visible extension methods for a receiver type, preserving compiler-selected overload
	/// group keys.
	/// </summary>
	private static void AddExtensionMethods(List<CompletionCandidate> candidates, TypeSymbol type, QueryState state)
	{
		// Preserve the exact overload-group key selected by the compiler. Rich completion must
		// never rebuild a member overload set from the short source name because unrelated
		// receiver types can legitimately expose methods with the same spelling.
		var visibleMethods = new SortedDictionary<string, string?>(StringComparer.Ordinal);

		foreach (var (memberName, function) in state.Context.GetExtensionMethodCandidates(type, state.Unit))
		{
			if (!IsVisible(state, function.Visibility, function.DeclaringUnit))
				continue;

			visibleMethods.TryAdd(memberName, FindCallableGroupKey(state.Context, function));
		}

		foreach (var (methodName, groupKey) in visibleMethods)
		{
			candidates.Add(new CompletionCandidate(methodName, methodName, CompletionKind.Method, groupKey));
		}
	}

	/// <summary>
	/// Adds the associated (receiverless) callables of a type written as a receiver. Associated
	/// functions are offered only for a type receiver; a value receiver never sees them.
	/// </summary>
	private static void AddAssociatedFunctions(List<CompletionCandidate> candidates, TypeSymbol type, QueryState state)
	{
		var visibleFunctions = new SortedDictionary<string, string?>(StringComparer.Ordinal);

		foreach (var (memberName, function) in state.Context.GetAssociatedFunctionCandidates(type, state.Unit))
		{
			// Operators are associated callables but are never named in source: they are reached
			// through the operator token in an expression, so offering their mangled token
			// (`op_add`) as a member label would be both misleading and non-insertable.
			if (OperatorTokens.IsOperatorToken(memberName))
				continue;

			if (!IsVisible(state, function.Visibility, function.DeclaringUnit))
				continue;

			visibleFunctions.TryAdd(memberName, FindCallableGroupKey(state.Context, function));
		}

		// An associated member that declares its own type parameters (`Layout .FromType<T>()`) is
		// parked as a template on its owner instead of entering the associated overload table, so it
		// is absent from the loop above. It is still a callable the reader can write at this cursor,
		// so it is offered from the template table by its source name.
		var genericDetails = new SortedDictionary<string, string>(StringComparer.Ordinal);

		foreach (var template in state.Context.GetGenericExtensionMethodTemplates(type, state.Unit))
		{
			var method = template.Method;
			if (!method.IsAssociated || OperatorTokens.IsOperatorToken(method.Name))
				continue;

			if (!IsVisible(state, method.SyntacticVisibility ?? Visibility.Internal, state.Unit))
				continue;

			visibleFunctions.TryAdd(method.Name, template.BaseMangledName);
			genericDetails[method.Name] = AssociatedSignatureOf(method);
		}

		foreach (var (functionName, groupKey) in visibleFunctions)
		{
			genericDetails.TryGetValue(functionName, out var signatureDetail);
			candidates.Add(new CompletionCandidate(functionName, functionName, CompletionKind.Method, groupKey, signatureDetail));
		}
	}

	/// <summary>
	/// The signature shown for an associated member that declares its own type parameters
	/// (`FromType&lt;T&gt;()`). Its parameter and return types are not resolved yet - the template is
	/// kept generic precisely so the IDE need not instantiate it - so the display names the method
	/// and its type parameters, which is what a reader needs to recognise the call.
	/// </summary>
	private static string AssociatedSignatureOf(FunctionDeclarationSyntax method)
	{
		var typeParameters = method.GenericParameters.Count == 0
			? string.Empty
			: $"<{string.Join(", ", method.GenericParameters)}>";

		return $"{method.Name}{typeParameters}()";
	}

	/// <summary>
	/// Finds the overload-group key that contains the function in either callable table.
	/// </summary>
	private static string? FindCallableGroupKey(BindingContext context, FunctionSymbol function)
	{
		foreach (var (key, overloads) in context.OverloadedFunctions)
		{
			if (overloads.Any(overload => ReferenceEquals(overload, function)))
				return key;
		}

		foreach (var (key, overloads) in context.AssociatedFunctions)
		{
			if (overloads.Any(overload => ReferenceEquals(overload, function)))
				return key;
		}

		return null;
	}

	/// <summary>
	/// Reports whether a callable carries the compiler-generated receiver parameter.
	/// </summary>
	private static bool IsReceiverBacked(FunctionSymbol function)
	{
		if (function.Parameters.Count == 0)
			return false;

		return string.Equals(function.Parameters[0].Name, "this", StringComparison.Ordinal);
	}

	/// <summary>
	/// Adds a deduplicated candidate identified by display label and completion kind.
	/// </summary>
	private static void AddCandidate(
		List<CompletionCandidate> candidates,
		HashSet<(string Label, CompletionKind Kind)> seen,
		string label,
		CompletionKind kind,
		string? callableGroupKey = null)
	{
		if (!seen.Add((label, kind)))
			return;

		candidates.Add(new CompletionCandidate(label, label, kind, callableGroupKey));
	}

	/// <summary>
	/// Adds a candidate deduplicated by display label when explicit insertion text is required.
	/// </summary>
	private static void AddCandidate(
		List<CompletionCandidate> candidates,
		HashSet<string> seen,
		string label,
		string insertText,
		CompletionKind kind)
	{
		if (!seen.Add(label))
			return;

		candidates.Add(new CompletionCandidate(label, insertText, kind));
	}

	/// <summary>
	/// Adds an undeduplicated candidate whose insertion text matches its display label.
	/// </summary>
	private static void AddCandidate(
		List<CompletionCandidate> candidates,
		string label,
		CompletionKind kind)
	{
		candidates.Add(new CompletionCandidate(label, label, kind));
	}

	/// <summary>
	/// Adds an undeduplicated candidate with explicit insertion text.
	/// </summary>
	private static void AddCandidate(
		List<CompletionCandidate> candidates,
		string label,
		string insertText,
		CompletionKind kind)
	{
		candidates.Add(new CompletionCandidate(label, insertText, kind));
	}

	/// <summary>
	/// Reports whether a symbol with the given visibility is accessible from the current unit.
	/// </summary>
	private static bool IsVisible(QueryState state, Visibility visibility, CompilationUnitSyntax? declaringUnit)
	{
		if (state.Context.LegacyVisibility)
			return true;

		return VisibilityChecker.IsAccessible(visibility, state.Context.CurrentUnit, declaringUnit);
	}

	/// <summary>
	/// Reports whether a field with the given visibility is accessible on its declaring owner.
	/// </summary>
	private static bool IsFieldVisible(QueryState state, TypeSymbol owner, Visibility visibility)
	{
		if (state.Context.LegacyVisibility)
			return true;

		return VisibilityChecker.IsAccessible(visibility, state.Context.CurrentUnit, GetDeclaringUnit(state, owner));
	}

	/// <summary>
	/// Reports whether the namespace prefix of a mangled symbol name is reachable from the current
	/// scope through the current namespace or active usings.
	/// </summary>
	private static bool IsReachableNamespace(QueryState state, string mangledName)
	{
		var lastDotIndex = mangledName.LastIndexOf('.');
		var namespacePart = lastDotIndex < 0 ? string.Empty : mangledName[..lastDotIndex];
		if (namespacePart.Length == 0)
			return true;

		if (string.Equals(namespacePart, state.Context.CurrentNamespace, StringComparison.Ordinal))
			return true;

		foreach (var usingNamespace in state.Context.GetActiveUsings(state.Unit))
		{
			if (string.Equals(namespacePart, usingNamespace, StringComparison.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Finds the compilation unit that declares a type, falling back to its generic template unit.
	/// </summary>
	private static CompilationUnitSyntax? GetDeclaringUnit(QueryState state, TypeSymbol type)
	{
		if (state.Context.SymbolUnits.TryGetValue(type.Name, out var directUnit))
			return directUnit;

		var genericIndex = type.Name.IndexOf('<');
		if (genericIndex > 0)
		{
			if (state.Context.SymbolUnits.TryGetValue(type.Name[..genericIndex], out var templateUnit))
				return templateUnit;
		}

		return null;
	}

	/// <summary>
	/// Resolves a written type name from completion context, returning no type for absent or
	/// whitespace input.
	/// </summary>
	/// <returns>
	/// The resolved semantic type, or <see langword="null"/> when input is empty or unresolved.
	/// </returns>
	private static TypeSymbol? ResolveTypeOrNull(QueryState state, string? typeName)
	{
		if (string.IsNullOrWhiteSpace(typeName))
			return null;

		var text = typeName.Trim();
		var isReferenceType = text.StartsWith("refvar ", StringComparison.Ordinal)
			|| text.StartsWith("ref ", StringComparison.Ordinal);
		if (isReferenceType)
			return state.Context.ResolveType(text);

		return state.Context.ResolveType(state.Context.NormalizeGenericName(text));
	}

	/// <summary>
	/// Resolves a receiver written as a type name, tolerating explicit generic arguments. A receiver
	/// such as <c>Option&lt;int&gt;.</c> carries type arguments that the plain name lookup may not
	/// accept, so when the full name does not resolve, retry with the arguments stripped to reach the
	/// generic template's members.
	/// </summary>
	private static TypeSymbol? ResolveWrittenType(QueryState state, string name)
	{
		var normalizedName = state.Context.NormalizeGenericName(name);
		if (state.Context.ResolveType(normalizedName) is { } resolved)
			return resolved;

		var genericIndex = name.IndexOf('<');
		if (genericIndex > 0)
			return state.Context.ResolveType(state.Context.NormalizeGenericName(name[..genericIndex]));

		return null;
	}

	/// <summary>
	/// Finds the innermost aggregate literal whose braces contain <paramref name="position"/>, so a
	/// cursor between <c>{</c> and <c>}</c> is treated as a field-initializer position rather than a
	/// free expression. The type-name prefix guard keeps a cursor on the type name itself (for
	/// example <c>Wi|ndow {</c>) out of the initializer context.
	/// </summary>
	private static StructInitializationExpressionSyntax? FindEnclosingInitializer(SyntaxNode node, int position)
	{
		foreach (var child in node.GetChildren())
		{
			if (!Touching(child.Span, position))
				continue;

			if (child is MemberInitializerSyntax member)
			{
				// Inside a member initializer the cursor is either in the field-name region (the
				// enclosing aggregate literal owns the completion) or in the value region (an
				// ordinary expression position, which may itself hold a nested aggregate literal).
				if (Touching(member.Expression.Span, position))
					return FindEnclosingInitializer(member.Expression, position);

				return node as StructInitializationExpressionSyntax;
			}

			var nested = FindEnclosingInitializer(child, position);
			if (nested is not null)
				return nested;
		}

		if (node is StructInitializationExpressionSyntax initializer)
		{
			var typeNameEnd = initializer.Span.Start + initializer.StructTypeName.Length;
			if (position >= typeNameEnd)
				return initializer;
		}

		return null;
	}

	/// <summary>
	/// Resolves the declared type of a member of an aggregate literal, or <c>null</c> when the
	/// aggregate type or the field is unknown. Used to reason about a value slot's expected type
	/// without depending on the recovered initializer node surviving the parser.
	/// </summary>
	public static TypeSymbol? ResolveInitializerFieldType(
		BindingContext context,
		string typeName,
		string fieldName)
	{
		var owner = context.ResolveType(context.NormalizeGenericName(typeName));

		return owner switch
		{
			StructTypeSymbol structure => structure.FindField(fieldName)?.Type,
			UnionTypeSymbol union => union.FindField(fieldName)?.Type,
			_ => null,
		};
	}

	/// <summary>
	/// Reports whether the named field of the named aggregate literal is a raw pointer, so a value
	/// slot for it must respect the raw-pointer null rule.
	/// </summary>
	public static bool IsRawPointerInitializerField(
		BindingContext context,
		string typeName,
		string fieldName)
	{
		return ResolveInitializerFieldType(context, typeName, fieldName) is RawPointerTypeSymbol;
	}

	/// <summary>
	/// Reports whether the position sits inside an effective unsafe region: an <c>unsafe</c> block
	/// or a function whose modifier is <c>unsafe</c>.
	/// </summary>
	public static bool IsWithinUnsafeRegion(SyntaxNode node, int position)
	{
		if (!Touching(node.Span, position))
			return false;

		if (node is UnsafeBlockStatementSyntax)
			return true;

		if (node is FunctionDeclarationSyntax function && function.Modifier == SafetyTier.Unsafe)
			return true;

		foreach (var child in node.GetChildren())
		{
			if (IsWithinUnsafeRegion(child, position))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Offers only the eligible instance fields of the aggregate being initialized. Supplied fields
	/// are excluded, accessibility is honored, and no ambient globals or functions leak in. The
	/// insertion text appends <c> = </c> so the field value can be filled immediately.
	/// </summary>
	private static IReadOnlyList<CompletionCandidate> EnumerateInitializerCandidates(
		StructInitializationExpressionSyntax initializer,
		QueryState state)
	{
		var candidates = new List<CompletionCandidate>();
		var type = ResolveTypeOrNull(state, initializer.StructTypeName);
		if (type is null)
			return candidates;

		var supplied = new HashSet<string>(StringComparer.Ordinal);

		foreach (var member in initializer.Initializers)
		{
			supplied.Add(member.MemberName);
		}

		var seen = new HashSet<string>(StringComparer.Ordinal);

		switch (type)
		{
			case StructTypeSymbol structType:
				foreach (var field in structType.Fields)
				{
					if (supplied.Contains(field.Name))
						continue;

					if (!IsFieldVisible(state, structType, field.Visibility))
						continue;

					if (!seen.Add(field.Name))
						continue;

					candidates.Add(new CompletionCandidate(
						field.Name, $"{field.Name} = ", CompletionKind.StructField, null,
						$"{field.Type.Name} {structType.Name}.{field.Name}"));
				}

				break;

			case UnionTypeSymbol unionType:
				foreach (var field in unionType.Fields)
				{
					if (field.IsVoidVariant)
						continue;

					if (supplied.Contains(field.Name))
						continue;

					if (!IsFieldVisible(state, unionType, field.Visibility))
						continue;

					if (!seen.Add(field.Name))
						continue;

					candidates.Add(new CompletionCandidate(
						field.Name, $"{field.Name} = ", CompletionKind.UnionVariant, null,
						$"{field.Type.Name} {unionType.Name}.{field.Name}"));
				}

				break;
		}

		return candidates;
	}

	/// <summary>
	/// Resolves a variable declaration's type from its compiler symbol, written type, or
	/// initializer, in that order.
	/// </summary>
	/// <returns>
	/// The variable's semantic type, or <see langword="null"/> when none can be inferred.
	/// </returns>
	private static TypeSymbol? ResolveVariableType(
		QueryState state,
		VariableDeclarationSyntax variable,
		List<ScopedVariable> frame)
	{
		if (state.Context.VariableSymbols.TryGetValue(variable, out var symbol) && symbol.Type is not null)
			return symbol.Type;

		if (!string.IsNullOrWhiteSpace(variable.Type))
			return ResolveTypeOrNull(state, variable.Type);

		// A `val` written without a type takes its type from the initializer. Inside an
		// uninstantiated template body the compiler emitted no variable symbol at all, so without
		// this `default(A)` types nothing and every member written on the result stays unreachable.
		var preceding = new Dictionary<string, ScopedVariable>(StringComparer.Ordinal);

		foreach (var scopedVariable in frame)
		{
			preceding[scopedVariable.Name] = scopedVariable;
		}

		return ExpressionTypeResolver.Resolve(state.Context, preceding, variable.Initializer);
	}

	/// <summary>
	/// Reports whether <paramref name="position"/> lies within the half-open text span.
	/// </summary>
	private static bool StrictContains(TextSpan span, int position)
	{
		return span.Start <= position && position < span.End;
	}

	/// <summary>
	/// Reports whether <paramref name="position"/> lies on or within the inclusive text span.
	/// </summary>
	private static bool Touching(TextSpan span, int position)
	{
		return span.Start <= position && position <= span.End;
	}

	/// <summary>
	/// Returns the final segment of a dotted or mangled symbol name.
	/// </summary>
	private static string Leaf(string mangledName)
	{
		var lastDotIndex = mangledName.LastIndexOf('.');

		return lastDotIndex < 0 ? mangledName : mangledName[(lastDotIndex + 1)..];
	}

	/// <summary>
	/// Captures the binding context and cursor position shared by completion helpers for one query.
	/// </summary>
	private sealed class QueryState(BindingContext context, CompilationUnitSyntax unit, int position)
	{
		/// <summary>
		/// Gets the binding context used to resolve symbols and compiler-owned completion facts.
		/// </summary>
		public BindingContext Context { get; } = context;

		/// <summary>
		/// Gets the compilation unit containing the completion cursor.
		/// </summary>
		public CompilationUnitSyntax Unit { get; } = unit;

		/// <summary>
		/// Gets the character position of the completion cursor within the syntax tree.
		/// </summary>
		public int Position { get; } = position;
	}
}
