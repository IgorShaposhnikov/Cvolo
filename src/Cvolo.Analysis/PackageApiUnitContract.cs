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
	private static readonly ImmutableDictionary<Type, ImmutableArray<PropertyInfo>> Properties = CaptureProperties();

	internal static string Fingerprint(CompilationUnitSyntax unit)
	{
		var builder = new StringBuilder();
		Write(builder, unit);
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
	}

	private static ImmutableDictionary<Type, ImmutableArray<PropertyInfo>> CaptureProperties()
	{
		var builder = ImmutableDictionary.CreateBuilder<Type, ImmutableArray<PropertyInfo>>();
		foreach (var type in typeof(SyntaxNode).Assembly.GetTypes().Concat(typeof(PackageApiUnitContract).Assembly.GetTypes()))
		{
			if (type.IsAbstract && type != typeof(SyntaxNode))
				continue;

			builder[type] = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
				.Where(property => property.GetIndexParameters().Length == 0 && property.Name is not ("Span" or "Context"))
				.OrderBy(property => property.Name, StringComparer.Ordinal)
				.ToImmutableArray();
		}

		return builder.ToImmutable();
	}

	private static void Write(StringBuilder builder, object? value)
	{
		if (value is null)
		{
			builder.Append("null;");
			return;
		}

		if (value is string text)
		{
			builder.Append("string(").Append(text.Length).Append("):").Append(text).Append(';');
			return;
		}

		var type = value.GetType();
		if (type.IsPrimitive || type.IsEnum || value is decimal)
		{
			builder.Append(type.Name).Append(':').Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)).Append(';');
			return;
		}

		if (value is SyntaxNode node)
		{
			builder.Append('{').Append(type.Name);
			WriteProperties(builder, value, type);
			builder.Append("}node;");
			return;
		}

		if (value is IEnumerable sequence)
		{
			builder.Append('[');
			foreach (var item in sequence)
				Write(builder, item);

			builder.Append("]list;");
			return;
		}

		builder.Append('{').Append(type.Name);
		WriteProperties(builder, value, type);
		builder.Append("}record;");
	}

	private static void WriteProperties(StringBuilder builder, object value, Type type)
	{
		if (!Properties.TryGetValue(type, out var properties))
		{
			properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
				.Where(property => property.GetIndexParameters().Length == 0 && property.Name is not ("Span" or "Context"))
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
