using System.Collections.Immutable;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Parameter passing mode of one selected call argument.
/// </summary>
internal enum HirPassingMode
{
	/// <summary>
	/// The argument is passed by value.
	/// </summary>
	Value,

	/// <summary>
	/// The argument is passed as a read-only reference.
	/// </summary>
	ReadOnlyReference,

	/// <summary>
	/// The argument is passed as a mutable reference.
	/// </summary>
	MutableReference,

	/// <summary>
	/// The argument is passed as a raw pointer.
	/// </summary>
	RawPointer,

	/// <summary>
	/// The argument is one trailing variadic operand without a declared parameter.
	/// </summary>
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
/// Classification of the selected receiver source.
/// </summary>
internal enum HirReceiverKind
{
	/// <summary>
	/// The receiver source is not yet classified and carries no capability facts.
	/// </summary>
	Unclassified,

	/// <summary>
	/// The receiver is a written explicit value expression.
	/// </summary>
	ExplicitValue,

	/// <summary>
	/// The receiver is the implicit this value of an instance member.
	/// </summary>
	ImplicitThis,

	/// <summary>
	/// The receiver identifies the fresh destination of a constructor call.
	/// </summary>
	ConstructorDestination,

	/// <summary>
	/// The receiver identifies the destination supplied by a delegating constructor.
	/// </summary>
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

	/// <summary>
	/// The materialized constraint witnesses captured for the receiver parameter.
	/// </summary>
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

	/// <summary>
	/// Checks that the selection carries a consistent receiver, call shape,
	/// conversion set, and argument vector before it is admitted to HIR.
	/// </summary>
	internal bool IsValid()
	{
		if (!HasValidConfiguration())
		{
			return false;
		}

		if (!HasValidReceiver())
		{
			return false;
		}

		return AreArgumentsValid();
	}

