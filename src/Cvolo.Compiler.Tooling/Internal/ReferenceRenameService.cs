using Antlr4.Runtime;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Snapshot-pure semantic reference and rename operations. Candidate source occurrences are
/// discovered lexically, but identity is accepted only after the compiler-backed navigation index
/// resolves the occurrence to the requested <see cref="SymbolId"/>.
/// </summary>
internal static class ReferenceRenameService
{
	/// <summary>
	/// Finds every source occurrence bound to the requested symbol, optionally excluding the
	/// declaration itself.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot whose documents and navigation index are searched.
	/// </param>
	/// <param name="symbol">
	/// The symbol whose references are collected.
	/// </param>
	/// <param name="includeDeclaration">
	/// Whether the symbol declaration span is included in the result.
	/// </param>
	/// <returns>
	/// The resolved references ordered by file path and source span.
	/// </returns>
	internal static IReadOnlyList<SymbolReference> GetReferences(ProjectSnapshot snapshot, SymbolId symbol, bool includeDeclaration)
	{
		var index = snapshot.GetNavigationIndex();
		if (!index.Owns(symbol))
			return [];

		var definitions = index.Definitions(symbol)
			.Select(definition => (definition.DocumentId, definition.SelectionSpan))
			.ToHashSet();
		var result = new List<SymbolReference>();
		var seen = new HashSet<(DocumentId DocumentId, int Start, int Length)>();

		foreach (var documentId in snapshot.DocumentIds)
		{
			var document = snapshot.GetDocument(documentId);

			foreach (var token in IdentifierTokens(document.Text.ToString()))
			{
				var position = token.StartIndex;
				var resolved = index.Lookup(documentId, position);
				if (resolved is null || resolved.SymbolId != symbol)
					continue;

				var span = resolved.SubjectSpan;
				if (span.Length <= 0 || span.Start < 0 || span.End > document.Text.Length)
					continue;

				var isDeclaration = definitions.Contains((documentId, span));
				if (!includeDeclaration && isDeclaration)
					continue;

				var isNewOccurrence = seen.Add((documentId, span.Start, span.Length));
				if (isNewOccurrence)
				{
					result.Add(new SymbolReference(documentId, span, isDeclaration));
				}
			}
		}

		return
		[
			.. result
				.OrderBy(reference => snapshot.GetDocument(reference.DocumentId).FilePath, StringComparer.Ordinal)
				.ThenBy(reference => reference.Span.Start)
				.ThenBy(reference => reference.Span.End)
		];
	}

	/// <summary>
	/// Checks whether a position names a source-owned symbol that can be used as a rename target.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing the navigation index.
	/// </param>
	/// <param name="document">
	/// The document containing the position.
	/// </param>
	/// <param name="position">
	/// The position to validate for rename.
	/// </param>
	/// <returns>
	/// The rename preparation metadata, or <see langword="null"/> when the position is not a valid
	/// identifier declaration.
	/// </returns>
	internal static RenamePreparation? PrepareRename(ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		var lookup = snapshot.GetNavigationIndex().Lookup(document.Id, position);
		if (lookup is null || !snapshot.GetNavigationIndex().IsSourceOwned(lookup.SymbolId))
			return null;

		if (lookup.SubjectSpan.Length <= 0 || lookup.SubjectSpan.End > document.Text.Length)
			return null;

		var placeholder = document.Text.GetText(lookup.SubjectSpan);
		if (string.IsNullOrWhiteSpace(placeholder) || !IsIdentifier(placeholder))
			return null;

		return new RenamePreparation(lookup.SymbolId, lookup.SubjectSpan, placeholder);
	}

