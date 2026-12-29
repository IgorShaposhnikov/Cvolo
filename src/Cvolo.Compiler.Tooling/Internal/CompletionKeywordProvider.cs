using System.Collections.Immutable;
using Cvolo.Analysis.Completion;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Compiler-owned keyword surface for completion contexts. The exact keyword spellings are supplied
/// by the authoritative lexer: every word below is asserted to be a member of
/// <see cref="LexerKeywordCatalog.AllKeywords"/> (derived from the ANTLR vocabulary), in a static
/// constructor. The context relevance subsets are curated here because the lexer is context-free and
/// the grammar interleaves punctuation; each set mirrors the grammar positions where a keyword may
/// begin a construct. The service applies prefix filtering and type-context narrowing.
/// </summary>
internal static class CompletionKeywordProvider
{
	/// <summary>
	/// Verifies that every curated completion keyword exists in the generated lexer vocabulary.
	/// </summary>
	static CompletionKeywordProvider()
	{
		foreach (var keyword in _typeKeywords
			.Concat(_expressionKeywords)
			.Concat(_declarationKeywords)
			.Concat(_statementKeywords)
			.Distinct())
		{
			if (!LexerKeywordCatalog.IsKeyword(keyword))
			{
				throw new InvalidOperationException($"CompletionKeywordProvider references '{keyword}', which is not a Cvolo lexer keyword.");
			}
		}
	}

	/// <summary>
	/// Type keyword spellings offered in type-name positions.
	/// </summary>
	private static readonly ImmutableArray<string> _typeKeywords =
	[
		"int", "uint", "long", "ulong", "short", "ushort",
		"byte", "sbyte", "nint", "nuint", "float", "double",
		"bool", "string", "char", "nchar", "void", "ref", "refvar"
	];

	/// <summary>
	/// Type names that can begin a value/argument type. <c>void</c> is excluded because it never
	/// names a value, so it must not be offered as a variable or generic-argument type.
	/// </summary>
	private static readonly ImmutableArray<string> _valueTypeKeywords =
	[
		"int", "uint", "long", "ulong", "short", "ushort",
		"byte", "sbyte", "nint", "nuint", "float", "double",
		"bool", "string", "char", "nchar", "ref", "refvar"
	];

	/// <summary>
	/// Expression-context keyword spellings offered by the provider.
	/// </summary>
	private static readonly ImmutableArray<string> _expressionKeywords =
	[
		"asm", "nameof", "typeof", "sizeof", "alignof", "offsetof", "heap", "true", "false",
		"null", "void", "default", "ref", "refvar", "panic"
	];

	/// <summary>
	/// Declaration-context keyword spellings offered by the provider.
	/// </summary>
	private static readonly ImmutableArray<string> _declarationKeywords =
	[
		"alias", "global", "val", "var", "private", "internal", "public",
		"extern", "expose", "struct", "union", "enum", "extension",
		"interface", "protocol", "delegate", "unsafe", "unbound", "builtin", "namespace", "using",
		.. _typeKeywords
	];

	/// <summary>
	/// Statement-context keyword spellings offered by the provider.
	/// </summary>
	private static readonly ImmutableArray<string> _statementKeywords =
	[
		"return", "val", "var", "ref", "refvar", "if", "while",
		"for", "foreach", "switch", "defer", "try", "break",
		"continue", "unsafe",
		.. _expressionKeywords,
		.. _valueTypeKeywords
	];

	/// <summary>
	/// Returns the keyword literals offered in the given completion context, in deterministic order.
	/// Member and None contexts offer no keywords.
	/// </summary>
	/// <param name="context">
	/// The completion context whose keyword subset is requested.
	/// </param>
	/// <returns>
	/// The curated keywords for <paramref name="context"/>.
	/// </returns>
	public static IReadOnlyList<string> For(CompletionQueryContext context)
	{
		return context switch
		{
			CompletionQueryContext.Declaration => _declarationKeywords,
			CompletionQueryContext.Statement => _statementKeywords,
			CompletionQueryContext.Expression => _expressionKeywords,
			_ => []
		};
	}

	/// <summary>
	/// Returns the type keywords retained when the token context indicates a type-only position.
	/// </summary>
	public static IReadOnlyList<string> TypeKeywordList
	{
		get => _typeKeywords;
	}

	/// <summary>
	/// Checks whether <paramref name="label"/> is a type keyword.
	/// </summary>
	/// <param name="label">
	/// The keyword spelling to check.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="label"/> is a type keyword; otherwise
	/// <see langword="false"/>.
	/// </returns>
	public static bool IsTypeKeyword(string label)
	{
		foreach (var keyword in _typeKeywords)
		{
			if (keyword == label)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether <paramref name="label"/> names a value/argument type (a type keyword other
	/// than <c>void</c>). Used to narrow a generic-argument slot, where <c>void</c> is never legal.
	/// </summary>
	/// <param name="label">
	/// The keyword spelling to check.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="label"/> is a value or argument type keyword;
	/// otherwise <see langword="false"/>.
	/// </returns>
	public static bool IsValueTypeKeyword(string label)
	{
		foreach (var keyword in _valueTypeKeywords)
		{
			if (keyword == label)
				return true;
		}

		return false;
	}
}
