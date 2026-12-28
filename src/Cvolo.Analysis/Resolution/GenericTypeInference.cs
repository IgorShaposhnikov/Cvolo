using System.Globalization;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Unifies written generic parameter type shapes against concrete canonical type symbols.
/// The walker recognises reference, raw-pointer, array, slice and constructed forms without
/// rewriting source text or binding a second substitution environment.
/// </summary>
internal static class GenericTypeInference
{
	/// <summary>
	/// Infers every generic parameter mentioned by a written parameter type. Non-inferential
	/// concrete type shapes leave the binding array unchanged and still report compatibility.
	/// </summary>
	internal static bool TryInfer(
		string parameterType,
		TypeSymbol argument,
		IReadOnlyList<string> genericParameters,
		IList<TypeSymbol?> inferred,
		IReadOnlyCollection<int>? explicitSlots = null)
	{
		if (inferred.Count != genericParameters.Count)
			throw new ArgumentException("Inference slots must match the declaration's generic parameters.", nameof(inferred));

		return TryInferCore(parameterType.Trim(), argument, genericParameters, inferred, explicitSlots);
	}

	/// <summary>
	/// Reports whether a parameter type spelling mentions any generic parameter of the declaration.
	/// </summary>
	internal static bool ReferencesParameter(string parameterType, IEnumerable<string> genericParameters)
	{
		var text = parameterType;

		foreach (var parameter in genericParameters)
		{
			var index = text.IndexOf(parameter, StringComparison.Ordinal);

			while (index >= 0)
			{
				var before = index == 0 || !IsIdentifierCharacter(text[index - 1]);
				var afterIndex = index + parameter.Length;
				var after = afterIndex >= text.Length || !IsIdentifierCharacter(text[afterIndex]);
				if (before && after)
					return true;

				index = text.IndexOf(parameter, index + parameter.Length, StringComparison.Ordinal);
			}
		}

		return false;
	}

	/// <summary>
	/// Walks one written type shape, unwrapping wrappers and recursively matching constructed arguments.
	/// </summary>
	/// <param name="parameterType">
	/// The trimmed written parameter type shape being matched.
	/// </param>
	/// <param name="argument">
	/// The concrete semantic argument type to unify against the shape.
	/// </param>
	/// <param name="genericParameters">
	/// The declaration's generic parameter names in ordinal order.
	/// </param>
	/// <param name="inferred">
	/// The mutable inference slots receiving matched concrete types.
	/// </param>
	/// <param name="explicitSlots">
	/// Parameter ordinals already fixed by explicit generic arguments, if any.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the shapes unify; otherwise <see langword="false"/>.
	/// </returns>
	private static bool TryInferCore(string parameterType, TypeSymbol argument, IReadOnlyList<string> genericParameters, IList<TypeSymbol?> inferred, IReadOnlyCollection<int>? explicitSlots)
	{
		if (parameterType.StartsWith("refvar ", StringComparison.Ordinal))
			return TryInferReference(parameterType[7..].Trim(), argument, genericParameters, inferred, explicitSlots);

		if (parameterType.StartsWith("ref ", StringComparison.Ordinal))
			return TryInferReference(parameterType[4..].Trim(), argument, genericParameters, inferred, explicitSlots);

		if (parameterType.EndsWith('*'))
		{
			if (argument is not RawPointerTypeSymbol pointer)
				return false;

			return TryInferCore(parameterType[..^1].Trim(), pointer.ElementType, genericParameters, inferred, explicitSlots);
		}

		if (parameterType.EndsWith("[]", StringComparison.Ordinal))
		{
			if (argument is not SliceTypeSymbol slice)
				return false;

			return TryInferCore(parameterType[..^2].Trim(), slice.ElementType, genericParameters, inferred, explicitSlots);
		}

		if (TryGetArrayExtent(parameterType, out var extentText, out var elementText))
		{
			if (argument is not ArrayTypeSymbol array)
				return false;

			if (!long.TryParse(extentText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var extent))
				return false;

			if (array.Size != extent)
				return false;

			return TryInferCore(elementText, array.ElementType, genericParameters, inferred, explicitSlots);
		}

		if (TrySplitConstructedType(parameterType, out var head, out var writtenArguments))
		{
			var actualArguments = GetConstructedArguments(argument);
			if (actualArguments.Count != writtenArguments.Count)
				return false;

			for (var index = 0; index < writtenArguments.Count; index++)
			{
				if (!TryInferCore(writtenArguments[index], actualArguments[index], genericParameters, inferred, explicitSlots))
					return false;
			}

			return true;
		}

		var parameterIndex = -1;

		for (var index = 0; index < genericParameters.Count; index++)
		{
			if (string.Equals(genericParameters[index], parameterType, StringComparison.Ordinal))
			{
				parameterIndex = index;

				break;
			}
		}

		if (parameterIndex < 0)
			return true;

		if (explicitSlots is not null && explicitSlots.Contains(parameterIndex))
			return true;

		if (inferred[parameterIndex] is { } existing && !existing.Equals(argument))
			return false;

		inferred[parameterIndex] = argument;

		return true;
	}

