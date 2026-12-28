using System.Collections.Immutable;
using System.Text;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Immutable lexical, import, visibility, extension, substitution, target and policy
/// inputs that govern one resolution request. Query keys capture the relevant fields
/// instead of reading mutable binder ambient state during memoized evaluation.
/// </summary>
public sealed record ResolutionEnvironment(
	CompilationUnitSyntax? DeclaringUnit,
	string? Namespace,
	SyntaxNode? LexicalOwner,
	ImmutableArray<string> Imports,
	ImmutableArray<string> VisibilitySet,
	ImmutableArray<string> ExtensionSet,
	GenericSubstitutionIdentity Substitution,
	TargetContext Target,
	CompilationSessionPolicy Policy)
{
	/// <summary>
	/// Stable source path of the declaring unit, when present.
	/// </summary>
	public string DeclaringFilePath
	{
		get => DeclaringUnit?.Context.FilePath ?? string.Empty;
	}

	/// <summary>
	/// Deterministic identity of the complete environment value. Length prefixes preserve
	/// boundaries so different import, visibility or extension sets cannot alias.
	/// </summary>
	public string Key
	{
		get
		{
			var builder = new StringBuilder();
			Append(builder, DeclaringFilePath);
			Append(builder, Namespace);
			Append(builder, LexicalOwner?.Kind.ToString());
			Append(builder, LexicalOwner?.Span.Start.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Append(builder, LexicalOwner?.Span.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
			AppendSequence(builder, Imports);
			AppendSequence(builder, VisibilitySet);
			AppendSequence(builder, ExtensionSet);
			Append(builder, Substitution.Key);
			Append(builder, Target.Triple);
			Append(builder, Target.PointerBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Append(builder, Target.DataLayout);
			Append(builder, Policy.StrictOption ? "strict" : "relaxed");
			Append(builder, Policy.LegacyVisibility ? "legacy" : "scoped");
			AppendSequence(builder, Policy.BaseSourcePaths);
			AppendSequence(builder, Policy.SystemSourcePaths);

			return builder.ToString();
		}
	}

	/// <summary>
	/// Appends a length-prefixed sequence of strings so element boundaries remain unambiguous.
	/// </summary>
	/// <param name="builder">
	/// The identity builder receiving the encoded sequence.
	/// </param>
	/// <param name="values">
	/// The ordered values to encode.
	/// </param>
	private static void AppendSequence(StringBuilder builder, ImmutableArray<string> values)
	{
		builder.Append(values.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':');

		foreach (var value in values)
		{
			Append(builder, value);
		}
	}

	/// <summary>
	/// Appends one length-prefixed string or a null sentinel to preserve identity boundaries.
	/// </summary>
	/// <param name="builder">
	/// The identity builder receiving the encoded value.
	/// </param>
	/// <param name="value">
	/// The string to encode, or <see langword="null"/> for the null sentinel.
	/// </param>
	private static void Append(StringBuilder builder, string? value)
	{
		if (value is null)
		{
			builder.Append("-1:");

			return;
		}

		builder.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value);
	}
}

/// <summary>
/// One parameter-identity binding used as explicit resolution evidence. The parameter
/// identity is the declaration-scoped slot, not a presentation spelling.
/// </summary>
public sealed record GenericParameterBinding(string ParameterIdentity, string ArgumentIdentity, string Label);

/// <summary>
/// Immutable structured substitution snapshot captured by a resolution environment.
/// Parameter-identity bindings and bound owner replacements are both part of the key.
/// </summary>
public sealed record GenericSubstitutionIdentity(
	ImmutableArray<GenericParameterBinding> Parameters,
	ImmutableArray<GenericParameterBinding> BoundTypes)
{
	/// <summary>
	/// An environment with no active structured substitution.
	/// </summary>
	public static GenericSubstitutionIdentity Empty { get; } = new([], []);

	/// <summary>
	/// Deterministic ordered serialization of all structured bindings.
	/// </summary>
	public string Key
	{
		get
		{
			var builder = new StringBuilder();
			Append(builder, Parameters);
			builder.Append('|');
			Append(builder, BoundTypes);

			return builder.ToString();
		}
	}

	/// <summary>
	/// Appends every binding in order with length-prefixed field boundaries.
	/// </summary>
	/// <param name="builder">
	/// The identity builder receiving the encoded bindings.
	/// </param>
	/// <param name="values">
	/// The ordered bindings to encode.
	/// </param>
	private static void Append(StringBuilder builder, ImmutableArray<GenericParameterBinding> values)
	{
		builder.Append(values.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':');

		foreach (var binding in values)
		{
			AppendField(builder, binding.ParameterIdentity);
			AppendField(builder, binding.ArgumentIdentity);
			AppendField(builder, binding.Label);
		}
	}

	/// <summary>
	/// Appends one length-prefixed field value so concatenated fields cannot alias.
	/// </summary>
	/// <param name="builder">
	/// The identity builder receiving the encoded field.
	/// </param>
	/// <param name="value">
	/// The field value to encode.
	/// </param>
	private static void AppendField(StringBuilder builder, string value)
	{
		builder.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value);
	}
}
