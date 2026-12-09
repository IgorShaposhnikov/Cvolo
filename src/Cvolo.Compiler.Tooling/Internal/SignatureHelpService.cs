using System.Linq;
using System.Text;
using Antlr4.Runtime;
using Cvolo.Analysis;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Compiler.Tooling.SignatureHelp;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Observability;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Computes compiler-backed signature help for ordinary calls and nominal delegate invocations.
/// The resolved function/delegate selected by semantic analysis is used directly, and the
/// resolved callable's overload group (when it is bound to an overloaded function name) is
/// presented in full, so overload and native-delegate identity stay aligned with compilation
/// semantics. Documentation stays out of the display label and is carried separately for the
/// signature and its parameters, matching ordinary signature-help presentation.
/// </summary>
internal static class SignatureHelpService
{
	internal static SignatureHelpInfo? Compute(ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		var observer = snapshot.Observer;
		var scope = observer.BeginOperation(new OperationStart
		{
			Event = "signature_help.document.started",
			Stage = "signature_help.document",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L0,
			SnapshotId = snapshot.SnapshotId,
		});

		try
		{
			var result = Compute(snapshot, document, position, allowIncompleteProbe: true);
			if (result is null)
			{
				scope.Complete("not_found");
			}
			else
			{
				scope.Complete("success", attributes: new KeyValuePair<string, string>[]
				{
					new("signatureCount", result.Signatures.Count.ToString()),
				});
			}

			return result;
		}
		catch
		{
			scope.Complete("faulted", reason: "exception");
			throw;
		}
	}

	private static SignatureHelpInfo? Compute(ProjectSnapshot snapshot, DocumentSnapshot document, int position, bool allowIncompleteProbe)
	{
		var analysis = snapshot.GetAnalysis();
		if (analysis.BinderContext is not { } context
			|| !analysis.UnitsByDocument.TryGetValue(document.Id, out var unit)
			|| unit is null)
		{
			return allowIncompleteProbe ? ProbeMissingClosingParenthesis(snapshot, document, position) : null;
		}

		var call = FindInnermostCall(unit, position);
		if (call is null)
			return allowIncompleteProbe ? ProbeMissingClosingParenthesis(snapshot, document, position) : null;

		var source = document.Text.ToString();

		var recovered = ObservedBinderLock.Run(snapshot.Observer, context, "binder_context.lock_wait", () =>
		{
			if (context.ResolvedCalls.TryGetValue(call, out var function))
				return Build(function, context, call, source, position);

			if (context.ResolvedDelegateCalls.TryGetValue(call, out var delegateType))
				return Build(delegateType, call, source, position);

			return RecoverBySyntax(context, unit, call, source, position);
		});

		// A parser-recovered call node can exist without a bound overload.
		// In that case the targeted syntax probe must still get a chance.
		return recovered ?? (allowIncompleteProbe
			? ProbeMissingClosingParenthesis(snapshot, document, position)
			: null);
	}

	/// <summary>
	/// A just-typed call opener (f(|) has no closing parenthesis yet. ANTLR
	/// may lose the call node or the entire unit, so a semantic query on the
	/// original text cannot find it. Probe a temporary immutable snapshot
	/// with the closing parenthesis inserted at the cursor. Never rewrite the
	/// user's document and never recurse through further probes.
	/// </summary>
	private static SignatureHelpInfo? ProbeMissingClosingParenthesis(
		ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		var text = document.Text.ToString();
		if (position < 1 || position > text.Length)
			return null;

		if (TryCompleteOpenCall(text, position) is { } completed)
		{
			var completedSnapshot = snapshot.WithDocument(document.Id, SourceText.From(completed));
			return Compute(completedSnapshot, completedSnapshot.GetDocument(document.Id), position, allowIncompleteProbe: false);
		}

		if (text[position - 1] != '(')
			return null;

		// Only treat a function-like identifier followed by '(' as a call;
		// controls such as if( and while( must never acquire call signatures.
		var end = position - 2;
		while (end >= 0 && char.IsWhiteSpace(text[end]))
			end--;
		if (end < 0 || !(char.IsLetterOrDigit(text[end]) || text[end] == '_'))
			return null;
		var begin = end;
		while (begin >= 0 && (char.IsLetterOrDigit(text[begin]) || text[begin] == '_'))
			begin--;
		var name = text[(begin + 1)..(end + 1)];
		if (name is "if" or "while" or "for" or "foreach" or "switch" or "catch")
			return null;

		string probeText;
		if (position < text.Length && text[position] == ')')
		{
			// The editor has already inserted the matching closer. When the
			// semicolon is still missing and the next line starts a new statement,
			// the parser can lose this call. Add only the terminator in the
			// temporary snapshot; inserting another ')' would make things worse.
			var next = position + 1;
			while (next < text.Length && text[next] is ' ' or '\t')
				next++;
			if (next < text.Length && text[next] == ';')
				return null;
			if (next < text.Length && text[next] is not ('\r' or '\n' or '}'))
				return null;
			probeText = text.Insert(position + 1, ";");
		}
		else
		{
			probeText = text.Insert(position, ")");
		}

		var probed = snapshot.WithDocument(document.Id, SourceText.From(probeText));
		var probeDocument = probed.GetDocument(document.Id);
		return Compute(probed, probeDocument, position, allowIncompleteProbe: false);
	}

