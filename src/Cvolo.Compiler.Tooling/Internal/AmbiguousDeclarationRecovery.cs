using Cvolo.Analysis;
using Cvolo.Analysis.Completion;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Refines the grammar's ambiguous 'type identifier(expression);' statement only after
/// the first project-wide bind has resolved actual types, namespaces and imports.
/// A physical newline is not a statement delimiter in Cvolo. A valid user type
/// always wins; an unresolved type on its own line cannot synthesize a local
/// variable in place of the following call. The second parse retains every
/// original source coordinate by masking only the incorrect head.
/// </summary>
internal static class AmbiguousDeclarationRecovery
{
	/// <summary>
	/// The built-in primitive type names that distinguish ordinary declarations from reparsable heads.
	/// </summary>
	private static readonly HashSet<string> _builtinTypeNames = new(StringComparer.Ordinal)
	{
		"int", "uint", "long", "ulong", "short", "ushort", "byte", "sbyte",
		"nint", "nuint", "float", "double", "bool", "string", "char", "nchar", "void",
	};

	/// <summary>
	/// Attempts a speculative reparse that masks ambiguous declaration heads identified after the
	/// first project-wide bind, returning fresh units and diagnostics for a second binding pass.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot containing the frozen source inputs.
	/// </param>
	/// <param name="binding">
	/// The binding context used to check whether a declaration head actually resolved.
	/// </param>
	/// <param name="originalUnits">
	/// The units produced by the first parse pass.
	/// </param>
	/// <returns>
	/// The reparsed units and diagnostics, or <see langword="null"/> when no recovery applies or a
	/// speculative parse would replace a usable syntax tree.
	/// </returns>
	internal static (
		IReadOnlyList<CompilationUnitSyntax> Units,
		IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument,
		IReadOnlyList<Diagnostic> Diagnostics)?
		TryRecover(
			ProjectSnapshot snapshot,
			BindingContext binding,
			IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> originalUnits)
	{
		var repairs = new Dictionary<DocumentId, Dictionary<int, (string TypeName, bool WasResolvedType)>>();

		foreach (var (documentId, unit) in originalUnits)
		{
			if (unit is null || !snapshot.TryGetDocument(documentId, out var document))
				continue;

			var source = document.Text.ToString();
			using var resolution = binding.EnterResolutionEnvironment(unit);

			// The binder ordinarily enters generic scopes while validating a
			// function body. Do not misinterpret an in-scope generic type
			// parameter from a different query context as an unknown type.
			var genericNames = Descendants(unit)
				.OfType<FunctionDeclarationSyntax>()
				.SelectMany(function => function.GenericParameters)
				.ToHashSet(StringComparer.Ordinal);
			var heads = new Dictionary<int, (string TypeName, bool WasResolvedType)>();

			foreach (var variable in Descendants(unit).OfType<VariableDeclarationSyntax>())
			{
				if (!TryGetSplitHead(source, variable, out var headStart, out var nameStart, out var assignment))
				{
					continue;
				}

				if (variable.Type is not { } typeName)
				{
					continue;
				}

				if (genericNames.Contains(typeName))
				{
					continue;
				}

				var typeResolved = binding.ResolveType(typeName) is not null;

				// 'Begi\ns = value;' must not introduce a second local when 's'
				// already exists in the lexical scope (including extension fields).
				// Conversely, 'MissingType\nnewName = value;' may be an intended
				// multiline declaration: without proof of an existing target
				// keep its ordinary unknown-type diagnostic.
				if (assignment)
				{
					if (typeResolved)
					{
						continue;
					}

					if (!HasVisibleAssignableName(binding, unit, nameStart, variable.Name))
					{
						continue;
					}
				}
				else
				{
					if (typeResolved)
					{
						if (!_builtinTypeNames.Contains(typeName))
						{
							continue;
						}

						if (!HasVisibleFunction(binding, unit, nameStart, variable.Name))
						{
							continue;
						}
					}
				}

				heads[headStart] = (typeName, typeResolved);
			}

			if (heads.Count != 0)
			{
				repairs.Add(documentId, heads);
			}
		}

		if (repairs.Count == 0)
			return null;

		// Every unit in the second binding universe must be fresh. Even an
		// unchanged document may have acquired defaults or other bound syntax
		// during the first pass. Reparse from the frozen snapshot inputs.
		var newUnits = new Dictionary<DocumentId, CompilationUnitSyntax?>();
		var newDiagnostics = new List<Diagnostic>();
		var docByFile = snapshot.Documents.ToDictionary(
			documentEntry => documentEntry.Value.FilePath,
			documentEntry => documentEntry.Key,
			StringComparer.OrdinalIgnoreCase);

		foreach (var documentId in snapshot.DocumentIds)
		{
			var parser = repairs.TryGetValue(documentId, out var heads)
				? new AntlrSyntaxParser(heads)
				: new AntlrSyntaxParser();
			var source = WorkspaceSemanticInputs.ReadDocument(snapshot.CompilationInputs, documentId);
			var unit = parser.Parse(new CompilationContext(source.Content, source.FilePath));

			// Never replace a usable AST with a failed speculative parse.
			if (unit is null)
			{
				if (heads is not null)
				{
					return null;
				}

				if (originalUnits.GetValueOrDefault(documentId) is not null)
				{
					return null;
				}
			}

			newUnits[documentId] = unit;
			newDiagnostics.AddRange(DiagnosticAdapter.ConvertDiagnostics(parser.Diagnostics, docByFile));
		}

		return (
			snapshot.DocumentIds
				.Where(id => newUnits[id] is not null)
				.Select(id => newUnits[id]!)
				.ToArray(),
			newUnits,
			newDiagnostics);
	}

