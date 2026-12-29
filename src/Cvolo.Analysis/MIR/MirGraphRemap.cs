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
	/// <summary>
	/// Returns the mapped revision for a previously seen revision or records
	/// a fresh one in the reference map.
	/// </summary>
	private static MirGraphRevision MapRevision(MirGraphRevision old, MirGraphRevision root, Dictionary<object, object> map)
	{
		if (map.TryGetValue(old, out var existing))
			return (MirGraphRevision)existing;

		var fresh = new MirGraphRevision();
		map[old] = fresh;

		return fresh;
	}

	/// <summary>
	/// Produces a fresh graph revision by remapping every nested body-scoped
	/// identity while preserving the existing body structure.
	/// </summary>
	internal static MirBody RemapRevision(MirBody body)
	{
		MirGraphRemapAot.EnsureInstantiations();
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

	/// <summary>
	/// Rewrites one nested value into the new graph revision, cloning records
	/// and remapping their body-scoped identities.
	/// </summary>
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

			case MirValueId valueId:
				return new MirValueId(
					new MirBlockId(MapRevision(valueId.Block.Revision, revision, map), valueId.Block.Ordinal),
					valueId.Ordinal);

			case MirPlaceId place:
				return new MirPlaceId(
					new MirBlockId(MapRevision(place.Block.Revision, revision, map), place.Block.Ordinal),
					place.Ordinal);

			case MirFormatSinkId sink:
				return new MirFormatSinkId(
					new MirBlockId(MapRevision(sink.Block.Revision, revision, map), sink.Block.Ordinal),
					sink.Ordinal);

			case MirExitSite exit:
				return new MirExitSite(
					new MirBlockId(MapRevision(exit.Source.Revision, revision, map), exit.Source.Ordinal),
					exit.Target is { } target
						? new MirBlockId(MapRevision(target.Revision, revision, map), target.Ordinal)
						: null);
		}

		var type = value.GetType();
		if (IsAtomicValue(type))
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
			var elements = ((IEnumerable)value)
				.Cast<object?>()
				.ToArray();
			var array = Array.CreateInstance(elementType, elements.Length);

			for (var index = 0; index < elements.Length; index++)
			{
				array.SetValue(Rewrite(elements[index], revision, map), index);
			}

			var createMethod = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
				.FirstOrDefault(IsCreateRangeOverEnumerable)
				?? throw new InvalidOperationException("ImmutableArray.CreateRange method metadata is unavailable.");
			var create = createMethod.MakeGenericMethod(elementType);

			return create.Invoke(null, [array]);
		}

		if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableDictionary<,>))
		{
			var arguments = type.GetGenericArguments();
			var keyType = arguments[0];
			var valueType = arguments[1];
			var keyValuePairType = typeof(KeyValuePair<,>).MakeGenericType(keyType, valueType);
			var entries = ((IEnumerable)value)
				.Cast<object?>()
				.ToArray();
			var array = Array.CreateInstance(keyValuePairType, entries.Length);

			for (var index = 0; index < entries.Length; index++)
			{
				var entry = entries[index]!;
				var entryType = entry.GetType();
				var keyProperty = entryType.GetProperty("Key")
					?? throw new InvalidOperationException("KeyValuePair.Key metadata is unavailable.");
				var valueProperty = entryType.GetProperty("Value")
					?? throw new InvalidOperationException("KeyValuePair.Value metadata is unavailable.");
				var key = keyProperty.GetValue(entry);
				var entryValue = valueProperty.GetValue(entry);
				var rewrittenEntry = Activator.CreateInstance(
					keyValuePairType,
					Rewrite(key, revision, map),
					Rewrite(entryValue, revision, map));
				array.SetValue(rewrittenEntry, index);
			}

			var createMethod = typeof(ImmutableDictionary).GetMethods(BindingFlags.Public | BindingFlags.Static)
				.FirstOrDefault(IsImmutableDictionaryCreateRange)
				?? throw new InvalidOperationException("ImmutableDictionary.CreateRange method metadata is unavailable.");
			var create = createMethod.MakeGenericMethod(keyType, valueType);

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

	/// <summary>
	/// Checks whether a type is an immutable scalar value that is copied
	/// without remapping.
	/// </summary>
	private static bool IsAtomicValue(Type type)
	{
		if (type.IsPrimitive || type.IsEnum)
			return true;

		if (type == typeof(string) || type == typeof(Type) || type == typeof(decimal))
			return true;

		return type == typeof(MirGraphRevision) || type.IsPointer;
	}

	/// <summary>
	/// Checks whether a reflected method is the generic create-range overload
	/// that accepts an enumerable sequence.
	/// </summary>
	private static bool IsCreateRangeOverEnumerable(MethodInfo method)
	{
		if (method.Name != "CreateRange")
			return false;

		if (!method.IsGenericMethodDefinition)
			return false;

		var parameters = method.GetParameters();
		if (parameters.Length != 1)
			return false;

		var parameterType = parameters[0].ParameterType;
		if (!parameterType.IsGenericType)
			return false;

		return parameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>);
	}

	/// <summary>
	/// Checks whether a reflected method is the two-argument generic
	/// create-range overload for immutable dictionaries.
	/// </summary>
	private static bool IsImmutableDictionaryCreateRange(MethodInfo method)
	{
		if (!IsCreateRangeOverEnumerable(method))
			return false;

		return method.GetGenericArguments().Length == 2;
	}

	/// <summary>
	/// Enumerates instance fields from the most-derived type through its
	/// base chain, excluding object fields.
	/// </summary>
	private static IEnumerable<FieldInfo> AllFields(Type type)
	{
		for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
		{
			foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
			{
				yield return field;
			}
		}
	}
}
