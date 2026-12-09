using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

internal enum HirPassingMode
{
	Value,
	ReadOnlyReference,
	MutableReference,
	RawPointer,
	Variadic
}

/// <summary>
/// One effective operand of a selected invocation. Parameter ordinals include
/// the synthetic receiver slot, but never a backend-only sret or thunk context.
/// A variadic operand has no declared parameter identity.
/// </summary>
internal sealed record HirCallArgument(int? ParameterOrdinal, TypeIdentity? ParameterType, HirPassingMode PassingMode, HirOrigin Origin,
	BoundDefaultArgument? Default);

/// <summary>
/// Immutable selection shared by scalar HIR, checked Result and the legacy
/// executable adapter. Signature parameters are the declared arguments only.
/// Receiver position is fixed here; receiver capability, expression conversion,
/// ownership proof and evaluation operations are not a completed body HIR.
/// </summary>
internal sealed record HirCallSelection(HirSignature Signature, CallableKind Kind, int ReceiverParameterCount, bool IsDelegate,
	bool IsNative, bool IsVariadic, int WrittenArgumentCount, ImmutableArray<HirCallArgument> Arguments)
{
	internal bool IsValid()
	{
		if (ReceiverParameterCount is < 0 or > 1 || IsDelegate && ReceiverParameterCount != 0
			|| Kind == CallableKind.Associated && ReceiverParameterCount != 0
			|| WrittenArgumentCount < 0 || WrittenArgumentCount > Arguments.Length
			|| Arguments.Length < Signature.Parameters.Length || !IsVariadic && Arguments.Length != Signature.Parameters.Length)
			return false;

		for (var index = 0; index < Arguments.Length; index++)
		{
			var argument = Arguments[index];
			if (index >= Signature.Parameters.Length)
			{
				if (!IsVariadic || index >= WrittenArgumentCount || argument.PassingMode != HirPassingMode.Variadic
					|| argument.ParameterOrdinal is not null || argument.ParameterType is not null
					|| argument.Default is not null || argument.Origin.DefaultParameter is not null)
					return false;

				continue;
			}

			var parameter = Signature.Parameters[index];
			if (argument.ParameterOrdinal != ReceiverParameterCount + index || !parameter.Type.Equals(argument.ParameterType)
				|| argument.PassingMode != parameter.PassingMode)
				return false;

			if (index < WrittenArgumentCount)
			{
				if (argument.Default is not null || argument.Origin.DefaultParameter is not null)
					return false;
			}
			else if (argument.Default is null || argument.Default != parameter.Default || !argument.Default.HasValidPayload()
				|| argument.Origin.DefaultParameter != argument.ParameterOrdinal)
			{
				return false;
			}
		}

		return true;
	}
}