	/// <summary>
	/// Produces all source edits for renaming a source-owned symbol, rejecting collisions and
	/// speculative rebinding failures before returning the edit set.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot containing the symbol.
	/// </param>
	/// <param name="symbol">
	/// The symbol to rename.
	/// </param>
	/// <param name="newName">
	/// The replacement identifier spelling.
	/// </param>
	/// <returns>
	/// The rename edit set or a failure describing why the rename is not valid.
	/// </returns>
	internal static RenameResult Rename(ProjectSnapshot snapshot, SymbolId symbol, string newName)
	{
		var index = snapshot.GetNavigationIndex();
		if (!index.Owns(symbol) || !index.IsSourceOwned(symbol))
			return new RenameFailure("The selected symbol is not renameable in this project.");

		if (!IsIdentifier(newName))
			return new RenameFailure($"'{newName}' is not a valid Cvolo identifier.");

		var definitions = index.Definitions(symbol);
		if (definitions.Count == 0)
			return new RenameFailure("The selected symbol does not have a source declaration in this project.");

		var firstDefinition = definitions[0];
		var currentName = snapshot.GetDocument(firstDefinition.DocumentId).Text.GetText(firstDefinition.SelectionSpan);
		if (string.Equals(currentName, newName, StringComparison.Ordinal))
			return new RenameSuccess([]);

		// Reject declaration collisions before producing edits. The speculative compiler pass below
		// remains the final authority for broader rebinding errors, but overload identity is cheap and
		// deterministic to validate directly here. In particular, two functions in the same declaration
		// scope may share a name only when their callable signatures are distinct.
		if (HasFunctionSignatureCollision(snapshot, index, symbol, newName))
		{
			var message = $"Renaming to '{newName}' conflicts with an existing function declaration with the same signature.";

			return new RenameFailure(message);
		}

		var references = GetReferences(snapshot, symbol, includeDeclaration: true);
		if (references.Count == 0)
		{
			var message = "The compiler could not establish a complete rename set for the selected symbol.";

			return new RenameFailure(message);
		}

		var edits = references
			.Select(reference => new RenameEdit(reference.DocumentId, reference.Span, newName))
			.ToList();

		// Speculatively apply the complete edit set to a derived immutable snapshot, then require every
		// edited occurrence to bind to one canonical renamed symbol. This catches declaration collisions
		// and rebinding without introducing an LSP-side or textual semantic rule.
		var candidate = snapshot;
		var adjustedStarts = new Dictionary<(DocumentId Document, int OriginalStart), int>();

		foreach (var group in edits.GroupBy(groupedEdit => groupedEdit.DocumentId))
		{
			var document = candidate.GetDocument(group.Key);
			var original = document.Text.ToString();
			var ordered = group
				.OrderBy(orderedEdit => orderedEdit.Span.Start)
				.ToArray();
			var delta = 0;

			foreach (var edit in ordered)
			{
				if (edit.Span.Start < 0 || edit.Span.Length <= 0 || edit.Span.End > original.Length)
				{
					var message = "The compiler produced an invalid source span for rename.";

					return new RenameFailure(message);
				}

				adjustedStarts[(group.Key, edit.Span.Start)] = edit.Span.Start + delta;
				delta += newName.Length - edit.Span.Length;
			}

			var rewritten = original;

			foreach (var edit in ordered.OrderByDescending(orderedEdit => orderedEdit.Span.Start))
			{
				rewritten = rewritten.Remove(edit.Span.Start, edit.Span.Length).Insert(edit.Span.Start, newName);
			}

			candidate = candidate.WithDocument(group.Key, SourceText.From(rewritten));
		}

		// Reject any compiler error introduced by the speculative rename before accepting the
		// rebinding result. Navigation alone is not sufficient here: when two declarations acquire
		// the same name/signature, the navigation index can still resolve every edited token to one
		// declaration even though the compiler has correctly diagnosed a duplicate definition.
		if (TryGetIntroducedError(snapshot, candidate, out var introducedError))
		{
			var message = $"Renaming to '{newName}' is not valid: {introducedError}";

			return new RenameFailure(message);
		}

		SymbolId? renamedId = null;

		foreach (var edit in edits)
		{
			var document = candidate.GetDocument(edit.DocumentId);
			var newStart = adjustedStarts[(edit.DocumentId, edit.Span.Start)];
			var resolved = document.GetSymbolAtPosition(newStart);
			if (resolved is null || !string.Equals(resolved.Name, newName, StringComparison.Ordinal))
			{
				var message = $"Renaming to '{newName}' would make at least one occurrence bind incorrectly.";

				return new RenameFailure(message);
			}

			renamedId ??= resolved.SymbolId;

			if (resolved.SymbolId != renamedId.Value)
			{
				var message = $"Renaming to '{newName}' conflicts with another declaration or changes symbol binding.";

				return new RenameFailure(message);
			}
		}

		return new RenameSuccess(edits);
	}

