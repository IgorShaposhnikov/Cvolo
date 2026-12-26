using System.Globalization;
using System.Text;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Deterministic transport descriptor using durable producer type keys, never
/// snapshot-local hashes. Artifact identity and package validation are separate.
/// </summary>
internal static class AbiExternalContract
{
	public static bool TryEncode(AbiSignaturePlan plan, out string contract)
	{
		contract = string.Empty;
		if (plan.Target.Triple == "host" || !plan.Target.IsLayoutSupported)
			return false;

		var builder = new StringBuilder("abi-signature:");
		AppendNumber(builder, AbiSignaturePlan.ContractRevision);
		AppendString(builder, plan.Target.Triple);
		AppendNumber(builder, plan.Target.PointerAlignment);
		AppendNumber(builder, plan.Target.IsLittleEndian ? 1 : 0);
		AppendString(builder, plan.Target.ToolchainAbiMode);
		AppendNumber(builder, (int)plan.Target.PlainCharSignedness);
		AppendNumber(builder, plan.Target.ExtendsSubWordIntegerArguments ? 1 : 0);
		AppendNumber(builder, plan.Target.BooleanArgumentsZeroExtended ? 1 : 0);
		foreach (var bits in new[] { 8, 16, 32, 64 })
		{
			AppendNumber(builder, plan.Target.ScalarAlignment('i', bits));
			AppendNumber(builder, plan.Target.ScalarAlignment('f', bits));
		}
		AppendNumber(builder, plan.Target.PointerBytes);
		AppendNumber(builder, (int)plan.Target.NativeAggregateFamily);
		AppendNumber(builder, (int)plan.Kind);
		AppendString(builder, plan.CallingConvention ?? string.Empty);
		AppendNumber(builder, plan.IsVariadic ? 1 : 0);
		AppendNumber(builder, plan.HasHiddenContext ? 1 : 0);
		AppendNumber(builder, plan.HasSRet ? 1 : 0);

		if (!AppendValue(builder, plan.Return))
			return false;

		AppendNumber(builder, plan.Parameters.Count);
		foreach (var parameter in plan.Parameters)
		{
			if (!AppendValue(builder, parameter))
				return false;
		}

		AppendNumber(builder, plan.Attributes.Count);
		foreach (var attribute in plan.Attributes)
		{
			AppendNumber(builder, attribute.Index);
			AppendNumber(builder, (int)attribute.Kind);
			if (attribute.StorageType is null)
			{
				AppendString(builder, string.Empty);
			}
			else
			{
				if (!attribute.StorageType.Identity.TryGetExternalKey(out var key))
					return false;

				AppendString(builder, key);
			}
		}

		contract = builder.ToString();
		return true;
	}

	private static bool AppendValue(StringBuilder builder, AbiValuePlan value)
	{
		if (!value.SemanticType.Identity.TryGetExternalKey(out var key))
			return false;

		AppendString(builder, key);
		AppendNumber(builder, (int)value.PassingMode);
		AppendNumber(builder, value.IntegerBits);
		AppendNumber(builder, value.ObjectSize);
		AppendNumber(builder, value.RequiredAlignment);
		if (value.OwnershipState is { } state)
		{
			if (!state.Element.TryGetExternalKey(out var elementKey))
				return false;

			AppendString(builder, "ownership-array-v1");
			AppendString(builder, elementKey);
			AppendNumber(builder, state.Extent);
		}

		return true;
	}

	private static void AppendNumber(StringBuilder builder, int value)
	{
		builder.Append(value.ToString(CultureInfo.InvariantCulture)).Append(':');
	}

	private static void AppendString(StringBuilder builder, string value)
	{
		AppendNumber(builder, value.Length);
		builder.Append(value);
	}
}
