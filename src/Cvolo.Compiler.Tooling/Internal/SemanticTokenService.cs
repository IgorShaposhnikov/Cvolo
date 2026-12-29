using Antlr4.Runtime;
using Cvolo.Analysis;
using Cvolo.Analysis.Completion;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Computes semantic tokens for one document from the compiler's own binding: every declaration
/// name and resolvable identifier/member/call occurrence is classified with the LSP-4 resolver, so
/// the result is semantic (never lexical) and snapshot-pinned. Unresolved occurrences are omitted.
/// </summary>
internal static class SemanticTokenService
{
	/// <summary>
	/// Computes semantic tokens for a document from its bound syntax and reports observation metrics.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis and observer services.
	/// </param>
	/// <param name="document">
	/// The document whose semantic tokens are computed.
	/// </param>
	/// <returns>
	/// The ordered semantic tokens for bound occurrences, or an empty list when no bound unit exists.
	/// </returns>
	internal static IReadOnlyList<SemanticTokenInfo> Compute(ProjectSnapshot snapshot, DocumentSnapshot document)
	{
		var observer = snapshot.Observer.Safe();
		var scope = observer.BeginOperation(new OperationStart
		{
			Event = "classification.document.started",
			Stage = "classification.document",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L1,
			SnapshotId = snapshot.SnapshotId,
		});

		var analysis = snapshot.GetAnalysis();
		if (analysis.BinderContext is null)
		{
			scope.Complete("not_available", attributes: [new KeyValuePair<string, string>("unavailableReason", "no_bound_unit")]);

			return [];
		}

		if (!analysis.UnitsByDocument.TryGetValue(document.Id, out var unit))
		{
			scope.Complete("not_available", attributes: [new KeyValuePair<string, string>("unavailableReason", "no_bound_unit")]);

			return [];
		}

		if (unit is null)
		{
			scope.Complete("not_available", attributes: [new KeyValuePair<string, string>("unavailableReason", "no_bound_unit")]);

			return [];
		}

		var source = document.Text.ToString();
		var tokens = new List<SemanticTokenInfo>();
		var seen = new HashSet<(int Start, int Length)>();
		var candidateCount = 0;
		var unresolvedCount = 0;
		var firstUnresolvedPosition = -1;
		var binderContext = analysis.BinderContext;

		foreach (var node in Descendants(unit))
		{
			if (node is NamespaceDeclarationSyntax declaration)
			{
				AddNamespaceHeaderTokens(node, declaration.Name, source, tokens, seen);
			}
			else if (node is UsingDirectiveSyntax import && NamespaceExists(binderContext, import.NamespaceName))
			{
				AddNamespaceHeaderTokens(node, import.NamespaceName, source, tokens, seen);
			}

			if (TryAddDirectToken(node, source, tokens, seen))
				continue;

			// A non-dotted call name is not resolved by the symbol resolver (a call has
			// no callee child node), so a name that denotes a type would otherwise fall
			// back to the lexical function colour. Resolve it as a type here.
			if (node is CallExpressionSyntax calleeTypeCall)
			{
				TryAddCalleeTypeToken(binderContext, unit, calleeTypeCall, source, tokens, seen);
			}

			// A namespace or namespace-alias receiver in a qualified reference resolves to no
			// value/type symbol, so it would otherwise lose its scope colour. Classify the
			// receiver name directly when it names a declared namespace or alias.
			if (node is MemberAccessExpressionSyntax memberAccess)
			{
				TryAddNamespaceReceiverToken(binderContext, unit, memberAccess.Expression, source, tokens, seen);
			}
			else if (node is CallExpressionSyntax receiverCall)
			{
				TryAddNamespaceReceiverToken(binderContext, unit, receiverCall, source, tokens, seen);
			}

			foreach (var position in CandidatePositions(node, source))
			{
				if (position < 0)
					continue;

				candidateCount++;
				var resolved = CompletionQuery.ResolveSymbol(binderContext, unit, position, includeDocumentationAndType: false);
				if (resolved is null)
				{
					unresolvedCount++;

					if (firstUnresolvedPosition < 0)
					{
						firstUnresolvedPosition = position;
					}

					continue;
				}

				var span = IdentifierSpan(source, resolved.SubjectSpan);
				if (span.Length <= 0)
					continue;

				var isNewToken = seen.Add((span.Start, span.Length));
				if (!isNewToken)
					continue;

				tokens.Add(new SemanticTokenInfo(span, NavigationIndex.MapKind(resolved.Kind), ModifiersFor(node, source, span, resolved)));
			}
		}

		// Recovery masks incomplete declarations from the syntax tree, but the
		// original source still contains their type heads. Restore semantic
		// colours only when those names resolve to real compiler types.
		AddRecoveredTypeHeads(binderContext, unit, source, tokens, seen);

		var ordered = tokens
			.OrderBy(token => token.Span.Start)
			.ThenBy(token => token.Span.Length)
			.ToArray();

		var summaryAttributes = new List<KeyValuePair<string, string>>
		{
			new("tokenCount", ordered.Length.ToString()),
			new("candidateCount", candidateCount.ToString()),
			new("unresolvedCount", unresolvedCount.ToString()),
		};

		if (firstUnresolvedPosition >= 0)
		{
			summaryAttributes.Add(new("firstUnresolvedPosition", firstUnresolvedPosition.ToString()));
		}

		if (observer.IsEnabled(CompilerEventKind.Metric, DiagnosticDetail.L1))
		{
			observer.Emit(new CompilerEvent
			{
				Event = "semantic_tokens.encoded",
				Kind = CompilerEventKind.Metric,
				Detail = DiagnosticDetail.L1,
				Stage = "classification.document",
				Outcome = "encoded",
				SnapshotId = snapshot.SnapshotId,
				Attributes = summaryAttributes,
			});
		}

		scope.Complete("success", attributes: summaryAttributes);

		return ordered;
	}

