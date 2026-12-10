using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Logical state transport for a directly owned fixed array. A slot's
/// availability belongs to the owner, independently of its payload bytes.
/// This contract does not select a physical ABI or authorize a new boundary.
/// </summary>
internal sealed record OwnershipArrayStatePlan(TypeIdentity Type, TypeIdentity Element, int Extent)
{
	/// <summary>
	/// Both bound and lowered consuming operations must preserve the exact
	/// logical slot domain; a non-array move carries no array state plan.
	/// </summary>
	internal static bool Matches(OwnershipArrayStatePlan? plan, HirStorageShape? shape)
	{
		if (shape is not HirArrayShape array)
			return plan is null;

		return plan is not null && plan.Type.Equals(array.Type)
			&& plan.Element.Equals(array.Element) && plan.Extent == array.Extent && plan.Extent > 0;
	}
}
