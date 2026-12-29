using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Symbols;

/// <summary>
/// Status-aware result of a semantic type predicate.
/// </summary>
public enum TypeFactStatus
{
	/// <summary>
	/// The rule is definitively not satisfied.
	/// </summary>
	False,

	/// <summary>
	/// The rule is definitively satisfied.
	/// </summary>
	True,

	/// <summary>
	/// The answer depends on an unsubstituted generic parameter.
	/// </summary>
	Dependent,

	/// <summary>
	/// The type contains an error that prevents evaluation.
	/// </summary>
	Error,

	/// <summary>
	/// The type form is outside the supported rule domain.
	/// </summary>
	Unsupported
}

/// <summary>
/// Evaluates the safe delegate and borrowed closure type rules. Status wrappers preserve
/// dependent and error outcomes instead of collapsing them into false; traversals are
/// cycle-safe for recursive aggregate declarations.
/// </summary>
public static class DelegateTypeHelpers
{
	/// <summary>
	/// Classifies whether a return type is free of provenance so it may cross a safe delegate boundary.
	/// </summary>
	public static TypeFactStatus IsProvenanceIndependentReturnStatus(TypeSymbol type)
	{
		return Visit(type, [], VisitProvenanceIndependentReturn);
	}

	/// <summary>
	/// Classifies whether a type transitively carries mutable borrow capability.
	/// </summary>
	public static TypeFactStatus ContainsMutableBorrowCapabilityStatus(TypeSymbol type)
	{
		return Visit(type, new HashSet<TypeIdentity>(), VisitMutableBorrowCapability);
	}

	/// <summary>
	/// Classifies whether a type structurally contains a safe delegate.
	/// </summary>
	public static TypeFactStatus ContainsSafeDelegateStatus(TypeSymbol type)
	{
		return Visit(type, new HashSet<TypeIdentity>(), VisitSafeDelegateContainment);
	}

	/// <summary>
	/// Classifies whether a type can expose a safe delegate through value or reference traversal.
	/// </summary>
	public static TypeFactStatus MayExposeSafeDelegateStatus(TypeSymbol type)
	{
		return Visit(type, [], VisitSafeDelegateExposure);
	}

