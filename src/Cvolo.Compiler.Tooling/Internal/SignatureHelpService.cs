using System.Text;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Compiler.Tooling.SignatureHelp;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Observability.Abstractions;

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
	/// <summary>
	/// Computes signature help for a document position while recording an observation scope.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis and template lookup.
	/// </param>
	/// <param name="document">
	/// The document containing the cursor position.
	/// </param>
	/// <param name="position">
	/// The source position where signature help is requested.
	/// </param>
	/// <returns>
	/// The computed signature help, or <see langword="null"/> when no call is active.
	/// </returns>
	internal static SignatureHelpInfo? Compute(ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		var observer = snapshot.Observer.Safe();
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

	/// <summary>
	/// Computes signature help for a bound or syntactically recoverable call, optionally probing a
	/// missing closing parenthesis when no complete call node exists.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis products.
	/// </param>
	/// <param name="document">
	/// The document containing the cursor position.
	/// </param>
	/// <param name="position">
	/// The source position where signature help is requested.
	/// </param>
	/// <param name="allowIncompleteProbe">
	/// Whether an incomplete opener may be probed with a temporary closing parenthesis.
	/// </param>
	/// <returns>
	/// The computed signature help, or <see langword="null"/> when no call is active.
	/// </returns>
	private static SignatureHelpInfo? Compute(ProjectSnapshot snapshot, DocumentSnapshot document, int position, bool allowIncompleteProbe)
	{
		var analysis = snapshot.GetAnalysis();
		if (analysis.BinderContext is not { } context)
		{
			return allowIncompleteProbe
				? ProbeMissingClosingParenthesis(snapshot, document, position)
				: null;
		}

		if (!analysis.UnitsByDocument.TryGetValue(document.Id, out var unit))
		{
			return allowIncompleteProbe
				? ProbeMissingClosingParenthesis(snapshot, document, position)
				: null;
		}

		if (unit is null)
		{
			return allowIncompleteProbe
				? ProbeMissingClosingParenthesis(snapshot, document, position)
				: null;
		}

		var call = FindInnermostCall(unit, position);
		if (call is null)
		{
			return allowIncompleteProbe
				? ProbeMissingClosingParenthesis(snapshot, document, position)
				: null;
		}

		var source = document.Text.ToString();
		var selection = context.GetHirCall(call)?.Selection;
		if (selection is { IsDelegate: false } && selection.IsValid())
		{
			if (context.FindSelectedFunction(selection.Signature.Callable) is { } function)
			{
				return Build(function, context, selection, call, source, position);
			}
		}

		if (selection is { IsDelegate: true } && selection.IsValid())
		{
			if (context.ResolveTypeIdentity(selection.Signature.Callable) is DelegateTypeSymbol delegateType)
			{
				return Build(delegateType, selection, call, source, position);
			}
		}

		if (context.Facts.FormattingOperations.TryGetValue(call, out var formatting))
		{
			if (formatting.BuiltinCallable is { } builtinCallable)
			{
				return Build(builtinCallable, context, null, call, source, position);
			}
		}

		var recovered = RecoverBySyntax(context, unit, call, source, position);

		// A parser-recovered call node can exist without a bound overload.
		// In that case the targeted syntax probe must still get a chance.
		return recovered
			?? (allowIncompleteProbe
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
		if (position < 1 || position > text.Length || text[position - 1] != '(')
			return null;

		// Only treat a function-like identifier followed by '(' as a call;
		// controls such as if( and while( must never acquire call signatures.
		var end = position - 2;

		while (end >= 0 && char.IsWhiteSpace(text[end]))
		{
			end--;
		}

		if (end < 0 || !(char.IsLetterOrDigit(text[end]) || text[end] == '_'))
			return null;

		var begin = end;

		while (begin >= 0 && (char.IsLetterOrDigit(text[begin]) || text[begin] == '_'))
		{
			begin--;
		}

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
			{
				next++;
			}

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
	/// Pure syntax recovery for incomplete or malformed call sites that have no published HIR
	/// selection. The compiler's overload table remains the source of callable candidate identity;
	/// the language-server layer never reconstructs overloads from text and never invents an
	/// executable body or a resolved call selection.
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
		{
			var template = FindVisibleGenericTemplate(context, call.FunctionName);
			if (template is null)
				return null;

			var templateSignature = BuildTemplateSignature(template);
			var templateActiveCount = template.Parameters.Count;
			var templateActive = templateActiveCount == 0
				? null
				: (int?)ActiveParameter(call, source, position, templateActiveCount);

			return new SignatureHelpInfo(
				[templateSignature with { ActiveParameter = templateActive }],
				0);
		}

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

	/// <summary>
	/// Builds signature help for a resolved function with its overload group and selected signature.
	/// </summary>
	/// <param name="function">
	/// The resolved function symbol.
	/// </param>
	/// <param name="context">
	/// The binder context providing overload and specialization data.
	/// </param>
	/// <param name="selection">
	/// The optional HIR call selection that carries the selected signature.
	/// </param>
	/// <param name="call">
	/// The call syntax node used to determine the active argument.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="position">
	/// The cursor position within the argument list.
	/// </param>
	/// <returns>
	/// The computed function signature help.
	/// </returns>
	private static SignatureHelpInfo Build(FunctionSymbol function, BindingContext context, HirCallSelection? selection, CallExpressionSyntax call, string source, int position)
	{
		var (group, resolvedIndex) = ResolveOverloadGroup(context, function);
		HirSignature? signature = null;

		if (selection is { } selected && selected.IsValid())
		{
			if (!selected.IsDelegate)
			{
				if (selected.Signature.Callable.Equals(context.GetSelectedCallableIdentity(function)))
				{
					if (selected.Signature.Parameters.Length == function.TotalDeclaredParameterCount)
					{
						signature = selected.Signature;
					}
				}
			}
		}

		var activeParameterCount = signature?.Parameters.Length ?? function.TotalDeclaredParameterCount;
		var activeParameter = activeParameterCount == 0
			? null
			: (int?)ActiveParameter(call, source, position, activeParameterCount);

		var evidenceDisplay = context.GetSpecializationEvidenceDisplay(function);
		var signatures = new SignatureCandidateInfo[group.Count];

		for (var index = 0; index < group.Count; index++)
		{
			var candidate = BuildStandardSignature(context, group[index], index == resolvedIndex ? signature : null);
			signatures[index] = index == resolvedIndex
				? candidate with { ActiveParameter = activeParameter, EvidenceDisplay = evidenceDisplay }
				: candidate;
		}

		return new SignatureHelpInfo(signatures, resolvedIndex);
	}

	/// <summary>
	/// Builds signature help for a nominal delegate invocation using its parameter and return types.
	/// </summary>
	/// <param name="delegateType">
	/// The delegate type whose invoke signature is displayed.
	/// </param>
	/// <param name="selection">
	/// The HIR call selection carrying the selected delegate signature.
	/// </param>
	/// <param name="call">
	/// The call syntax node used to determine the active argument.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="position">
	/// The cursor position within the argument list.
	/// </param>
	/// <returns>
	/// The computed delegate signature help.
	/// </returns>
	private static SignatureHelpInfo Build(DelegateTypeSymbol delegateType, HirCallSelection selection, CallExpressionSyntax call, string source, int position)
	{
		var signature = selection.IsValid() && selection.IsDelegate ? selection.Signature : null;
		var parameters = delegateType.Parameters
			.Select((parameter, index) => FormatDelegateParameter(delegateType, signature, index, parameter))
			.ToArray();
		var nativePrefix = delegateType.IsNative
			? $"unsafe \"{delegateType.CallingConvention ?? "C"}\" "
			: string.Empty;

		var returnType = signature is not null
			&& TryDisplayIdentityForTooling(delegateType, signature.ReturnType, out var selectedReturn)
			? selectedReturn
			: delegateType.ReturnType.Name;
		var builder = new StringBuilder(nativePrefix).Append("delegate ").Append(returnType)
			.Append(' ').Append(Leaf(delegateType.Name)).Append('(');
		var infos = new SignatureParameterInfo[parameters.Length];

		for (var index = 0; index < parameters.Length; index++)
		{
			if (index > 0)
			{
				builder.Append(", ");
			}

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

	/// <summary>
	/// Formats one delegate parameter display label, preferring the selected concrete argument type
	/// when available.
	/// </summary>
	/// <param name="delegateType">
	/// The delegate whose parameter list is displayed.
	/// </param>
	/// <param name="signature">
	/// The optional selected concrete delegate signature.
	/// </param>
	/// <param name="index">
	/// The parameter index in the delegate and selected signature.
	/// </param>
	/// <param name="parameter">
	/// The declared delegate parameter symbol.
	/// </param>
	/// <returns>
	/// The formatted parameter display text.
	/// </returns>
	private static string FormatDelegateParameter(DelegateTypeSymbol delegateType, HirSignature? signature, int index, ParameterSymbol parameter)
	{
		var parameterType = signature is not null
			&& index < signature.Parameters.Length
			&& TryDisplayIdentityForTooling(delegateType, signature.Parameters[index].Type, out var selectedType)
			? selectedType
			: parameter.Type.Name;

		return $"{parameterType} {parameter.Name}";
	}

	/// <summary>
	/// Resolves a selected concrete type identity to its display spelling for a delegate signature.
	/// </summary>
	/// <param name="delegateType">
	/// The delegate whose return and parameter types supply display names.
	/// </param>
	/// <param name="identity">
	/// The type identity to resolve.
	/// </param>
	/// <param name="display">
	/// Receives the display spelling when the identity belongs to the delegate signature.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a display spelling was found; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryDisplayIdentityForTooling(DelegateTypeSymbol delegateType, TypeIdentity identity, out string display)
	{
		display = string.Empty;

		if (identity.IsDependent)
		{
			return false;
		}

		if (delegateType.ReturnType.Identity.Equals(identity))
		{
			display = delegateType.ReturnType.Name;

			return true;
		}

		var parameter = delegateType.Parameters.FirstOrDefault(candidate => candidate.Type.Identity.Equals(identity));
		if (parameter?.Type is { } parameterType)
		{
			display = parameterType.Name;

			return true;
		}

		return false;
	}

	/// <summary>
	/// Finds the generic function template matching a visible unresolved function name.
	/// </summary>
	/// <param name="context">
	/// The binder context containing generic templates.
	/// </param>
	/// <param name="functionName">
	/// The unresolved function spelling to match.
	/// </param>
	/// <returns>
	/// The matching template declaration, or <see langword="null"/> when none matches.
	/// </returns>
	private static FunctionDeclarationSyntax? FindVisibleGenericTemplate(BindingContext context, string functionName)
	{
		var leaf = Leaf(functionName);

		return context.GenericFunctionTemplates.Values
			.FirstOrDefault(declaration => string.Equals(declaration.Name, leaf, StringComparison.Ordinal));
	}

	/// <summary>
	/// Presents an uninstantiated generic template as a dependent signature. Its type
	/// parameters and parameter types stay dependent instead of acquiring concrete substitutes.
	/// </summary>
	private static SignatureCandidateInfo BuildTemplateSignature(FunctionDeclarationSyntax declaration)
	{
		var genericParameters = declaration.GenericParameters.Count == 0
			? string.Empty
			: $"<{string.Join(", ", declaration.GenericParameters)}>";
		var builder = new StringBuilder(declaration.ReturnType)
			.Append(' ')
			.Append(declaration.Name)
			.Append(genericParameters)
			.Append('(');
		var parameters = new SignatureParameterInfo[declaration.Parameters.Count];

		for (var index = 0; index < declaration.Parameters.Count; index++)
		{
			if (index > 0)
			{
				builder.Append(", ");
			}

			var start = builder.Length;
			var parameter = declaration.Parameters[index];
			var text = $"{parameter.Type} {parameter.Name}";
			builder.Append(text);
			parameters[index] = new SignatureParameterInfo(new SignatureLabelSpan(start, text.Length));
		}

		builder.Append(')');

		foreach (var parameter in declaration.GenericParameters)
		{
			if (declaration.GenericParameterConstraints.TryGetValue(parameter, out var bounds) && bounds.Count > 0)
			{
				builder.Append(" where ").Append(parameter).Append(" : ").Append(string.Join(", ", bounds));
			}

			if (declaration.GenericParameterDefaults.TryGetValue(parameter, out var defaultValue) && !string.IsNullOrWhiteSpace(defaultValue))
			{
				builder.Append(" where default ").Append(parameter).Append(" : ").Append(defaultValue);
			}
		}

		return new SignatureCandidateInfo(builder.ToString(), null, parameters, null);
	}

	/// <summary>
	/// Formats a selected signature with its frozen parameter defaults. Symbol
	/// names and documentation remain presentation data for the editor.
	/// </summary>
	private static SignatureCandidateInfo BuildStandardSignature(BindingContext context, FunctionSymbol function, HirSignature? signature = null)
	{
		var parameters = function.DeclaredParameters;

		var declaration = FindDeclaration(context, function);
		string? documentation = null;

		if (declaration is { } found)
		{
			if (context.FileContexts.TryGetValue(found.Unit, out var fileContext))
			{
				documentation = ExtractDocumentation(fileContext.Source, found.Node.Span.Start);
			}
		}

		IReadOnlyList<ParameterSyntax> syntaxParameters = declaration?.Node switch
		{
			FunctionDeclarationSyntax functionDeclaration => functionDeclaration.Parameters,
			ConstructorDeclarationSyntax constructorDeclaration => constructorDeclaration.Parameters,
			_ => [],
		};

		string? selectedReturnType = null;

		if (signature is not null)
		{
			if (TryDisplayIdentity(context, signature.ReturnType, out var selectedReturn))
			{
				selectedReturnType = selectedReturn;
			}
		}

		var returnTypeDisplay = selectedReturnType ?? function.ReturnType.Name;
		var builder = new StringBuilder(returnTypeDisplay).Append(' ').Append(SourceName(context, function)).Append('(');
		var infos = new SignatureParameterInfo[parameters.Count];

		for (var index = 0; index < parameters.Count; index++)
		{
			if (index > 0)
			{
				builder.Append(", ");
			}

			var start = builder.Length;
			var parameter = parameters[index];
			string? selectedParameterType = null;

			if (signature is not null)
			{
				if (index < signature.Parameters.Length)
				{
					if (TryDisplayIdentity(context, signature.Parameters[index].Type, out var selectedParameter))
					{
						selectedParameterType = selectedParameter;
					}
				}
			}

			var parameterTypeDisplay = selectedParameterType ?? parameter.Type.Name;
			var text = $"{parameterTypeDisplay} {parameter.Name}";
			var defaultArgument = signature is null ? parameter.DefaultArgument : signature.Parameters[index].Default;
			if (defaultArgument is not null)
			{
				text += $" = {defaultArgument.DisplayText}";
			}

			builder.Append(text);

			string? parameterDocumentation = null;

			if (declaration is { } parameterOwner)
			{
				if (index < syntaxParameters.Count)
				{
					if (context.FileContexts.TryGetValue(parameterOwner.Unit, out var parameterFileContext))
					{
						parameterDocumentation = ExtractDocumentation(parameterFileContext.Source, syntaxParameters[index].Span.Start);
					}
				}
			}

			infos[index] = new SignatureParameterInfo(
				new SignatureLabelSpan(start, text.Length),
				parameterDocumentation,
				defaultArgument is not null,
				defaultArgument?.DisplayText);
		}

		builder.Append(')');

		return new SignatureCandidateInfo(builder.ToString(), documentation, infos, null);
	}

	/// <summary>
	/// The built-in type symbols used to map selected identities to primitive display names.
	/// </summary>
	private static readonly TypeSymbol[] _primitiveTypes =
	[
		TypeSymbol.Void, TypeSymbol.Int, TypeSymbol.UInt, TypeSymbol.Long, TypeSymbol.ULong,
		TypeSymbol.Short, TypeSymbol.UShort, TypeSymbol.Byte, TypeSymbol.SByte, TypeSymbol.NInt,
		TypeSymbol.NUInt, TypeSymbol.Float, TypeSymbol.Double, TypeSymbol.Bool, TypeSymbol.String,
		TypeSymbol.Char, TypeSymbol.Null,
	];

	/// <summary>
	/// Resolves a selected concrete identity to its display spelling without substituting open
	/// dependent parameters: open templates stay dependent instead of acquiring a fake primitive.
	/// </summary>
	private static bool TryDisplayIdentity(BindingContext context, TypeIdentity identity, out string display)
	{
		display = string.Empty;

		if (identity.IsDependent)
			return false;

		foreach (var primitive in _primitiveTypes)
		{
			if (identity.Equals(primitive.Identity))
			{
				display = primitive.Name;

				return true;
			}
		}

		foreach (var symbol in context.StructTypes.Values
			.Concat<TypeSymbol>(context.UnionTypes.Values)
			.Concat(context.EnumTypes.Values)
			.Concat(context.DelegateTypes.Values)
			.Concat(context.InterfaceTypes.Values)
			.Concat(context.ProtocolTypes.Values))
		{
			if (identity.Equals(symbol.Identity))
			{
				display = symbol.Name;

				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Locates the source declaration corresponding to a bound function. This is semantic matching:
	/// the same binder mangling/signature rules are re-used, so documentation is never attached by a
	/// same-spelling textual search.
	/// </summary>
	private static (CompilationUnitSyntax Unit, SyntaxNode Node)? FindDeclaration(BindingContext context, FunctionSymbol function)
	{
		if (function.DeclaringUnit is { } declaringUnit)
		{
			foreach (var member in declaringUnit.NamespaceDeclaration?.Members ?? declaringUnit.Members)
			{
				if (member is FunctionDeclarationSyntax declaration)
				{
					if (ReferenceEquals(context.DeclaredFunctionSymbols.GetValueOrDefault(declaration), function))
					{
						return (declaringUnit, declaration);
					}
				}

				if (member is ExposeExternBlockSyntax exports)
				{
					foreach (var exported in exports.Functions)
					{
						if (ReferenceEquals(context.DeclaredFunctionSymbols.GetValueOrDefault(exported), function))
							return (declaringUnit, exported);
					}
				}

				if (member is ExtensionDeclarationSyntax extension)
				{
					foreach (var method in extension.Methods)
					{
						if (ReferenceEquals(context.FindDeclaredExtensionSymbol(method), function))
							return (declaringUnit, method);
					}

					foreach (var constructor in extension.Constructors)
					{
						if (ReferenceEquals(context.FindConstructorSymbol(constructor), function))
							return (declaringUnit, constructor);
					}
				}
			}
		}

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

	/// <summary>
	/// Matches one top-level declaration against a bound function by its mangled overload name.
	/// </summary>
	/// <param name="context">
	/// The binder context providing mangling and signature helpers.
	/// </param>
	/// <param name="node">
	/// The declaration node to inspect.
	/// </param>
	/// <param name="ns">
	/// The enclosing namespace name, or <see langword="null"/> at file scope.
	/// </param>
	/// <param name="function">
	/// The bound function whose declaration is sought.
	/// </param>
	/// <returns>
	/// The matching declaration node, or <see langword="null"/> when the node does not match.
	/// </returns>
	private static SyntaxNode? MatchNode(BindingContext context, SyntaxNode node, string? ns, FunctionSymbol function)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax func:
				{
					var baseName = func.Name is "main" or "Main" ? "main" : context.GetMangledName(func.Name, ns);

					if (TryResolveParameters(context, func.Parameters) is not { } types)
						return null;

					if (string.Equals(context.GetOverloadedMangledName(baseName, types), function.Name, StringComparison.Ordinal))
						return node;

					return null;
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

						if (TryResolveParameters(context, constructor.Parameters) is { } types)
						{
							if (string.Equals(context.GetOverloadedMangledName(baseName, types), function.Name, StringComparison.Ordinal))
							{
								return constructor;
							}
						}
					}

					return null;
				}

			default:
				return null;
		}
	}

	/// <summary>
	/// Resolves each declared parameter type for overload signature reconstruction.
	/// </summary>
	/// <param name="context">
	/// The binder context used to resolve parameter types.
	/// </param>
	/// <param name="parameters">
	/// The declared parameter syntax list.
	/// </param>
	/// <returns>
	/// The resolved parameter types, or <see langword="null"/> when any type does not resolve.
	/// </returns>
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
		{
			scan--;
		}

		var lines = new Stack<string>();

		while (scan > 0)
		{
			var lineEnd = scan;

			while (lineEnd > 0 && source[lineEnd - 1] is '\r' or '\n')
			{
				lineEnd--;
			}

			var lineStart = lineEnd;

			while (lineStart > 0 && source[lineStart - 1] is not '\r' and not '\n')
			{
				lineStart--;
			}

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

			if (!string.IsNullOrEmpty(currentNamespace))
			{
				if (GroupFor(context, context.GetMangledName(expanded, currentNamespace), out group))
				{
					return true;
				}
			}
		}
		else
		{
			if (!string.IsNullOrEmpty(currentNamespace))
			{
				if (GroupFor(context, context.GetMangledName(expanded, currentNamespace), out group))
				{
					return true;
				}
			}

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

	/// <summary>
	/// Derives the un-overloaded overload-table key of a resolved function symbol.
	/// </summary>
	/// <param name="context">
	/// The binder context used to recover the source name.
	/// </param>
	/// <param name="resolved">
	/// The resolved function whose overload key is requested.
	/// </param>
	/// <returns>
	/// The overload-table key, or <see langword="null"/> when the symbol name is qualified by leaf.
	/// </returns>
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

	/// <summary>
	/// Determines which argument index is active at a cursor position by scanning the call's
	/// argument list while ignoring nested delimiters and string or character literals.
	/// </summary>
	/// <param name="call">
	/// The call syntax whose argument list is scanned.
	/// </param>
	/// <param name="source">
	/// The captured document source text.
	/// </param>
	/// <param name="position">
	/// The cursor position within the argument list.
	/// </param>
	/// <param name="parameterCount">
	/// The number of declared parameters used to clamp the active index.
	/// </param>
	/// <returns>
	/// The zero-based active argument index.
	/// </returns>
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
					if (depth > 0)
					{
						depth--;
					}

					break;

				case ',' when depth == 0:
					active++;

					break;
			}
		}

		return Math.Min(active, parameterCount - 1);
	}

	/// <summary>
	/// Finds the innermost call expression whose argument list contains a source position.
	/// </summary>
	/// <param name="node">
	/// The syntax root to search.
	/// </param>
	/// <param name="position">
	/// The cursor position used to select the innermost argument list.
	/// </param>
	/// <returns>
	/// The innermost containing call, or <see langword="null"/> when no call contains the position.
	/// </returns>
	private static CallExpressionSyntax? FindInnermostCall(SyntaxNode node, int position)
	{
		CallExpressionSyntax? best = null;

		foreach (var candidate in Descendants(node).OfType<CallExpressionSyntax>())
		{
			var span = candidate.ArgumentListSpan;
			if (position < span.Start || position > span.End)
				continue;

			if (best is null || span.Length < best.ArgumentListSpan.Length)
			{
				best = candidate;
			}
		}

		return best;
	}

	/// <summary>
	/// Enumerates a syntax node and its descendants in parent-first order while tolerating
	/// recovered nodes with missing children.
	/// </summary>
	/// <param name="root">
	/// The root node to traverse, or <see langword="null"/> when no node is available.
	/// </param>
	/// <returns>
	/// The root node followed by every descendant in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode? root)
	{
		// Parser recovery can leave missing children in an incomplete editor buffer.
		if (root is null)
			yield break;

		yield return root;

		foreach (var child in root.GetChildren())
		{
			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}

	/// <summary>
	/// Gets the final dotted segment of a type or function name.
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
	/// Recovers the source-level callable name from a bound function symbol by locating its
	/// declaration or removing binder mangling suffixes.
	/// </summary>
	/// <param name="context">
	/// The binder context used to locate declarations.
	/// </param>
	/// <param name="function">
	/// The bound function whose display name is requested.
	/// </param>
	/// <returns>
	/// The source-level function or constructor spelling.
	/// </returns>
	private static string SourceName(BindingContext context, FunctionSymbol function)
	{
		// Prefer the declaration spelling so receiver/type mangling never leaks into editor labels.
		if (FindDeclaration(context, function) is { Node: FunctionDeclarationSyntax declaration })
			return declaration.Name;

		if (FindDeclaration(context, function) is { Node: ConstructorDeclarationSyntax constructor })
			return constructor.StructName;

		var name = Leaf(function.Name);

		var suffixMarkers = new[] { "$evidence$", "$overload$" };


		foreach (var suffixMarker in suffixMarkers)
		{
			var marker = name.IndexOf(suffixMarker, StringComparison.Ordinal);
			if (marker >= 0)
			{
				name = name[..marker];
			}
		}

		var nonThis = function.Parameters
			.Where(parameter => parameter.Name != "this")
			.ToList();
		var suffix = string.Concat(nonThis.Select(parameter => "_" + MangleTypeName(parameter.Type.Name)));
		if (suffix.Length == 0)
		{
			suffix = "_void";
		}

		return name.EndsWith(suffix, StringComparison.Ordinal)
			? name[..^suffix.Length]
			: name;
	}

	/// <summary>
	/// Mangles a type name into the binder's parameter-suffix encoding used for SQL-like function
	/// names.
	/// </summary>
	/// <param name="name">
	/// The type name to mangle.
	/// </param>
	/// <returns>
	/// The mangled type-name suffix.
	/// </returns>
	private static string MangleTypeName(string name)
	{
		return name.Replace("<", "_")
			.Replace(">", "_")
			.Replace("[", "Arr")
			.Replace("]", "")
			.Replace(" ", "")
			.Replace(",", "_")
			.Replace(".", "_")
			.Replace("*", "Ptr");
	}
}
