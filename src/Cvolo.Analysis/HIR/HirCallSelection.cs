using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Semantics;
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
	BoundDefaultArgument? Default, HirArgumentConversion? Conversion);

/// <summary>
/// Frozen source-to-parameter conversion, without a revision-local symbol or
/// syntax reference. Target-typed values and canonical defaults are produced
/// directly in their selected parameter type.
/// </summary>
internal sealed record HirArgumentConversion(CallArgumentConversionKind Kind, TypeIdentity? Source, TypeIdentity? Target);

/// <summary>
/// Immutable selection shared by scalar HIR, checked Result and the legacy
/// executable adapter. Signature parameters are the declared arguments only.
/// Receiver position and admitted argument conversions are fixed here; receiver
/// capability, ownership proof and evaluation operations are not completed body HIR.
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
			if (argument.Conversion is { } conversion)
			{
				var producedInTarget = conversion.Kind is CallArgumentConversionKind.TargetTypedCallable or CallArgumentConversionKind.DefaultMaterialization;
				if (!Equals(conversion.Target, argument.ParameterType)
					|| producedInTarget != (conversion.Source is null)
					|| conversion.Kind == CallArgumentConversionKind.Identity && !Equals(conversion.Source, conversion.Target)
					|| (conversion.Kind == CallArgumentConversionKind.DefaultMaterialization) != (argument.Default is not null)
					|| (conversion.Kind == CallArgumentConversionKind.Variadic) != (argument.ParameterOrdinal is null))
					return false;
			}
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