	/// <summary>
	/// Unwraps a reference wrapper and unifies the referent type against a pointer argument.
	/// </summary>
	/// <param name="referentText">
	/// The written referent type shape after removing the reference prefix.
	/// </param>
	/// <param name="argument">
	/// The concrete semantic argument type to unify.
	/// </param>
	/// <param name="genericParameters">
	/// The declaration's generic parameter names in ordinal order.
	/// </param>
	/// <param name="inferred">
	/// The mutable inference slots receiving matched concrete types.
	/// </param>
	/// <param name="explicitSlots">
	/// Parameter ordinals already fixed by explicit generic arguments, if any.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the referent unifies; otherwise <see langword="false"/>.
	/// </returns>
	private static bool TryInferReference(string referentText, TypeSymbol argument, IReadOnlyList<string> genericParameters, IList<TypeSymbol?> inferred, IReadOnlyCollection<int>? explicitSlots)
	{
		if (argument is not PointerTypeSymbol pointer)
			return false;

		return TryInferCore(referentText, pointer.ReferencedType, genericParameters, inferred, explicitSlots);
	}

	/// <summary>
	/// Parses a fixed-extent array shape such as <c>T[4]</c> into its extent and element spelling.
	/// </summary>
	/// <param name="text">
	/// The written type spelling to parse.
	/// </param>
	/// <param name="extent">
	/// Receives the decimal extent text when the shape is a fixed-extent array.
	/// </param>
	/// <param name="element">
	/// Receives the trimmed element type spelling when the shape is a fixed-extent array.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the spelling is a fixed-extent array; otherwise <see langword="false"/>.
	/// </returns>
	private static bool TryGetArrayExtent(string text, out string extent, out string element)
	{
		extent = string.Empty;
		element = string.Empty;

		if (!text.EndsWith(']'))
			return false;

		var open = text.LastIndexOf('[');
		if (open < 0 || open >= text.Length - 2)
			return false;

		var extentText = text[(open + 1)..^1];
		if (extentText.Length == 0 || !extentText.All(char.IsDigit))
			return false;

		extent = extentText;
		element = text[..open].Trim();

		return element.Length > 0;
	}

	/// <summary>
	/// Splits a constructed type spelling into its head name and ordered argument spellings.
	/// </summary>
	/// <param name="text">
	/// The written type spelling to split.
	/// </param>
	/// <param name="head">
	/// Receives the trimmed head name without arguments.
	/// </param>
	/// <param name="arguments">
	/// Receives the ordered generic argument spellings when the shape is constructed.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the spelling is a well-formed constructed type; otherwise <see langword="false"/>.
	/// </returns>
	private static bool TrySplitConstructedType(string text, out string head, out IReadOnlyList<string> arguments)
	{
		head = string.Empty;
		arguments = [];

		if (!text.EndsWith('>'))
			return false;

		var depth = 0;
		var open = -1;

		for (var index = 0; index < text.Length; index++)
		{
			var character = text[index];
			if (character == '<')
			{
				if (depth == 0)
				{
					open = index;
				}

				depth++;
			}
			else if (character == '>')
			{
				depth--;

				if (depth < 0)
					return false;

				if (depth == 0 && index != text.Length - 1)
					return false;
			}
		}

		if (open <= 0 || depth != 0)
			return false;

		var inner = text[(open + 1)..^1];
		if (!BindingContext.TrySplitTypeArguments(inner, out var split))
			return false;

		if (split.Count == 0)
			return false;

		head = text[..open].Trim();
		arguments = split;

		return head.Length > 0;
	}

	/// <summary>
	/// Returns the candidate generic arguments exposed by a concrete constructed type symbol.
	/// </summary>
	/// <param name="symbol">
	/// The semantic type whose constructed arguments are requested.
	/// </param>
	/// <returns>
	/// The ordered generic arguments, or an empty list when the type exposes none.
	/// </returns>
	private static IReadOnlyList<TypeSymbol> GetConstructedArguments(TypeSymbol symbol)
	{
		return symbol switch
		{
			StructTypeSymbol structure => structure.GenericTypeArguments.Count > 0 ? structure.GenericTypeArguments : structure.OpenApplication?.Arguments ?? [],
			UnionTypeSymbol union => union.GenericTypeArguments.Count > 0 ? union.GenericTypeArguments : union.OpenApplication?.Arguments ?? [],
			DelegateTypeSymbol delegateType => delegateType.GenericTypeArguments,
			InterfaceTypeSymbol interfaceType => interfaceType.TypeArguments,
			ProtocolTypeSymbol protocol => protocol.BoundTypeArguments ?? protocol.OpenApplication?.Arguments ?? [],
			_ => []
		};
	}

	/// <summary>
	/// Reports whether a character can continue an identifier token in a written type spelling.
	/// </summary>
	/// <param name="character">
	/// The character to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is an identifier character; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsIdentifierCharacter(char character)
	{
		return char.IsLetterOrDigit(character) || character == '_';
	}
}
