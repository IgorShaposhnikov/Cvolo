using AnalysisLayout = Cvolo.Analysis.Layout;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Maps the compiler's internal layout inspection onto the tooling DTO. The numeric facts are
/// copied verbatim, so the editor can never disagree with <c>sizeof</c>/<c>alignof</c>/<c>offsetof</c>
/// or with the layout CodeLens, which is produced from the same inspection.
/// </summary>
internal static class TypeLayoutAdapter
{
	/// <summary>
	/// Converts a compiler layout inspection into its tooling projection while preserving the
	/// computed layout facts verbatim.
	/// </summary>
	/// <param name="inspection">
	/// The compiler inspection to project, or <see langword="null"/> when layout facts are unavailable.
	/// </param>
	/// <returns>
	/// The tooling layout inspection, or <see langword="null"/> when the input is <see langword="null"/>.
	/// </returns>
	public static TypeLayoutInspection ToTooling(AnalysisLayout.TypeLayoutInspection? inspection)
	{
		if (inspection is null)
			return null!;

		var members = new List<TypeLayoutMemberInspection>(inspection.Members.Count);

		foreach (var member in inspection.Members)
		{
			members.Add(new TypeLayoutMemberInspection(member.Name, member.TypeDisplay, member.Offset, member.Size, member.Alignment));
		}

		var padding = new List<TypeLayoutPaddingInspection>(inspection.Padding.Count);

		foreach (var region in inspection.Padding)
		{
			padding.Add(new TypeLayoutPaddingInspection(region.Offset, region.Size, ToTooling(region.Kind)));
		}

		return new TypeLayoutInspection(
			inspection.TypeDisplay,
			inspection.TargetDisplay,
			inspection.Size,
			inspection.Alignment,
			inspection.PayloadSize,
			inspection.PaddingSize,
			inspection.Stride,
			inspection.ElementCount,
			inspection.ElementSize,
			inspection.ElementAlignment,
			members,
			padding);
	}

	/// <summary>
	/// Maps a compiler padding classification onto the corresponding tooling kind.
	/// </summary>
	/// <param name="kind">
	/// The compiler padding classification to map.
	/// </param>
	/// <returns>
	/// The tooling padding kind for <paramref name="kind"/>.
	/// </returns>
	private static ToolingPaddingKind ToTooling(AnalysisLayout.TypeLayoutPaddingKind kind)
	{
		return kind switch
		{
			AnalysisLayout.TypeLayoutPaddingKind.Tail => ToolingPaddingKind.Tail,
			_ => ToolingPaddingKind.Internal,
		};
	}
}