	/// <summary>
	/// Classifies whether storing through a type can make a delegate escape.
	/// </summary>
	public static TypeFactStatus IsDelegateEscapingStoreDestinationStatus(TypeSymbol type)
	{
		return Visit(type, [], VisitDelegateEscapingStoreDestination);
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
	public static bool ContainsSafeDelegate(TypeSymbol type)
	{
		return ContainsSafeDelegateStatus(type) == TypeFactStatus.True;
	}

	/// <summary>
	/// A13.0.2 MayExposeSafeDelegate(T). Reader-side capability through value aggregates,
	/// ref/refvar and slices; raw pointers are excluded.
	/// </summary>
	public static bool MayExposeSafeDelegate(TypeSymbol type)
	{
		return MayExposeSafeDelegateStatus(type) == TypeFactStatus.True;
	}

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

	/// <summary>
	/// Checks whether a type still contains an unsubstituted generic parameter or open application.
	/// </summary>
	private static bool IsDependent(TypeSymbol type)
	{
		if (type is TypeParameterSymbol)
			return true;

		if (type.Identity.IsDependent)
			return true;

		return type.OpenApplication is not null;
	}

	/// <summary>
	/// Visits a type while tracking identities already on the recursion path to stop cycles.
	/// </summary>
	private static TypeFactStatus Visit(
		TypeSymbol type,
		HashSet<TypeIdentity> active,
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

	/// <summary>
	/// Applies the provenance-independent return classification to one type before recursing into fields.
	/// </summary>
	private static TypeFactStatus VisitProvenanceIndependentReturn(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> recurse,
		TypeSymbol candidate,
		HashSet<TypeIdentity> visited)
	{
		if (IsDependent(candidate))
			return TypeFactStatus.Dependent;

		return candidate switch
		{
			PointerTypeSymbol or SliceTypeSymbol or DelegateTypeSymbol => TypeFactStatus.False,
			StructTypeSymbol structure => All(recurse, structure.Fields.Select(field => field.Type), visited),
			UnionTypeSymbol union => All(recurse, union.Fields.Select(field => field.Type), visited),
			ArrayTypeSymbol array => recurse(array.ElementType, visited),
			_ => TypeFactStatus.True
		};
	}

	/// <summary>
	/// Applies the mutable borrow capability classification to one type before recursing into fields.
	/// </summary>
	private static TypeFactStatus VisitMutableBorrowCapability(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> recurse,
		TypeSymbol candidate,
		HashSet<TypeIdentity> visited)
	{
		if (IsDependent(candidate))
			return TypeFactStatus.Dependent;

		return candidate switch
		{
			PointerTypeSymbol pointer => pointer.IsMutable ? TypeFactStatus.True : TypeFactStatus.False,
			SliceTypeSymbol => TypeFactStatus.True,
			StructTypeSymbol structure => Any(recurse, structure.Fields.Select(field => field.Type), visited),
			UnionTypeSymbol union => Any(recurse, union.Fields.Select(field => field.Type), visited),
			ArrayTypeSymbol array => recurse(array.ElementType, visited),
			DelegateTypeSymbol => TypeFactStatus.False,
			_ => TypeFactStatus.False
		};
	}

	/// <summary>
	/// Applies the safe delegate containment classification to one type before recursing into fields.
	/// </summary>
	private static TypeFactStatus VisitSafeDelegateContainment(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> recurse,
		TypeSymbol candidate,
		HashSet<TypeIdentity> visited)
	{
		if (IsDependent(candidate))
			return TypeFactStatus.Dependent;

		return candidate switch
		{
			DelegateTypeSymbol => TypeFactStatus.True,
			StructTypeSymbol structure => Any(recurse, structure.Fields.Select(field => field.Type), visited),
			UnionTypeSymbol union => Any(recurse, EnumeratePayloadFieldTypes(union), visited),
			ArrayTypeSymbol array => recurse(array.ElementType, visited),
			_ => TypeFactStatus.False
		};
	}

	/// <summary>
	/// Applies the safe delegate exposure classification to one type before recursing into fields.
	/// </summary>
	private static TypeFactStatus VisitSafeDelegateExposure(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> recurse,
		TypeSymbol candidate,
		HashSet<TypeIdentity> visited)
	{
		if (IsDependent(candidate))
			return TypeFactStatus.Dependent;

		return candidate switch
		{
			DelegateTypeSymbol => TypeFactStatus.True,
			StructTypeSymbol structure => Any(recurse, structure.Fields.Select(field => field.Type), visited),
			UnionTypeSymbol union => Any(recurse, EnumeratePayloadFieldTypes(union), visited),
			ArrayTypeSymbol array => recurse(array.ElementType, visited),
			SliceTypeSymbol slice => recurse(slice.ElementType, visited),
			PointerTypeSymbol pointer => recurse(pointer.ReferencedType, visited),
			_ => TypeFactStatus.False
		};
	}

	/// <summary>
	/// Applies the delegate escaping store destination classification to one type before recursing into fields.
	/// </summary>
	private static TypeFactStatus VisitDelegateEscapingStoreDestination(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> recurse,
		TypeSymbol candidate,
		HashSet<TypeIdentity> visited)
	{
		if (IsDependent(candidate))
			return TypeFactStatus.Dependent;

		return candidate switch
		{
			PointerTypeSymbol pointer => pointer.IsMutable ? TypeFactStatus.True : TypeFactStatus.False,
			SliceTypeSymbol => TypeFactStatus.True,
			StructTypeSymbol structure => Any(recurse, structure.Fields.Select(field => field.Type), visited),
			UnionTypeSymbol union => Any(recurse, EnumeratePayloadFieldTypes(union), visited),
			ArrayTypeSymbol array => recurse(array.ElementType, visited),
			_ => TypeFactStatus.False
		};
	}

	/// <summary>
	/// Projects the non-void variant payload types of a union for recursive traversal.
	/// </summary>
	private static IEnumerable<TypeSymbol> EnumeratePayloadFieldTypes(UnionTypeSymbol union)
	{
		return union.Fields
			.Where(field => !field.IsVoidVariant)
			.Select(field => field.Type);
	}

	/// <summary>
	/// Folds child statuses for an all-fields rule while preserving error, false, and dependent precedence.
	/// </summary>
	private static TypeFactStatus All(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> visit,
		IEnumerable<TypeSymbol> children,
		HashSet<TypeIdentity> active)
	{
		var result = TypeFactStatus.True;
		foreach (var child in children)
		{
			var status = visit(child, active);
			if (status is TypeFactStatus.Unsupported or TypeFactStatus.Error or TypeFactStatus.False)
				return status;

			if (status == TypeFactStatus.Dependent)
			{
				result = TypeFactStatus.Dependent;
			}
		}

		return result;
	}

	/// <summary>
	/// Folds child statuses for an any-field rule, returning unsupported or true immediately
	/// and retaining error over dependent outcomes.
	/// </summary>
	private static TypeFactStatus Any(
		Func<TypeSymbol, HashSet<TypeIdentity>, TypeFactStatus> visit,
		IEnumerable<TypeSymbol> children,
		HashSet<TypeIdentity> active)
	{
		var result = TypeFactStatus.False;
		foreach (var child in children)
		{
			var status = visit(child, active);
			if (status is TypeFactStatus.Unsupported or TypeFactStatus.True)
				return status;

			if (status == TypeFactStatus.Error)
			{
				result = TypeFactStatus.Error;
			}
			else if (status == TypeFactStatus.Dependent && result == TypeFactStatus.False)
			{
				result = TypeFactStatus.Dependent;
			}
		}

		return result;
	}
}