	/// <summary>
	/// Complete unmatched call parentheses at a proven statement boundary.
	/// Lexer tokens keep literal contents out of delimiter counting. The
	/// placeholder for a trailing comma exists only in the private probe.
	/// </summary>
	private static string? TryCompleteOpenCall(string text, int position)
	{
		var lexer = new CvoloLexer(new AntlrInputStream(text));
		lexer.RemoveErrorListeners();
		var tokens = lexer.GetAllTokens();
		var openCalls = new Stack<bool>();
		IToken? previous = null;
		IToken? following = null;

		foreach (var token in tokens)
		{
			if (token.Type == CvoloLexer.WS)
				continue;

			if (token.StartIndex < position && token.StopIndex >= position)
				return null;

			if (token.Channel != Lexer.DefaultTokenChannel)
				continue;

			if (token.StartIndex >= position)
			{
				following = token;
				break;
			}

			switch (token.Type)
			{
				case CvoloLexer.SEMI:
				case CvoloLexer.LBRACE:
				case CvoloLexer.RBRACE:
					openCalls.Clear();
					break;
				case CvoloLexer.LPAREN:
					openCalls.Push(previous?.Type == CvoloLexer.Identifier);
					break;
				case CvoloLexer.RPAREN:
					if (openCalls.Count > 0)
						openCalls.Pop();
					break;
			}

			previous = token;
		}

		if (previous is null || following is null || openCalls.Count == 0 || openCalls.Any(call => !call))
			return null;

		if (text.AsSpan(previous.StopIndex + 1, position - previous.StopIndex - 1).IndexOfAny('\r', '\n') >= 0)
			return null;

		var hasTerminator = following.Type == CvoloLexer.SEMI;
		var independentStatement = following.Line > previous.Line && following.Type is
			(CvoloLexer.VAL or CvoloLexer.VAR or CvoloLexer.RETURN or CvoloLexer.IF or CvoloLexer.WHILE
			or CvoloLexer.FOR or CvoloLexer.FOREACH or CvoloLexer.SWITCH or CvoloLexer.TRY
			or CvoloLexer.UNSAFE or CvoloLexer.DEFER or CvoloLexer.BREAK or CvoloLexer.CONTINUE);
		if (!hasTerminator && !independentStatement && following.Type != CvoloLexer.RBRACE)
			return null;

		var argument = previous.Type == CvoloLexer.COMMA ? "default" : string.Empty;
		var closers = new string(')', openCalls.Count);
		var terminator = hasTerminator ? string.Empty : ";";
		return text.Insert(position, argument + closers + terminator);
	}

