using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Symbols;

/// <summary>Status-aware result of a semantic type predicate.</summary>
public enum TypeFactStatus
{
	False,
	True,
	Dependent,
	Error,
	Unsupported
}

/// <summary>
/// Static helpers for the ''Safe Delegates &amp; Borrowed Closures'' type rules.
/// Status wrappers preserve dependent/error outcomes instead of collapsing them
/// into false; traversals are cycle-safe for recursive aggregate declarations.
/// </summary>
public static class DelegateTypeHelpers
{
	public static TypeFactStatus IsProvenanceIndependentReturnStatus(TypeSymbol type)
	{
		return Visit(type, [], static (self, candidate, visited) =>
		{
			if (IsDependent(candidate))
				return TypeFactStatus.Dependent;

			return candidate switch
			{
				PointerTypeSymbol or SliceTypeSymbol or DelegateTypeSymbol => TypeFactStatus.False,
				StructTypeSymbol structure => All(self, structure.Fields.Select(field => field.Type), visited),
				UnionTypeSymbol union => All(self, union.Fields.Select(field => field.Type), visited),
				ArrayTypeSymbol array => self(array.ElementType, visited),
				_ => TypeFactStatus.True
			};
		});
	}

	public static TypeFactStatus ContainsMutableBorrowCapabilityStatus(TypeSymbol type)
	{
		return Visit(type, new HashSet<TypeIdentity>(), static (self, candidate, visited) =>
		{
			if (IsDependent(candidate))
				return TypeFactStatus.Dependent;

			return candidate switch
			{
				PointerTypeSymbol pointer => pointer.IsMutable ? TypeFactStatus.True : TypeFactStatus.False,
				SliceTypeSymbol => TypeFactStatus.True,
				StructTypeSymbol structure => Any(self, structure.Fields.Select(field => field.Type), visited),
				UnionTypeSymbol union => Any(self, union.Fields.Select(field => field.Type), visited),
				ArrayTypeSymbol array => self(array.ElementType, visited),
				DelegateTypeSymbol => TypeFactStatus.False,
				_ => TypeFactStatus.False
			};
		});
	}

	public static TypeFactStatus ContainsSafeDelegateStatus(TypeSymbol type)
	{
		return Visit(type, new HashSet<TypeIdentity>(), static (self, candidate, visited) =>
		{
			if (IsDependent(candidate))
				return TypeFactStatus.Dependent;

			return candidate switch
			{
				DelegateTypeSymbol => TypeFactStatus.True,
				StructTypeSymbol structure => Any(self, structure.Fields.Select(field => field.Type), visited),
				UnionTypeSymbol union => Any(self, union.Fields.Where(field => !field.IsVoidVariant).Select(field => field.Type), visited),
				ArrayTypeSymbol array => self(array.ElementType, visited),
				_ => TypeFactStatus.False
			};
		});
	}

	public static TypeFactStatus MayExposeSafeDelegateStatus(TypeSymbol type)
	{
		return Visit(type, [], static (self, candidate, visited) =>
		{
			if (IsDependent(candidate))
				return TypeFactStatus.Dependent;

			return candidate switch
			{
				DelegateTypeSymbol => TypeFactStatus.True,
				StructTypeSymbol structure => Any(self, structure.Fields.Select(field => field.Type), visited),
				UnionTypeSymbol union => Any(self, union.Fields.Where(field => !field.IsVoidVariant).Select(field => field.Type), visited),
				ArrayTypeSymbol array => self(array.ElementType, visited),
				SliceTypeSymbol slice => self(slice.ElementType, visited),
				PointerTypeSymbol pointer => self(pointer.ReferencedType, visited),
				_ => TypeFactStatus.False
			};
		});
	}

	public static TypeFactStatus IsDelegateEscapingStoreDestinationStatus(TypeSymbol type)
	{
		return Visit(type, [], static (self, candidate, visited) =>
		{
			if (IsDependent(candidate))
				return TypeFactStatus.Dependent;

			return candidate switch
			{
				PointerTypeSymbol pointer => pointer.IsMutable ? TypeFactStatus.True : TypeFactStatus.False,
				SliceTypeSymbol => TypeFactStatus.True,
				StructTypeSymbol structure => Any(self, structure.Fields.Select(field => field.Type), visited),
				UnionTypeSymbol union => Any(self, union.Fields.Where(field => !field.IsVoidVariant).Select(field => field.Type), visited),
				ArrayTypeSymbol array => self(array.ElementType, visited),
				_ => TypeFactStatus.False
			};
		});
	}