	/// <summary>
	/// Keeps semantic token spans on one identifier. Some tooling symbol
	/// results intentionally cover a whole generic receiver for hover; token
	/// decoration must still stay within the first identifier.
	/// </summary>
	private static TextSpan IdentifierSpan(string source, Cvolo.Core.Diagnostics.TextSpan subject)
	{
		var start = Math.Clamp(subject.Start, 0, source.Length);
		var end = Math.Clamp(subject.End, start, source.Length);
		if (start < end && IsIdentifierStart(source[start]) && IsIdentifierPart(source[end - 1]))
		{
			return new TextSpan(subject.Start, subject.Length);
		}

		if (start < source.Length && IsIdentifierStart(source[start]))
		{
			if (source.IndexOf('<', start, Math.Max(0, end - start)) >= 0)
			{
				var length = 1;

				while (start + length < source.Length && IsIdentifierPart(source[start + length]))
				{
					length++;
				}

				return new TextSpan(start, length);
			}
		}

		return new TextSpan(subject.Start, subject.Length);
	}

	/// <summary>
	/// Checks whether a character can start a Cvolo identifier.
	/// </summary>
	/// <param name="value">
	/// The character to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is a letter or underscore; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsIdentifierStart(char value)
	{
		return char.IsLetter(value) || value == '_';
	}

	/// <summary>
	/// Checks whether a character can continue a Cvolo identifier.
	/// </summary>
	/// <param name="value">
	/// The character to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is a letter, digit, or underscore; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsIdentifierPart(char value)
	{
		return char.IsLetterOrDigit(value) || value == '_';
	}

	/// <summary>
	/// Colour a known type in a partial declaration before the next independent
	/// control-flow statement. Such declarations are deliberately masked during
	/// parser recovery, so they have no AST node for the usual semantic-token walk.
	/// Inspect lexer tokens rather than text/uppercase heuristics: comments,
	/// strings and unknown identifiers must never be invented as types.
	/// </summary>
	private static void AddRecoveredTypeHeads(
		BindingContext context, CompilationUnitSyntax unit, string source,
		List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		var lexer = new CvoloLexer(new AntlrInputStream(source));
		lexer.RemoveErrorListeners();
		var stream = new CommonTokenStream(lexer);
		stream.Fill();
		var visible = stream.GetTokens()
			.Where(token => token.Channel == Lexer.DefaultTokenChannel && token.Type != TokenConstants.EOF)
			.ToArray();

		using var resolution = context.EnterResolutionEnvironment(unit);
		{
			for (var i = 1; i + 1 < visible.Length; i++)
			{
				var head = visible[i];
				if (head.Type != CvoloLexer.Identifier)
				{
					continue;
				}

				if (visible[i - 1].Type is not (CvoloLexer.SEMI or CvoloLexer.LBRACE or CvoloLexer.RBRACE))
				{
					continue;
				}

				// The declaration may have a name, e.g. "Window x", but it must
				// still be unambiguously separated from the next control keyword.
				var end = i;

				while (end + 1 < visible.Length)
				{
					if (visible[end + 1].Line != head.Line)
					{
						break;
					}

					if (!IsPartialDeclarationToken(visible[end + 1].Type))
					{
						break;
					}

					end++;
				}

				// Only accept an unfinished declaration prefix, never an
				// assignment to a same-named value (Type = ...).
				if (visible[end].Type == CvoloLexer.ASSIGN)
				{
					if (end == i + 1)
					{
						continue;
					}
				}

				if (end + 1 >= visible.Length)
					continue;

				if (visible[end + 1].Line <= visible[end].Line)
					continue;

				if (!IsRecoveryStatementKeyword(visible[end + 1].Type))
					continue;

				if (head.StartIndex < 0)
					continue;

				var span = new TextSpan(head.StartIndex, head.Text!.Length);
				if (seen.Contains((span.Start, span.Length)))
					continue;

				var type = context.ResolveType(head.Text!);
				if (type is null)
					continue;

				seen.Add((span.Start, span.Length));
				tokens.Add(new SemanticTokenInfo(span, TypeKind(type), SemanticTokenModifiers.None));
			}
		}
	}

	/// <summary>
	/// Checks whether a lexer token type can continue a partially recovered declaration prefix.
	/// </summary>
	/// <param name="type">
	/// The lexer token type to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the token may appear in a declaration prefix; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsPartialDeclarationToken(int type)
	{
		return type is
			CvoloLexer.Identifier or CvoloLexer.ASSIGN or CvoloLexer.STAR
			or CvoloLexer.QMARK or CvoloLexer.LT or CvoloLexer.GT
			or CvoloLexer.COMMA or CvoloLexer.LBRACK or CvoloLexer.RBRACK
			or CvoloLexer.DOT or CvoloLexer.INT or CvoloLexer.UINT
			or CvoloLexer.LONG or CvoloLexer.ULONG or CvoloLexer.BOOL;
	}

	/// <summary>
	/// Checks whether a lexer token type starts a statement that closes a recovered declaration.
	/// </summary>
	/// <param name="type">
	/// The lexer token type to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the token is a recovery boundary statement keyword; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsRecoveryStatementKeyword(int type)
	{
		return type is
			CvoloLexer.IF or CvoloLexer.WHILE or CvoloLexer.FOR or CvoloLexer.FOREACH
			or CvoloLexer.RETURN or CvoloLexer.SWITCH or CvoloLexer.TRY
			or CvoloLexer.BREAK or CvoloLexer.CONTINUE or CvoloLexer.DEFER
			or CvoloLexer.UNSAFE or CvoloLexer.VAR or CvoloLexer.VAL;
	}

