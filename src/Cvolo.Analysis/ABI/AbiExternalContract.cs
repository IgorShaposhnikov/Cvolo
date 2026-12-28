using System.Globalization;
using System.Text;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Deterministic transport descriptor using durable producer type keys, never
/// snapshot-local hashes. Artifact identity and package validation are separate.
/// </summary>
internal static class AbiExternalContract
{
	/// <summary>
	/// Encodes a deterministic external contract descriptor for a supported
	/// concrete signature.
	/// </summary>
	/// <param name="plan">
	/// Signature plan whose target profile, value transports, and attributes form the descriptor.
	/// </param>
	/// <param name="contract">
	/// Encoded descriptor when the method returns <see langword="true"/>; otherwise an empty string.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when every type has a durable external key and the target is explicit;
	/// otherwise <see langword="false"/>.
	/// </returns>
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

		var scalarBitWidths = new[] { 8, 16, 32, 64 };

		foreach (var bits in scalarBitWidths)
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
			if (!TryAppendAttribute(builder, attribute))
				return false;
		}

		contract = builder.ToString();

		return true;
	}

	/// <summary>
	/// Appends one attribute entry and rejects storage types without an external key.
	/// </summary>
	private static bool TryAppendAttribute(StringBuilder builder, AbiAttributePlan attribute)
	{
		AppendNumber(builder, attribute.Index);
		AppendNumber(builder, (int)attribute.Kind);

		if (attribute.StorageType is null)
		{
			AppendString(builder, string.Empty);

			return true;
		}

		if (!attribute.StorageType.Identity.TryGetExternalKey(out var storageKey))
			return false;

		AppendString(builder, storageKey);

		return true;
	}

	/// <summary>
	/// Appends one value transport entry, including its optional ownership array contract.
	/// </summary>
	private static bool AppendValue(StringBuilder builder, AbiValuePlan valuePlan)
	{
		if (!valuePlan.SemanticType.Identity.TryGetExternalKey(out var semanticKey))
			return false;

		AppendString(builder, semanticKey);
		AppendNumber(builder, (int)valuePlan.PassingMode);
		AppendNumber(builder, valuePlan.IntegerBits);
		AppendNumber(builder, valuePlan.ObjectSize);
		AppendNumber(builder, valuePlan.RequiredAlignment);

		if (valuePlan.OwnershipState is not { } state)
			return true;

		if (!state.Element.TryGetExternalKey(out var elementKey))
			return false;

		AppendString(builder, "ownership-array-v1");
		AppendString(builder, elementKey);
		AppendNumber(builder, state.Extent);

		return true;
	}

	/// <summary>
	/// Appends an invariant decimal number followed by its field delimiter.
	/// </summary>
	private static void AppendNumber(StringBuilder builder, int number)
	{
		builder.Append(number.ToString(CultureInfo.InvariantCulture)).Append(':');
	}

	/// <summary>
	/// Appends a length-prefixed string so the encoding remains self-delimiting.
	/// </summary>
	private static void AppendString(StringBuilder builder, string text)
	{
		AppendNumber(builder, text.Length);
		builder.Append(text);
	}
}
