using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// Phase-1 canonical structural member tokens for protocols. Each token is
/// "{Return}:{Name}({Param1},{Param2},...)" with fully-qualified type names
/// resolved against the given binding context, so structural matching is
/// O(1) set membership that is topological and independent of local naming.
///
/// Generic type parameters normalize to positional $-placeholders ($T0, $T1, ...)
/// so width-lock matching ignores how each side names its type parameter.
/// `Self` stays a literal anchor by default, but conformance time can pass a
/// <c>selfReplacement</c> (the enclosing concrete type's name) to substitute the
/// anchor literally. ref/refvar/*/[]/[N] wrappers are preserved around the resolved
/// inner token. Types that cannot be resolved yet (forward references) fall back to
/// their raw, space-free text; Phase-2 semantic validation re-checks them via
/// TypeSymbol.Equals.
/// </summary>
internal static class ProtocolCanonicalizer
{
	/// <summary>
	/// Builds the canonical member token set for a protocol declaration.
	/// </summary>
	public static IReadOnlySet<string> BuildCanonicalMembers(ProtocolDeclarationSyntax protocolDecl, BindingContext context, IReadOnlyList<string>? concreteTypeArguments = null)
	{
		var tokens = new HashSet<string>();
		foreach (var member in protocolDecl.Members)
		{
			tokens.Add(BuildMemberToken(member, protocolDecl.GenericParameters, context, selfReplacement: null, concreteTypeArguments));
		}

		return tokens;
	}

	/// <summary>
	/// Builds the canonical token for a single protocol member. When
	/// <paramref name="selfReplacement"/> is non-null, every literal `Self` in the
	/// member's return or parameter types is replaced with it (used at conformance
	/// time to compare against a candidate concrete type's canonical token). When
	/// <paramref name="concreteTypeArguments"/> is non-null (a generic protocol
	/// instantiation, e.g. IContainer&lt;int&gt;), each positional $-placeholder is
	/// replaced with its concrete type argument instead.
	/// </summary>
	public static string BuildMemberToken(
		ProtocolMethodDeclarationSyntax member,
		IReadOnlyList<string> genericParameters,
		BindingContext context,
		string? selfReplacement,
		IReadOnlyList<string>? concreteTypeArguments = null)
	{
		var returnToken = CanonicalizeProtocolType(member.ReturnType, genericParameters, context, selfReplacement, concreteTypeArguments);
		var paramTokens = member.Parameters
			.Select(parameter => CanonicalizeProtocolType(
				parameter.Type,
				genericParameters,
				context,
				selfReplacement,
				concreteTypeArguments));

		return string.Join(":", returnToken, $"{member.Name}({string.Join(",", paramTokens)})");
	}

	/// <summary>
	/// Builds the canonical token for a default-implementation method written in an
	/// extension block on a protocol definition. Mirrors <see cref="BuildMemberToken"/>
	/// for a <see cref="FunctionDeclarationSyntax"/> (the method has an implicit
	/// `this` receiver of the protocol type, which is outside the token).
	/// </summary>
	public static string BuildFunctionToken(
		FunctionDeclarationSyntax method,
		IReadOnlyList<string> genericParameters,
		BindingContext context,
		IReadOnlyList<string>? concreteTypeArguments = null)
	{
		var returnToken = CanonicalizeProtocolType(method.ReturnType, genericParameters, context, selfReplacement: null, concreteTypeArguments);
		var paramTokens = method.Parameters
			.Select(parameter => CanonicalizeProtocolType(
				parameter.Type,
				genericParameters,
				context,
				selfReplacement: null,
				concreteTypeArguments));

		return string.Join(":", returnToken, $"{method.Name}({string.Join(",", paramTokens)})");
	}

	/// <summary>
	/// Removes any leading ref/refvar and trailing * / [N] / [] wrappers, leaving
	/// the bare inner type name (e.g. "refvar Self[4]" -> "Self").
	/// </summary>
	public static string StripWrappers(string rawType)
	{
		var unwrapped = rawType.Trim();
		while (true)
		{
			if (unwrapped.StartsWith("refvar ", StringComparison.Ordinal))
			{
				unwrapped = unwrapped[7..];
			}
			else if (unwrapped.StartsWith("ref ", StringComparison.Ordinal))
			{
				unwrapped = unwrapped[4..];
			}
			else if (unwrapped.EndsWith("[]", StringComparison.Ordinal))
			{
				unwrapped = unwrapped[..^2];
			}
			else if (unwrapped.EndsWith("*", StringComparison.Ordinal))
			{
				unwrapped = unwrapped[..^1];
			}
			else if (unwrapped.EndsWith("]", StringComparison.Ordinal))
			{
				var openBracket = unwrapped.LastIndexOf('[');
				if (openBracket <= 0)
					return unwrapped;

				unwrapped = unwrapped[..openBracket];
			}
			else
			{
				return unwrapped;
			}
		}
	}

