using System.Collections.Immutable;
using Cvolo.Analysis.Semantics;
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
	BoundDefaultArgument? Default, HirArgumentConversion? Conversion);

/// <summary>
/// Frozen source-to-parameter conversion, without a revision-local symbol or
/// syntax reference. Target-typed values and canonical defaults are produced
/// directly in their selected parameter type.
/// </summary>
internal sealed record HirArgumentConversion(CallArgumentConversionKind Kind, TypeIdentity? Source, TypeIdentity? Target);

internal enum HirReceiverKind
{
	Unclassified,
	ExplicitValue,
	ImplicitThis,
	ConstructorDestination,
	DelegatingDestination
}

/// <summary>
/// Receiver source facts captured by the resolver that adjusted the argument
/// vector. StoragePath is a compatibility address spelling, not a local ID.
/// Unknown sources remain explicit instead of claiming a capability proof.
/// </summary>
internal sealed record HirReceiverSource(HirReceiverKind Kind, TypeIdentity? Type, bool? IsMutable, string? StoragePath)
{
	/// <summary>
	/// The declaration slot selected when the receiver is a field lifted into
	/// an extension scope. The enclosing reference controls actual access.
	/// </summary>
	internal (TypeIdentity Owner, TypeIdentity Type, int Ordinal)? ReceiverField { get; init; }

	/// <summary>
	/// Distinguishes selection through a parameter's materialized witnesses
	/// from ordinary member discovery. An empty evidence list is incomplete
	/// and cannot be admitted as a concrete constrained HIR invocation.
	/// </summary>
	internal bool UsesConstraintWitness { get; init; }
	internal ImmutableArray<HirConstraintWitness> ConstraintWitnesses { get; init; } = [];
}

/// <summary>
/// Closed semantic identities of the selected structural requirement,
/// its implementation, and its defining default when applicable.
/// </summary>
internal sealed record HirConstraintWitness(TypeIdentity Subject, TypeIdentity Protocol, TypeIdentity Requirement,
	TypeIdentity Implementation, TypeIdentity? DefaultDeclaration);

/// <summary>
/// The selected receiver parameter and available source capability. The
/// storage address and ownership proof are obligations of body HIR/MIR.
/// </summary>
internal sealed record HirReceiver(TypeIdentity ParameterType, HirPassingMode PassingMode, HirOrigin Origin, HirReceiverSource Source);