	/// <summary>
	/// Classifies a non-dotted call name that denotes a type. A call node has no callee
	/// child, so the symbol resolver does not resolve <c>WP</c> in <c>WP()</c>; a type name
	/// would otherwise fall back to the lexical function colour.
	/// </summary>
	private static void TryAddCalleeTypeToken(
		BindingContext context,
		CompilationUnitSyntax unit,
		CallExpressionSyntax call,
		string source,
		List<SemanticTokenInfo> tokens,
		HashSet<(int Start, int Length)> seen)
	{
		if (call.FunctionName.Contains('.'))
		{
			return;
		}

		if (!TryIndexOf(source, call.Span, call.FunctionName, out var nameStart))
		{
			return;
		}

		var type = context.ResolveType(context.GetMangledName(call.FunctionName, unit.NamespaceDeclaration?.Name))
			?? context.ResolveType(call.FunctionName);

		if (type is null)
		{
			return;
		}

		var span = new TextSpan(nameStart, call.FunctionName.Length);
		var isNewToken = seen.Add((span.Start, span.Length));
		if (!isNewToken)
		{
			return;
		}

		tokens.Add(new SemanticTokenInfo(span, TypeKind(type), SemanticTokenModifiers.None));
	}

	/// <summary>
	/// Maps a semantic type symbol onto the tooling symbol kind used for semantic tokens.
	/// </summary>
	/// <param name="type">
	/// The resolved type symbol to classify.
	/// </param>
	/// <returns>
	/// The tooling symbol kind representing <paramref name="type"/>.
	/// </returns>
	private static ToolingSymbolKind TypeKind(TypeSymbol type)
	{
		return type switch
		{
			StructTypeSymbol => ToolingSymbolKind.Struct,
			UnionTypeSymbol => ToolingSymbolKind.Union,
			EnumTypeSymbol => ToolingSymbolKind.Enum,
			InterfaceTypeSymbol => ToolingSymbolKind.Interface,
			ProtocolTypeSymbol => ToolingSymbolKind.Protocol,
			DelegateTypeSymbol => ToolingSymbolKind.Delegate,
			TypeParameterSymbol => ToolingSymbolKind.TypeParameter,
			_ => ToolingSymbolKind.OtherType,
		};
	}

	/// <summary>
	/// Adds keyword and operator tokens that come directly from syntax nodes without symbol lookup.
	/// </summary>
	/// <param name="node">
	/// The syntax node to classify.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="tokens">
	/// The semantic token accumulator.
	/// </param>
	/// <param name="seen">
	/// The set of token spans already recorded.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node was handled directly and identifier scanning should skip
	/// it; otherwise <see langword="false"/>.
	/// </returns>
	private static bool TryAddDirectToken(SyntaxNode node, string source, List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		switch (node)
		{
			case BooleanLiteralExpressionSyntax booleanLiteral:
				AddDirectToken(tokens, seen, booleanLiteral.Span, ToolingSymbolKind.Keyword);

				return true;
			case NullLiteralExpressionSyntax nullLiteral:
				AddDirectToken(tokens, seen, nullLiteral.Span, ToolingSymbolKind.Keyword);

				return true;
			case IdentifierExpressionSyntax identifier when identifier.Name == "this":
				AddDirectToken(tokens, seen, identifier.Span, ToolingSymbolKind.Keyword);

				return true;
			case FunctionDeclarationSyntax function when function.Receiver != ReceiverContract.None:
				TryAddReceiverToken(function, source, tokens, seen);

				return false;
			case BinaryExpressionSyntax binary:
				TryAddOperatorToken(binary, source, tokens, seen);

				return false;
			case CoalesceExpressionSyntax coalesce:
				TryAddCoalesceOperatorToken(coalesce, source, tokens, seen);

				return false;
			case OptionalChainExpressionSyntax optionalChain:
				TryAddOptionalChainOperatorToken(optionalChain, source, tokens, seen);

				return false;
			case OperatorDeclarationSyntax operatorDeclaration:
				// The declared operator token is the declaration's name; the `operator` keyword
				// itself stays unclassified so it renders as ordinary punctuation-adjacent text.
				AddDirectToken(tokens, seen, operatorDeclaration.OperatorSpan, ToolingSymbolKind.Operator);

				return false;
			case SizeofExpressionSyntax:
				AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(node.Span.Start, "sizeof".Length), ToolingSymbolKind.Keyword);

				return false;
			case AlignofExpressionSyntax:
				AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(node.Span.Start, "alignof".Length), ToolingSymbolKind.Keyword);