	/// <summary>
	/// Preserves wrapper prefixes and suffixes while canonicalizing the inner type name.
	/// </summary>
	private static string CanonicalizeProtocolType(
		string rawType,
		IReadOnlyList<string> genericParameters,
		BindingContext context,
		string? selfReplacement,
		IReadOnlyList<string>? concreteTypeArguments)
	{
		var prefix = "";
		var suffix = "";

		var remaining = rawType.Trim();
		while (true)
		{
			if (remaining.StartsWith("refvar ", StringComparison.Ordinal))
			{
				prefix += "refvar ";
				remaining = remaining[7..];
			}
			else if (remaining.StartsWith("ref ", StringComparison.Ordinal))
			{
				prefix += "ref ";
				remaining = remaining[4..];
			}
			else if (remaining.EndsWith("[]", StringComparison.Ordinal))
			{
				suffix = "[]" + suffix;
				remaining = remaining[..^2];
			}
			else if (remaining.EndsWith("*", StringComparison.Ordinal))
			{
				suffix = "*" + suffix;
				remaining = remaining[..^1];
			}
			else if (remaining.EndsWith("]", StringComparison.Ordinal))
			{
				var openBracket = remaining.LastIndexOf('[');
				if (openBracket <= 0)
					break;

				suffix = remaining[openBracket..] + suffix;
				remaining = remaining[..openBracket];
			}
			else
			{
				break;
			}
		}

		return prefix + CanonicalizeProtocolInner(remaining, genericParameters, context, selfReplacement, concreteTypeArguments) + suffix;
	}

	/// <summary>
	/// Canonicalizes a bare inner type name using generic placeholders, resolved symbols,
	/// and a fallback reconstruction for unresolved generic applications.
	/// </summary>
	private static string CanonicalizeProtocolInner(
		string typeName,
		IReadOnlyList<string> genericParameters,
		BindingContext context,
		string? selfReplacement,
		IReadOnlyList<string>? concreteTypeArguments)
	{
		// `Self` is a compile-time anchor resolving to the enclosing concrete type:
		// kept verbatim in stored tokens, substituted literally at conformance time.
		if (typeName == "Self")
			return selfReplacement ?? "Self";

		// Generic type parameters normalize to positional width-lock placeholders,
		// so `protocol IContainer<T> { void Store(T); }` matches a same-topology
		// `struct Bag<T>` regardless of how each side names its type parameter.
		// A concrete instantiation (e.g. IContainer<int>) substitutes the argument
		// in that position, keeping the pre-match O(1).
		var genericIndex = IndexOfGeneric(genericParameters, typeName);
		if (genericIndex >= 0)
		{
			if (concreteTypeArguments is not null && genericIndex < concreteTypeArguments.Count)
				return concreteTypeArguments[genericIndex];

			return $"$T{genericIndex}";
		}

		var resolved = context.ResolveType(typeName);
		if (resolved is not null)
			return resolved.Name;

		// Unresolvable at Pass 0 (e.g. a generic instantiation whose argument is
		// itself a generic parameter or Self): reconstruct canonically from parts.
		if (typeName.Contains('<'))
		{
			var openBracket = typeName.IndexOf('<');
			var closeBracket = typeName.LastIndexOf('>');
			if (closeBracket > openBracket)
			{
				var baseName = typeName[..openBracket];
				var baseIndex = IndexOfGeneric(genericParameters, baseName);
				var baseToken = baseIndex >= 0 ? $"$T{baseIndex}" : NormalizeRawTypeName(baseName);

				if (!BindingContext.TrySplitTypeArguments(typeName[(openBracket + 1)..closeBracket], out var splitArguments))
					return NormalizeRawTypeName(typeName);

				var arguments = splitArguments
					.Select(argument => CanonicalizeProtocolInner(
						argument,
						genericParameters,
						context,
						selfReplacement,
						concreteTypeArguments));

				return $"{baseToken}<{string.Join(",", arguments)}>";
			}
		}

		return NormalizeRawTypeName(typeName);
	}

	/// <summary>
	/// Removes all spaces from an unresolved raw type name to form a stable fallback token.
	/// </summary>
	private static string NormalizeRawTypeName(string rawType)
	{
		return rawType.Replace(" ", "");
	}

	/// <summary>
	/// Returns the position of a generic parameter name, or -1 when it is not declared.
	/// </summary>
	private static int IndexOfGeneric(IReadOnlyList<string> genericParameters, string name)
	{
		for (var index = 0; index < genericParameters.Count; index++)
		{
			if (genericParameters[index] == name)
				return index;
		}

		return -1;
	}
}