	/// <summary>
	/// Recovers signature help for incomplete/nested call sites that the binder did not retain in
	/// <see cref="BindingContext.ResolvedCalls"/>. The compiler's overload table remains the source
	/// of callable identity; the language-server layer never reconstructs overloads from text.
	/// </summary>
	private static SignatureHelpInfo? RecoverBySyntax(BindingContext context, CompilationUnitSyntax unit, CallExpressionSyntax call, string source, int position)
	{
		if (string.IsNullOrEmpty(call.FunctionName))
			return null;

		// When a malformed call lacks a bound symbol, resolve its overload
		// group using the same visibility priorities as normal name binding:
		// current namespace, global, then imported namespaces. In particular,
		// OpenGL.Clear() must not be looked up only as App.Clear().
		if (!TryFindVisibleGroup(context, unit, call.FunctionName, out var group) || group.Count == 0)
			return null;

		var signatures = new SignatureCandidateInfo[group.Count];
		var applicable = new List<(int Index, int OmittedDefaults)>();
		for (var index = 0; index < group.Count; index++)
		{
			signatures[index] = BuildStandardSignature(context, group[index]);
			if (!group[index].IsApplicableWithDeclaredArgumentCount(call.Arguments.Count))
				continue;

			applicable.Add((index, group[index].OmittedDefaults(call.Arguments.Count).Count()));
		}

		var resolvedIndex = 0;
		if (applicable.Count > 0)
		{
			var minimumOmitted = applicable.Min(candidate => candidate.OmittedDefaults);
			resolvedIndex = applicable.First(candidate => candidate.OmittedDefaults == minimumOmitted).Index;
		}

		var activeCount = group[resolvedIndex].TotalDeclaredParameterCount;
		var activeParameter = activeCount == 0
			? null
			: (int?)ActiveParameter(call, source, position, activeCount);

		signatures[resolvedIndex] = signatures[resolvedIndex] with { ActiveParameter = activeParameter };
		return new SignatureHelpInfo(signatures, resolvedIndex);
	}

	private static SignatureHelpInfo Build(FunctionSymbol function, BindingContext context, CallExpressionSyntax call, string source, int position)
	{
		var (group, resolvedIndex) = ResolveOverloadGroup(context, function);
		var activeParameterCount = function.TotalDeclaredParameterCount;
		var activeParameter = activeParameterCount == 0
			? null
			: (int?)ActiveParameter(call, source, position, activeParameterCount);

		var signatures = new SignatureCandidateInfo[group.Count];
		for (var index = 0; index < group.Count; index++)
		{
			var signature = BuildStandardSignature(context, group[index]);
			signatures[index] = index == resolvedIndex
				? signature with { ActiveParameter = activeParameter }
				: signature;
		}

		return new SignatureHelpInfo(signatures, resolvedIndex);
	}

	private static SignatureHelpInfo Build(DelegateTypeSymbol delegateType, CallExpressionSyntax call, string source, int position)
	{
		var parameters = delegateType.Parameters
			.Select(parameter => $"{parameter.Type.Name} {parameter.Name}")
			.ToArray();
		var nativePrefix = delegateType.IsNative
			? $"unsafe \"{delegateType.CallingConvention ?? "C"}\" "
			: string.Empty;

		var builder = new StringBuilder(nativePrefix).Append("delegate ").Append(delegateType.ReturnType.Name)
			.Append(' ').Append(Leaf(delegateType.Name)).Append('(');
		var infos = new SignatureParameterInfo[parameters.Length];
		for (var index = 0; index < parameters.Length; index++)
		{
			if (index > 0)
				builder.Append(", ");
			var start = builder.Length;
			builder.Append(parameters[index]);
			infos[index] = new SignatureParameterInfo(new SignatureLabelSpan(start, parameters[index].Length));
		}

		builder.Append(')');
		var activeParameter = parameters.Length == 0
			? null
			: (int?)ActiveParameter(call, source, position, parameters.Length);

		return new SignatureHelpInfo(
			[new SignatureCandidateInfo(builder.ToString(), null, infos, activeParameter)],
			0);
	}

