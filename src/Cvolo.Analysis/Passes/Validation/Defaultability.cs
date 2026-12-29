using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Identifies whether formation occurs in general storage or in an embedded struct field.
/// </summary>
public enum FormationContextKind
{
	/// <summary>
	/// Formation occurs in ordinary storage outside an embedded struct field.
	/// </summary>
	General,

	/// <summary>
	/// Formation occurs inside an embedded struct field slot.
	/// </summary>
	Embedded
}

/// <summary>
/// Formation context for a value stored in an embedded struct field.
/// </summary>
public sealed class EmbeddedFormationContext(string path) : IFormationContext
{
	/// <summary>
	/// Gets the embedded formation kind.
	/// </summary>
	public FormationContextKind Kind => FormationContextKind.Embedded;

	/// <summary>
	/// Gets the embedded field path that provides the formation context.
	/// </summary>
	public string Path { get; } = path;
}

/// <summary>
/// General formation context shared by ordinary storage positions.
/// </summary>
public sealed class GeneralFormationContext : IFormationContext
{
	/// <summary>
	/// Shared instance of the general formation context.
	/// </summary>
	public static readonly GeneralFormationContext Instance = new();

	/// <summary>
	/// Gets the general formation kind.
	/// </summary>
	public FormationContextKind Kind => FormationContextKind.General;
}

/// <summary>
/// Describes the storage context in which a type-level default may be formed.
/// </summary>
public interface IFormationContext
{
	/// <summary>
	/// Gets the formation kind represented by this context.
	/// </summary>
	FormationContextKind Kind { get; }
}

/// <summary>
/// Represents the verification state of type-level defaultability.
/// </summary>
public enum DefaultabilityState
{
	/// <summary>
	/// Defaultability has not been determined yet.
	/// </summary>
	Unknown,

	/// <summary>
	/// The type has a valid default value in the current context.
	/// </summary>
	Eligible,

	/// <summary>
	/// The type has no valid default value in the current context.
	/// </summary>
	Ineligible,

	/// <summary>
	/// The type requires an external proof that has not been verified.
	/// </summary>
	Unverified
}

/// <summary>
/// Describes the resolved defaultability verdict for a type in a formation context.
/// </summary>
public sealed class DefaultPlan
{
	/// <summary>
	/// Gets the type whose defaultability was evaluated.
	/// </summary>
	public required TypeSymbol Type { get; init; }

	/// <summary>
	/// Gets the formation context used for the evaluation.
	/// </summary>
	public required IFormationContext Context { get; init; }

	/// <summary>
	/// Gets whether the type can be default-initialized.
	/// </summary>
	public required bool IsEligible { get; init; }

	/// <summary>
	/// Gets the reason the type is ineligible or unverified, when one exists.
	/// </summary>
	public string? Reason { get; init; }

	/// <summary>
	/// Gets the detailed defaultability state.
	/// </summary>
	public DefaultabilityState State { get; init; } = DefaultabilityState.Unknown;
}

/// <summary>
/// A packaging-neutral view of a producer-emitted type-level defaultability proof,
/// registered against an imported type's mangled name. The state is one of <c>Eligible</c>,
/// <c>Ineligible</c> or <c>Unverified</c>; the fingerprint binds the proof to the serialized
/// type shape so a stale/mismatched certificate is not honored.
/// </summary>
public sealed record ImportedDefaultCertificate(string State, string? Reason, string? Fingerprint)
{
	/// <summary>
	/// Producer certificate state indicating an eligible default value.
	/// </summary>
	public const string Eligible = "Eligible";

	/// <summary>
	/// Producer certificate state indicating an ineligible default value.
	/// </summary>
	public const string Ineligible = "Ineligible";

	/// <summary>
	/// Producer certificate state indicating an unverified default value.
	/// </summary>
	public const string Unverified = "Unverified";
}

