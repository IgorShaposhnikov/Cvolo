using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Ownership classification for text views and native C-string seams.
/// Borrowed and static views never invoke a deallocator.
/// </summary>
internal enum MirTextOwnership
{
	/// <summary>
	/// The text view owns its allocation and must release it once.
	/// </summary>
	Owned,

	/// <summary>
	/// The text view borrows memory owned by another value.
	/// </summary>
	Borrowed,

	/// <summary>
	/// The text view references static immutable memory.
	/// </summary>
	Static
}

/// <summary>
/// Common origin stamp for synthetic internal text plans.
/// </summary>
internal abstract record MirTextPlan(HirOrigin Origin);

/// <summary>
/// UTF-8 character iteration plan. Decoding occurs once per cursor step
/// using the actual deterministic UTF-8 lead-byte width, never assuming
/// one byte equals one character.
/// </summary>
internal sealed record MirTextCharsPlan(
	HirOrigin Origin,
	MirBlockId Decode,
	MirBlockId Continue,
	byte LeadByte,
	int DecodedWidth,
	bool DecodesOnce,
	bool TerminatesAtNul) : MirTextPlan(Origin);

/// <summary>
/// Staged text builder. Publication is legal only after staging, layout
/// receipt, and NUL termination have completed; a fallible builder has an
/// explicit distinct failure target that cannot publish.
/// </summary>
internal sealed record MirTextBuilderPlan(
	HirOrigin Origin,
	MirBlockId Stage,
	MirBlockId LayoutReceipt,
	MirBlockId Publish,
	MirBlockId? FallibleFailure,
	bool EndsWithNul) : MirTextPlan(Origin);

/// <summary>
/// Borrowed/owned C-string view contract. An owned string names its release
/// target exactly once; borrowed and static strings never deallocate.
/// </summary>
internal sealed record MirCStringPlan(
	HirOrigin Origin,
	MirTextOwnership Ownership,
	MirBlockId Source,
	MirBlockId? Release,
	bool TerminatesAtNul) : MirTextPlan(Origin);

/// <summary>
/// Validates the synthetic text seam contracts and their deterministic
/// UTF-8 width table.
/// </summary>
internal static class MirTextPlanValidator
{
	/// <summary>
	/// Returns the deterministic UTF-8 lead-byte width for one lead byte, or
	/// zero when the byte cannot start a valid UTF-8 sequence.
	/// </summary>
	internal static int Utf8LeadWidth(byte lead)
	{
		if (lead <= 0x7F)
			return 1;

		if (lead >= 0xC2 && lead <= 0xDF)
			return 2;

		if (lead >= 0xE0 && lead <= 0xEF)
			return 3;

		if (lead >= 0xF0 && lead <= 0xF4)
			return 4;

		return 0;
	}

	/// <summary>
	/// Checks that one synthetic text plan has a valid origin and satisfies
	/// the contract for its concrete plan kind.
	/// </summary>
	internal static bool IsValid(MirBody body, MirTextPlan plan)
	{
		if (plan is null || plan.Origin is null || !OriginValid(body, plan.Origin))
			return false;

		return plan switch
		{
			MirTextCharsPlan chars => ValidateChars(body, chars),
			MirTextBuilderPlan builder => ValidateBuilder(body, builder),
			MirCStringPlan cString => ValidateCString(body, cString),
			_ => false
		};
	}

	/// <summary>
	/// Validates one UTF-8 character iteration plan and its deterministic
	/// decode width against the block order.
	/// </summary>
	private static bool ValidateChars(MirBody body, MirTextCharsPlan plan)
	{
		if (!Exists(body, plan.Decode))
			return false;

		if (!Exists(body, plan.Continue))
			return false;

		if (plan.Decode == plan.Continue)
			return false;

		if (!plan.DecodesOnce)
			return false;

		if (!plan.TerminatesAtNul)
			return false;

		var width = Utf8LeadWidth(plan.LeadByte);
		if (width <= 0 || width > 4)
			return false;

		if (plan.DecodedWidth != width)
			return false;

		return plan.Decode.Ordinal < plan.Continue.Ordinal;
	}

	/// <summary>
	/// Validates one staged builder plan, including its ordered stage blocks
	/// and distinct fallible failure target when present.
	/// </summary>
	private static bool ValidateBuilder(MirBody body, MirTextBuilderPlan plan)
	{
		if (!plan.EndsWithNul)
			return false;

		if (!Exists(body, plan.Stage))
			return false;

		if (!Exists(body, plan.LayoutReceipt))
			return false;

		if (!Exists(body, plan.Publish))
			return false;

		if (plan.Stage == plan.LayoutReceipt || plan.LayoutReceipt == plan.Publish || plan.Stage == plan.Publish)
			return false;

		if (plan.Stage.Ordinal >= plan.LayoutReceipt.Ordinal)
			return false;

		if (plan.LayoutReceipt.Ordinal >= plan.Publish.Ordinal)
			return false;

		if (plan.FallibleFailure is not { } failure)
			return true;

		if (!Exists(body, failure))
			return false;

		if (failure == plan.Publish)
			return false;

		if (failure == plan.LayoutReceipt)
			return false;

		return failure != plan.Stage;
	}

	/// <summary>
	/// Validates one C-string plan, requiring exactly one distinct release
	/// block for owned strings and no release block for borrowed or static
	/// strings.
	/// </summary>
	private static bool ValidateCString(MirBody body, MirCStringPlan plan)
	{
		if (!Exists(body, plan.Source) || !plan.TerminatesAtNul)
			return false;

		if (plan.Ownership == MirTextOwnership.Owned)
		{
			if (plan.Release is not { } release)
				return false;

			if (!Exists(body, release))
				return false;

			return release != plan.Source;
		}

		return plan.Release is null;
	}

	/// <summary>
	/// Checks that at least one scope in the body carries the same source file
	/// as the supplied origin.
	/// </summary>
	private static bool OriginValid(MirBody body, HirOrigin origin)
	{
		return body.Scopes.Any(scope => scope.Origin.FilePath == origin.FilePath);
	}

	/// <summary>
	/// Checks that a block identity belongs to the body revision and has an
	/// in-range ordinal.
	/// </summary>
	private static bool Exists(MirBody body, MirBlockId id)
	{
		if (!ReferenceEquals(id.Revision, body.Revision))
			return false;

		if (id.Ordinal < 0)
			return false;

		return id.Ordinal < body.Blocks.Length;
	}
}
