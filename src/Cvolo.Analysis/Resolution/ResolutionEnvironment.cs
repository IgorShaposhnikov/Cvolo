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
	string? Substitution,
	TargetContext Target,
	CompilationSessionPolicy Policy)
{
	/// <summary>Stable source path of the declaring unit, when present.</summary>
	public string DeclaringFilePath => DeclaringUnit?.Context.FilePath ?? string.Empty;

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
			Append(builder, Substitution);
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

	private static void AppendSequence(StringBuilder builder, ImmutableArray<string> values)
	{
		builder.Append(values.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':');
		foreach (var value in values)
		{
			Append(builder, value);
		}
	}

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
