namespace Cvolo.Analysis;

/// <summary>
/// Existing specialization name format, shared by source lookup, emission and tooling.
/// </summary>
/// <remarks>
/// This spelling is not a semantic identity. Free-function specialization caching uses the
/// selected declaration's canonical identity and ordered TypeIdentity arguments in BindingContext.
/// The name format is retained for current linkage and compatibility consumers.
/// </remarks>
public readonly record struct MonomorphizationIdentity(string Definition, string TypeArguments)
{
	/// <summary>
	/// Builds an identity from a fully qualified, already-mangled definition name and the ordered
	/// names of the concrete type arguments filling its parameters.
	/// </summary>
	public static MonomorphizationIdentity For(string definition, IEnumerable<string> typeArgumentNames)
	{
		ArgumentNullException.ThrowIfNull(definition);
		ArgumentNullException.ThrowIfNull(typeArgumentNames);

		return new MonomorphizationIdentity(definition, string.Join(",", typeArgumentNames));
	}

	/// <summary>
	/// The existing name of this specialization. Whitespace is not significant; callers still run the
	/// result through the binder's generic-name normalizer when they write it into a symbol table.
	/// </summary>
	public string CanonicalKey => $"{Definition}<{TypeArguments}>";
}