	/// <summary>
	/// A3.2 provenance-independent return rule. Raw pointers (T*) are permitted;
	/// dependent generic parameters stay dependent until substitution.
	/// </summary>
	public static bool IsProvenanceIndependentReturn(TypeSymbol type)
	{
		var status = IsProvenanceIndependentReturnStatus(type);
		return status is TypeFactStatus.True or TypeFactStatus.Dependent;
	}

	/// <summary>
	/// A8.9 ContainsMutableBorrowCapability(T). True for refvar/slice or a value aggregate
	/// transitively carrying one; read-only references inside aggregates are ignored.
	/// </summary>
	public static bool ContainsMutableBorrowCapability(TypeSymbol type)
	{
		var status = ContainsMutableBorrowCapabilityStatus(type);
		return status is TypeFactStatus.True or TypeFactStatus.Dependent;
	}

	/// <summary>
	/// A13.0.1 ContainsSafeDelegate(T). Stops at pointer/slice indirection.
	/// </summary>
	public static bool ContainsSafeDelegate(TypeSymbol type) => ContainsSafeDelegateStatus(type) == TypeFactStatus.True;

	/// <summary>
	/// A13.0.2 MayExposeSafeDelegate(T). Reader-side capability through value aggregates,
	/// ref/refvar and slices; raw pointers are excluded.
	/// </summary>
	public static bool MayExposeSafeDelegate(TypeSymbol type) => MayExposeSafeDelegateStatus(type) == TypeFactStatus.True;

	/// <summary>
	/// A13.0.3 IsDelegateEscapingStoreDestination. Stores to refvar/mutable slice or writable
	/// projections rooted there escape only for static/provenance-free delegate contexts.
	/// </summary>
	public static bool IsDelegateEscapingStoreDestination(TypeSymbol type)
	{
		var status = IsDelegateEscapingStoreDestinationStatus(type);
		return status is TypeFactStatus.True or TypeFactStatus.Dependent;
	}

	/// <summary>
	/// A safe delegate is a plain two-word value copy; distinct declarations never implicitly convert.
	/// </summary>
	public static bool IsSafeDelegateDuplicateable(TypeSymbol type)
	{
		return type is DelegateTypeSymbol;
	}

	private static bool IsDependent(TypeSymbol type)
	{
		return type is TypeParameterSymbol || type.Identity.IsDependent || type.OpenApplication is not null;
	}

	private static TypeFactStatus Visit(TypeSymbol type, HashSet<TypeIdentity> active,
		Func<Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus>, TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> visit)
	{
		if (!active.Add(type.Identity))
			return TypeFactStatus.False;

		try
		{
			return visit((candidate, visited) => Visit(candidate, visited, visit), type, active);
		}
		finally
		{
			active.Remove(type.Identity);
		}
	}

	private static TypeFactStatus All(Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> visit, IEnumerable<TypeSymbol> children, HashSet<TypeIdentity> active)
	{
		var result = TypeFactStatus.True;
		foreach (var child in children)
		{
			var status = visit(child, active);
			if (status == TypeFactStatus.Unsupported)
				return status;
			if (status == TypeFactStatus.Error)
				return status;
			if (status == TypeFactStatus.False)
				return status;
			if (status == TypeFactStatus.Dependent)
				result = TypeFactStatus.Dependent;
		}

		return result;
	}

	private static TypeFactStatus Any(Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> visit, IEnumerable<TypeSymbol> children, HashSet<TypeIdentity> active)
	{
		var result = TypeFactStatus.False;
		foreach (var child in children)
		{
			var status = visit(child, active);
			if (status == TypeFactStatus.Unsupported)
				return status;
			if (status == TypeFactStatus.True)
				return status;
			if (status == TypeFactStatus.Error)
				result = TypeFactStatus.Error;
			else if (status == TypeFactStatus.Dependent && result == TypeFactStatus.False)
				result = TypeFactStatus.Dependent;
		}

		return result;
	}
}