	/// <summary>
	/// Checks whether renaming a target function would collide with another declaration in the
	/// same namespace and extension scope with the same callable signature.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing the analyzed units.
	/// </param>
	/// <param name="index">
	/// The navigation index used to resolve the target declaration.
	/// </param>
	/// <param name="symbol">
	/// The symbol being renamed.
	/// </param>
	/// <param name="newName">
	/// The proposed replacement name.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an identical callable signature already uses the name; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool HasFunctionSignatureCollision(ProjectSnapshot snapshot, NavigationIndex index, SymbolId symbol, string newName)
	{
		if (index.Declaration(symbol) is not FunctionDeclarationSyntax target)
			return false;

		var analysis = snapshot.GetAnalysis();
		if (!TryFindFunctionScope(analysis, target, out var targetNamespace, out var targetOwner))
			return false;

		foreach (var (_, unit) in analysis.UnitsByDocument)
		{
			if (unit is null || !string.Equals(unit.NamespaceDeclaration?.Name, targetNamespace, StringComparison.Ordinal))
				continue;

			var members = unit.NamespaceDeclaration is { } ns ? ns.Members : unit.Members;

			foreach (var member in members)
			{
				if (targetOwner is null)
				{
					if (member is not FunctionDeclarationSyntax candidate)
					{
						continue;
					}

					if (ReferenceEquals(candidate, target))
					{
						continue;
					}

					if (!string.Equals(candidate.Name, newName, StringComparison.Ordinal))
					{
						continue;
					}

					if (SameCallableSignature(target, candidate))
					{
						return true;
					}

					continue;
				}

				if (member is not ExtensionDeclarationSyntax extension)
				{
					continue;
				}

				if (!string.Equals(extension.ExtendedTypeName, targetOwner, StringComparison.Ordinal))
				{
					continue;
				}

				foreach (var candidate in extension.Methods)
				{
					if (ReferenceEquals(candidate, target))
					{
						continue;
					}

					if (!string.Equals(candidate.Name, newName, StringComparison.Ordinal))
					{
						continue;
					}

					if (SameCallableSignature(target, candidate))
					{
						return true;
					}
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Finds the namespace and optional extension owner that define the declaration scope of a
	/// target function.
	/// </summary>
	/// <param name="analysis">
	/// The analyzed project whose units are searched.
	/// </param>
	/// <param name="target">
	/// The function declaration to locate.
	/// </param>
	/// <param name="namespaceName">
	/// Receives the namespace name containing the target, or <see langword="null"/> at file scope.
	/// </param>
	/// <param name="extensionOwner">
	/// Receives the extended type name when the target is an extension method; otherwise
	/// <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the target declaration was found; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryFindFunctionScope(AnalyzedProject analysis, FunctionDeclarationSyntax target, out string? namespaceName, out string? extensionOwner)
	{
		foreach (var (_, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
				continue;

			var members = unit.NamespaceDeclaration is { } ns ? ns.Members : unit.Members;

			foreach (var member in members)
			{
				if (ReferenceEquals(member, target))
				{
					namespaceName = unit.NamespaceDeclaration?.Name;
					extensionOwner = null;

					return true;
				}

				if (member is ExtensionDeclarationSyntax extension && extension.Methods.Any(method => ReferenceEquals(method, target)))
				{
					namespaceName = unit.NamespaceDeclaration?.Name;
					extensionOwner = extension.ExtendedTypeName;

					return true;
				}
			}
		}

		namespaceName = null;
		extensionOwner = null;

		return false;
	}

	/// <summary>
	/// Compares callable identity facts that determine whether two function declarations collide
	/// when renamed to the same name.
	/// </summary>
	/// <param name="left">
	/// The first callable declaration.
	/// </param>
	/// <param name="right">
	/// The second callable declaration.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both declarations have the same callable signature; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool SameCallableSignature(FunctionDeclarationSyntax left, FunctionDeclarationSyntax right)
	{
		// An associated function and an instance method of the same name are distinct callables
		// and never share a rename/refs group.
		if (left.IsAssociated != right.IsAssociated)
			return false;

		if (left.GenericParameters.Count != right.GenericParameters.Count)
			return false;

		if (left.Parameters.Count != right.Parameters.Count)
			return false;

		if (left.Receiver != right.Receiver)
			return false;

		for (var i = 0; i < left.Parameters.Count; i++)
		{
			if (!string.Equals(left.Parameters[i].Type, right.Parameters[i].Type, StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks whether a speculative rename introduces a compiler error that was not present in the
	/// original project diagnostics.
	/// </summary>
	/// <param name="original">
	/// The original project snapshot providing baseline diagnostics.
	/// </param>
	/// <param name="candidate">
	/// The speculative renamed project snapshot.
	/// </param>
	/// <param name="message">
	/// Receives the first introduced error message, or an empty string when none was introduced.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the rename introduced an error; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryGetIntroducedError(ProjectSnapshot original, ProjectSnapshot candidate, out string message)
	{
		var baseline = ErrorMultiset(original.GetAnalysis().ResultDiagnostics);
		var remaining = new Dictionary<(string Id, string Message), int>(baseline);
		var errors = candidate.GetAnalysis().ResultDiagnostics
			.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

		foreach (var diagnostic in errors)
		{
			var key = (diagnostic.Id, diagnostic.Message);
			if (remaining.TryGetValue(key, out var count) && count > 0)
			{
				remaining[key] = count - 1;

				continue;
			}

			message = diagnostic.Message;

			return true;
		}

		message = string.Empty;

		return false;
	}

	/// <summary>
	/// Counts error diagnostics by identifier and message so speculative rename diagnostics can be
	/// compared against the baseline.
	/// </summary>
	/// <param name="diagnostics">
	/// The diagnostics whose errors are counted.
	/// </param>
	/// <returns>
	/// A multiset of error diagnostic keys and their counts.
	/// </returns>
	private static Dictionary<(string Id, string Message), int> ErrorMultiset(IReadOnlyList<Diagnostic> diagnostics)
	{
		var result = new Dictionary<(string Id, string Message), int>();
		var errors = diagnostics
			.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

		foreach (var diagnostic in errors)
		{
			var key = (diagnostic.Id, diagnostic.Message);
			result.TryGetValue(key, out var count);
			result[key] = count + 1;
		}

		return result;
	}

	/// <summary>
	/// Enumerates identifier tokens from source text for lexical occurrence scanning.
	/// </summary>
	/// <param name="source">
	/// The source text to tokenize.
	/// </param>
	/// <returns>
	/// The identifier tokens in lexer order.
	/// </returns>
	private static IEnumerable<IToken> IdentifierTokens(string source)
	{
		var lexer = new CvoloLexer(new AntlrInputStream(source));

		foreach (var token in lexer.GetAllTokens())
		{
			if (token.Channel == Lexer.DefaultTokenChannel && token.Type == CvoloLexer.Identifier)
			{
				yield return token;
			}
		}
	}

	/// <summary>
	/// Checks whether text lexes as exactly one complete Cvolo identifier.
	/// </summary>
	/// <param name="text">
	/// The candidate identifier text.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the text is one identifier token spanning the whole input;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsIdentifier(string text)
	{
		if (string.IsNullOrEmpty(text))
			return false;

		var lexer = new CvoloLexer(new AntlrInputStream(text));
		var tokens = lexer.GetAllTokens()
			.Where(token => token.Channel == Lexer.DefaultTokenChannel && token.Type != TokenConstants.EOF)
			.ToArray();
		if (tokens.Length != 1)
			return false;

		if (tokens[0].Type != CvoloLexer.Identifier)
			return false;

		if (tokens[0].StartIndex != 0)
			return false;

		return tokens[0].StopIndex == text.Length - 1;
	}
}
