using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	/// <summary>
	/// Syntax and symbol references are confined to this revision-local adapter.
	/// The immutable selection can be shared by HIR operations without them.
	/// </summary>
	private sealed record SelectedInvocation(
		object Target,
		HirCallSelection? Selection,
		ImmutableArray<BoundDefaultArgument> Defaults,
		ImmutableArray<ExpressionSyntax> Arguments,
		ImmutableArray<TypeSymbol> ParameterTypes);

	private readonly Dictionary<CallExpressionSyntax, SelectedInvocation> _selectedInvocations = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<CallExpressionSyntax, (FunctionSymbol Target, HirReceiverSource Source)> _selectedReceiverInputs = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Records the receiver that participated in selection, not a second
	/// lookup based on the chosen function's name. Publication consumes the
	/// input only for the same selected symbol and source occurrence.
	/// </summary>
	internal void RecordSelectedReceiver(CallExpressionSyntax call, FunctionSymbol target, HirReceiverSource source)
	{
		_selectedReceiverInputs[call] = (target, source);
	}

	/// <summary>
	/// Publishes the selected direct callable and its effective arguments.
	/// The same entry is constructed by checked query replay and constructor
	/// delegation. Source syntax is never extended by omitted operands.
	/// </summary>
	internal void PublishSelectedCall(CallExpressionSyntax call, FunctionSymbol target, IReadOnlyList<BoundDefaultArgument> defaults, IReadOnlyList<ExpressionSyntax> expressions, IReadOnlyList<TypeSymbol> argumentTypes, HirReceiverSource? receiverSource = null)
	{
		var receiverCount = target.IsAssociated ? 0 : target.DeclaredParameterStart;
		var parameters = target.Parameters.Skip(receiverCount).ToArray();
		var removedReceiverInput = _selectedReceiverInputs.Remove(call, out var captured);
		if (removedReceiverInput)
		{
			if (ReferenceEquals(captured.Target, target))
			{
				receiverSource ??= captured.Source;
			}
		}

		var receiverParameter = receiverCount == 1 ? target.Parameters[0].Type : null;
		var selected = CreateSelectedInvocation(
			call,
			target,
			GetSelectedCallableIdentity(target),
			target.Name,
			target.ReturnType,
			parameters,
			receiverCount,
			target.CallableKind,
			isDelegate: false,
			isNative: target.IsNativeAbi || target.IsExtern || target.IsExported,
			isVariadic: target.IsVariadic,
			defaults,
			expressions,
			argumentTypes,
			receiverParameter,
			receiverSource);
		_selectedInvocations[call] = selected;
		FactsWriter.Calls[call] = target;
	}

	/// <summary>
	/// Publishes a nominal delegate invocation without treating its hidden thunk
	/// context as a source parameter or allowing declaration defaults.
	/// </summary>
	internal void PublishSelectedDelegateCall(CallExpressionSyntax call, DelegateTypeSymbol target, IReadOnlyList<TypeSymbol> argumentTypes, VariableSymbol? global)
	{
		_selectedInvocations[call] = CreateSelectedInvocation(
			call,
			target,
			target.Identity,
			target.Name,
			target.ReturnType,
			target.Parameters,
			0,
			CallableKind.Free,
			isDelegate: true,
			isNative: target.IsNative,
			isVariadic: false,
			[],
			[],
			argumentTypes,
			delegateGlobal: global is null ? null : GetHirGlobalStorage(global));
		FactsWriter.DelegateCalls[call] = target;
	}

	/// <summary>
	/// Creates one immutable invocation record with its optional typed call selection and default bindings.
	/// </summary>
	private SelectedInvocation CreateSelectedInvocation(
		CallExpressionSyntax call,
		object target,
		TypeIdentity identity,
		string name,
		TypeSymbol returnType,
		IReadOnlyList<ParameterSymbol> parameters,
		int receiverCount,
		CallableKind kind,
		bool isDelegate,
		bool isNative,
		bool isVariadic,
		IReadOnlyList<BoundDefaultArgument> defaults,
		IReadOnlyList<ExpressionSyntax> expressions,
		IReadOnlyList<TypeSymbol> argumentTypes,
		TypeSymbol? receiverParameter = null,
		HirReceiverSource? receiverSource = null,
		HirGlobalStorage? delegateGlobal = null)
	{
		if (defaults.Count != expressions.Count)
		{
			throw new ArgumentException("Every omitted value must have a matching compatibility expression.", nameof(expressions));
		}

		ImmutableArray<ExpressionSyntax> arguments = defaults.Count == 0
			? call.Arguments.ToImmutableArray()
			: [.. call.Arguments.Take(call.WrittenArgumentCount), .. expressions];
		var signature = new HirSignature(
			identity,
			name,
			returnType.Identity,
			[.. parameters.Select(CreateSignatureParameter)])
		{
			ReturnArrayState = isNative || isDelegate ? null : AbiPlans.GetOwnershipArrayState(returnType)
		};
		HirCallSelection? selection = null;

		if (CurrentUnit is not null && FileContexts.TryGetValue(CurrentUnit, out var file))
		{
			if (call.Arguments.Count == call.WrittenArgumentCount)
			{
				var operands = ImmutableArray.CreateBuilder<HirCallArgument>(arguments.Length);
				var callOrigin = WrittenOrigin(file.FilePath, call.Span);
				var defaultCallOrigin = WrittenOrigin(file.FilePath, call.ArgumentListSpan);

				for (var index = 0; index < arguments.Length; index++)
				{
					var parameter = index < signature.Parameters.Length ? signature.Parameters[index] : null;
					var declaredParameter = index < parameters.Count ? parameters[index] : null;
					var omitted = index >= call.WrittenArgumentCount;
					int? parameterOrdinal = parameter is null ? null : receiverCount + index;
					HirOrigin origin = omitted
						? HirOrigin.Defaulted(
							ParameterOrigin(target, declaredParameter, defaultCallOrigin),
							defaultCallOrigin,
							parameterOrdinal ?? 0)
						: WrittenOrigin(file.FilePath, arguments[index].Span);
					var defaultArgument = omitted ? defaults[index - call.WrittenArgumentCount] : null;
					var conversion = CaptureArgumentConversion(index, arguments[index], parameter is null ? null : parameters[index].Type, defaultArgument, argumentTypes, target);
					operands.Add(new HirCallArgument(parameterOrdinal, parameter?.Type, parameter?.PassingMode ?? HirPassingMode.Variadic, origin, defaultArgument, conversion));
				}

				var receiver = receiverParameter is null ? null : new HirReceiver(receiverParameter.Identity, PassingMode(receiverParameter),
					callOrigin, receiverSource ?? new HirReceiverSource(HirReceiverKind.Unclassified, null, null, null));
				var candidate = new HirCallSelection(
					signature,
					kind,
					receiverCount,
					isDelegate,
					isNative,
					isVariadic,
					call.WrittenArgumentCount,
					operands.MoveToImmutable(),
					receiver)
				{
					DelegateGlobal = delegateGlobal,
					IsSafeExportCall = IsSafeExportCall(target),
					IsSafeNativeImport = IsSafeNativeImport(target),
					IsSafeStandaloneExtern = IsSafeStandaloneExtern(target),
					QueryRevision = SnapshotRevision,
					Intrinsic = target is FunctionSymbol { IntrinsicName: { } operation } intrinsic
						? new HirIntrinsicSelection(identity, operation, intrinsic.SafetyTier) : null
				};
				if (candidate.IsValid())
				{
					selection = candidate;
				}
			}
		}

		return new SelectedInvocation(
			target,
			selection,
			[.. defaults],
			arguments,
			[.. parameters.Select(parameter => parameter.Type)]);

		// <summary>
		// Builds the frozen signature parameter descriptor for one declared callable parameter.
		// </summary>
		HirParameter CreateSignatureParameter(ParameterSymbol parameter)
		{
			return new HirParameter(parameter.Type.Identity, parameter.DefaultArgument, PassingMode(parameter.Type))
			{
				ArrayState = isNative || isDelegate ? null : AbiPlans.GetOwnershipArrayState(parameter.Type)
			};
		}
	}

	/// <summary>
	/// Determines whether an exported function can be selected as a safe export call without unsafe crossing.
	/// </summary>
	private static bool IsSafeExportCall(object target)
	{
		if (target is not FunctionSymbol { IsExported: true, IsExtern: false, IsNativeAbi: false } exported)
		{
			return false;
		}

		return exported.SafetyTier != SafetyTier.Unsafe;
	}

	/// <summary>
	/// Determines whether an imported native function can be selected as a safe C import call.
	/// </summary>
	private static bool IsSafeNativeImport(object target)
	{
		if (target is not FunctionSymbol { IsExtern: true, IsUnsafeBody: false, IsVariadic: false } imported)
		{
			return false;
		}

		if (imported.SafetyTier != SafetyTier.Safe)
		{
			return false;
		}

		return imported.CallingConvention == "C";
	}

	/// <summary>
	/// Determines whether a standalone extern function can be selected as a safe C call.
	/// </summary>
	private static bool IsSafeStandaloneExtern(object target)
	{
		if (target is not FunctionSymbol { IsExtern: true, IsUnsafeBody: false, LibraryName: null } standalone)
		{
			return false;
		}

		if (standalone.SafetyTier != SafetyTier.Safe)
		{
			return false;
		}

		return standalone.CallingConvention == "C";
	}

	/// <summary>
	/// Locates the written declaration parameter that supplied an omitted
	/// ordinary default. The declaration span belongs to the selected
	/// callable's defining unit, not the caller's lexical position.
	/// </summary>
	internal HirDefaultedOrigin CreateDefaultedArgumentOrigin(object target, ParameterSymbol parameter, HirWrittenOrigin callOrigin, int parameterOrdinal)
	{
		return HirOrigin.Defaulted(ParameterOrigin(target, parameter, callOrigin), callOrigin, parameterOrdinal);
	}

	/// <summary>
	/// Resolves the declaring parameter span origin, falling back to the written call origin when unavailable.
	/// </summary>
	private HirWrittenOrigin ParameterOrigin(object target, ParameterSymbol? parameter, HirWrittenOrigin callOrigin)
	{
		if (parameter?.DeclarationSpan is not { } span)
		{
			return callOrigin;
		}

		if (target is Symbol { DeclaringUnit: { } declaringUnit })
		{
			if (FileContexts.TryGetValue(declaringUnit, out var declaringFile))
			{
				return WrittenOrigin(declaringFile.FilePath, span);
			}
		}

		if (CurrentUnit is not null && FileContexts.TryGetValue(CurrentUnit, out var currentFile))
		{
			if (span.Start >= 0 && span.End <= currentFile.Source.Length)
			{
				return WrittenOrigin(currentFile.FilePath, span);
			}
		}

		return callOrigin;
	}

	/// <summary>
	/// Captures adjustment of the selected argument using the types already
	/// supplied to overload resolution. This does not perform candidate lookup.
	/// Unsupported or erroneous legacy operands carry no conversion fact.
	/// </summary>
	private HirArgumentConversion? CaptureArgumentConversion(int index, ExpressionSyntax expression, TypeSymbol? target,
		BoundDefaultArgument? defaultArgument, IReadOnlyList<TypeSymbol> argumentTypes, object? callable = null)
	{
		if (defaultArgument is not null)
			return new HirArgumentConversion(CallArgumentConversionKind.DefaultMaterialization, null, target?.Identity);

		if (index >= argumentTypes.Count)
			return null;

		var source = argumentTypes[index];

		if (target is null)
			return new HirArgumentConversion(CallArgumentConversionKind.Variadic, source.Identity, null);

		var conversion = CallArgumentSemantics.Classify(target, source, expression, this, callable as FunctionSymbol);
		if (conversion is null)
			return null;

		var sourceIdentityType = conversion.Value.Kind == CallArgumentConversionKind.Borrow && source is PointerTypeSymbol sourceBorrow
			? sourceBorrow.ReferencedType
			: source;
		var sourceIdentity = source == OverloadResolver.DeferredCallableArgument ? null : sourceIdentityType.Identity;

		return new HirArgumentConversion(conversion.Value.Kind, sourceIdentity, target.Identity);
	}

	/// <summary>
	/// Returns the selected semantic conversion for an effective argument.
	/// Backend ABI packing remains separate from this source-level contract.
	/// </summary>
	public CallArgumentConversionKind? GetSelectedCallConversion(CallExpressionSyntax call, int index, TypeSymbol source, TypeSymbol target)
	{
		var selection = GetCallSelection(call);
		if (selection is null || index < 0 || index >= selection.Arguments.Length)
			return null;

		var conversion = selection.Arguments[index].Conversion;
		// The legacy emitter may still materialize declaration defaults or
		// contextual delegate values through a different representation.
		// Only consume a source conversion for its exact semantic operands.
		if (conversion is null)
		{
			return null;
		}

		if (!source.Identity.Equals(conversion.Source))
		{
			return null;
		}

		if (!target.Identity.Equals(conversion.Target))
		{
			return null;
		}

		return conversion.Kind;
	}

	/// <summary>
	/// Maps a semantic type to the passing mode used for parameters and receivers of that type.
	/// </summary>
	internal static HirPassingMode PassingMode(TypeSymbol type)
	{
		return type switch
		{
			PointerTypeSymbol { IsMutable: true } => HirPassingMode.MutableReference,
			PointerTypeSymbol => HirPassingMode.ReadOnlyReference,
			RawPointerTypeSymbol => HirPassingMode.RawPointer,
			_ => HirPassingMode.Value
		};
	}

	/// <summary>
	/// Returns the selected invocation stored for a call when it still matches the current compatibility facts.
	/// </summary>
	private SelectedInvocation? GetSelectedInvocation(CallExpressionSyntax call)
	{
		if (!_selectedInvocations.TryGetValue(call, out var invocation))
			return null;

		// Some not-yet-migrated generated operations still publish directly to
		// the compatibility tables. They must not inherit an obsolete selection.
		if (IsCurrentSelection(call, invocation))
			return invocation;

		return null;
	}

	/// <summary>
	/// Checks whether the compatibility call tables still reference the exact target of a stored invocation.
	/// </summary>
	private bool IsCurrentSelection(CallExpressionSyntax call, SelectedInvocation invocation)
	{
		if (invocation.Target is FunctionSymbol function)
		{
			if (!Facts.Calls.TryGetValue(call, out var currentFunction))
			{
				return false;
			}

			return ReferenceEquals(function, currentFunction);
		}

		if (invocation.Target is DelegateTypeSymbol delegateType)
		{
			if (!Facts.DelegateCalls.TryGetValue(call, out var currentDelegate))
			{
				return false;
			}

			return ReferenceEquals(delegateType, currentDelegate);
		}

		return false;
	}

	/// <summary>
	/// Returns the full ordered arguments selected during binding, or the
	/// existing syntax operands of a legacy generated call.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax> GetEffectiveCallArguments(CallExpressionSyntax call)
	{
		if (GetSelectedInvocation(call) is { } invocation)
			return invocation.Arguments;

		return call.Arguments;
	}

	/// <summary>
	/// Returns the stored default argument bindings for a selected call, or an empty array when absent.
	/// </summary>
	internal IReadOnlyList<BoundDefaultArgument> GetSelectedCallDefaults(CallExpressionSyntax call)
	{
		return GetSelectedInvocation(call)?.Defaults ?? ImmutableArray<BoundDefaultArgument>.Empty;
	}

	/// <summary>
	/// Returns the immutable call selection published for a call, or null when the call is unselected.
	/// </summary>
	internal HirCallSelection? GetCallSelection(CallExpressionSyntax call)
	{
		return GetSelectedInvocation(call)?.Selection;
	}

	/// <summary>
	/// Keeps already-published receiver selections aligned when deferred
	/// extension validation upgrades a shared generated method receiver from
	/// readonly to mutable. The receiver slot is not part of the argument
	/// signature, so only its type and passing mode change.
	/// </summary>
	internal void RefreshExtensionReceiverSelection(FunctionSymbol target, TypeSymbol receiverType)
	{
		foreach (var entry in _selectedInvocations.ToArray())
		{
			var invocation = entry.Value;
			var selection = invocation.Selection;
			if (!ReferenceEquals(invocation.Target, target) || selection?.Receiver is not { } receiver)
				continue;

			var updatedReceiver = receiver with
			{
				ParameterType = receiverType.Identity,
				PassingMode = PassingMode(receiverType)
			};
			var updatedSelection = selection with { Receiver = updatedReceiver };
			if (updatedSelection.IsValid())
			{
				_selectedInvocations[entry.Key] = invocation with { Selection = updatedSelection };
			}
		}
	}

	/// <summary>
	/// Supplies the selected ordinary parameter types in effective argument order
	/// to the compatibility emitter. No ABI receiver or hidden context is included.
	/// A null result denotes an invocation not yet migrated to this adapter.
	/// </summary>
	public IReadOnlyList<TypeSymbol>? GetSelectedCallParameterTypes(CallExpressionSyntax call)
	{
		var invocation = GetSelectedInvocation(call);

		return invocation?.Selection is not null ? invocation.ParameterTypes : null;
	}

	/// <summary>
	/// Returns the selected source signature's receiver slot count, independently
	/// of whether the caller supplies that slot through constructor storage.
	/// </summary>
	public int? GetSelectedCallReceiverCount(CallExpressionSyntax call)
	{
		return GetCallSelection(call)?.ReceiverParameterCount;
	}

	/// <summary>
	/// Compatibility storage spelling of the receiver actually selected by
	/// binding. A null value retains the legacy route for unclassified calls.
	/// </summary>
	public string? GetSelectedExplicitReceiverPath(CallExpressionSyntax call)
	{
		var receiver = GetCallSelection(call)?.Receiver;

		return receiver?.Source.Kind == HirReceiverKind.ExplicitValue ? receiver.Source.StoragePath : null;
	}
}