	private static SignatureCandidateInfo BuildStandardSignature(BindingContext context, FunctionSymbol function)
	{
		var parameters = function.DeclaredParameters;

		var declaration = FindDeclaration(context, function);
		var documentation = declaration is { } found
			&& context.FileContexts.TryGetValue(found.Unit, out var fileContext)
			? ExtractDocumentation(fileContext.Source, found.Node.Span.Start)
			: null;

		IReadOnlyList<ParameterSyntax> syntaxParameters = declaration?.Node switch
		{
			FunctionDeclarationSyntax functionDeclaration => functionDeclaration.Parameters,
			ConstructorDeclarationSyntax constructorDeclaration => constructorDeclaration.Parameters,
			_ => [],
		};

		var builder = new StringBuilder(function.ReturnType.Name).Append(' ').Append(SourceName(context, function)).Append('(');
		var infos = new SignatureParameterInfo[parameters.Count];
		for (var index = 0; index < parameters.Count; index++)
		{
			if (index > 0)
				builder.Append(", ");

			var start = builder.Length;
			var parameter = parameters[index];
			var text = $"{parameter.Type.Name} {parameter.Name}";
			if (parameter.DefaultArgument is { } defaultArgument)
			{
				text += $" = {defaultArgument.DisplayText}";
			}

			builder.Append(text);

			string? parameterDocumentation = null;
			if (declaration is { } parameterOwner
				&& index < syntaxParameters.Count
				&& context.FileContexts.TryGetValue(parameterOwner.Unit, out var parameterFileContext))
			{
				parameterDocumentation = ExtractDocumentation(parameterFileContext.Source, syntaxParameters[index].Span.Start);
			}

			infos[index] = new SignatureParameterInfo(
				new SignatureLabelSpan(start, text.Length),
				parameterDocumentation,
				parameter.HasDefault,
				parameter.DefaultArgument?.DisplayText);
		}

		builder.Append(')');
		return new SignatureCandidateInfo(builder.ToString(), documentation, infos, null);
	}

	/// <summary>
	/// Locates the source declaration corresponding to a bound function. This is semantic matching:
	/// the same binder mangling/signature rules are re-used, so documentation is never attached by a
	/// same-spelling textual search.
	/// </summary>
	private static (CompilationUnitSyntax Unit, SyntaxNode Node)? FindDeclaration(BindingContext context, FunctionSymbol function)
	{
		foreach (var unit in context.FileContexts.Keys)
		{
			var ns = unit.NamespaceDeclaration?.Name;
			if (unit.NamespaceDeclaration is { } namespaceDeclaration)
			{
				foreach (var member in namespaceDeclaration.Members)
				{
					if (MatchNode(context, member, ns, function) is { } node)
						return (unit, node);
				}
			}

			foreach (var member in unit.Members)
			{
				if (MatchNode(context, member, ns, function) is { } node)
					return (unit, node);
			}
		}

		return null;
	}

