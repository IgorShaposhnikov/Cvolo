using System.Globalization;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Stable target, ABI, policy and revision identity printed by managed
/// inspection dumps. The text contains only explicit session inputs and
/// closed policy revisions, never host process state or timing data.
/// </summary>
internal sealed record InspectionDumpIdentity(TargetContext Target, CompilationSessionPolicy Policy, string Revision)
{
	internal static InspectionDumpIdentity From(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		return new InspectionDumpIdentity(snapshot.Target, snapshot.Policy, snapshot.Revision);
	}

	internal string PolicyIdentity()
	{
		var baseSources = string.Join(",", Policy.BaseSourcePaths.OrderBy(path => path, StringComparer.Ordinal).Select(path => JsonSerializer.Serialize(path)));
		var systemSources = string.Join(",", Policy.SystemSourcePaths.OrderBy(path => path, StringComparer.Ordinal).Select(path => JsonSerializer.Serialize(path)));
		var canonical = $"strict:{Policy.StrictOption}|legacy:{Policy.LegacyVisibility}|base:[{baseSources}]|system:[{systemSources}]";
		return VerifiedPublicationBoundary.Hash(canonical);
	}

	/// <summary>
	/// Writes the normalized target/ABI/policy/revision lines shared by HIR,
	/// MIR and CFG inspection output.
	/// </summary>
	internal void Write(StringBuilder builder)
	{
		builder.Append("  target=").Append(JsonSerializer.Serialize(Target.Triple))
			.Append(" architecture=").Append(JsonSerializer.Serialize(Target.Architecture))
			.Append(" pointer-bytes=").Append(Target.PointerBytes.ToString(CultureInfo.InvariantCulture))
			.Append(" data-layout=").Append(Target.DataLayout is null ? "none" : JsonSerializer.Serialize(Target.DataLayout))
			.Append(" abi-family=").Append(Target.NativeAggregateFamily)
			.Append(" abi-revision=").Append(AbiSignaturePlan.ContractRevision.ToString(CultureInfo.InvariantCulture))
			.AppendLine();
		builder.Append("  policy-revision=").Append(PolicyIdentity())
			.Append(" strict-option=").Append(Policy.StrictOption ? "true" : "false")
			.Append(" legacy-visibility=").Append(Policy.LegacyVisibility ? "true" : "false")
			.Append(" base-source-count=").Append(Policy.BaseSourcePaths.Length.ToString(CultureInfo.InvariantCulture))
			.Append(" system-source-count=").Append(Policy.SystemSourcePaths.Length.ToString(CultureInfo.InvariantCulture))
			.AppendLine();
		builder.Append("  revision=").Append(Revision).AppendLine();
	}
}
