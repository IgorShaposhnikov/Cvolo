using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Canonical structural fingerprints for archive-backed package API units.
/// Syntax spans and file contexts are excluded because reconstructed API
/// units carry synthetic zero-width spans and package-owned paths.
/// </summary>
internal static class PackageApiUnitContract
{
	/// <summary>
	/// Captures the ordered public properties inspected for each syntax and
	/// contract record type.
	/// </summary>
	private static readonly ImmutableDictionary<Type, ImmutableArray<PropertyInfo>> _properties = CaptureProperties();

	/// <summary>
	/// Computes the canonical structural fingerprint of a package API unit.
	/// </summary>
	internal static string Fingerprint(CompilationUnitSyntax unit)
	{
		var builder = new StringBuilder();
		Write(builder, unit);

		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
	}

	/// <summary>
	/// Builds the property lookup that excludes abstract non-root syntax types
	/// and the non-structural span and context properties.
	/// </summary>
	private static ImmutableDictionary<Type, ImmutableArray<PropertyInfo>> CaptureProperties()
	{
		var builder = ImmutableDictionary.CreateBuilder<Type, ImmutableArray<PropertyInfo>>();
		var syntaxTypes = typeof(SyntaxNode).Assembly.GetTypes();
		var contractTypes = typeof(PackageApiUnitContract).Assembly.GetTypes();
		var candidateTypes = syntaxTypes.Concat(contractTypes);

		foreach (var type in candidateTypes)
		{
			if (type.IsAbstract && type != typeof(SyntaxNode))
				continue;

			builder[type] = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
				.Where(IsStructuralProperty)
				.OrderBy(property => property.Name, StringComparer.Ordinal)
				.ToImmutableArray();
		}

		return builder.ToImmutable();
	}

	/// <summary>
	/// Checks whether a public instance property participates in canonical API
	/// fingerprints instead of positional span or source context metadata.
	/// </summary>
	private static bool IsStructuralProperty(PropertyInfo property)
	{
		if (property.GetIndexParameters().Length != 0)
			return false;

		return property.Name is not ("Span" or "Context");
	}

	/// <summary>
	/// Writes one canonical value representation, dispatching by runtime shape
	/// so syntax nodes and package records use stable property ordering.
	/// </summary>
	private static void Write(StringBuilder builder, object? value)
	{
		if (value is null)
		{
			builder.Append("null;");

			return;
		}

		if (value is string text)
		{
			builder
				.Append("string(")
				.Append(text.Length)
				.Append("):")
				.Append(text)
				.Append(';');

			return;
		}

		var type = value.GetType();
		if (type.IsPrimitive || type.IsEnum || value is decimal)
		{
			builder
				.Append(type.Name)
				.Append(':')
				.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture))
				.Append(';');

			return;
		}

		if (value is SyntaxNode)
		{
			builder.Append('{').Append(type.Name);
			WriteProperties(builder, value, type);
			builder.Append("}node;");

			return;
		}

		if (value is IEnumerable sequence)
		{
			builder.Append('[');

			foreach (var element in sequence)
			{
				Write(builder, element);
			}

			builder.Append("]list;");

			return;
		}

		builder.Append('{').Append(type.Name);
		WriteProperties(builder, value, type);
		builder.Append("}record;");
	}

	/// <summary>
	/// Writes every captured public property of a value after appending its
	/// type name, caching property metadata for types missing from the table.
	/// </summary>
	private static void WriteProperties(StringBuilder builder, object value, Type type)
	{
		var hasProperties = _properties.TryGetValue(type, out var properties);
		if (!hasProperties)
		{
			properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
				.Where(IsStructuralProperty)
				.OrderBy(property => property.Name, StringComparer.Ordinal)
				.ToImmutableArray();
		}

		foreach (var property in properties)
		{
			builder.Append(property.Name).Append('=');
			Write(builder, property.GetValue(value));
		}
	}
}