	private static SyntaxNode? MatchNode(BindingContext context, SyntaxNode node, string? ns, FunctionSymbol function)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax func:
				{
					var baseName = func.Name is "main" or "Main" ? "main" : context.GetMangledName(func.Name, ns);
					return TryResolveParameters(context, func.Parameters) is { } types
						&& string.Equals(context.GetOverloadedMangledName(baseName, types), function.Name, StringComparison.Ordinal)
						? node
						: null;
				}
			case ExtensionDeclarationSyntax extension:
				{
					var extendedType = context.ResolveType(context.NormalizeGenericName(extension.ExtendedTypeName));
					foreach (var method in extension.Methods)
					{
						var baseName = context.GetMangledName($"{extension.ExtendedTypeName}.{method.Name}", ns);
						if (extendedType is not null && TryResolveParameters(context, method.Parameters) is { } types)
						{
							// Associated callables carry no synthetic receiver, so their signature is
							// compared against the declared parameters only.
							IReadOnlyList<TypeSymbol> signatureTypes = types;
							if (!method.IsAssociated)
							{
								var withReceiver = new List<TypeSymbol>(types.Count + 1)
							{
								new PointerTypeSymbol(extendedType, isMutable: false),
							};
								withReceiver.AddRange(types);
								signatureTypes = withReceiver;
							}

							if (string.Equals(context.GetOverloadedMangledName(baseName, signatureTypes), function.Name, StringComparison.Ordinal))
								return method;
						}
					}

					foreach (var constructor in extension.Constructors)
					{
						var baseName = context.GetMangledName(extension.ExtendedTypeName, ns);
						if (TryResolveParameters(context, constructor.Parameters) is { } types
							&& string.Equals(context.GetOverloadedMangledName(baseName, types), function.Name, StringComparison.Ordinal))
						{
							return constructor;
						}
					}

					return null;
				}
			default:
				return null;
		}
	}

	private static IReadOnlyList<TypeSymbol>? TryResolveParameters(BindingContext context, IReadOnlyList<ParameterSyntax> parameters)
	{
		var types = new List<TypeSymbol>(parameters.Count);
		foreach (var parameter in parameters)
		{
			var type = context.ResolveType(context.NormalizeGenericName(parameter.Type));
			if (type is null)
				return null;

			types.Add(type);
		}

		return types;
	}

	/// <summary>
	/// Reads only Cvolo documentation comments (<c>///</c>). Ordinary <c>//</c> comments are never
	/// surfaced as API documentation, including when they immediately precede a declaration.
	/// </summary>
	private static string? ExtractDocumentation(string source, int position)
	{
		if (position <= 0 || position > source.Length)
			return null;

		// AST declaration/parameter spans start at the first token rather than at indentation.
		// Normalize to the physical line start before scanning the immediately preceding /// block.
		var scan = position;
		while (scan > 0 && source[scan - 1] is not '\r' and not '\n')
			scan--;

		var lines = new Stack<string>();
		while (scan > 0)
		{
			var lineEnd = scan;
			while (lineEnd > 0 && source[lineEnd - 1] is '\r' or '\n')
				lineEnd--;

			var lineStart = lineEnd;
			while (lineStart > 0 && source[lineStart - 1] is not '\r' and not '\n')
				lineStart--;

			var line = source[lineStart..lineEnd].Trim();
			if (line.Length == 0 || !line.StartsWith("///", StringComparison.Ordinal))
				break;

			lines.Push(line[3..].Trim());
			scan = lineStart;
		}

		return lines.Count == 0 ? null : string.Join("\n", lines);
	}

	/// <summary>
	/// Re-derives the plain (un-overloaded) binder key of the resolved function and looks it up in the
	/// overload table. Extension methods and other callables whose names are otherwise not present in
	/// the table collapse to a single-signature result.
	/// </summary>
	private static (IReadOnlyList<FunctionSymbol> Group, int ResolvedIndex) ResolveOverloadGroup(BindingContext context, FunctionSymbol resolved)
	{
		if (KeyOf(context, resolved) is { } key && GroupFor(context, key, out var group))
		{
			for (var index = 0; index < group.Count; index++)
			{
				if (ReferenceEquals(group[index], resolved))
					return (group, index);
			}
		}

		return ([resolved], 0);
	}

	/// <summary>
	/// Instance extension groups and associated groups live in separate overload tables that share
	/// one key shape, so an exact key names exactly one of them. Signatures are never merged.
	/// </summary>
	private static bool GroupFor(BindingContext context, string key, out IReadOnlyList<FunctionSymbol> group)
	{
		if (context.OverloadedFunctions.TryGetValue(key, out var instance))
		{
			group = instance;
			return true;
		}

		if (context.AssociatedFunctions.TryGetValue(key, out var associated))
		{
			group = associated;
			return true;
		}

		group = [];
		return false;
	}

	/// <summary>
	/// Recovers visible overloads without guessing a globally same-spelled
	/// callable from another package. Imports are considered only after local
	/// and root names, and ambiguous imports fail closed.
	/// </summary>
	private static bool TryFindVisibleGroup(
		BindingContext context,
		CompilationUnitSyntax unit,
		string functionName,
		out IReadOnlyList<FunctionSymbol> group)
	{
		var expanded = context.ExpandNamespaceAlias(unit, functionName);
		var currentNamespace = unit.NamespaceDeclaration?.Name;

		if (expanded.Contains('.', StringComparison.Ordinal))
		{
			// Explicit qualification (including namespace aliases) takes
			// precedence over the current namespace.
			if (GroupFor(context, expanded, out group))
				return true;
			if (!string.IsNullOrEmpty(currentNamespace) &&
				GroupFor(context, context.GetMangledName(expanded, currentNamespace), out group))
				return true;
		}
		else
		{
			if (!string.IsNullOrEmpty(currentNamespace) &&
				GroupFor(context, context.GetMangledName(expanded, currentNamespace), out group))
				return true;
			if (GroupFor(context, expanded, out group))
				return true;
		}

		IReadOnlyList<FunctionSymbol>? imported = null;
		foreach (var usingNamespace in context.GetActiveUsings(unit))
		{
			if (!GroupFor(context, context.GetMangledName(expanded, usingNamespace), out var found))
				continue;
			if (imported is not null)
			{
				// Multiple imports with the same visible spelling are ambiguous.
				group = [];
				return false;
			}
			imported = found;
		}

		group = imported ?? [];
		return imported is not null;
	}

	private static string? KeyOf(BindingContext context, FunctionSymbol resolved)
	{
		var name = resolved.Name;
		var leaf = Leaf(name);
		if (leaf.Contains('.'))
			return null;

		var sourceName = SourceName(context, resolved);
		var dot = name.LastIndexOf('.');
		return dot < 0 ? sourceName : $"{name[..dot]}.{sourceName}";
	}

	private static int ActiveParameter(CallExpressionSyntax call, string source, int position, int parameterCount)
	{
		if (parameterCount == 0)
			return 0;

		var start = Math.Clamp(call.ArgumentListSpan.Start + 1, 0, source.Length);
		var end = Math.Clamp(position, start, Math.Min(call.ArgumentListSpan.End, source.Length));
		var depth = 0;
		var active = 0;
		var inString = false;
		var inChar = false;
		var escaped = false;

		for (var i = start; i < end; i++)
		{
			var ch = source[i];
			if (escaped)
			{
				escaped = false;
				continue;
			}

			if ((inString || inChar) && ch == '\\')
			{
				escaped = true;
				continue;
			}

			if (!inChar && ch == '"')
			{
				inString = !inString;
				continue;
			}
			if (!inString && ch == '\'')
			{
				inChar = !inChar;
				continue;
			}
			if (inString || inChar)
				continue;

			switch (ch)
			{
				case '(':
				case '[':
				case '{':
					depth++;
					break;
				case ')':
				case ']':
				case '}':
					if (depth > 0) depth--;
					break;
				case ',' when depth == 0:
					active++;
					break;
			}
		}

		return Math.Min(active, parameterCount - 1);
	}

	private static CallExpressionSyntax? FindInnermostCall(SyntaxNode node, int position)
	{
		CallExpressionSyntax? best = null;
		foreach (var candidate in Descendants(node).OfType<CallExpressionSyntax>())
		{
			var span = candidate.ArgumentListSpan;
			if (position < span.Start || position > span.End)
				continue;
			if (best is null || span.Length < best.ArgumentListSpan.Length)
				best = candidate;
		}
		return best;
	}

	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode? root)
	{
		// Parser recovery can leave missing children in an incomplete editor buffer.
		if (root is null)
			yield break;

		yield return root;
		foreach (var child in root.GetChildren())
		{
			foreach (var descendant in Descendants(child))
				yield return descendant;
		}
	}

	private static string Leaf(string name)
	{
		var dot = name.LastIndexOf('.');
		return dot < 0 ? name : name[(dot + 1)..];
	}

	private static string SourceName(BindingContext context, FunctionSymbol function)
	{
		// Prefer the declaration spelling so receiver/type mangling never leaks into editor labels.
		if (FindDeclaration(context, function) is { Node: FunctionDeclarationSyntax declaration })
			return declaration.Name;

		if (FindDeclaration(context, function) is { Node: ConstructorDeclarationSyntax constructor })
			return constructor.StructName;

		var name = Leaf(function.Name);
		var nonThis = function.Parameters.Where(parameter => parameter.Name != "this").ToList();
		var suffix = string.Concat(nonThis.Select(parameter => "_" + MangleTypeName(parameter.Type.Name)));
		if (suffix.Length == 0)
			suffix = "_void";

		return name.EndsWith(suffix, StringComparison.Ordinal)
			? name[..^suffix.Length]
			: name;
	}

	private static string MangleTypeName(string name) =>
		name.Replace("<", "_")
			.Replace(">", "_")
			.Replace("[", "Arr")
			.Replace("]", "")
			.Replace(" ", "")
			.Replace(",", "_")
			.Replace(".", "_")
			.Replace("*", "Ptr");
}