/// <summary>
/// Canonical type-shape fingerprints shared by the package producer (Sector 1 metadata)
/// and the consumer (rehydrated declarations). Both sides derive the same digest from the same
/// field/attribute shape, so a certificate that no longer matches its metadata is detected.
/// </summary>
public static class DefaultabilityFingerprint
{
	/// <summary>
	/// Computes the canonical fingerprint for a struct declaration shape.
	/// </summary>
	/// <param name="name">
	/// The declared struct name.
	/// </param>
	/// <param name="embeddedType">
	/// The optional embedded type name carried by the struct declaration.
	/// </param>
	/// <param name="fields">
	/// The ordered fields with their type, name, and visibility text.
	/// </param>
	/// <param name="attributes">
	/// The zero-argument attribute names applied to the struct.
	/// </param>
	/// <returns>
	/// The uppercase SHA-256 fingerprint of the serialized shape.
	/// </returns>
	public static string Struct(
		string name,
		string? embeddedType,
		IEnumerable<(string Type, string Name, string Visibility)> fields,
		IEnumerable<string> attributes)
	{
		return Compute("struct", name, embeddedType ?? string.Empty, fields, attributes);
	}

	/// <summary>
	/// Computes the canonical fingerprint for a union declaration shape.
	/// </summary>
	/// <param name="name">
	/// The declared union name.
	/// </param>
	/// <param name="isUnsafe">
	/// Whether the union is declared unsafe.
	/// </param>
	/// <param name="fields">
	/// The ordered variants with their type, name, and visibility text.
	/// </param>
	/// <param name="attributes">
	/// The zero-argument attribute names applied to the union.
	/// </param>
	/// <returns>
	/// The uppercase SHA-256 fingerprint of the serialized shape.
	/// </returns>
	public static string Union(
		string name,
		bool isUnsafe,
		IEnumerable<(string Type, string Name, string Visibility)> fields,
		IEnumerable<string> attributes)
	{
		return Compute(isUnsafe ? "union:unsafe" : "union:safe", name, string.Empty, fields, attributes);
	}

	/// <summary>
	/// Serializes the shared declaration shape and hashes it for certificate comparison.
	/// </summary>
	/// <param name="kind">
	/// The declaration kind prefix included in the shape.
	/// </param>
	/// <param name="name">
	/// The declared type name.
	/// </param>
	/// <param name="embeddedType">
	/// The embedded type name, or an empty string when none applies.
	/// </param>
	/// <param name="fields">
	/// The ordered fields with their type, name, and visibility text.
	/// </param>
	/// <param name="attributes">
	/// The zero-argument attribute names applied to the declaration.
	/// </param>
	/// <returns>
	/// The uppercase SHA-256 fingerprint of the serialized shape.
	/// </returns>
	private static string Compute(
		string kind,
		string name,
		string embeddedType,
		IEnumerable<(string Type, string Name, string Visibility)> fields,
		IEnumerable<string> attributes)
	{
		var builder = new System.Text.StringBuilder();
		builder.Append(kind).Append('|').Append(name).Append('|').Append(embeddedType).Append('|');

		foreach (var field in fields)
		{
			builder.Append(field.Type).Append(':').Append(field.Name).Append(':').Append(field.Visibility).Append(';');
		}

		builder.Append('|');

		foreach (var attribute in attributes)
		{
			builder.Append(attribute).Append(',');
		}

		var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(builder.ToString()));

		return Convert.ToHexString(bytes);
	}
}

/// <summary>
/// Resolves producer-emitted defaultability certificates for imported types from a binding
/// context. Shared by the local-expression and global-initializer validation paths so an imported
/// aggregate is judged identically wherever it appears.
/// </summary>
public static class ImportedDefaultCertificateResolver
{
	/// <summary>
	/// Returns whether the type is declared in an external package metadata unit.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the declaring unit is part of the external package surface;
	/// otherwise <see langword="false"/>.
	/// </returns>
	public static bool IsImported(BindingContext context, TypeSymbol type)
	{
		var unit = GetDeclaringUnit(context, type);

		return unit is not null && context.ExternalPackageUnits.Contains(unit);
	}

