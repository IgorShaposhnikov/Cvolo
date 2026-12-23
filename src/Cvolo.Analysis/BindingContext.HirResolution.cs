using System.Diagnostics.CodeAnalysis;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	/// <summary>
	/// Materializes the semantic type symbol for a concrete identity retained by
	/// published HIR or a selected call plan. Missing symbols return null instead
	/// of fabricating a fallback type.
	/// </summary>
	internal TypeSymbol? ResolveTypeIdentity(TypeIdentity identity)
	{
		if (identity.Primitive is var primitive && primitive != PrimitiveKind.None)
		{
			var primitiveName = primitive.ToString().ToLowerInvariant();
			return TypeSymbol.FromName(primitiveName);
		}

		if (_constructedTypes.TryGetValue(identity, out var constructed))
		{
			return constructed;
		}

		if (FindDeclaredType(identity) is { } declared)
		{
			return declared;
		}

		var elementIdentity = identity.ElementIdentity;
		if (identity.ReferenceReferent is { } referentIdentity && ResolveTypeIdentity(referentIdentity) is { } referent)
		{
			return new PointerTypeSymbol(referent, identity.ReferenceIsMutable);
		}

		if (identity.IsRawPointer && elementIdentity is not null && ResolveTypeIdentity(elementIdentity) is { } rawElement)
		{
			return new RawPointerTypeSymbol(rawElement);
		}

		if (identity.IsArray && elementIdentity is not null && ResolveTypeIdentity(elementIdentity) is { } arrayElement)
		{
			return new ArrayTypeSymbol(arrayElement, identity.ArrayExtent);
		}

		if (identity.IsSlice && elementIdentity is not null && ResolveTypeIdentity(elementIdentity) is { } sliceElement)
		{
			return new SliceTypeSymbol(sliceElement);
		}

		return null;
	}

	/// <summary>
	/// Finds the selected function symbol whose stable callable identity is stored
	/// in a published HIR call selection.
	/// </summary>
	internal FunctionSymbol? FindSelectedFunction(TypeIdentity callableIdentity)
	{
		foreach (var pair in _selectedCallableIdentities)
		{
			if (pair.Value.Equals(callableIdentity))
			{
				return pair.Key;
			}
		}

		return null;
	}

	private TypeSymbol? FindDeclaredType(TypeIdentity identity)
	{
		var tables = new IEnumerable<TypeSymbol>[]
		{
			StructTypes.Values,
			UnionTypes.Values,
			EnumTypes.Values,
			DelegateTypes.Values,
			InterfaceTypes.Values,
			ProtocolTypes.Values,
		};

		foreach (var table in tables)
		{
			foreach (var type in table)
			{
				if (type.Identity.Equals(identity))
				{
					return type;
				}
			}
		}

		return null;
	}

	/// <summary>
	/// Resolves a direct call target from the published HIR selection first and
	/// falls back to the legacy compatibility projection only for unrepresented
	/// call sites.
	/// </summary>
	internal bool TryGetEmitterCallTarget(CallExpressionSyntax call, [NotNullWhen(true)] out FunctionSymbol? target)
	{
		var selection = GetHirCall(call)?.Selection;
		if (selection is { IsDelegate: false } && selection.IsValid()
			&& FindSelectedFunction(selection.Signature.Callable) is { } selected)
		{
			target = selected;
			return true;
		}

		return ResolvedCalls.TryGetValue(call, out target);
	}

	/// <summary>
	/// Resolves a delegate invocation target from the published HIR selection
	/// first and falls back to the legacy compatibility projection only when
	/// no published call exists.
	/// </summary>
	internal bool TryGetEmitterDelegateCallTarget(CallExpressionSyntax call, [NotNullWhen(true)] out DelegateTypeSymbol? target)
	{
		var selection = GetHirCall(call)?.Selection;
		if (selection is { IsDelegate: true } && selection.IsValid()
			&& ResolveTypeIdentity(selection.Signature.Callable) is DelegateTypeSymbol selected)
		{
			target = selected;
			return true;
		}

		return ResolvedDelegateCalls.TryGetValue(call, out target);
	}

	/// <summary>
	/// Reads the canonical binary binding published for emission without exposing
	/// the mutable compatibility dictionary directly to the backend.
	/// </summary>
	internal bool TryGetEmitterBinaryExpression(BinaryExpressionSyntax binary, [NotNullWhen(true)] out ResolvedBinaryExpression? resolved)
	{
		RequireLegacySourceResolution("Legacy binary emitter lookup");
		return ResolvedBinaryExpressions.TryGetValue(binary, out resolved);
	}

	/// <summary>
	/// Reads the ownership assignment plan published for emission without exposing
	/// the mutable compatibility dictionary directly to the backend.
	/// </summary>
	internal bool TryGetEmitterAssignment(BinaryExpressionSyntax binary, [NotNullWhen(true)] out Ownership.ResolvedAssignmentOperation? assignment)
	{
		RequireLegacySourceResolution("Legacy assignment emitter lookup");
		return ResolvedAssignments.TryGetValue(binary, out assignment);
	}
}
