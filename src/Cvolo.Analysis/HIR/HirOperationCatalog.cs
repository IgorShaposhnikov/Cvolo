using System.Collections.Immutable;
using System.Reflection;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Semantic role played by one operation operand reference in the closed catalog.
/// </summary>
internal enum HirOperandRole
{
	/// <summary>
	/// The operand is a general data input or child operation.
	/// </summary>
	Operand,

	/// <summary>
	/// The operand supplies the condition evaluated by structured control.
	/// </summary>
	Condition,

	/// <summary>
	/// The operand is the region executed when a condition holds.
	/// </summary>
	ThenBranch,

	/// <summary>
	/// The operand is the region executed when a condition fails.
	/// </summary>
	ElseBranch,

	/// <summary>
	/// The operand addresses storage rather than producing a loaded value.
	/// </summary>
	Place,

	/// <summary>
	/// The operand supplies the receiver of a call or member access.
	/// </summary>
	Receiver,

	/// <summary>
	/// The operand names a target region, local, or dispatch destination.
	/// </summary>
	Target,

	/// <summary>
	/// The operand identifies a local storage slot.
	/// </summary>
	Local,

	/// <summary>
	/// The operand identifies a lexical region.
	/// </summary>
	Region,

	/// <summary>
	/// The operand is one element of an ordered child sequence.
	/// </summary>
	Sequence
}

/// <summary>
/// Descriptor for one child reference declared by a catalog operation.
/// </summary>
internal sealed record HirOperandRoleSpec(string PropertyName, HirOperandRole Role, bool IsOptional, bool IsSequence);

/// <summary>
/// Closed-catalog metadata for one concrete HIR operation type. The metadata
/// identifies result semantics, children, payload fields, lowering authority,
/// structural verification owner and required obligations before execution.
/// </summary>
internal sealed record HirOperationDescriptor(
	Type OperationType,
	HirValueCategory ResultCategory,
	ImmutableArray<HirOperandRoleSpec> ChildRoles,
	ImmutableArray<string> PayloadFields,
	string LoweringHandler,
	string StructuralVerifier,
	ImmutableArray<HirObligationKind> RequiredObligations,
	HirDischargePhase DischargePhase)
{
	/// <summary>
	/// Closed rule identity that must construct this operation during MIR lowering.
	/// </summary>
	internal string MirConstructionRule { get; init; } = string.Empty;

	/// <summary>
	/// Analysis obligation that must be discharged before this operation is executable.
	/// </summary>
	internal string RequiredAnalysisObligation { get; init; } = string.Empty;
}

/// <summary>
/// Closed operation vocabulary registry. Unknown concrete operation types,
/// malformed descriptors and missing catalog metadata are rejected rather
/// than admitted through a permissive category fallback.
/// </summary>
internal static class HirOperationCatalog
{
	private static readonly ImmutableDictionary<Type, HirOperationDescriptor> _descriptors = Build();

	/// <summary>
	/// Looks up catalog metadata for a concrete operation type.
	/// </summary>
	internal static bool TryGetDescriptor(Type operationType, out HirOperationDescriptor descriptor)
	{
		ArgumentNullException.ThrowIfNull(operationType);

		if (_descriptors.TryGetValue(operationType, out var found))
		{
			descriptor = found;

			return true;
		}

		descriptor = null!;

		return false;
	}

	/// <summary>
	/// Looks up catalog metadata for an instantiated operation's concrete type.
	/// </summary>
	internal static bool TryGetDescriptor(HirOperation operation, out HirOperationDescriptor descriptor)
	{
		ArgumentNullException.ThrowIfNull(operation);

		return TryGetDescriptor(operation.GetType(), out descriptor);
	}

	/// <summary>
	/// Checks that a descriptor carries every required catalog rule, role, and
	/// obligation invariant before it can be registered.
	/// </summary>
	internal static bool IsWellFormed(HirOperationDescriptor? descriptor)
	{
		if (descriptor is null)
		{
			return false;
		}

		if (descriptor.OperationType is null)
		{
			return false;
		}

		var operationType = descriptor.OperationType;
		var typeName = operationType.Name;

		if (operationType == typeof(HirOperation))
		{
			return false;
		}

		if (!operationType.IsSubclassOf(typeof(HirOperation)))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(typeName))
		{
			return false;
		}

		if (descriptor.ResultCategory == HirValueCategory.Unset)
		{
			return false;
		}

		if (descriptor.ChildRoles.IsDefault)
		{
			return false;
		}

		if (descriptor.PayloadFields.IsDefault)
		{
			return false;
		}