	/// <summary>
	/// Validates call flags, receiver counts, declared argument counts, and the
	/// compatibility association between those fields.
	/// </summary>
	private bool HasValidConfiguration()
	{
		if (ReceiverParameterCount is < 0 or > 1)
		{
			return false;
		}

		if (IsDelegate && ReceiverParameterCount != 0)
		{
			return false;
		}

		if (IsSafeExportCall && !HasFreeNativeCallShape())
		{
			return false;
		}

		if (IsSafeNativeImport)
		{
			if (IsSafeExportCall || !HasFreeNativeCallShape())
			{
				return false;
			}
		}

		if (IsSafeStandaloneExtern)
		{
			if (IsSafeExportCall || !HasStandaloneExternShape())
			{
				return false;
			}
		}

		if (DelegateGlobal is { } global)
		{
			if (!IsDelegate)
			{
				return false;
			}

			if (!global.Type.Equals(Signature.Callable))
			{
				return false;
			}
		}

		if (Kind == CallableKind.Associated && ReceiverParameterCount != 0)
		{
			return false;
		}

		if ((ReceiverParameterCount == 1) != (Receiver is not null))
		{
			return false;
		}

		if (WrittenArgumentCount < 0)
		{
			return false;
		}

		if (WrittenArgumentCount > Arguments.Length)
		{
			return false;
		}

		if (Arguments.Length < Signature.Parameters.Length)
		{
			return false;
		}

		if (!IsVariadic && Arguments.Length != Signature.Parameters.Length)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Checks the free-function native call shape required by safe export and
	/// safe imported calls.
	/// </summary>
	private bool HasFreeNativeCallShape()
	{
		if (!IsNative)
		{
			return false;
		}

		if (IsDelegate)
		{
			return false;
		}

		if (IsVariadic)
		{
			return false;
		}

		if (Kind != CallableKind.Free)
		{
			return false;
		}

		return ReceiverParameterCount == 0;
	}

	/// <summary>
	/// Checks the native call shape permitted for a safe standalone extern,
	/// which may be variadic.
	/// </summary>
	private bool HasStandaloneExternShape()
	{
		if (!IsNative)
		{
			return false;
		}

		if (IsDelegate)
		{
			return false;
		}

		if (Kind != CallableKind.Free)
		{
			return false;
		}

		return ReceiverParameterCount == 0;
	}

	/// <summary>
	/// Validates the selected receiver origin, capability facts, and constraint
	/// witnesses when a receiver is present.
	/// </summary>
	private bool HasValidReceiver()
	{
		if (Receiver is not { } receiver)
		{
			return true;
		}

		var source = receiver.Source;

		if (receiver.Origin is not (HirWrittenOrigin or HirGeneratedOrigin))
		{
			return false;
		}

		if (receiver.Origin.DefaultParameter is not null)
		{
			return false;
		}

		if (receiver.PassingMode == HirPassingMode.Variadic)
		{
			return false;
		}

		if ((source.Kind == HirReceiverKind.Unclassified) != (source.Type is null))
		{
			return false;
		}

		if ((source.Type is null) != (source.IsMutable is null))
		{
			return false;
		}

		if ((source.Kind is HirReceiverKind.ExplicitValue or HirReceiverKind.ImplicitThis) != (source.StoragePath is not null))
		{
			return false;
		}

		if (source.Kind is HirReceiverKind.ConstructorDestination or HirReceiverKind.DelegatingDestination)
		{
			if (source.IsMutable != true)
			{
				return false;
			}
		}

		if (source.ReceiverField is { } field)
		{
			if (source.Kind != HirReceiverKind.ExplicitValue)
			{
				return false;
			}

			if (field.Ordinal < 0)
			{
				return false;
			}

			if (!field.Type.Equals(source.Type))
			{
				return false;
			}
		}

		if (source.UsesConstraintWitness && source.Kind != HirReceiverKind.ExplicitValue)
		{
			return false;
		}

		if (!source.UsesConstraintWitness && !source.ConstraintWitnesses.IsEmpty)
		{
			return false;
		}

		return !source.ConstraintWitnesses.Any(HasInvalidConstraintWitness);
	}

	/// <summary>
	/// Checks whether one captured constraint witness names a different
	/// callable or depends on unresolved substitution.
	/// </summary>
	private bool HasInvalidConstraintWitness(HirConstraintWitness witness)
	{
		if (!witness.Implementation.Equals(Signature.Callable))
		{
			return true;
		}

		if (witness.Subject.IsDependent)
		{
			return true;
		}

		if (witness.Protocol.IsDependent)
		{
			return true;
		}

		if (witness.Requirement.IsDependent)
		{
			return true;
		}

		return witness.DefaultDeclaration is { IsDependent: true };
	}

	/// <summary>
	/// Validates every argument against its conversion, declared parameter, or
	/// variadic tail position.
	/// </summary>
	private bool AreArgumentsValid()
	{
		for (var index = 0; index < Arguments.Length; index++)
		{
			var argument = Arguments[index];
			if (argument.Conversion is { } conversion)
			{
				if (!IsValidConversion(argument, conversion))
				{
					return false;
				}
			}

			if (index >= Signature.Parameters.Length)
			{
				if (!IsValidVariadicTailArgument(argument, index))
				{
					return false;
				}

				continue;
			}

			var parameter = Signature.Parameters[index];
			if (!IsValidParameterArgument(argument, parameter, index))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Validates the frozen conversion facts attached to one call argument.
	/// </summary>
	private static bool IsValidConversion(HirCallArgument argument, HirArgumentConversion conversion)
	{
		var producedInTarget = conversion.Kind is CallArgumentConversionKind.TargetTypedCallable
			or CallArgumentConversionKind.DefaultMaterialization;

		if (!Equals(conversion.Target, argument.ParameterType))
		{
			return false;
		}

		if (producedInTarget != (conversion.Source is null))
		{
			return false;
		}

		if (conversion.Kind == CallArgumentConversionKind.Identity && !Equals(conversion.Source, conversion.Target))
		{
			return false;
		}

		if ((conversion.Kind == CallArgumentConversionKind.DefaultMaterialization) != (argument.Default is not null))
		{
			return false;
		}

		if ((conversion.Kind == CallArgumentConversionKind.Variadic) != (argument.ParameterOrdinal is null))
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Validates one trailing argument beyond the declared signature parameters.
	/// </summary>
	private bool IsValidVariadicTailArgument(HirCallArgument argument, int index)
	{
		if (!IsVariadic)
		{
			return false;
		}

		if (index >= WrittenArgumentCount)
		{
			return false;
		}

		if (argument.PassingMode != HirPassingMode.Variadic)
		{
			return false;
		}

		if (argument.ParameterOrdinal is not null)
		{
			return false;
		}

		if (argument.ParameterType is not null)
		{
			return false;
		}

		if (argument.Default is not null)
		{
			return false;
		}

		return argument.Origin is HirWrittenOrigin or HirGeneratedOrigin;
	}

	/// <summary>
	/// Validates one argument bound to a declared parameter ordinal, including
	/// the omitted-default distinction for trailing parameters.
	/// </summary>
	private bool IsValidParameterArgument(HirCallArgument argument, HirParameter parameter, int index)
	{
		if (argument.ParameterOrdinal != ReceiverParameterCount + index)
		{
			return false;
		}

		if (!parameter.Type.Equals(argument.ParameterType))
		{
			return false;
		}

		if (argument.PassingMode != parameter.PassingMode)
		{
			return false;
		}

		if (index < WrittenArgumentCount)
		{
			if (argument.Default is not null)
			{
				return false;
			}

			return argument.Origin is HirWrittenOrigin or HirGeneratedOrigin;
		}

		return IsValidDefaultedArgument(argument, parameter);
	}

	/// <summary>
	/// Validates an omitted trailing argument against the selected default and
	/// its written parameter and call origins.
	/// </summary>
	private static bool IsValidDefaultedArgument(HirCallArgument argument, HirParameter parameter)
	{
		if (argument.Default is null)
		{
			return false;
		}

		if (argument.Default != parameter.Default)
		{
			return false;
		}

		if (!argument.Default.HasValidPayload())
		{
			return false;
		}

		if (argument.Origin is not HirDefaultedOrigin defaulted)
		{
			return false;
		}

		if (defaulted.ParameterOrdinal != argument.ParameterOrdinal)
		{
			return false;
		}

		if (defaulted.ParameterOrdinal < 0)
		{
			return false;
		}

		if (defaulted.ParameterOrigin is not HirWrittenOrigin)
		{
			return false;
		}

		if (defaulted.CallOrigin is not HirWrittenOrigin)
		{
			return false;
		}

		return !Equals(defaulted.ParameterOrigin, defaulted.CallOrigin);
	}
}