	/// <summary>
	/// Consults the registered certificate for an imported type. Returns false when no certificate is
	/// registered (caller must fail closed). When true, <paramref name="eligible"/> is the honored
	/// verdict, <paramref name="reason"/> is the producer cause, and <paramref name="fingerprintMatches"/>
	/// is false when the proof no longer matches the serialized shape (treat as Unverified).
	/// </summary>
	public static bool TryResolve(
		BindingContext context,
		TypeSymbol type,
		out bool eligible,
		out string? reason,
		out bool fingerprintMatches)
	{
		eligible = false;
		reason = null;
		fingerprintMatches = false;

		if (!IsImported(context, type))
			return false;

		if (!context.ImportedDefaultCertificates.TryGetValue(type.Name, out var certificate))
			return false;

		var actualFingerprint = TryComputeFingerprint(context, type);
		fingerprintMatches = IsFingerprintMatch(certificate.Fingerprint, actualFingerprint);
		eligible = certificate.State == ImportedDefaultCertificate.Eligible;
		reason = certificate.Reason;

		return true;
	}

	/// <summary>
	/// Recomputes the canonical type-shape fingerprint from the rehydrated declaration.
	/// </summary>
	/// <returns>
	/// The canonical fingerprint, or <see langword="null"/> when no matching declaration is found.
	/// </returns>
	public static string? TryComputeFingerprint(BindingContext context, TypeSymbol type)
	{
		var unit = GetDeclaringUnit(context, type);
		if (unit is null)
			return null;

		var simpleName = type.Name.Contains('.') ? type.Name[(type.Name.LastIndexOf('.') + 1)..] : type.Name;
		var namespaceDeclaration = unit.NamespaceDeclaration;
		var members = namespaceDeclaration is null ? unit.Members : namespaceDeclaration.Members;

		foreach (var structDeclaration in members.OfType<StructDeclarationSyntax>())
		{
			if (structDeclaration.Name == simpleName)
			{
				var fields = structDeclaration.Fields.Select(field => (field.Type, field.Name, field.Visibility.ToString()));

				return DefaultabilityFingerprint.Struct(
					structDeclaration.Name,
					structDeclaration.EmbeddedType,
					fields,
					ZeroArgumentAttributeNames(structDeclaration.Attributes));
			}
		}

		foreach (var unionDeclaration in members.OfType<UnionDeclarationSyntax>())
		{
			if (unionDeclaration.Name == simpleName)
			{
				var fields = unionDeclaration.Fields.Select(field => (field.Type, field.Name, field.Visibility.ToString()));

				return DefaultabilityFingerprint.Union(
					unionDeclaration.Name,
					unionDeclaration.IsUnsafe,
					fields,
					ZeroArgumentAttributeNames(unionDeclaration.Attributes));
			}
		}

		return null;
	}

	/// <summary>
	/// Checks a producer certificate fingerprint against the current shape fingerprint while
	/// treating a missing fingerprint on either side as an unverified match.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the certificate still matches or either fingerprint is absent;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsFingerprintMatch(string? expected, string? actual)
	{
		if (expected is null)
			return true;

		if (actual is null)
			return true;

		return string.Equals(expected, actual, StringComparison.Ordinal);
	}

	/// <summary>
	/// Finds the compilation unit that declares the type, trying the concrete name first and then
	/// the open generic template name.
	/// </summary>
	/// <returns>
	/// The declaring unit, or <see langword="null"/> when the type is not registered.
	/// </returns>
	private static CompilationUnitSyntax? GetDeclaringUnit(BindingContext context, TypeSymbol type)
	{
		foreach (var name in ExpandTemplateNames(type))
		{
			if (context.SymbolUnits.TryGetValue(name, out var unit))
				return unit;
		}

		return null;
	}

	/// <summary>
	/// Enumerates the concrete type name and, for generic instantiations, the unspecialized
	/// template name used by declaration-unit lookup.
	/// </summary>
	/// <remarks>
	/// The sequence is lazy and produces one or two names from the semantic type name.
	/// </remarks>
	private static IEnumerable<string> ExpandTemplateNames(TypeSymbol type)
	{
		yield return type.Name;
		var openBracket = type.Name.IndexOf('<');
		if (openBracket > 0)
		{
			yield return type.Name[..openBracket];
		}
	}

	/// <summary>
	/// Projects the names of attributes that take no arguments, preserving their declaration order.
	/// </summary>
	private static IEnumerable<string> ZeroArgumentAttributeNames(IEnumerable<AttributeSyntax> attributes)
	{
		return attributes
			.Where(attribute => attribute.Arguments.Count == 0)
			.Select(attribute => attribute.Name);
	}
}
