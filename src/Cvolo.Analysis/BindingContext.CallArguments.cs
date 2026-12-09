using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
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
	private sealed record SelectedInvocation(object Target, HirCallSelection? Selection, ImmutableArray<BoundDefaultArgument> Defaults,
		ImmutableArray<ExpressionSyntax> Arguments, ImmutableArray<TypeSymbol> ParameterTypes);

	private readonly Dictionary<CallExpressionSyntax, SelectedInvocation> _selectedInvocations = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Publishes the selected direct callable and its effective arguments.
	/// The same entry is constructed by checked query replay and constructor
	/// delegation. Source syntax is never extended by omitted operands.
	/// </summary>
	internal void PublishSelectedCall(CallExpressionSyntax call, FunctionSymbol target, IReadOnlyList<BoundDefaultArgument> defaults, IReadOnlyList<ExpressionSyntax> expressions)
	{
		var receiverCount = target.IsAssociated ? 0 : target.DeclaredParameterStart;
		var parameters = target.Parameters.Skip(receiverCount).ToArray();
		var selected = CreateSelectedInvocation(call, target, GetSelectedCallableIdentity(target), target.Name, target.ReturnType,
			parameters, receiverCount, target.CallableKind, false, target.IsNativeAbi || target.IsExtern || target.IsExported, target.IsVariadic, defaults, expressions);
		_selectedInvocations[call] = selected;
		ResolvedCalls[call] = target;
	}

	/// <summary>
	/// Publishes a nominal delegate invocation without treating its hidden thunk
	/// context as a source parameter or allowing declaration defaults.
	/// </summary>
	internal void PublishSelectedDelegateCall(CallExpressionSyntax call, DelegateTypeSymbol target)
	{
		_selectedInvocations[call] = CreateSelectedInvocation(call, target, target.Identity, target.Name, target.ReturnType,
			target.Parameters, 0, CallableKind.Free, true, target.IsNative, false, [], []);
		ResolvedDelegateCalls[call] = target;
	}

	private SelectedInvocation CreateSelectedInvocation(CallExpressionSyntax call, object target, TypeIdentity identity, string name,
		TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters, int receiverCount, CallableKind kind, bool isDelegate, bool isNative,
		bool isVariadic, IReadOnlyList<BoundDefaultArgument> defaults, IReadOnlyList<ExpressionSyntax> expressions)
	{
		if (defaults.Count != expressions.Count)
			throw new ArgumentException("Every omitted value must have a matching compatibility expression.", nameof(expressions));

		ImmutableArray<ExpressionSyntax> arguments = defaults.Count == 0
			? call.Arguments.ToImmutableArray()
			: [.. call.Arguments.Take(call.WrittenArgumentCount), .. expressions];
		var signature = new HirSignature(identity, name, returnType.Identity,
			[.. parameters.Select(parameter => new HirParameter(parameter.Type.Identity, parameter.DefaultArgument, PassingMode(parameter.Type)))]);
		HirCallSelection? selection = null;
		if (CurrentUnit is not null && FileContexts.TryGetValue(CurrentUnit, out var file)
			&& call.Arguments.Count == call.WrittenArgumentCount)
		{
			var operands = ImmutableArray.CreateBuilder<HirCallArgument>(arguments.Length);
			for (var index = 0; index < arguments.Length; index++)
			{
				var parameter = index < signature.Parameters.Length ? signature.Parameters[index] : null;
				var omitted = index >= call.WrittenArgumentCount;
				int? parameterOrdinal = parameter is null ? null : receiverCount + index;
				var origin = new HirOrigin(file.FilePath, omitted ? call.ArgumentListSpan : arguments[index].Span, omitted ? parameterOrdinal : null);
				var defaultArgument = omitted ? defaults[index - call.WrittenArgumentCount] : null;
				operands.Add(new HirCallArgument(parameterOrdinal, parameter?.Type, parameter?.PassingMode ?? HirPassingMode.Variadic, origin, defaultArgument));
			}

			var candidate = new HirCallSelection(signature, kind, receiverCount, isDelegate, isNative, isVariadic, call.WrittenArgumentCount, operands.MoveToImmutable());
			if (candidate.IsValid())
				selection = candidate;
		}

		return new SelectedInvocation(target, selection, [.. defaults], arguments, [.. parameters.Select(parameter => parameter.Type)]);
	}

	private static HirPassingMode PassingMode(TypeSymbol type)
	{
		return type switch
		{
			PointerTypeSymbol { IsMutable: true } => HirPassingMode.MutableReference,
			PointerTypeSymbol => HirPassingMode.ReadOnlyReference,
			RawPointerTypeSymbol => HirPassingMode.RawPointer,
			_ => HirPassingMode.Value
		};
	}

	private SelectedInvocation? GetSelectedInvocation(CallExpressionSyntax call)
	{
		if (!_selectedInvocations.TryGetValue(call, out var invocation))
			return null;

		// Some not-yet-migrated generated operations still publish directly to
		// the compatibility tables. They must not inherit an obsolete selection.
		if (invocation.Target is FunctionSymbol function && ResolvedCalls.TryGetValue(call, out var currentFunction)
			&& ReferenceEquals(function, currentFunction))
			return invocation;

		if (invocation.Target is DelegateTypeSymbol delegateType && ResolvedDelegateCalls.TryGetValue(call, out var currentDelegate)
			&& ReferenceEquals(delegateType, currentDelegate))
			return invocation;

		return null;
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

	internal IReadOnlyList<BoundDefaultArgument> GetSelectedCallDefaults(CallExpressionSyntax call)
	{
		return GetSelectedInvocation(call)?.Defaults ?? ImmutableArray<BoundDefaultArgument>.Empty;
	}

	internal HirCallSelection? GetCallSelection(CallExpressionSyntax call)
	{
		return GetSelectedInvocation(call)?.Selection;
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
}