	/// <summary>
	/// Checks whether a candidate is a visible local, parameter, or global with the given name.
	/// </summary>
	/// <param name="candidate">
	/// The completion candidate to classify.
	/// </param>
	/// <param name="name">
	/// The candidate name to match.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the candidate is an assignable visible name; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsAssignableCandidate(CompletionCandidate candidate, string name)
	{
		if (candidate.Kind is not (CompletionKind.Local or CompletionKind.Parameter or CompletionKind.Global))
			return false;

		return string.Equals(candidate.Label, name, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a candidate is a visible function with the given name.
	/// </summary>
	/// <param name="candidate">
	/// The completion candidate to classify.
	/// </param>
	/// <param name="name">
	/// The candidate name to match.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the candidate is a matching function; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsFunctionCandidate(CompletionCandidate candidate, string name)
	{
		if (candidate.Kind != CompletionKind.Function)
			return false;

		return string.Equals(candidate.Label, name, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether an existing visible local, parameter, global, or receiver field can receive
	/// the split declaration name.
	/// </summary>
	/// <param name="binding">
	/// The binding context used to compute visible completion candidates.
	/// </param>
	/// <param name="unit">
	/// The syntax unit containing the declaration.
	/// </param>
	/// <param name="nameStart">
	/// The source position where the candidate name begins.
	/// </param>
	/// <param name="name">
	/// The candidate declaration name.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a matching assignable name is visible; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool HasVisibleAssignableName(
		BindingContext binding, CompilationUnitSyntax unit, int nameStart, string name)
	{
		// Completion's lexical-scope walker excludes the declaration currently
		// being inspected. It includes earlier locals, parameters, globals, and
		// accessible fields of the enclosing extension's receiver.
		var candidates = CompletionQuery.Compute(binding, unit, nameStart).Candidates;

		return candidates.Any(candidate => IsAssignableCandidate(candidate, name));
	}

	/// <summary>
	/// Checks whether a function with the split declaration name is visible in completion scope.
	/// </summary>
	/// <param name="binding">
	/// The binding context used to compute visible completion candidates.
	/// </param>
	/// <param name="unit">
	/// The syntax unit containing the declaration.
	/// </param>
	/// <param name="nameStart">
	/// The source position where the candidate name begins.
	/// </param>
	/// <param name="name">
	/// The candidate declaration name.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a matching visible function exists; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool HasVisibleFunction(
		BindingContext binding, CompilationUnitSyntax unit, int nameStart, string name)
	{
		// CompletionQuery applies the compiler's namespace, import and visibility
		// rules. Merely finding a function of that name in an unrelated package is
		// not sufficient evidence to split a well-formed primitive declaration.
		var candidates = CompletionQuery.Compute(binding, unit, nameStart).Candidates;

		return candidates.Any(candidate => IsFunctionCandidate(candidate, name));
	}

	/// <summary>
	/// Detects a declaration head that may actually be a type-name line followed by a statement
	/// line, returning the masked head span and assignment shape.
	/// </summary>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="variable">
	/// The ambiguous variable declaration to inspect.
	/// </param>
	/// <param name="headStart">
	/// Receives the start offset of the candidate type-name head, or -1 when no split applies.
	/// </param>
	/// <param name="nameStart">
	/// Receives the start offset of the second-line name, or -1 when no split applies.
	/// </param>
	/// <param name="assignment">
	/// Receives whether the second line begins with an assignment rather than a call.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the declaration can be split as ambiguous recovery; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryGetSplitHead(
		string source, VariableDeclarationSyntax variable,
		out int headStart, out int nameStart, out bool assignment)
	{
		headStart = -1;
		nameStart = -1;
		assignment = false;
		var typeName = variable.Type;
		if (string.IsNullOrEmpty(typeName))
			return false;

		if (string.IsNullOrEmpty(variable.Name))
			return false;

		if (variable.Initializer is null)
			return false;

		var start = variable.Span.Start;
		if (start < 0)
			return false;

		if (start + typeName.Length > source.Length)
			return false;

		if (!source.AsSpan(start, typeName.Length).SequenceEqual(typeName.AsSpan()))
			return false;

		// Only a bare identifier head on its *own* physical line qualifies.
		// Qualified names, generic arguments, pointers, comments, and all
		// same-line constructor-style initializers remain untouched.
		if (!char.IsLetter(typeName[0]) && typeName[0] != '_')
			return false;

		if (typeName.Any(character => !(char.IsLetterOrDigit(character) || character == '_')))
			return false;

		var cursor = start + typeName.Length;
		var newLine = false;

		while (cursor < source.Length && char.IsWhiteSpace(source[cursor]))
		{
			if (source[cursor] is '\r' or '\n')
			{
				newLine = true;
			}

			cursor++;
		}

		if (!newLine)
			return false;

		if (cursor + variable.Name.Length > source.Length)
			return false;

		if (!source.AsSpan(cursor, variable.Name.Length).SequenceEqual(variable.Name.AsSpan()))
			return false;

		nameStart = cursor;
		cursor += variable.Name.Length;

		if (cursor < source.Length && (char.IsLetterOrDigit(source[cursor]) || source[cursor] == '_'))
			return false;

		// Only a second-line call or assignment is ambiguous. A normal
		// multiline declaration ('Window\nvariable;') remains one declaration.
		while (cursor < source.Length && source[cursor] is ' ' or '\t')
		{
			cursor++;
		}

		if (cursor >= source.Length || source[cursor] is not ('(' or '='))
			return false;

		assignment = source[cursor] == '=';

		if (assignment && cursor + 1 < source.Length && source[cursor + 1] == '=')
			return false;

		headStart = start;

		return true;
	}

	/// <summary>
	/// Enumerates a syntax node and all of its descendants without assuming damaged trees have
	/// complete children.
	/// </summary>
	/// <param name="node">
	/// The root node to traverse, or <see langword="null"/> when no node is available.
	/// </param>
	/// <returns>
	/// The root node followed by every descendant in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode? node)
	{
		// Damaged ANTLR trees can omit required children. Recovery must never
		// crash unrelated editor queries when traversing a null placeholder.
		if (node is null)
			yield break;

		yield return node;

		foreach (var child in node.GetChildren())
		{
			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
