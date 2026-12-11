using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Revision-local evidence that a selected source callable cannot change
/// caller storage on its normal continuation. The initial supported subset
/// is closed scalar bodies with private locals and direct calls to other
/// members of the same verified set. This does not assert termination,
/// absence of traps, general purity or an external artifact contract.
/// </summary>
internal sealed class MirCallEffects
{
	private readonly ImmutableDictionary<TypeIdentity, MirBody> _preserving;
	private readonly ImmutableHashSet<HirBodyRevision> _sources;

	private MirCallEffects(ImmutableDictionary<TypeIdentity, MirBody> preserving, ImmutableHashSet<HirBodyRevision> sources)
	{
		_preserving = preserving;
		_sources = sources;
	}

	/// <summary>
	/// Builds evidence only from actual published source bodies in the
	/// completed binding universe. Missing or ambiguous targets stay
	/// opaque. Each candidate is lowered and independently verified
	/// without any inferred call effect assumptions.
	/// </summary>
	internal static MirCallEffects Analyze(BindingContext context, IEnumerable<FunctionDeclarationSyntax> declarations)
	{
		var candidates = new Dictionary<TypeIdentity, MirBody>();
		var ambiguous = new HashSet<TypeIdentity>();
		var sources = ImmutableHashSet.CreateBuilder<HirBodyRevision>();
		if (!context.Diagnostics.HasErrors)
		{
			foreach (var declaration in declarations.Distinct())
			{
				if (!context.DeclaredFunctionSymbols.TryGetValue(declaration, out var symbol)
					|| symbol.IsExtern || symbol.IsNativeAbi || symbol.IsExported || symbol.CallableKind != CallableKind.Free
					|| symbol.DeclaringUnit is not { } unit || context.ExternalPackageUnits.Contains(unit)
					|| context.GetHirBodyResult(declaration) is not HirConcreteBody input)
					continue;

				sources.Add(input.Body.Revision);
				if (MirLowerer.Lower(input) is not MirLoweredBody lowered || !IsCandidate(lowered.Body))
					continue;

				var graph = lowered.Body;
				if (!candidates.TryAdd(graph.Signature.Callable, graph))
					ambiguous.Add(graph.Signature.Callable);
			}
		}

		foreach (var identity in ambiguous)
		{
			candidates.Remove(identity);
		}

		// Greatest closed subset of the locally verified candidates.
		// Recursive SCCs are permitted: any normally returning execution
		// uses only private scalar storage. An opaque dependency removes
		// every transitive caller, without an arbitrary iteration limit.
		bool changed;
		do
		{
			changed = false;
			foreach (var (identity, graph) in candidates.ToArray())
			{
				if (graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>())
					.All(call => Matches(candidates, call)))
					continue;

				candidates.Remove(identity);
				changed = true;
			}
		}
		while (changed);

		return new MirCallEffects(candidates.ToImmutableDictionary(), sources.ToImmutable());
	}

	/// <summary>
	/// Evidence applies only to a caller from the analyzed source
	/// publication and to the exact selected callable and signature.
	/// A spelling, scalar argument list or native ABI is not evidence.
	/// </summary>
	internal bool PreservesLocalFacts(MirBody caller, MirInvoke call)
	{
		return _sources.Contains(caller.SourceRevision) && Matches(_preserving, call);
	}

	private static bool Matches(IReadOnlyDictionary<TypeIdentity, MirBody> candidates, MirInvoke call)
	{
		var selected = call.Selection;
		if (call.Receiver is not null || selected.Receiver is not null || selected.IsNative || selected.IsDelegate || selected.IsVariadic
			|| selected.Intrinsic is not null || selected.Kind != CallableKind.Free
			|| !candidates.TryGetValue(selected.Signature.Callable, out var target))
			return false;

		var signature = selected.Signature;
		return target.Signature.ReturnType.Equals(signature.ReturnType)
			&& Equals(target.Signature.ReturnArrayState, signature.ReturnArrayState)
			&& target.Signature.Parameters.SequenceEqual(signature.Parameters);
	}

	/// <summary>
	/// Fails closed for every operation outside the proved scalar family.
	/// In particular global storage, reference and raw access, allocation,
	/// destructor, delegate invocation, formatting and foreign calls
	/// cannot contribute a preserving summary in this subset.
	/// </summary>
	private static bool IsCandidate(MirBody body)
	{
		if (body.AllowsUnsafe || body.NativeExport is not null || body.Receiver is not null
			|| body.ConstructorOwner is not null || body.DestructorOwner is not null || body.LambdaOrigin is not null
			|| body.ForwardingThunk is not null || !body.CleanupActions.IsEmpty || !body.ExitCleanup.IsEmpty
			|| body.Scopes.Any(scope => scope.IsUnsafe || !scope.OwnedCleanup.IsEmpty)
			|| body.Locals.Any(local => local.IsHeapAllocated || !ScalarPrimitiveFacts.IsScalar(local.Type))
			|| !(ScalarPrimitiveFacts.IsScalar(body.Signature.ReturnType) || body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			|| body.Signature.Parameters.Any(parameter => parameter.PassingMode != HirPassingMode.Value || !ScalarPrimitiveFacts.IsScalar(parameter.Type)))
			return false;

		foreach (var block in body.Blocks)
		{
			if (block.Terminator is not (MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch or MirReturn or MirTrap))
				return false;

			foreach (var instruction in block.Instructions)
			{
				if (!IsLocalOperation(body, instruction))
					return false;
			}
		}

		return true;
	}

	private static bool IsLocalOperation(MirBody body, MirInstruction instruction)
	{
		return instruction switch
		{
			MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant
				or MirDefaultConstant or MirFormDefault or MirBlockParameter or MirStorageBegin or MirInitialize
				or MirIntegerConvert or MirFloatingConvert or MirScalarUnary or MirScalarBinary or MirLocalAddress => true,
			MirRead read => IsDirectLocal(body, read.Place),
			MirStore store => IsDirectLocal(body, store.Place),
			MirIntrinsic intrinsic => intrinsic.Selection.Intrinsic is { } selected && selected.Matches(intrinsic.Selection),
			MirInvoke => true,
			_ => false
		};
	}

	private static bool IsDirectLocal(MirBody body, MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] is MirLocalAddress;
	}
}