		if (!string.Equals(descriptor.LoweringHandler, $"mir.lower.{typeName}", StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(descriptor.StructuralVerifier, $"hir.verify.{typeName}", StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(descriptor.MirConstructionRule, $"mir.construct.{typeName}", StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(descriptor.RequiredAnalysisObligation, $"analysis.hir.{typeName}", StringComparison.Ordinal))
		{
			return false;
		}

		if (descriptor.RequiredObligations.IsDefaultOrEmpty)
		{
			return false;
		}

		if (descriptor.DischargePhase == HirDischargePhase.Unset)
		{
			return false;
		}

		if (descriptor.ChildRoles.Any(role => role is null || string.IsNullOrWhiteSpace(role.PropertyName)))
		{
			return false;
		}

		if (descriptor.PayloadFields.Any(string.IsNullOrWhiteSpace))
		{
			return false;
		}

		var obligations = new HashSet<HirObligationKind>();

		foreach (var obligation in descriptor.RequiredObligations)
		{
			if (!Enum.IsDefined(obligation))
			{
				return false;
			}

			var added = obligations.Add(obligation);
			if (!added)
			{
				return false;
			}
		}

		return obligations.Count != 0;
	}

	/// <summary>
	/// Returns all descriptor metadata ordered by full operation type name.
	/// </summary>
	internal static ImmutableArray<HirOperationDescriptor> All()
	{
		return [.. _descriptors.Values.OrderBy(descriptor => descriptor.OperationType.FullName, StringComparer.Ordinal)];
	}

	/// <summary>
	/// Builds the immutable registry of all concrete HIR operation descriptors.
	/// </summary>
	private static ImmutableDictionary<Type, HirOperationDescriptor> Build()
	{
		var builder = ImmutableDictionary.CreateBuilder<Type, HirOperationDescriptor>();
		RegisterValue(builder, typeof(HirInteger));
		RegisterValue(builder, typeof(HirBoolean));
		RegisterValue(builder, typeof(HirFloating));
		RegisterValue(builder, typeof(HirCharacter));
		RegisterValue(builder, typeof(HirString));
		RegisterValue(builder, typeof(HirTypeDescriptor));
		RegisterValue(builder, typeof(HirStringComparison));
		RegisterValue(builder, typeof(HirStringConcatenation));
		RegisterValue(builder, typeof(HirStringView));
		RegisterValue(builder, typeof(HirLayoutConstant));
		RegisterValue(builder, typeof(HirDefault));
		RegisterValue(builder, typeof(HirFormDefault));
		RegisterValue(builder, typeof(HirLocalReference));
		RegisterValue(builder, typeof(HirOwnedMove));
		RegisterValue(builder, typeof(HirIsLive));
		RegisterValue(builder, typeof(HirIntegerConversion));
		RegisterValue(builder, typeof(HirFloatingConversion));
		RegisterValue(builder, typeof(HirUnary));
		RegisterValue(builder, typeof(HirMutation));
		RegisterValue(builder, typeof(HirBinary));
		RegisterValue(builder, typeof(HirUserBinary));
		RegisterValue(builder, typeof(HirUserUnary));
		RegisterValue(builder, typeof(HirEnumUnary));
		RegisterValue(builder, typeof(HirConditional));
		RegisterValue(builder, typeof(HirCoalesce));
		RegisterValue(builder, typeof(HirOptionValue));
		RegisterValue(builder, typeof(HirOptionPayload));
		RegisterValue(builder, typeof(HirOptionalChain));
		RegisterValue(builder, typeof(HirEnumValue));
		RegisterValue(builder, typeof(HirResultValue));
		RegisterValue(builder, typeof(HirUnionValue));
		RegisterValue(builder, typeof(HirRawUnionValue));
		RegisterValue(builder, typeof(HirVariantTest));
		RegisterValue(builder, typeof(HirCatchValue));
		RegisterValue(builder, typeof(HirCall));
		RegisterValue(builder, typeof(HirInlineAsm));
		RegisterValue(builder, typeof(HirFunctionDelegate));
		RegisterValue(builder, typeof(HirBoundMethodDelegate));
		RegisterValue(builder, typeof(HirNativeFunctionAddress));
		RegisterValue(builder, typeof(HirLambda));
		RegisterValue(builder, typeof(HirSliceFromArray));
		RegisterValue(builder, typeof(HirSliceLength));
		RegisterValue(builder, typeof(HirStringLength));
		RegisterValue(builder, typeof(HirStringClone));
		RegisterValue(builder, typeof(HirStringAsCString));
		RegisterValue(builder, typeof(HirStringAsUtf8Pointer));
		RegisterValue(builder, typeof(HirStringTryAsCString));
		RegisterValue(builder, typeof(HirStringByteView));
		RegisterValue(builder, typeof(HirStringScalarAt));
		RegisterValue(builder, typeof(HirStringInterpolation));
		RegisterValue(builder, typeof(HirRawAddress));
		RegisterValue(builder, typeof(HirRawNull));
		RegisterValue(builder, typeof(HirRawCast));
		RegisterValue(builder, typeof(HirRawBinary));
		RegisterValue(builder, typeof(HirLoad));
		RegisterValue(builder, typeof(HirBorrow));
		RegisterValue(builder, typeof(HirReferenceQualification));
		RegisterValue(builder, typeof(HirStructValue));
		RegisterValue(builder, typeof(HirArrayValue));
		RegisterValue(builder, typeof(HirArrayReplication));

		RegisterPlace(builder, typeof(HirLocalPlace));
		RegisterPlace(builder, typeof(HirGlobalPlace));
		RegisterPlace(builder, typeof(HirConstructionPlace));
		RegisterPlace(builder, typeof(HirFieldPlace));
		RegisterPlace(builder, typeof(HirUnionPayloadPlace));
		RegisterPlace(builder, typeof(HirRawUnionFieldPlace));
		RegisterPlace(builder, typeof(HirIndexPlace));
		RegisterPlace(builder, typeof(HirSliceIndexPlace));
		RegisterPlace(builder, typeof(HirRawIndexPlace));
		RegisterPlace(builder, typeof(HirRawDereferencePlace));
		RegisterPlace(builder, typeof(HirDereferencePlace));

		RegisterUpdate(builder, typeof(HirAssignment));
		RegisterUpdate(builder, typeof(HirOwnedReplace));
		RegisterUpdate(builder, typeof(HirOwnedExternalStore));
		RegisterUpdate(builder, typeof(HirUnionStore));
		RegisterUpdate(builder, typeof(HirCompoundAssignment));

		RegisterStorage(builder, typeof(HirDeclaration));
		RegisterStorage(builder, typeof(HirHeapDeclaration));

		RegisterControl(builder, typeof(HirCatchDiscard));
		RegisterControl(builder, typeof(HirTryStep));
		RegisterControl(builder, typeof(HirTry));
		RegisterControl(builder, typeof(HirBlock));
		RegisterControl(builder, typeof(HirDefer));
		RegisterControl(builder, typeof(HirIf));
		RegisterControl(builder, typeof(HirSwitch));
		RegisterControl(builder, typeof(HirWhile));
		RegisterControl(builder, typeof(HirFor));
		RegisterControl(builder, typeof(HirForeach));
		RegisterControl(builder, typeof(HirJump));
		RegisterControl(builder, typeof(HirReturn));
		RegisterControl(builder, typeof(HirConsoleFormat));
		RegisterControl(builder, typeof(HirFormatterWrite));
		RegisterControl(builder, typeof(HirExpressionStatement));

		RegisterCleanup(builder, typeof(HirDiscard));

		return builder.ToImmutable();
	}

	/// <summary>
	/// Registers a pure value operation descriptor.
	/// </summary>
	private static void RegisterValue(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type)
	{
		Add(builder, type, HirValueCategory.Value, HirDischargePhase.Selection);
	}

	/// <summary>
	/// Registers a place operation descriptor.
	/// </summary>
	private static void RegisterPlace(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type)
	{
		Add(builder, type, HirValueCategory.Place, HirDischargePhase.Selection);
	}

	/// <summary>
	/// Registers an update operation descriptor.
	/// </summary>
	private static void RegisterUpdate(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type)
	{
		Add(builder, type, HirValueCategory.Update, HirDischargePhase.Ownership);
	}

	/// <summary>
	/// Registers a storage operation descriptor.
	/// </summary>
	private static void RegisterStorage(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type)
	{
		Add(builder, type, HirValueCategory.Storage, HirDischargePhase.Ownership);
	}

	/// <summary>
	/// Registers a structured control operation descriptor.
	/// </summary>
	private static void RegisterControl(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type)
	{
		Add(builder, type, HirValueCategory.Control, HirDischargePhase.Flow);
	}

	/// <summary>
	/// Registers a cleanup operation descriptor.
	/// </summary>
	private static void RegisterCleanup(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type)
	{
		Add(builder, type, HirValueCategory.Cleanup, HirDischargePhase.Completion);
	}

	/// <summary>
	/// Describes and registers one operation type, rejecting duplicate or malformed entries.
	/// </summary>
	private static void Add(ImmutableDictionary<Type, HirOperationDescriptor>.Builder builder, Type type,
		HirValueCategory category, HirDischargePhase phase)
	{
		var descriptor = Describe(type, category, phase);
		if (!IsWellFormed(descriptor))
		{
			throw new InvalidOperationException($"The HIR operation catalog cannot register '{type.Name}'.");
		}

		var added = builder.TryAdd(type, descriptor);
		if (!added)
		{
			throw new InvalidOperationException($"The HIR operation catalog cannot register '{type.Name}'.");
		}
	}

	/// <summary>
	/// Inspects an operation type's declared properties and builds its catalog descriptor.
	/// </summary>
	private static HirOperationDescriptor Describe(Type type, HirValueCategory category, HirDischargePhase phase)
	{
		var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
			.Where(property => property.GetMethod is not null && property.Name != "EqualityContract")
			.OrderBy(property => property.Name, StringComparer.Ordinal)
			.ToArray();
		var children = ImmutableArray.CreateBuilder<HirOperandRoleSpec>();
		var payload = ImmutableArray.CreateBuilder<string>();

		foreach (var property in properties)
		{
			if (property.Name is "Id" or "Origin")
			{
				continue;
			}

			if (TryGetChildSpec(property, out var child))
			{
				children.Add(child);

				continue;
			}

			if (property.PropertyType != typeof(TypeIdentity) && property.PropertyType != typeof(HirSignature))
			{
				payload.Add(property.Name);
			}
		}

		var obligations = ImmutableArray.CreateBuilder<HirObligationKind>();
		obligations.Add(HirObligationKind.OperandDefined);
		obligations.Add(HirObligationKind.ResultTyped);
		obligations.Add(HirObligationKind.OriginBound);
		obligations.Add(HirObligationKind.SafetyChecked);

		if (category is HirValueCategory.Place or HirValueCategory.Update or HirValueCategory.Storage)
		{
			obligations.Add(HirObligationKind.ScopeValid);
		}

		if (category is HirValueCategory.Update or HirValueCategory.Cleanup)
		{
			obligations.Add(HirObligationKind.TransferChecked);
		}

		if (category is HirValueCategory.Update or HirValueCategory.Storage or HirValueCategory.Cleanup)
		{
			obligations.Add(HirObligationKind.CleanupScheduled);
		}

		if (category == HirValueCategory.Control)
		{
			obligations.Add(HirObligationKind.ControlClosed);
		}

		return new HirOperationDescriptor(type, category, children.ToImmutable(), payload.ToImmutable(),
			$"mir.lower.{type.Name}", $"hir.verify.{type.Name}", obligations.ToImmutable(), phase)
		{
			MirConstructionRule = $"mir.construct.{type.Name}",
			RequiredAnalysisObligation = $"analysis.hir.{type.Name}"
		};
	}

	/// <summary>
	/// Recognizes one declared property as a child operation, local, or region operand.
	/// </summary>
	private static bool TryGetChildSpec(PropertyInfo property, out HirOperandRoleSpec spec)
	{
		var propertyType = property.PropertyType;
		var nullableUnderlying = Nullable.GetUnderlyingType(propertyType);
		var isNullable = nullableUnderlying is not null;
		var underlying = nullableUnderlying ?? propertyType;
		var isSequence = false;

		if (underlying.IsGenericType && underlying.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
		{
			isSequence = true;
			underlying = underlying.GetGenericArguments()[0];
		}

		if (underlying == typeof(HirOperationId))
		{
			var role = property.Name switch
			{
				"Condition" => HirOperandRole.Condition,
				"Then" => HirOperandRole.ThenBranch,
				"Else" => HirOperandRole.ElseBranch,
				"Place" or "PlaceOperand" => HirOperandRole.Place,
				"Receiver" or "ReceiverPlace" => HirOperandRole.Receiver,
				"Target" => HirOperandRole.Target,
				_ => isSequence ? HirOperandRole.Sequence : HirOperandRole.Operand
			};
			spec = new HirOperandRoleSpec(property.Name, role, isNullable, isSequence);

			return true;
		}

		if (underlying == typeof(HirLocalId))
		{
			spec = new HirOperandRoleSpec(property.Name, HirOperandRole.Local, isNullable, isSequence);

			return true;
		}

		if (underlying == typeof(HirRegionId))
		{
			spec = new HirOperandRoleSpec(property.Name, HirOperandRole.Region, isNullable, isSequence);

			return true;
		}

		spec = null!;

		return false;
	}
}
