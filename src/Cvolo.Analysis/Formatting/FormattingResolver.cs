using Cvolo.Analysis.Builtins;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Formatting;

/// <summary>
/// The single canonical formatting pipeline. It classifies a call shape as one of the recognized
/// formatting contexts and binds a <see cref="ResolvedFormattingOperation"/> (or a
/// <see cref="ResolvedFormatterInterpolationOperation"/> for interpolated formatter writes) using
/// one precedence rule set shared by every consumer. Code generation consumes only the already-bound
/// operations kept in <see cref="BindingContext"/>.
/// </summary>
internal sealed class FormattingResolver(
	BindingContext context,
	OverloadResolver overloads,
	Func<string, bool> isNamespaceName,
	Action<ExpressionSyntax, SymbolTable> validate,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> getType)
{
	private static readonly HashSet<string> _primitiveNames =
	[
		"int", "uint", "long", "ulong", "short", "ushort", "byte", "sbyte",
		"nint", "nuint", "float", "double", "bool", "char", "nchar",
	];

	/// <summary>
	/// Recognizes whether a single-argument call is one of the canonical formatting contexts:
	/// <c>formatter.Write(value)</c> on a canonical Base <c>Formatter</c> value, or
	/// <c>Console.Write(value)</c>/<c>Console.WriteLine(value)</c> against the console backend.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the call matches a canonical formatting context; otherwise
	/// <see langword="false"/>.
	/// </returns>
	public bool TryClassifyContext(CallExpressionSyntax call, SymbolTable scope, out FormattingContextKind kind)
	{
		kind = default;

		if (call.Arguments.Count != 1)
			return false;

		var functionName = call.FunctionName;
		var lastDot = LastTopLevelDotIndex(functionName);
		if (lastDot <= 0)
			return false;

		var memberName = functionName[(lastDot + 1)..];
		if (memberName is not ("Write" or "WriteLine"))
			return false;

		var receiver = functionName[..lastDot];

		// (i) A value receiver whose unwrapped type is the canonical Base Formatter struct selects the
		// formatter-interpolation/format-context dispatch, regardless of the source spelling used.
		var formatterKind = ResolveFormatterWriteContext(call, functionName, scope, memberName);
		if (formatterKind is { } contextKind)
		{
			kind = contextKind;

			return true;
		}

		// (ii) The console backend namespace. 'Console' only counts when it resolves as the
		// System.Console namespace through an active using, preserving the existing "unknown type
		// 'Console'" diagnostic when no console namespace is imported.
		if (receiver is "Console" or "System.Console" && isNamespaceName(receiver))
		{
			kind = memberName == "WriteLine" ? FormattingContextKind.ConsoleWriteLine : FormattingContextKind.ConsoleWrite;

			return true;
		}

		return false;
	}

	/// <summary>
	/// Resolves the receiver of a canonical <c>Formatter.Write(...)</c> call without assuming the
	/// overload comes from the builtin catalog. User-defined extension methods on the same receiver
	/// and member name still pass through ordinary overload resolution.
	/// </summary>
	public bool TryGetFormatterReceiver(CallExpressionSyntax call, SymbolTable scope, out VariableSymbol? receiver)
	{
		receiver = null;

		if (call.Arguments.Count != 1)
			return false;

		var functionName = call.FunctionName;
		var lastDot = LastTopLevelDotIndex(functionName);
		if (lastDot <= 0)
			return false;

		if (!string.Equals(functionName[(lastDot + 1)..], "Write", StringComparison.Ordinal))
			return false;

		if (!overloads.TryGetValueReceiver(functionName, scope, out var variable, out var splitMember))
			return false;

		if (variable is null)
			return false;

		if (!string.Equals(splitMember, "Write", StringComparison.Ordinal))
			return false;

		var unwrapped = UnwrapFormatterReceiverType(variable.Type);
		if (unwrapped is not StructTypeSymbol { IsCanonicalFormatter: true })
			return false;

		receiver = variable;

		return true;
	}

	/// <summary>
	/// Returns whether a resolved function symbol carries a signature-keyed builtin extension entry
	/// for a canonical <c>Formatter.Write</c> overload.
	/// </summary>
	public bool IsCatalogFormatterWriteFunction(FunctionSymbol? function, out BuiltinExtensionEntry entry)
	{
		entry = null!;

		if (function is null || !function.IsBuiltin)
			return false;

		if (!BuiltinCatalog.TryGetExtension(function.BuiltinId, out var catalogEntry))
			return false;

		if (!IsCatalogFormatterWriteEntry(catalogEntry))
			return false;

		entry = catalogEntry;

		return true;
	}

	/// <summary>
	/// Checks whether the canonical Formatter receiver exposes the cataloged builtin overload for the
	/// given source parameter type name.
	/// </summary>
	public bool HasCatalogFormatterWriteOverload(VariableSymbol receiver, string parameterTypeName)
	{
		var unwrapped = UnwrapFormatterReceiverType(receiver.Type);
		var extensionCandidates = context.GetExtensionMethodCandidates(unwrapped, context.CurrentUnit, "Write");

		foreach (var (_, function) in extensionCandidates)
		{
			if (!IsCatalogFormatterWriteFunction(function, out var entry))
				continue;

			if (entry.ParameterTypes.Count != 1)
				continue;

			if (!string.Equals(entry.ParameterTypes[0], parameterTypeName, StringComparison.Ordinal))
				continue;

			return true;
		}

		return false;
	}

	/// <summary>
	/// Binds a formatter value call only when ordinary overload resolution selected a cataloged
	/// <c>Formatter.Write</c> builtin entry. The selected entry supplies the operation identity; user
	/// extension overloads with the same name resolve through the ordinary call path instead.
	/// </summary>
	public bool TryBindFormatterCatalogCall(
		CallExpressionSyntax call,
		SymbolTable scope,
		FunctionSymbol function,
		IReadOnlyList<TypeSymbol> argTypes,
		out ResolvedFormattingOperation? operation)
	{
		operation = null;

		if (!IsCatalogFormatterWriteFunction(function, out var entry))
			return false;

		if (argTypes.Count != 1)
			return false;

		var argumentType = argTypes[0];
		if (ReferenceEquals(argumentType, OverloadResolver.DeferredCallableArgument))
			return false;

		if (ReferenceEquals(argumentType, OverloadResolver.UnresolvedArgument))
			return false;

		if (!TryGetFormatterReceiver(call, scope, out var receiver))
			return false;

		if (receiver is null)
			return false;

		var bound = TryBind(argumentType, scope);
		if (bound is null)
		{
			ReportTypeIsNotFormattable(call, argumentType, call.ArgumentListSpan);

			return true;
		}

		context.FactsWriter.FormatterReceivers[call] = receiver;
		operation = bound with
		{
			Context = FormattingContextKind.FormatterWrite,
			BuiltinId = entry.Id,
			BuiltinCallable = function,
		};

		return true;
	}

	/// <summary>
	/// Binds the §7.1 formatter-interpolation operation for <c>formatter.Write($"...")</c>. Each
	/// expression segment is validated and bound through the same <see cref="TryBind"/> pipeline used
	/// for direct formatting; a non-formattable segment is reported with the dedicated diagnostic and
	/// the whole operation is rejected. The interpolation is never materialized as a string.
	/// </summary>
	public bool TryBindFormatterInterpolation(CallExpressionSyntax call, SymbolTable scope, out ResolvedFormatterInterpolationOperation operation)
	{
		operation = null!;

		if (call.Arguments.Count != 1)
			return false;

		if (call.Arguments[0] is not InterpolatedStringExpressionSyntax interpolated)
			return false;

		if (interpolated.Segments.Count == 0)
			return false;

		if (!TryGetFormatterReceiver(call, scope, out var receiver))
			return false;

		if (receiver is null)
			return false;

		if (!HasCatalogFormatterWriteOverload(receiver, "string"))
			return false;

		var isBound = BindInterpolationSegments(interpolated, scope, out operation);
		if (!isBound)
			return false;

		context.FactsWriter.FormatterReceivers[call] = receiver;

		return true;
	}

	/// <summary>
	/// Binds each segment of a value-producing interpolated string. Expression
	/// segments resolve through the canonical formatting pipeline; literal
	/// segments stay as ordered text chunks. The caller receives the complete
	/// operation so interpolation can build one immutable UTF-8 result without
	/// re-running overload or conformance resolution.
	/// </summary>
	public bool TryBindStringInterpolation(
		InterpolatedStringExpressionSyntax interpolated,
		SymbolTable scope,
		out ResolvedFormatterInterpolationOperation operation)
	{
		return BindInterpolationSegments(interpolated, scope, out operation);
	}

	/// <summary>
	/// Binds every literal and expression segment of an interpolated string in source order so
	/// formatter-directed interpolation can reuse the canonical formatting operations.
	/// </summary>
	private bool BindInterpolationSegments(
		InterpolatedStringExpressionSyntax interpolated,
		SymbolTable scope,
		out ResolvedFormatterInterpolationOperation operation)
	{
		operation = null!;
		var segments = new List<FormatterInterpolationSegment>(interpolated.Segments.Count);

		foreach (var segment in interpolated.Segments)
		{
			if (!segment.IsExpression)
			{
				segments.Add(new FormatterInterpolationSegment(false, segment.Text, null, null));

				continue;
			}

			if (segment.Expression is not { } expression)
			{
				ReportNotFormattable(interpolated.Span, "interpolation segment", null);

				return false;
			}

			validate(expression, scope);
			var expressionType = getType(expression, scope);
			if (expressionType is null)
			{
				ReportNotFormattable(expression.Span, "interpolation segment", null);

				return false;
			}

			var valueOperation = TryBind(expressionType, scope);
			if (valueOperation is null)
			{
				ReportNotFormattable(expression.Span, expressionType.Name, null);

				return false;
			}

			segments.Add(new FormatterInterpolationSegment(true, segment.Text, expression, valueOperation));
		}

		operation = new ResolvedFormatterInterpolationOperation { Segments = segments };

		return true;
	}

	/// <summary>
	/// Binds the canonical formatting operation for one value type. Precedence is frozen:
	/// explicit <see cref="IFormattable"/> conformance, then explicit <see cref="IStringable"/>
	/// conformance, then the canonical <c>Option</c>/<c>Result</c> composite, then primitive/string
	/// exact handling. <see langword="null"/> means the type is not formattable.
	/// </summary>
	public ResolvedFormattingOperation? TryBind(TypeSymbol valueType, SymbolTable scope)
	{
		// (1) Explicit user IFormattable conformance takes precedence over every kind below.
		var formatTarget = FindConformanceMember(valueType, scope, "IFormattable", "Format", IsFormatSignature);
		if (formatTarget is not null)
		{
			return Present(valueType, FormattingOperationKind.IFormattable, formatTarget);
		}

		// (2) Explicit user IStringable conformance is checked after IFormattable.
		var toStringTarget = FindConformanceMember(valueType, scope, "IStringable", "ToString", IsToStringSignature);
		if (toStringTarget is not null)
		{
			return Present(valueType, FormattingOperationKind.IStringable, toStringTarget);
		}

		// (3) The canonical Option<T> composite formats as Some(...) or None.
		if (TryGetCanonicalOptionPayload(valueType, out var payloadVariant))
		{
			var payloadOperation = TryBind(payloadVariant.Type, scope);
			if (payloadOperation is null)
				return null;

			return new ResolvedFormattingOperation
			{
				ValueType = valueType,
				Kind = FormattingOperationKind.Option,
				Payload = payloadOperation,
				OpenText = "Some(",
				CloseText = ")",
				AlternateText = "None",
				Context = FormattingContextKind.FormatterWrite,
			};
		}

		// (4) The canonical Result<T, E> composite formats as Ok(...) or Err(...).
		if (TryGetCanonicalResultVariants(valueType, out var okVariant, out var errVariant))
		{
			var successOperation = TryBind(okVariant.Type, scope);
			var errorOperation = TryBind(errVariant.Type, scope);
			if (successOperation is null || errorOperation is null)
				return null;

			return new ResolvedFormattingOperation
			{
				ValueType = valueType,
				Kind = FormattingOperationKind.Result,
				SuccessPayload = successOperation,
				ErrorPayload = errorOperation,
				OpenText = "Ok(",
				AlternateOpenText = "Err(",
				CloseText = ")",
				Context = FormattingContextKind.FormatterWrite,
			};
		}

		// (5) Exact primitive and string names use their canonical spelling.
		if (_primitiveNames.Contains(valueType.Name))
			return Present(valueType, FormattingOperationKind.Primitive, null);

		if (valueType.Name == "string")
			return Present(valueType, FormattingOperationKind.String, null);

		return null;
	}

	/// <summary>
	/// Reports the dedicated 'not formattable' diagnostic.
	/// </summary>
	public void ReportTypeIsNotFormattable(CallExpressionSyntax call, TypeSymbol valueType, TextSpan span)
	{
		ReportNotFormattable(span, valueType.Name, call.FunctionName);
	}

	/// <summary>
	/// Creates a canonical formatting operation that targets the Base <c>Formatter</c> receiver for
	/// the supplied value type and operation kind.
	/// </summary>
	private static ResolvedFormattingOperation Present(
		TypeSymbol valueType,
		FormattingOperationKind kind,
		FunctionSymbol? target)
	{
		return new()
		{
			ValueType = valueType,
			Kind = kind,
			TargetMethod = target,
			Context = FormattingContextKind.FormatterWrite,
		};
	}

	/// <summary>
	/// Resolves the canonical formatter-write context when the call targets the Base
	/// <c>Formatter</c> value receiver and <c>Write</c>; records the selected receiver for the emitter.
	/// </summary>
	private FormattingContextKind? ResolveFormatterWriteContext(
		CallExpressionSyntax call,
		string functionName,
		SymbolTable scope,
		string memberName)
	{
		if (!overloads.TryGetValueReceiver(functionName, scope, out var variable, out var splitMember))
			return null;

		if (variable is null || splitMember != memberName)
			return null;

		if (memberName != "Write")
			return null;

		var unwrapped = UnwrapFormatterReceiverType(variable.Type);
		if (unwrapped is not StructTypeSymbol { IsCanonicalFormatter: true })
			return null;

		context.FactsWriter.FormatterReceivers[call] = variable;

		return FormattingContextKind.FormatterWrite;
	}

	/// <summary>
	/// Checks whether a catalog extension entry names the canonical <c>Formatter</c> <c>Write</c>
	/// overload with no generic arity.
	/// </summary>
	private static bool IsCatalogFormatterWriteEntry(BuiltinExtensionEntry entry)
	{
		if (entry.Receiver != "Formatter")
			return false;

		if (entry.Name != "Write")
			return false;

		return entry.GenericArity == 0;
	}

	/// <summary>
	/// Resolves the file context for the active compilation unit, falling back to the first
	/// registered context when the unit is absent or has no entry.
	/// </summary>
	private CompilationContext? ResolveCurrentFileContext()
	{
		if (context.CurrentUnit is not { } currentUnit)
			return context.FileContexts.Values.FirstOrDefault();

		if (!context.FileContexts.TryGetValue(currentUnit, out var named))
			return context.FileContexts.Values.FirstOrDefault();

		return named;
	}

	/// <summary>
	/// Reports the dedicated <c>not formattable</c> diagnostic for a value type at the supplied
	/// span, naming the callee when the failure came from a call.
	/// </summary>
	private void ReportNotFormattable(TextSpan span, string typeName, string? callee)
	{
		var fileContext = ResolveCurrentFileContext();
		if (fileContext is null)
			return;

		var callNote = callee is null ? "" : $" in '{callee}'";
		var message = $"Type '{typeName}' is not formattable{callNote}; it must conform to IFormattable or IStringable or be a supported primitive, string, Option, or Result.";
		context.Diagnostics.Report(fileContext, span, message, DiagnosticIds.TypeIsNotFormattable);
	}

	/// <summary>
	/// Unwraps a formatter receiver pointer to its referenced type so the canonical Base
	/// <c>Formatter</c> struct is detected behind <c>refvar</c> storage.
	/// </summary>
	private static TypeSymbol UnwrapFormatterReceiverType(TypeSymbol type)
	{
		if (type is PointerTypeSymbol pointer)
			return pointer.ReferencedType;

		return type;
	}

	/// <summary>
	/// Checks whether a type is the canonical <c>Option</c> composite and exposes its payload
	/// variant when the empty variant is also present.
	/// </summary>
	private static bool TryGetCanonicalOptionPayload(TypeSymbol valueType, out UnionFieldSymbol payloadVariant)
	{
		payloadVariant = null!;

		if (valueType is not UnionTypeSymbol optionUnion)
			return false;

		if (!IsCompositeName(optionUnion.Name, "Option"))
			return false;

		if (optionUnion.PayloadVariant is not { } payload)
			return false;

		if (optionUnion.NoneVariant is null)
			return false;

		payloadVariant = payload;

		return true;
	}

	/// <summary>
	/// Checks whether a type is the canonical <c>Result</c> composite and exposes its <c>Ok</c> and
	/// <c>Err</c> variants when both are present.
	/// </summary>
	private static bool TryGetCanonicalResultVariants(
		TypeSymbol valueType,
		out UnionFieldSymbol okVariant,
		out UnionFieldSymbol errVariant)
	{
		okVariant = null!;
		errVariant = null!;

		if (valueType is not UnionTypeSymbol resultUnion)
			return false;

		if (!IsCompositeName(resultUnion.Name, "Result"))
			return false;

		if (resultUnion.FindField("Ok") is not { } ok)
			return false;

		if (resultUnion.FindField("Err") is not { } err)
			return false;

		okVariant = ok;
		errVariant = err;

		return true;
	}

	/// <summary>
	/// Checks whether a candidate union name matches the composite base name either as the bare
	/// definition or as an instantiated generic spelling.
	/// </summary>
	private static bool IsCompositeName(string name, string compositeName)
	{
		if (name == compositeName)
			return true;

		return name.StartsWith(compositeName + "<", StringComparison.Ordinal);
	}

	/// <summary>
	/// Finds the concrete conformance member for a value type that conforms to the named interface,
	/// matching the frozen member signature (<c>Format(refvar Formatter)</c> /
	/// <c>ToString()</c>). Generic instantiations fall back to the uninstantiated base name so
	/// explicit <c>Option&lt;T&gt;</c>/<c>Result&lt;T,E&gt;</c> conformance stays reachable.
	/// </summary>
	private FunctionSymbol? FindConformanceMember(
		TypeSymbol valueType,
		SymbolTable scope,
		string interfaceName,
		string memberName,
		Func<FunctionSymbol, bool> signatureMatches)
	{
		_ = scope;

		if (!ConformsToFormattingInterface(valueType, interfaceName))
			return null;

		var valueCandidates = context.GetExtensionMethodCandidates(valueType, context.CurrentUnit, memberName);

		foreach (var (_, function) in valueCandidates)
		{
			if (signatureMatches(function))
				return function;
		}

		var baseName = BaseTypeName(valueType.Name);
		if (baseName == valueType.Name)
			return null;

		if (context.ResolveType(baseName) is not { } baseType)
			return null;

		var baseCandidates = context.GetExtensionMethodCandidates(baseType, context.CurrentUnit, memberName);

		foreach (var (_, function) in baseCandidates)
		{
			if (signatureMatches(function))
				return function;
		}

		return null;
	}

	/// <summary>
	/// Checks whether the extension function carries the frozen
	/// <c>void Format(refvar Formatter formatter)</c> signature.
	/// </summary>
	private static bool IsFormatSignature(FunctionSymbol function)
	{
		if (function.Parameters.Count != 2)
			return false;

		if (function.Parameters[0].Name != "this")
			return false;

		if (function.Parameters[1].Type is not PointerTypeSymbol formatter)
			return false;

		if (formatter.ReferencedType is not StructTypeSymbol { IsCanonicalFormatter: true })
			return false;

		return true;
	}

	/// <summary>
	/// Checks whether the extension function carries the frozen <c>string ToString()</c> signature,
	/// which declares only the implicit receiver parameter.
	/// </summary>
	private static bool IsToStringSignature(FunctionSymbol function)
	{
		if (function.Parameters.Count != 1)
			return false;

		return function.Parameters[0].Name == "this";
	}

	/// <summary>
	/// Queries published nominal evidence for the formatting contract. Retains the
	/// existing generic-definition fallback using the resolved definition identity.
	/// </summary>
	private bool ConformsToFormattingInterface(TypeSymbol type, string interfaceName)
	{
		if (!context.InterfaceTypes.TryGetValue(interfaceName, out var contract))
			return false;

		if (context.HasInterfaceConformance(type, contract))
			return true;

		var baseName = BaseTypeName(type.Name);
		if (baseName == type.Name)
			return false;

		if (context.ResolveType(baseName) is not { } definition)
			return false;

		return context.HasInterfaceConformance(definition, contract);
	}

	/// <summary>
	/// Extracts the uninstantiated base name from a possibly generic type spelling.
	/// </summary>
	private static string BaseTypeName(string name)
	{
		var typeArgumentStart = name.IndexOf('<', StringComparison.Ordinal);

		return typeArgumentStart > 0 ? name[..typeArgumentStart] : name;
	}

	/// <summary>
	/// Returns the index of the last top-level '.' in a qualified name, skipping dots inside
	/// generic brackets, or <c>-1</c> when no top-level dot exists.
	/// </summary>
	private static int LastTopLevelDotIndex(string name)
	{
		var bracketDepth = 0;

		for (var i = name.Length - 1; i >= 0; i--)
		{
			switch (name[i])
			{
				case '>' or ']':
					bracketDepth++;

					break;
				case '<' or '[':
					if (bracketDepth > 0)
					{
						bracketDepth--;
					}

					break;
				case '.' when bracketDepth == 0:
					return i;
			}
		}

		return -1;
	}
}