				return false;
			case OffsetofExpressionSyntax:
				AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(node.Span.Start, "offsetof".Length), ToolingSymbolKind.Keyword);

				return false;
			case DefaultExpressionSyntax:
				// `default(T)` carries the default-value keyword; only the keyword itself is
				// classified, so the parenthesised type argument keeps its ordinary type token.
				AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(node.Span.Start, "default".Length), ToolingSymbolKind.Keyword);

				return false;
			case FunctionDeclarationSyntax builtinFunction when builtinFunction.BuiltinSpan is { } builtinFunctionSpan:
				AddDirectToken(tokens, seen, builtinFunctionSpan, ToolingSymbolKind.Keyword);

				return false;
			case StructDeclarationSyntax builtinStruct when builtinStruct.BuiltinSpan is { } builtinStructSpan:
				AddDirectToken(tokens, seen, builtinStructSpan, ToolingSymbolKind.Keyword);

				return false;
			case UnionDeclarationSyntax builtinUnion when builtinUnion.BuiltinSpan is { } builtinUnionSpan:
				AddDirectToken(tokens, seen, builtinUnionSpan, ToolingSymbolKind.Keyword);

				return false;
			case EnumDeclarationSyntax builtinEnum when builtinEnum.BuiltinSpan is { } builtinEnumSpan:
				AddDirectToken(tokens, seen, builtinEnumSpan, ToolingSymbolKind.Keyword);

				return false;
			case ConstructorDeclarationSyntax builtinConstructor when builtinConstructor.BuiltinSpan is { } builtinConstructorSpan:
				AddDirectToken(tokens, seen, builtinConstructorSpan, ToolingSymbolKind.Keyword);

				return false;
			case DestructorDeclarationSyntax builtinDestructor when builtinDestructor.BuiltinSpan is { } builtinDestructorSpan:
				AddDirectToken(tokens, seen, builtinDestructorSpan, ToolingSymbolKind.Keyword);

				return false;
			case UsingDirectiveSyntax { AliasSpan: { } aliasSpan } namespaceAlias:
				// 'using Alias = Namespace.Path;' declares a compile-time namespace prefix, so the
				// alias name is the declaration and gets the alias token kind.
				AddDirectToken(tokens, seen, aliasSpan, ToolingSymbolKind.NamespaceAlias);

				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a namespace name is declared directly or as a prefix of a declared namespace.
	/// </summary>
	/// <param name="context">
	/// The binder context providing declared namespaces.
	/// </param>
	/// <param name="name">
	/// The namespace name to check.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the namespace exists in the binder; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool NamespaceExists(BindingContext context, string name)
	{
		if (context.DeclaredNamespaces.Contains(name))
			return true;

		return context.DeclaredNamespaces.Any(namespaceName =>
			namespaceName.StartsWith(name + ".", StringComparison.Ordinal));
	}

	/// <summary>
	/// Classifies the identifiers in a namespace declaration or using directive header.
	/// </summary>
	/// <param name="node">
	/// The namespace or using node whose header is inspected.
	/// </param>
	/// <param name="name">
	/// The namespace name to match in the header tokens.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="tokens">
	/// The semantic token accumulator.
	/// </param>
	/// <param name="seen">
	/// The set of token spans already recorded.
	/// </param>
	private static void AddNamespaceHeaderTokens(
		SyntaxNode node, string name, string source,
		List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		// Read actual lexer spans: comments and whitespace may separate dotted names.
		var lexer = new CvoloLexer(new AntlrInputStream(source[node.Span.Start..]));
		lexer.RemoveErrorListeners();
		var header = new List<IToken>();

		for (var token = lexer.NextToken(); token.Type != TokenConstants.EOF; token = lexer.NextToken())
		{
			if (token.Text is ";" or "{")
				break;

			if (token.Channel == Lexer.DefaultTokenChannel)
			{
				header.Add(token);
			}
		}

		var start = header.FindIndex(token => token.Text == "=");
		start = start >= 0 ? start + 1 : header.FindIndex(token => token.Text is "namespace" or "using") + 1;
		var parts = name.Split('.');
		if (start <= 0 || header.Count - start != parts.Length * 2 - 1)
			return;

		for (var i = 0; i < parts.Length; i++)
		{
			if (header[start + i * 2].Text != parts[i])
			{
				return;
			}

			if (i > 0 && header[start + i * 2 - 1].Text != ".")
			{
				return;
			}
		}

		for (var i = 0; i < parts.Length; i++)
		{
			var token = header[start + i * 2];
			AddDirectToken(
				tokens,
				seen,
				new Cvolo.Core.Diagnostics.TextSpan(node.Span.Start + token.StartIndex, token.Text.Length),
				ToolingSymbolKind.Namespace);
		}
	}

	/// <summary>
	/// Classifies a namespace receiver unless a real value/type symbol shadows it.
	/// </summary>
	private static void TryAddNamespaceReceiverToken(
		BindingContext context,
		CompilationUnitSyntax unit,
		SyntaxNode node,
		string source,
		List<SemanticTokenInfo> tokens,
		HashSet<(int Start, int Length)> seen)
	{
		string? name;
		int spanStart;

		switch (node)
		{
			case IdentifierExpressionSyntax identifier:
				name = identifier.Name;
				spanStart = identifier.Span.Start;

				break;

			case CallExpressionSyntax call when call.FunctionName.Contains('.'):
				name = ReceiverName(call.FunctionName);

				if (name is null || !TryIndexOf(source, call.Span, name, out var receiverStart))
					return;

				spanStart = receiverStart;

				break;

			default:
				return;
		}

		if (string.IsNullOrEmpty(name) || spanStart < 0)
			return;

		// A local, parameter or type that shadows the receiver takes precedence.
		// A qualified call has only a callee AST node: at the receiver position the
		// resolver can fall back to the call's *function* symbol (e.g. Cos), whose
		// SubjectSpan is farther along the source. That is not a receiver shadow.
		var separatorIndex = name.IndexOf('.');
		var firstSegmentLength = separatorIndex >= 0 ? separatorIndex : name.Length;
		var receiverResolution = CompletionQuery.ResolveSymbol(context, unit, spanStart, includeDocumentationAndType: false);
		if (receiverResolution is { } shadow)
		{
			if (shadow.SubjectSpan.Start == spanStart)
			{
				if (shadow.SubjectSpan.Length >= firstSegmentLength)
				{
					if (shadow.Kind != ResolvedSymbolKind.NamespaceAlias)
					{
						return;
					}
				}
			}
		}

		// Qualified calls store the receiver as one dotted name, but VS Code semantic
		// token spans must be individual identifiers. Recognize namespace prefixes
		// (including those known only through their children), preserving dots as
		// punctuation and distinguishing an alias from a regular namespace.
		var parts = name.Split('.');
		var aliases = context.GetNamespaceAliases(unit);
		var expandedPrefix = "";
		var offset = spanStart;

		for (var i = 0; i < parts.Length; i++)
		{
			var part = parts[i];
			if (part.Length == 0)
				break;

			if (offset + part.Length > source.Length)
				break;

			if (!source.AsSpan(offset, part.Length).SequenceEqual(part.AsSpan()))
				break;

			var isAlias = i == 0 && aliases.TryGetValue(part, out _);

			if (i == 0 && aliases.TryGetValue(part, out var target))
			{
				expandedPrefix = target.NamespaceName;
			}
			else
			{
				expandedPrefix = i == 0 ? part : expandedPrefix + "." + part;
			}

			var isNamespace = context.DeclaredNamespaces.Contains(expandedPrefix);
			if (!isNamespace)
			{
				isNamespace = context.DeclaredNamespaces.Any(namespaceName =>
					namespaceName.StartsWith(expandedPrefix + ".", StringComparison.Ordinal));
			}

			if (!isAlias && !isNamespace)
				break;

			AddDirectToken(
				tokens,
				seen,
				new Cvolo.Core.Diagnostics.TextSpan(offset, part.Length),
				isAlias ? ToolingSymbolKind.NamespaceAlias : ToolingSymbolKind.Namespace);
			offset += part.Length + 1;
		}
	}

	/// <summary>
	/// Classifies the implicit receiver keyword before an extension function body.
	/// </summary>
	/// <param name="function">
	/// The extension function declaration whose receiver is inspected.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="tokens">
	/// The semantic token accumulator.
	/// </param>
	/// <param name="seen">
	/// The set of token spans already recorded.
	/// </param>
	private static void TryAddReceiverToken(FunctionDeclarationSyntax function, string source, List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		if (function.Body is not { } body)
			return;

		var start = function.Span.Start;
		var limit = body.Span.Start;
		if (start < 0 || limit > source.Length || start > limit)
			return;

		var index = source.IndexOf("this", start, limit - start, StringComparison.Ordinal);
		if (index < 0)
			return;

		AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(index, "this".Length), ToolingSymbolKind.Keyword);
	}

	/// <summary>
	/// Classifies the operator token between two binary operands.
	/// </summary>
	/// <param name="binary">
	/// The binary expression whose operator is located.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="tokens">
	/// The semantic token accumulator.
	/// </param>
	/// <param name="seen">
	/// The set of token spans already recorded.
	/// </param>
	private static void TryAddOperatorToken(BinaryExpressionSyntax binary, string source, List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		var start = binary.Left.Span.End;
		var end = binary.Right.Span.Start;

		if (binary.Operator.Length == 0)
			return;

		if (start < 0)
			return;

		if (end > source.Length)
			return;

		if (start > end)
			return;

		var index = source.IndexOf(binary.Operator, start, end - start, StringComparison.Ordinal);
		if (index < 0)
			return;

		AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(index, binary.Operator.Length), ToolingSymbolKind.Operator);
	}

	/// <summary>
	/// Classifies the fallback operator between the two operands. The operator is a dedicated token
	/// rather than a stored string, so its extent is located in the gap between the operands exactly
	/// as a binary operator's is.
	/// </summary>
	private static void TryAddCoalesceOperatorToken(CoalesceExpressionSyntax coalesce, string source, List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		var start = coalesce.Left.Span.End;
		var end = coalesce.Right.Span.Start;
		if (start < 0 || end > source.Length || start > end)
			return;

		var index = source.IndexOf("??", start, end - start, StringComparison.Ordinal);
		if (index < 0)
			return;

		AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(index, 2), ToolingSymbolKind.Operator);
	}

	/// <summary>
	/// Classifies the optional-chaining operator between the receiver and the member. `?` and `.` are
	/// separate tokens, but the operator is rendered as the contiguous `?.` glyph, so its extent is
	/// located in the gap between the receiver and the member rather than being stored on the node.
	/// </summary>
	private static void TryAddOptionalChainOperatorToken(OptionalChainExpressionSyntax optionalChain, string source, List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen)
	{
		var start = optionalChain.Receiver.Span.End;
		var end = optionalChain.Span.End;
		if (start < 0 || end > source.Length || start > end)
			return;

		var index = source.IndexOf("?.", start, end - start, StringComparison.Ordinal);
		if (index < 0)
			return;

		AddDirectToken(tokens, seen, new Cvolo.Core.Diagnostics.TextSpan(index, 2), ToolingSymbolKind.Operator);
	}

	/// <summary>
	/// Records one direct semantic token when its span is valid and has not already been seen.
	/// </summary>
	/// <param name="tokens">
	/// The semantic token accumulator.
	/// </param>
	/// <param name="seen">
	/// The set of token spans already recorded.
	/// </param>
	/// <param name="span">
	/// The source span to add.
	/// </param>
	/// <param name="kind">
	/// The tooling symbol kind assigned to the token.
	/// </param>
	private static void AddDirectToken(List<SemanticTokenInfo> tokens, HashSet<(int Start, int Length)> seen, Cvolo.Core.Diagnostics.TextSpan span, ToolingSymbolKind kind)
	{
		if (span.Start < 0 || span.Length <= 0)
			return;

		var isNewToken = seen.Add((span.Start, span.Length));
		if (!isNewToken)
			return;

		tokens.Add(new SemanticTokenInfo(new TextSpan(span.Start, span.Length), kind, SemanticTokenModifiers.None));
	}

	/// <summary>
	/// Combines declaration, mutability, constant, and extern modifiers for one semantic token.
	/// </summary>
	/// <param name="node">
	/// The syntax node that owns the token.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="span">
	/// The identifier span being classified.
	/// </param>
	/// <param name="resolved">
	/// The resolved symbol bound at the position, when available.
	/// </param>
	/// <returns>
	/// The semantic token modifier set for the occurrence.
	/// </returns>
	private static SemanticTokenModifiers ModifiersFor(SyntaxNode node, string source, TextSpan span, ResolvedSymbol? resolved)
	{
		var modifiers = IsDeclarationName(node, source, span) ? SemanticTokenModifiers.Declaration : SemanticTokenModifiers.None;

		switch (node)
		{
			case VariableDeclarationSyntax variable when !variable.IsMutable:
				modifiers |= SemanticTokenModifiers.Readonly;

				break;

			case GlobalVariableDeclarationSyntax global:
				modifiers |= SemanticTokenModifiers.Static;

				if (!global.IsMutable)
				{
					modifiers |= SemanticTokenModifiers.Readonly;
				}

				break;
		}

		// A constant is a compiler-proven immutable top-level global. Deriving this from the
		// resolved declaration (not the spelling, casing or an immutable local `val`) keeps the
		// classification identical at the declaration and every usage occurrence, including
		// usages reached through a namespace or a namespace alias.
		if (resolved?.Declaration is GlobalVariableDeclarationSyntax globalDeclaration)
		{
			modifiers |= SemanticTokenModifiers.Static;

			if (!globalDeclaration.IsMutable)
			{
				modifiers |= SemanticTokenModifiers.Readonly | SemanticTokenModifiers.Constant;
			}
		}

		// A true imported extern function: the declaration node itself proves the import
		// direction. An `expose extern` export, a native-ABI (`unsafe "C"`) Cvolo function with a
		// body, a delegate, a delegate-valued variable, a loader or a wrapper is a different node
		// kind and never reaches this marker.
		if (resolved?.Declaration is ExternDeclarationSyntax or ExternBlockFunctionSyntax)
		{
			modifiers |= SemanticTokenModifiers.ExternFunction;
		}

		return modifiers;
	}

	/// <summary>
	/// Checks whether a source span is the declared name of the supplied syntax node.
	/// </summary>
	/// <param name="node">
	/// The declaration node to inspect.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="span">
	/// The identifier span being classified.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the span is the declaration's own name; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsDeclarationName(SyntaxNode node, string source, TextSpan span)
	{
		var name = node switch
		{
			FunctionDeclarationSyntax function => function.Name,
			ConstructorDeclarationSyntax constructor => constructor.StructName,
			DestructorDeclarationSyntax destructor => destructor.StructName,
			StructDeclarationSyntax structDeclaration => structDeclaration.Name,
			UnionDeclarationSyntax unionDeclaration => unionDeclaration.Name,
			EnumDeclarationSyntax enumDeclaration => enumDeclaration.Name,
			InterfaceDeclarationSyntax interfaceDeclaration => interfaceDeclaration.Name,
			ProtocolDeclarationSyntax protocolDeclaration => protocolDeclaration.Name,
			DelegateDeclarationSyntax delegateDeclaration => delegateDeclaration.Name,
			TypeAliasDeclarationSyntax typeAlias => typeAlias.Name,
			VariableDeclarationSyntax variable => variable.Name,
			ParameterSyntax parameter => parameter.Name,
			GlobalVariableDeclarationSyntax global => global.Name,
			ExternDeclarationSyntax externDeclaration => externDeclaration.Name,
			ExternBlockFunctionSyntax externFunction => externFunction.Name,
			StructFieldSyntax structField => structField.Name,
			UnionFieldSyntax unionField => unionField.Name,
			EnumVariantDeclarationSyntax enumVariant => enumVariant.Name,
			_ => null,
		};

		if (name is null)
			return false;

		if (!TryIndexOf(source, node.Span, name, out var position))
			return false;

		if (span.Start != position)
			return false;

		return span.Length == name.Length;
	}

	/// <summary>
	/// Enumerates candidate identifier positions for semantic resolution within one syntax node.
	/// </summary>
	/// <param name="node">
	/// The syntax node whose candidate positions are enumerated.
	/// </param>
	/// <param name="source">
	/// The captured document source text used to locate names.
	/// </param>
	/// <returns>
	/// The candidate positions in source-near order.
	/// </returns>
	private static IEnumerable<int> CandidatePositions(SyntaxNode node, string source)
	{
		switch (node)
		{
			case IdentifierExpressionSyntax identifier:
				yield return identifier.Span.Start;

				break;

			case MemberAccessExpressionSyntax memberAccess:
				yield return memberAccess.Span.End - memberAccess.MemberName.Length;

				break;

			case CallExpressionSyntax call:
				yield return call.Span.Start + call.FunctionName.Length - Leaf(call.FunctionName).Length;

				if (ReceiverName(call.FunctionName) is { Length: > 0 } callReceiver
					&& TryIndexOf(source, call.Span, callReceiver, out var callReceiverPosition))
				{
					yield return callReceiverPosition;
				}

				break;

			case SizeofExpressionSyntax sizeofExpression:
				if (TryIndexOf(source, sizeofExpression.Span, sizeofExpression.TypeName, out var sizeofType))
				{
					yield return sizeofType;
				}

				break;

			case AlignofExpressionSyntax alignofExpression:
				if (TryIndexOf(source, alignofExpression.Span, alignofExpression.TypeName, out var alignofType))
				{
					yield return alignofType;
				}

				break;

			case OffsetofExpressionSyntax offsetofExpression:
				if (TryIndexOf(source, offsetofExpression.Span, offsetofExpression.TypeName, out var offsetofType))
				{
					yield return offsetofType;
				}

				foreach (var offsetofMember in offsetofExpression.Members)
				{
					yield return offsetofMember.Span.Start;
				}

				break;

			case FunctionDeclarationSyntax function:
				yield return function.NameSpan.Start;

				foreach (var genericPosition in GenericPositions(source, function.Span, function.Name, function.GenericParameters))
				{
					yield return genericPosition;
				}

				foreach (var bounds in function.GenericParameterConstraints.Values)
				{
					foreach (var bound in bounds)
					{
						if (TryIndexOf(source, function.Span, bound, out var boundPosition))
						{
							yield return boundPosition;
						}
					}
				}

				foreach (var defaultType in function.GenericParameterDefaults.Values)
				{
					if (TryIndexOf(source, function.Span, defaultType, out var functionDefaultPosition))
					{
						yield return functionDefaultPosition;
					}
				}

				break;

			case ConstructorDeclarationSyntax constructor:
				yield return constructor.NameSpan.Start;

				break;

			case VariableDeclarationSyntax variable:
				if (variable.Type is not null)
				{
					if (TryIndexOf(source, variable.Span, variable.Type, out var variableType))
					{
						yield return variableType;
					}
				}

				if (TryIndexOf(source, variable.Span, variable.Name, out var variableName))
				{
					yield return variableName;
				}

				break;

			case ParameterSyntax parameter:
				if (TryIndexOf(source, parameter.Span, parameter.Type, out var parameterType))
				{
					yield return parameterType;
				}

				if (TryIndexOf(source, parameter.Span, parameter.Name, out var parameterName))
				{
					yield return parameterName;
				}

				break;

			case GlobalVariableDeclarationSyntax global:
				if (TryIndexOf(source, global.Span, global.Type, out var globalType))
				{
					yield return globalType;
				}

				if (TryIndexOf(source, global.Span, global.Name, out var globalName))
				{
					yield return globalName;
				}

				break;

			case ExternDeclarationSyntax externDeclaration:
				if (TryIndexOf(source, externDeclaration.Span, externDeclaration.Name, out var externName))
				{
					yield return externName;
				}

				break;

			case ExternBlockFunctionSyntax externFunction:
				if (TryIndexOf(source, externFunction.Span, externFunction.Name, out var externFunctionName))
				{
					yield return externFunctionName;
				}

				break;

			case StructDeclarationSyntax structDeclaration:
				if (TryIndexOf(source, structDeclaration.Span, structDeclaration.Name, out var structName))
				{
					yield return structName;
				}

				foreach (var genericPosition in GenericPositions(source, structDeclaration.Span, structDeclaration.Name, structDeclaration.GenericParameters))
				{
					yield return genericPosition;
				}

				foreach (var bounds in structDeclaration.GenericParameterConstraints.Values)
				{
					foreach (var bound in bounds)
					{
						if (TryIndexOf(source, structDeclaration.Span, bound, out var boundPosition))
						{
							yield return boundPosition;
						}
					}
				}

				foreach (var defaultType in structDeclaration.GenericParameterDefaults.Values)
				{
					if (TryIndexOf(source, structDeclaration.Span, defaultType, out var structDefaultPosition))
					{
						yield return structDefaultPosition;
					}
				}

				break;

			case UnionDeclarationSyntax unionDeclaration:
				if (TryIndexOf(source, unionDeclaration.Span, unionDeclaration.Name, out var unionName))
				{
					yield return unionName;
				}

				foreach (var genericPosition in GenericPositions(source, unionDeclaration.Span, unionDeclaration.Name, unionDeclaration.GenericParameters))
				{
					yield return genericPosition;
				}

				foreach (var defaultType in unionDeclaration.GenericParameterDefaults.Values)
				{
					if (TryIndexOf(source, unionDeclaration.Span, defaultType, out var unionDefaultPosition))
					{
						yield return unionDefaultPosition;
					}
				}

				foreach (var bounds in unionDeclaration.GenericParameterConstraints.Values)
				{
					foreach (var bound in bounds)
					{
						if (TryIndexOf(source, unionDeclaration.Span, bound, out var unionBoundPosition))
						{
							yield return unionBoundPosition;
						}
					}
				}

				break;

			case EnumDeclarationSyntax enumDeclaration:
				if (TryIndexOf(source, enumDeclaration.Span, enumDeclaration.Name, out var enumName))
				{
					yield return enumName;
				}

				break;

			case InterfaceDeclarationSyntax interfaceDeclaration:
				if (TryIndexOf(source, interfaceDeclaration.Span, interfaceDeclaration.Name, out var interfaceName))
				{
					yield return interfaceName;
				}

				foreach (var genericPosition in GenericPositions(source, interfaceDeclaration.Span, interfaceDeclaration.Name, interfaceDeclaration.GenericParameters))
				{
					yield return genericPosition;
				}

				break;

			case ProtocolDeclarationSyntax protocolDeclaration:
				if (TryIndexOf(source, protocolDeclaration.Span, protocolDeclaration.Name, out var protocolName))
				{
					yield return protocolName;
				}

				foreach (var genericPosition in GenericPositions(source, protocolDeclaration.Span, protocolDeclaration.Name, protocolDeclaration.GenericParameters))
				{
					yield return genericPosition;
				}

				break;

			case DelegateDeclarationSyntax delegateDeclaration:
				if (TryIndexOf(source, delegateDeclaration.Span, delegateDeclaration.Name, out var delegateName))
				{
					yield return delegateName;
				}

				foreach (var genericPosition in GenericPositions(source, delegateDeclaration.Span, delegateDeclaration.Name, delegateDeclaration.GenericParameters))
				{
					yield return genericPosition;
				}

				break;

			case TypeAliasDeclarationSyntax typeAlias:
				if (TryIndexOf(source, typeAlias.Span, typeAlias.Name, out var aliasName))
				{
					yield return aliasName;
				}

				foreach (var genericPosition in GenericPositions(source, typeAlias.Span, typeAlias.Name, typeAlias.GenericParameters))
				{
					yield return genericPosition;
				}

				break;

			case ExtensionDeclarationSyntax extensionDeclaration:
				if (extensionDeclaration.ExtendedTypeName.Length > 0)
				{
					if (TryIndexOf(source, extensionDeclaration.Span, extensionDeclaration.ExtendedTypeName, out var extendedTypeName))
					{
						yield return extendedTypeName;
					}
				}

				foreach (var genericPosition in GenericPositions(source, extensionDeclaration.Span, extensionDeclaration.ExtendedTypeName, extensionDeclaration.GenericParameters))
				{
					yield return genericPosition;
				}

				foreach (var defaultType in extensionDeclaration.GenericParameterDefaults.Values)
				{
					if (TryIndexOf(source, extensionDeclaration.Span, defaultType, out var extensionDefaultPosition))
					{
						yield return extensionDefaultPosition;
					}
				}

				foreach (var bounds in extensionDeclaration.GenericParameterConstraints.Values)
				{
					foreach (var bound in bounds)
					{
						if (TryIndexOf(source, extensionDeclaration.Span, bound, out var extensionBoundPosition))
						{
							yield return extensionBoundPosition;
						}
					}
				}

				break;

			case StructFieldSyntax structField:
				if (TryIndexOf(source, structField.Span, structField.Type, out var structFieldType))
				{
					yield return structFieldType;
				}

				if (TryIndexOf(source, structField.Span, structField.Name, out var structFieldName))
				{
					yield return structFieldName;
				}

				break;

			case UnionFieldSyntax unionField:
				if (TryIndexOf(source, unionField.Span, unionField.Type, out var unionFieldType))
				{
					yield return unionFieldType;
				}

				if (TryIndexOf(source, unionField.Span, unionField.Name, out var unionFieldName))
				{
					yield return unionFieldName;
				}

				break;

			case EnumVariantDeclarationSyntax enumVariant:
				if (TryIndexOf(source, enumVariant.Span, enumVariant.Name, out var enumVariantName))
				{
					yield return enumVariantName;
				}

				break;
		}
	}

	/// <summary>
	/// Locates a declaration name inside a token/declaration span.
	/// </summary>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="span">
	/// The declaration span that bounds the search.
	/// </param>
	/// <param name="name">
	/// The name to find.
	/// </param>
	/// <param name="position">
	/// Receives the name start offset, or 0 when the lookup fails.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the name is found within the span; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryIndexOf(string source, Cvolo.Core.Diagnostics.TextSpan span, string name, out int position)
	{
		if (name.Length == 0 || span.Start < 0 || span.End > source.Length)
		{
			position = 0;

			return false;
		}

		var index = source.IndexOf(name, span.Start, StringComparison.Ordinal);
		if (index < 0 || index >= span.End)
		{
			position = 0;

			return false;
		}

		position = index;

		return true;
	}

	/// <summary>
	/// Gets the final dotted segment of a qualified name.
	/// </summary>
	/// <param name="name">
	/// The qualified or unqualified name to shorten.
	/// </param>
	/// <returns>
	/// The final segment after the last dot, or the original name when undotted.
	/// </returns>
	private static string Leaf(string name)
	{
		var dot = name.LastIndexOf('.');

		return dot < 0 ? name : name[(dot + 1)..];
	}

	/// <summary>
	/// Extracts the namespace or receiver prefix from a dotted function name.
	/// </summary>
	/// <param name="functionName">
	/// The dotted function name to inspect.
	/// </param>
	/// <returns>
	/// The receiver prefix before the final dot, or <see langword="null"/> when undotted.
	/// </returns>
	private static string? ReceiverName(string functionName)
	{
		var dot = functionName.LastIndexOf('.');

		return dot <= 0 ? null : functionName[..dot];
	}

	/// <summary>
	/// Positions of the names in a declaration's generic-parameter list. The list is located by
	/// finding the opening angle bracket after the declaration name and then its matching close, so
	/// a parameter is never confused with a same-named identifier elsewhere in the declaration.
	/// </summary>
	private static IEnumerable<int> GenericPositions(string source, Cvolo.Core.Diagnostics.TextSpan span, string declarationName, IReadOnlyList<string> names)
	{
		if (names.Count == 0)
			yield break;

		var searchStart = span.Start;

		if (declarationName.Length > 0 && TryIndexOf(source, span, declarationName, out var namePosition))
		{
			searchStart = namePosition + declarationName.Length;
		}

		var open = source.IndexOf('<', searchStart);
		if (open < 0 || open >= span.End)
			yield break;

		var close = MatchingAngle(source, open, span.End);
		var listEnd = close < 0 ? span.End : close;

		foreach (var name in names)
		{
			if (name.Length == 0)
				continue;

			if (TryIndexOf(source, new Cvolo.Core.Diagnostics.TextSpan(open + 1, listEnd - open - 1), name, out var position))
			{
				yield return position;
			}
		}
	}

	/// <summary>
	/// Finds the matching closing angle bracket for a generic parameter list opener.
	/// </summary>
	/// <param name="source">
	/// The source text containing the generic list.
	/// </param>
	/// <param name="open">
	/// The offset of the opening angle bracket.
	/// </param>
	/// <param name="limit">
	/// The exclusive upper bound for the search.
	/// </param>
	/// <returns>
	/// The offset of the matching closing bracket, or -1 when none is found within the limit.
	/// </returns>
	private static int MatchingAngle(string source, int open, int limit)
	{
		var depth = 0;
		var end = Math.Min(limit, source.Length);

		for (var i = open; i < end; i++)
		{
			if (source[i] == '<')
			{
				depth++;
			}
			else if (source[i] == '>')
			{
				depth--;

				if (depth == 0)
					return i;
			}
		}

		return -1;
	}

	/// <summary>
	/// Enumerates a syntax node and all descendants in parent-first order while skipping recovered
	/// null children.
	/// </summary>
	/// <param name="root">
	/// The root node whose descendants are enumerated.
	/// </param>
	/// <returns>
	/// The descendant nodes in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode root)
	{
		yield return root;

		foreach (var child in root.GetChildren())
		{
			// Error-recovered syntax may expose a missing child. Keep the
			// remaining valid syntax available instead of failing the request.
			if (child is null)
				continue;

			foreach (var node in Descendants(child))
			{
				yield return node;
			}
		}
	}
}
