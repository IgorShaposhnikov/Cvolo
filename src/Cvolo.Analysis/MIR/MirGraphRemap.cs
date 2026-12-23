using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Produces a fresh graph revision for every mutation while remapping all
/// body-scoped block/value/place identities and nested records. A proof or
/// operand stamp from the previous revision can never identify the new graph.
/// </summary>
internal static class MirGraphRemap
{
	private static MirGraphRevision MapRevision(MirGraphRevision old, MirGraphRevision root, Dictionary<object, object> map)
	{
		if (map.TryGetValue(old, out var existing))
			return (MirGraphRevision)existing;
		var fresh = new MirGraphRevision();
		map[old] = fresh;
		return fresh;
	}

	internal static MirBody RemapRevision(MirBody body)
	{
		var revision = new MirGraphRevision();
		var map = new Dictionary<object, object>(ReferenceEqualityComparer.Instance) { [body.Revision] = revision };
		var remapped = RuntimeHelpers.GetUninitializedObject(typeof(MirBody));
		map[body] = remapped;
		foreach (var field in AllFields(typeof(MirBody)))
		{
			if (field.Name.Contains("CleanupFacts", StringComparison.Ordinal))
			{
				field.SetValue(remapped, null);
				continue;
			}

			var value = field.GetValue(body);
			field.SetValue(remapped, value is MirBody nested ? nested : Rewrite(value, revision, map));
		}

		return (MirBody)remapped;
	}

	private static object? Rewrite(object? value, MirGraphRevision revision, Dictionary<object, object> map)
	{
		if (value is null || value is MirBody)
			return value;
		if (value is MirGraphRevision existingRevision)
			return MapRevision(existingRevision, revision, map);

		switch (value)
		{
			case MirBlockId block:
				return new MirBlockId(MapRevision(block.Revision, revision, map), block.Ordinal);
			case MirValueId val:
				return new MirValueId(new MirBlockId(MapRevision(val.Block.Revision, revision, map), val.Block.Ordinal), val.Ordinal);
			case MirPlaceId place:
				return new MirPlaceId(new MirBlockId(MapRevision(place.Block.Revision, revision, map), place.Block.Ordinal), place.Ordinal);
			case MirFormatSinkId sink:
				return new MirFormatSinkId(new MirBlockId(MapRevision(sink.Block.Revision, revision, map), sink.Block.Ordinal), sink.Ordinal);
			case MirExitSite exit:
				return new MirExitSite(new MirBlockId(MapRevision(exit.Source.Revision, revision, map), exit.Source.Ordinal),
					exit.Target is { } target ? new MirBlockId(MapRevision(target.Revision, revision, map), target.Ordinal) : null);
		}

		var type = value.GetType();
		if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(Type) || type == typeof(decimal)
			|| type == typeof(MirGraphRevision) || type.IsPointer)
			return value;

		if (type.IsArray)
		{
			var array = (Array)value;
			var elementType = type.GetElementType()!;
			var result = Array.CreateInstance(elementType, array.Length);
			for (var index = 0; index < array.Length; index++)
			{
				result.SetValue(Rewrite(array.GetValue(index), revision, map), index);
			}

			return result;
		}

		if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
		{
			var elementType = type.GetGenericArguments()[0];
			var source = ((IEnumerable)value).Cast<object?>().ToArray();
			var array = Array.CreateInstance(elementType, source.Length);
			for (var index = 0; index < source.Length; index++)
			{
				array.SetValue(Rewrite(source[index], revision, map), index);
			}

			var create = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
				.First(method => method.Name == "CreateRange" && method.IsGenericMethodDefinition
					&& method.GetParameters().Length == 1
					&& method.GetParameters()[0].ParameterType.IsGenericType
					&& method.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
				.MakeGenericMethod(elementType);
			return create.Invoke(null, [array]);
		}

		if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableDictionary<,>))
		{
			var arguments = type.GetGenericArguments();
			var keyType = arguments[0];
			var valueType = arguments[1];
			var kvpType = typeof(KeyValuePair<,>).MakeGenericType(keyType, valueType);
			var entries = ((IEnumerable)value).Cast<object?>().ToArray();
			var array = Array.CreateInstance(kvpType, entries.Length);
			for (var index = 0; index < entries.Length; index++)
			{
				var entry = entries[index]!;
				var entryType = entry.GetType();
				var key = entryType.GetProperty("Key")!.GetValue(entry);
				var item = entryType.GetProperty("Value")!.GetValue(entry);
				array.SetValue(Activator.CreateInstance(kvpType, Rewrite(key, revision, map), Rewrite(item, revision, map)), index);
			}

			var create = typeof(ImmutableDictionary).GetMethods(BindingFlags.Public | BindingFlags.Static)
				.First(method => method.Name == "CreateRange" && method.IsGenericMethodDefinition
					&& method.GetGenericArguments().Length == 2
					&& method.GetParameters().Length == 1
					&& method.GetParameters()[0].ParameterType.IsGenericType
					&& method.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
				.MakeGenericMethod(keyType, valueType);
			return create.Invoke(null, [array]);
		}

		if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
		{
			var inner = Rewrite(value, revision, map) ?? throw new InvalidOperationException("Nullable rewrite lost its value.");
			var innerType = Nullable.GetUnderlyingType(type)!;
			return Activator.CreateInstance(type, Convert.ChangeType(inner, innerType));
		}

		if (type.Namespace != typeof(MirBody).Namespace)
			return value;

		if (type.IsValueType)
		{
			var copy = RuntimeHelpers.GetUninitializedObject(type);
			foreach (var field in AllFields(type))
			{
				field.SetValue(copy, Rewrite(field.GetValue(value), revision, map));
			}

			return copy;
		}

		if (map.TryGetValue(value, out var existing))
			return existing;

		var clone = RuntimeHelpers.GetUninitializedObject(type);
		map[value] = clone;
		foreach (var field in AllFields(type))
		{
			field.SetValue(clone, Rewrite(field.GetValue(value), revision, map));
		}

		return clone;
	}

	private static IEnumerable<FieldInfo> AllFields(Type type)
	{
		for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
		{
			foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
				yield return field;
		}
	}
}