/// <summary>
/// Immutable selection shared by scalar HIR, checked Result and the legacy
/// executable adapter. Signature parameters are the declared arguments only.
/// Receiver requirements and captured source capability accompany argument
/// conversions. Ownership proof and evaluation operations remain body obligations.
/// </summary>
internal sealed record HirCallSelection(HirSignature Signature, CallableKind Kind, int ReceiverParameterCount, bool IsDelegate,
	bool IsNative, bool IsVariadic, int WrittenArgumentCount, ImmutableArray<HirCallArgument> Arguments, HirReceiver? Receiver = null)
{
	/// <summary>
	/// Compiler operation selected from the declaration marker, never from
	/// the spelling of the source call.
	/// </summary>
	internal HirIntrinsicSelection? Intrinsic { get; init; }

	/// <summary>
	/// The exact declaration selected for a delegate stored in a global slot.
	/// </summary>
	internal HirGlobalStorage? DelegateGlobal { get; init; }

	/// <summary>
	/// A safe call to a source-defined export uses the native ABI but does
	/// not acquire the unsafe caller contract of a foreign invocation.
	/// </summary>
	internal bool IsSafeExportCall { get; init; }

	/// <summary>
	/// A call to a validated safe imported library binding uses the native
	/// ABI without granting raw unsafe caller authority.
	/// </summary>
	internal bool IsSafeNativeImport { get; init; }

	/// <summary>
	/// A validated plain extern declaration uses the C calling convention
	/// without an imported library attribute; safe calls remain permitted
	/// including variadic declarations such as printf.
	/// </summary>
	internal bool IsSafeStandaloneExtern { get; init; }

	/// <summary>
	/// Snapshot revision of the overload query that produced this selection.
	/// The publication boundary rejects missing or stale query evidence.
	/// </summary>
	internal HirSnapshotRevision? QueryRevision { get; init; }

	internal bool IsValid()
	{
		if (ReceiverParameterCount is < 0 or > 1 || IsDelegate && ReceiverParameterCount != 0
			|| IsSafeExportCall && (!IsNative || IsDelegate || IsVariadic || Kind != CallableKind.Free || ReceiverParameterCount != 0)
			|| IsSafeNativeImport && (IsSafeExportCall || !IsNative || IsDelegate || IsVariadic || Kind != CallableKind.Free || ReceiverParameterCount != 0)
			|| IsSafeStandaloneExtern && (IsSafeExportCall || !IsNative || IsDelegate || Kind != CallableKind.Free || ReceiverParameterCount != 0)
			|| DelegateGlobal is { } global && (!IsDelegate || !global.Type.Equals(Signature.Callable))
			|| Kind == CallableKind.Associated && ReceiverParameterCount != 0
			|| (ReceiverParameterCount == 1) != (Receiver is not null)
			|| WrittenArgumentCount < 0 || WrittenArgumentCount > Arguments.Length
			|| Arguments.Length < Signature.Parameters.Length || !IsVariadic && Arguments.Length != Signature.Parameters.Length)
			return false;

		if (Receiver is { } receiver)
		{
			var source = receiver.Source;
			if (receiver.Origin is not (HirWrittenOrigin or HirGeneratedOrigin) || receiver.Origin.DefaultParameter is not null
				|| receiver.PassingMode == HirPassingMode.Variadic
				|| (source.Kind == HirReceiverKind.Unclassified) != (source.Type is null)
				|| (source.Type is null) != (source.IsMutable is null)
				|| (source.Kind is HirReceiverKind.ExplicitValue or HirReceiverKind.ImplicitThis) != (source.StoragePath is not null)
				|| (source.Kind is HirReceiverKind.ConstructorDestination or HirReceiverKind.DelegatingDestination) && source.IsMutable != true
				|| source.ReceiverField is { } field && (source.Kind != HirReceiverKind.ExplicitValue || field.Ordinal < 0 || !field.Type.Equals(source.Type))
				|| source.UsesConstraintWitness && source.Kind != HirReceiverKind.ExplicitValue
				|| !source.UsesConstraintWitness && !source.ConstraintWitnesses.IsEmpty
				|| source.ConstraintWitnesses.Any(witness => !witness.Implementation.Equals(Signature.Callable)
					|| witness.Subject.IsDependent || witness.Protocol.IsDependent || witness.Requirement.IsDependent
					|| witness.DefaultDeclaration is { IsDependent: true }))
				return false;
		}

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
					|| argument.Default is not null || argument.Origin is not (HirWrittenOrigin or HirGeneratedOrigin))
					return false;

				continue;
			}

			var parameter = Signature.Parameters[index];
			if (argument.ParameterOrdinal != ReceiverParameterCount + index || !parameter.Type.Equals(argument.ParameterType)
				|| argument.PassingMode != parameter.PassingMode)
				return false;

			if (index < WrittenArgumentCount)
			{
				if (argument.Default is not null || argument.Origin is not (HirWrittenOrigin or HirGeneratedOrigin))
					return false;
			}
			else if (argument.Default is null || argument.Default != parameter.Default || !argument.Default.HasValidPayload()
				|| argument.Origin is not HirDefaultedOrigin defaulted
				|| defaulted.ParameterOrdinal != argument.ParameterOrdinal
				|| defaulted.ParameterOrdinal < 0
				|| defaulted.ParameterOrigin is not HirWrittenOrigin
				|| defaulted.CallOrigin is not HirWrittenOrigin
				|| Equals(defaulted.ParameterOrigin, defaulted.CallOrigin))
			{
				return false;
			}
		}

		return true;
	}
}
