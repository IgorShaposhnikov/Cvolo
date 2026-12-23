using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Ownership classification for text views and native C-string seams.
/// Borrowed and static views never invoke a deallocator.
/// </summary>
internal enum MirTextOwnership
{
	Owned,
	Borrowed,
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

	private static bool ValidateChars(MirBody body, MirTextCharsPlan plan)
	{
		if (!Exists(body, plan.Decode) || !Exists(body, plan.Continue) || plan.Decode == plan.Continue
			|| !plan.DecodesOnce || !plan.TerminatesAtNul)
			return false;

		var width = Utf8LeadWidth(plan.LeadByte);
		return width is > 0 and <= 4 && plan.DecodedWidth == width
			&& plan.Decode.Ordinal < plan.Continue.Ordinal;
	}

	private static bool ValidateBuilder(MirBody body, MirTextBuilderPlan plan)
	{
		if (!plan.EndsWithNul || !Exists(body, plan.Stage) || !Exists(body, plan.LayoutReceipt)
			|| !Exists(body, plan.Publish))
			return false;

		if (plan.Stage == plan.LayoutReceipt || plan.LayoutReceipt == plan.Publish || plan.Stage == plan.Publish)
			return false;

		if (plan.Stage.Ordinal >= plan.LayoutReceipt.Ordinal
			|| plan.LayoutReceipt.Ordinal >= plan.Publish.Ordinal)
			return false;

		if (plan.FallibleFailure is not { } failure)
			return true;

		return Exists(body, failure) && failure != plan.Publish && failure != plan.LayoutReceipt
			&& failure != plan.Stage;
	}

	private static bool ValidateCString(MirBody body, MirCStringPlan plan)
	{
		if (!Exists(body, plan.Source) || !plan.TerminatesAtNul)
			return false;

		if (plan.Ownership == MirTextOwnership.Owned)
			return plan.Release is { } release && Exists(body, release) && release != plan.Source;

		return plan.Release is null;
	}

	private static bool OriginValid(MirBody body, HirOrigin origin)
	{
		return body.Scopes.Any(scope => scope.Origin.FilePath == origin.FilePath);
	}

	private static bool Exists(MirBody body, MirBlockId id)
	{
		return ReferenceEquals(id.Revision, body.Revision)
			&& id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
	}
}
