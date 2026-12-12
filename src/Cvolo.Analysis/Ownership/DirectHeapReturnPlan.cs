using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Exact backing selections for one source return. A non-null alternative
/// denotes two terminal alternatives: Backings belongs to the true arm,
/// ElseBackings to the false arm. An empty arm transfers nothing.
/// </summary>
public sealed record HeapReturnSelection(IReadOnlyList<VariableDeclarationSyntax> Backings,
	IReadOnlyList<VariableDeclarationSyntax>? ElseBackings = null)
{
	/// <summary>
	/// Backing releases on the verified terminal edge in cleanup order.
	/// Null denotes a historical selection without elaborated MIR evidence.
	/// </summary>
	public IReadOnlyList<VariableDeclarationSyntax>? ReleasedBackings { get; init; }

	/// <summary>
	/// The independent release obligations of the false terminal alternative.
	/// </summary>
	public IReadOnlyList<VariableDeclarationSyntax>? ElseReleasedBackings { get; init; }

	/// <summary>
	/// The return follows a branch containing only checked reference-slot
	/// rebindings or whole descriptor stores, optionally followed by pure
	/// reference copies or selected projected stores. Lower it on the original predecessors.
	/// </summary>
	public bool SplitPredecessor { get; init; }

	/// <summary>
	/// Number of consecutive reference-copy declarations between the
	/// branch and return. They execute once on the selected predecessor.
	/// </summary>
	public int PredecessorCopies => PredecessorStatements.Count(statement => statement is VariableDeclarationSyntax);

	/// <summary>
	/// Exact source operations replayed on the selected predecessor.
	/// A changed lowered suffix cannot reuse this selection.
	/// </summary>
	public IReadOnlyList<SyntaxNode> PredecessorStatements { get; init; } = [];

	/// <summary>
	/// Finds the checked terminal suffix in the actual lowered block.
	/// The source proof is indexed by its preserved return identity.
	/// </summary>
	public static (ReturnStatementSyntax Returned, HeapReturnSelection Selection, IReadOnlyList<SyntaxNode> Suffix)? FindSplit(
		BlockStatementSyntax block, int branchIndex, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? plan)
	{
		if (plan is null)
			return null;

		var suffix = new List<SyntaxNode>();
		for (var index = branchIndex + 1; index < block.Statements.Count; index++)
		{
			var statement = block.Statements[index];
			if (statement is VariableDeclarationSyntax or ExpressionStatementSyntax)
			{
				suffix.Add(statement);
				continue;
			}

			if (statement is ReturnStatementSyntax returned
				&& plan.GetValueOrDefault(returned) is { SplitPredecessor: true } selection
				&& selection.PredecessorStatements.Count == suffix.Count
				&& selection.PredecessorStatements.Zip(suffix).All(pair => ReferenceEquals(pair.First, pair.Second)))
				return (returned, selection, suffix);

			break;
		}

		return null;
	}
}

/// <summary>
/// Readonly compatibility projection for one verified callable. Direct
/// jumps, normal scope completion and intermediate cleanup boundaries
/// each use their own edge obligations.
/// </summary>
public sealed record VerifiedHeapCleanupPlan(IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection> Returns,
	IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>> DirectJumpReleases,
	IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> NormalScopeReleases,
	IReadOnlyDictionary<CleanupExitSite, VerifiedHeapCleanupBoundary> RoutedReleases)
{
	/// <summary>
	/// A release-only projection for an otherwise unresolved callable.
	/// Returns is empty in this mode; no transfer is claimed for any
	/// of the remaining heap owners.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>? PartialTerminalReleases { get; init; }
}

/// <summary>
/// Exact ordered local cleanup of one intermediate edge, including
/// stack owners accompanying a verified heap release.
/// </summary>
public sealed record VerifiedHeapCleanupBoundary(IReadOnlyList<VariableDeclarationSyntax> Owners,
	IReadOnlyList<VariableDeclarationSyntax> ReleasedBackings);

/// <summary>
/// One normal lexical completion, keyed by its exact heap declaration
/// identities in cleanup order. Shared cleanup copies retain the original
/// declaration identity, never a name or source span.
/// Only ReleasedBackings authorizes destruction of backing storage.
/// </summary>
public sealed record VerifiedHeapScopeCompletion(IReadOnlyList<VariableDeclarationSyntax> Owners,
	IReadOnlyList<VariableDeclarationSyntax> ReleasedBackings);

/// <summary>
/// Historical AST proof retained as an independent migration oracle for
/// direct unbound heap returns, not as a production selection authority.
/// Fresh objects in lexical
/// blocks, checked scalar initialization, exact reference slot rebindings,
/// scalar condition parameters and direct aggregate descriptor stores are admitted.
/// Direct field borrows retain the enclosing allocation, not a field-sized
/// allocation. Only active initializer fields contribute backing obligations.
/// While and for loops retain invariant outer backing facts and forget
/// non-invariant slots until an exact overwrite restores their origin.
/// Iteration-local activations cannot establish an outer loop invariant.
/// A for initializer has a separate enclosing activation.
/// Selected scalar payload stores and closed non-retaining calls preserve
/// backing identity. Opaque calls, ownership-changing mutation and captures are excluded.
/// The selected declaration is the owner, not the reference result type.
/// </summary>
internal static class DirectHeapReturnPlan
{
	/// <summary>
	/// An exact whole backing set with optional logical struct components.
	/// Equal whole sets do not imply equal component sets. Facts are never
	/// mutated after formation; copying a descriptor captures this value.
	/// </summary>
	private sealed record DescriptorFact(HashSet<VariableDeclarationSyntax> Backings, IReadOnlyDictionary<int, DescriptorFact>? Fields = null)
	{
		internal static DescriptorFact Structure(Dictionary<int, DescriptorFact> fields)
		{
			var backings = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
			foreach (var field in fields.Values)
			{
				backings.UnionWith(field.Backings);
			}

			return new DescriptorFact(backings, fields);
		}

		internal DescriptorFact? Replace(int[] path, int depth, DescriptorFact value)
		{
			if (depth == path.Length)
				return value;

			if (Fields is null || !Fields.TryGetValue(path[depth], out var field)
				|| field.Replace(path, depth + 1, value) is not { } updated)
				return null;

			var fields = new Dictionary<int, DescriptorFact>(Fields) { [path[depth]] = updated };
			return Structure(fields);
		}

		internal bool Equivalent(DescriptorFact other)
		{
			if (!Backings.SetEquals(other.Backings))
				return false;

			if (Fields is null || other.Fields is null)
				return Fields is null && other.Fields is null;

			return Fields.Count == other.Fields.Count
				&& Fields.All(pair => other.Fields.TryGetValue(pair.Key, out var fact) && pair.Value.Equivalent(fact));
		}

		internal DescriptorFact? Join(DescriptorFact other)
		{
			if (!Backings.SetEquals(other.Backings))
				return null;

			if (Fields is null || other.Fields is null || Fields.Count != other.Fields.Count)
				return new DescriptorFact(Backings);

			var fields = new Dictionary<int, DescriptorFact>();
			foreach (var (ordinal, field) in Fields)
			{
				if (!other.Fields.TryGetValue(ordinal, out var alternative) || field.Join(alternative) is not { } joined)
					return new DescriptorFact(Backings);

				fields.Add(ordinal, joined);
			}

			return Structure(fields);
		}
	}

	internal static IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? TryBind(BindingContext context, FunctionDeclarationSyntax function,
		Func<MirCallEffects> getEffects)
	{
		if (context.Diagnostics.HasErrors
			|| !context.DeclaredFunctionSymbols.TryGetValue(function, out var callable)
			|| callable.SafetyTier != SafetyTier.Unbound || callable.CallableKind != CallableKind.Free
			|| callable.ReturnType is not (PointerTypeSymbol or StructTypeSymbol or UnionTypeSymbol)
			|| callable.Parameters.Any(parameter => !IsControlScalar(parameter.Type)))
			return null;

		var parameters = callable.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
		var scalarLocals = callable.Parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Type, StringComparer.Ordinal);
		var writableScalars = new HashSet<string>(StringComparer.Ordinal);
		var loopInvariants = new Stack<(string? Label, Func<bool> MatchesEntry)>();
		var owners = new Dictionary<string, VariableDeclarationSyntax>(StringComparer.Ordinal);
		var aliases = new Dictionary<string, (VariableDeclarationSyntax Owner, PointerTypeSymbol Type)>(StringComparer.Ordinal);
		var rebindable = new Dictionary<string, PointerTypeSymbol>(StringComparer.Ordinal);
		var descriptors = new Dictionary<string, (TypeSymbol Type, DescriptorFact Fact)>(StringComparer.Ordinal);
		var writableDescriptors = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
		var returns = new Dictionary<ReturnStatementSyntax, HeapReturnSelection>(ReferenceEqualityComparer.Instance);
		// Legacy code generation still indexes local storage by name.
		// Reject reused names rather than conflate lexical owners.
		var names = new HashSet<string>(parameters, StringComparer.Ordinal);
		var hasAllocation = false;
		if (!BindBlock(function.Body) || !hasAllocation || returns.Count == 0)
			return null;

		// A completely independent result also has an exact empty transfer.
		// Blanket retention must not keep unrelated allocations alive.
		return new System.Collections.ObjectModel.ReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>(returns);

		bool BindDeclaration(VariableDeclarationSyntax declaration)
		{
			if (!names.Add(declaration.Name) || !context.VariableSymbols.TryGetValue(declaration, out var local))
				return false;

			if (!local.IsHeapAllocated && IsControlScalar(local.Type) && declaration.Initializer is { } scalar)
			{
				if (ScalarType(scalar, allowCalls: true) is not { } valueType || !valueType.Equals(local.Type))
					return false;

				scalarLocals.Add(declaration.Name, local.Type);
				if (local.IsMutable)
					writableScalars.Add(declaration.Name);

				return true;
			}

			if (local.Type is PointerTypeSymbol aliasType && !local.IsHeapAllocated)
			{
				if (declaration.Initializer is not { } operand
					|| ResolveReference(operand, aliasType) is not { } origin)
					return false;

				aliases.Add(declaration.Name, origin);
				// Match the selected local reference assignment contract:
				// an explicitly typed refvar is writable without var.
				if (local.IsMutable || aliasType.IsMutable)
					rebindable.Add(declaration.Name, aliasType);

				return true;
			}

			if (!local.IsHeapAllocated && local.Type is StructTypeSymbol or UnionTypeSymbol
				&& !OwnershipTypeFacts.NeedsDestruction(local.Type, context) && declaration.Initializer is { } descriptor)
			{
				if (Describe(descriptor, local.Type) is not { } fact)
					return false;

				descriptors.Add(declaration.Name, (local.Type, fact));
				if (local.IsMutable)
					writableDescriptors.Add(declaration.Name, local.Type);

				return true;
			}

			if (declaration.Initializer is not HeapAllocationExpressionSyntax { Expression: StructInitializationExpressionSyntax initializer }
				|| !local.IsHeapAllocated || local.Type is not StructTypeSymbol structure
				|| structure.Fields.Any(field => field.IsCycleCut || !IsControlScalar(field.Type))
				|| initializer.Initializers.Count != structure.Fields.Count
				|| !initializer.Initializers.Select(field => field.MemberName).ToHashSet(StringComparer.Ordinal)
					.SetEquals(structure.Fields.Select(field => field.Name))
				|| initializer.Initializers.Any(field => structure.FindField(field.MemberName) is not { } selected
					|| ScalarType(field.Expression, allowCalls: true)?.Equals(selected.Type) != true))
				return false;

			owners.Add(declaration.Name, declaration);
			hasAllocation = true;
			return true;
		}

		// Declarations are visible only after formation and only within
		// their lexical scope. Selections retain the declaration identity
		// after the temporary lookup entries have been removed.
		bool BindBlock(BlockStatementSyntax block)
		{
			var introduced = new List<string>();
			try
			{
				for (var index = 0; index < block.Statements.Count; index++)
				{
					var statement = block.Statements[index];
					if (statement is IfStatementSyntax { Condition: IdentifierExpressionSyntax condition } branch
						&& ScalarType(condition)?.Equals(TypeSymbol.Bool) == true
						&& FindReturnSuffix(block, index) is { } suffix
						&& IsDescriptorWriteOnly(branch.ThenStatement)
						&& (branch.ElseClause is null || IsDescriptorWriteOnly(branch.ElseClause.Body)))
					{
						if (!BindBranch(branch, suffix.Returned, suffix.Source, suffix.Statements))
							return false;

						if (returns.ContainsKey(suffix.Returned))
						{
							foreach (var copy in suffix.Statements.OfType<VariableDeclarationSyntax>())
							{
								names.Add(copy.Name);
							}

							index += suffix.Statements.Count + 1;
						}

						continue;
					}

					if (statement is VariableDeclarationSyntax declaration)
					{
						if (!BindDeclaration(declaration))
							return false;

						introduced.Add(declaration.Name);
					}
					else if (!BindExit(statement))
					{
						return false;
					}
				}

				return true;
			}
			finally
			{
				foreach (var name in introduced)
				{
					EndDeclaration(name);
				}
			}
		}

		// Only exact descriptor copies may be moved onto the original
		// predecessors. Validate the chain against the bound declaration
		// types and the global unique-name restriction of this adapter.
		(ReturnStatementSyntax Returned, IdentifierExpressionSyntax Source, List<SyntaxNode> Statements)? FindReturnSuffix(BlockStatementSyntax block, int branchIndex)
		{
			var statements = new List<SyntaxNode>();
			var copies = new List<VariableDeclarationSyntax>();
			var introduced = new HashSet<string>(StringComparer.Ordinal);
			IdentifierExpressionSyntax? source = null;
			PointerTypeSymbol? reference = null;
			for (var index = branchIndex + 1; index < block.Statements.Count; index++)
			{
				if (block.Statements[index] is ReturnStatementSyntax { Expression: IdentifierExpressionSyntax result } returned)
				{
					if (statements.Count == 0)
						return rebindable.ContainsKey(result.Name) || writableDescriptors.ContainsKey(result.Name)
							? (returned, result, statements) : null;

					if (copies.Count == 0)
						return writableDescriptors.TryGetValue(result.Name, out var descriptorType)
							&& descriptorType.Equals(callable.ReturnType) ? (returned, result, statements) : null;

					return result.Name == copies[^1].Name && reference!.Equals(callable.ReturnType)
						? (returned, source!, statements) : null;
				}

				if (copies.Count == 0 && block.Statements[index] is ExpressionStatementSyntax
					{ Expression: BinaryExpressionSyntax { Operator: "=" } assignment } store && ProjectedStore(assignment) is not null)
				{
					statements.Add(store);
					continue;
				}

				if (statements.Count != copies.Count || block.Statements[index] is not VariableDeclarationSyntax { Initializer: IdentifierExpressionSyntax operand } copy
					|| names.Contains(copy.Name) || !introduced.Add(copy.Name)
					|| !context.VariableSymbols.TryGetValue(copy, out var symbol) || symbol.IsHeapAllocated
					|| symbol.Type is not PointerTypeSymbol copyType
					|| context.ResolvedValueConversions.ContainsKey(copy))
					return null;

				if (copies.Count == 0)
				{
					if (!rebindable.TryGetValue(operand.Name, out reference))
						return null;

					source = operand;
				}
				else if (operand.Name != copies[^1].Name)
				{
					return null;
				}

				if (!copyType.Equals(reference))
					return null;

				copies.Add(copy);
				statements.Add(copy);
			}

			return null;
		}

		// Leaving a lexical activation removes its lookup entries, not
		// the recorded return selections that name its allocation.
		void EndDeclaration(string name)
		{
			owners.Remove(name);
			aliases.Remove(name);
			rebindable.Remove(name);
			descriptors.Remove(name);
			writableDescriptors.Remove(name);
			scalarLocals.Remove(name);
			writableScalars.Remove(name);
		}

		bool BindExit(SyntaxNode node)
		{
			switch (node)
			{
				case ReturnStatementSyntax { Expression: { } expression } returned:
				{
					var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
					if (expression is TernaryExpressionSyntax { Condition: IdentifierExpressionSyntax test } conditional
						&& callable.ReturnType is StructTypeSymbol or UnionTypeSymbol
						&& !OwnershipTypeFacts.NeedsDestruction(callable.ReturnType, context) && parameters.Contains(test.Name))
					{
						var otherwise = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
						if (!Collect(conditional.ThenExpression, callable.ReturnType, selected)
							|| !Collect(conditional.ElseExpression, callable.ReturnType, otherwise))
							return false;

						if (!selected.SetEquals(otherwise))
							return returns.TryAdd(returned, new HeapReturnSelection(Order(selected), Order(otherwise)));
					}
					else if (!Collect(expression, callable.ReturnType, selected))
					{
						return false;
					}

					return returns.TryAdd(returned, new HeapReturnSelection(Order(selected)));
				}

				case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax slot } assignment }
					when rebindable.TryGetValue(slot.Name, out var reference)
						&& context.ResolvedReferenceRebinds.Contains(assignment):
				{
					if (ResolveReference(assignment.Right, reference) is not { } origin)
						return false;

					aliases[slot.Name] = origin;
					return true;
				}

				case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax target } store }
					when IsDescriptorStore(store, target.Name):
				{
					var type = writableDescriptors[target.Name];
					if (Describe(store.Right, type) is not { } fact)
						return false;

					descriptors[target.Name] = (type, fact);
					return true;
				}

				case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: MemberAccessExpressionSyntax } projected }
					when ProjectedStore(projected) is { } destination:
				{
					if (!descriptors.TryGetValue(destination.Root, out var previous)
						|| Describe(projected.Right, destination.Type) is not { } value
						|| previous.Fact.Replace(destination.Ordinals, 0, value) is not { } updated)
						return false;

					descriptors[destination.Root] = (previous.Type, updated);
					return true;
				}

				case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax scalarSlot } scalarStore }
					when writableScalars.Contains(scalarSlot.Name):
					return IsScalarStore(scalarStore);

				case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=" } payloadStore }
					when IsHeapScalarStore(payloadStore):
					return true;

				case ExpressionStatementSyntax { Expression: CallExpressionSyntax call }:
					return IsBackingPreservingCall(call, TypeSymbol.Void);

				case IfStatementSyntax branch:
					return ScalarType(branch.Condition)?.Equals(TypeSymbol.Bool) == true && BindBranch(branch);

				case WhileStatementSyntax { Body: BlockStatementSyntax body } loop:
					return ScalarType(loop.Condition)?.Equals(TypeSymbol.Bool) == true && BindLoop(body, loop.Label);

				case ForStatementSyntax { Body: BlockStatementSyntax } loop:
					return BindFor(loop);

				case BreakStatementSyntax jump:
					return CheckLoopJump(jump.TargetLabel);

				case ContinueStatementSyntax jump:
					return CheckLoopJump(jump.Label);

				case BlockStatementSyntax { DeferredAction: null, IsFinallyExitCopy: false } block:
					return BindBlock(block);

				default:
					return false;
			}
		}

		// The exact-or-unknown domain widens only slots whose entry facts
		// fail an inductive edge check. Recheck the entire body, including
		// returns, from the weaker header. Each retry forgets at least one
		// additional slot, so the proof terminates without an iteration limit.
		// Zero iterations and all exits agree only on the remaining invariants.
		bool BindLoop(BlockStatementSyntax body, string? label)
		{
			if (body.DeferredAction is not null || body.IsFinallyExitCopy)
				return false;

			var slots = rebindable.Keys.ToArray();
			var entry = slots.Where(aliases.ContainsKey).ToDictionary(slot => slot, slot => aliases[slot], StringComparer.Ordinal);
			var aggregateSlots = writableDescriptors.Keys.ToArray();
			var aggregateEntry = aggregateSlots.Where(descriptors.ContainsKey)
				.ToDictionary(slot => slot, slot => descriptors[slot], StringComparer.Ordinal);
			var unknownAliases = slots.Where(slot => !entry.ContainsKey(slot)).ToHashSet(StringComparer.Ordinal);
			var unknownDescriptors = aggregateSlots.Where(slot => !aggregateEntry.ContainsKey(slot)).ToHashSet(StringComparer.Ordinal);
			var entryNames = new HashSet<string>(names, StringComparer.Ordinal);
			var entryReturns = new HashSet<ReturnStatementSyntax>(returns.Keys, ReferenceEqualityComparer.Instance);
			var entryHasAllocation = hasAllocation;
			var changedAliases = new HashSet<string>(StringComparer.Ordinal);
			var changedDescriptors = new HashSet<string>(StringComparer.Ordinal);

			while (true)
			{
				changedAliases.Clear();
				changedDescriptors.Clear();
				loopInvariants.Push((label, MatchesEntry));
				bool valid;
				try
				{
					valid = BindBlock(body) && MatchesEntry();
				}
				finally
				{
					loopInvariants.Pop();
				}

				if (valid)
				{
					foreach (var slot in unknownAliases)
					{
						aliases.Remove(slot);
					}

					foreach (var slot in unknownDescriptors)
					{
						descriptors.Remove(slot);
					}

					return true;
				}

				if (changedAliases.Count == 0 && changedDescriptors.Count == 0)
					return false;

				unknownAliases.UnionWith(changedAliases);
				unknownDescriptors.UnionWith(changedDescriptors);

				// A failed attempt may have recorded returns or allocated names
				// in the body. None of those proofs survive header widening.
				names.IntersectWith(entryNames);
				foreach (var returned in returns.Keys.Where(returned => !entryReturns.Contains(returned)).ToArray())
				{
					returns.Remove(returned);
				}

				hasAllocation = entryHasAllocation;
				foreach (var slot in slots)
				{
					aliases.Remove(slot);
					if (!unknownAliases.Contains(slot) && entry.TryGetValue(slot, out var initial))
						aliases.Add(slot, initial);
				}

				foreach (var slot in aggregateSlots)
				{
					descriptors.Remove(slot);
					if (!unknownDescriptors.Contains(slot) && aggregateEntry.TryGetValue(slot, out var initial))
						descriptors.Add(slot, initial);
				}
			}

			bool MatchesEntry()
			{
				var matches = true;
				foreach (var slot in slots)
				{
					if (unknownAliases.Contains(slot))
						continue;

					if (!aliases.TryGetValue(slot, out var current) || entry[slot] != current)
					{
						changedAliases.Add(slot);
						matches = false;
					}
				}

				foreach (var slot in aggregateSlots)
				{
					if (unknownDescriptors.Contains(slot))
						continue;

					if (!descriptors.TryGetValue(slot, out var current) || !aggregateEntry[slot].Fact.Equivalent(current.Fact))
					{
						changedDescriptors.Add(slot);
						matches = false;
					}
				}

				return matches;
			}
		}

		// The initializer executes once and is retained by the header,
		// increment and body. An independent increment cannot change a
		// backing fact, so the same header proof covers each continue edge.
		bool BindFor(ForStatementSyntax loop)
		{
			if (loop.Body is not BlockStatementSyntax body || !BindDeclaration(loop.Initializer))
				return false;

			try
			{
				return ScalarType(loop.Condition)?.Equals(TypeSymbol.Bool) == true
					&& loop.Increment is BinaryExpressionSyntax increment && IsScalarStore(increment)
					&& BindLoop(body, loop.Label);
			}
			finally
			{
				EndDeclaration(loop.Initializer.Name);
			}
		}

		// A named transfer may cross several loop activations. Conservatively
		// check each crossed frame's remaining invariants until the selected
		// target is reached. Labels outside this domain are not admitted.
		bool CheckLoopJump(string? label)
		{
			foreach (var frame in loopInvariants)
			{
				if (!frame.MatchesEntry())
					return false;

				if (label is null || frame.Label == label)
					return true;
			}

			return false;
		}

		bool IsScalarStore(BinaryExpressionSyntax assignment)
		{
			return assignment is { Operator: "=", Left: IdentifierExpressionSyntax target }
				&& writableScalars.Contains(target.Name) && scalarLocals.TryGetValue(target.Name, out var type)
				&& IsSelectedStore(assignment, type) && ScalarType(assignment.Right)?.Equals(type) == true;
		}

		// The selected scalar assignment changes bytes inside a live
		// backing, never a reference descriptor or allocation identity.
		// Restrict the source to independent scalar operands and the
		// receiver to a known active allocation or its mutable alias.
		bool IsHeapScalarStore(BinaryExpressionSyntax assignment)
		{
			if (context.ResolvedReferenceRebinds.Contains(assignment)
				|| !context.ResolvedBinaryExpressions.TryGetValue(assignment, out var binding)
				|| !binding.IsSuccess || binding.IsUserDefined || binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
				|| binding.LeftConversion is not { IsIdentity: true } || binding.RightConversion is not { IsIdentity: true }
				|| binding.RightType is not { } valueType || !IsControlScalar(valueType)
				|| ScalarType(assignment.Right)?.Equals(valueType) != true)
				return false;

			if (assignment.Left is IdentifierExpressionSyntax scalarAlias)
			{
				return aliases.TryGetValue(scalarAlias.Name, out var retained) && retained.Type.IsMutable
					&& retained.Type.ReferencedType.Equals(valueType) && binding.LeftType?.Equals(retained.Type) == true
					&& owners.TryGetValue(retained.Owner.Name, out var active) && ReferenceEquals(active, retained.Owner);
			}

			if (assignment.Left is not MemberAccessExpressionSyntax { Expression: IdentifierExpressionSyntax receiver } member
				|| !context.ResolvedFieldPlaces.TryGetValue(member, out var field)
				|| !field.Type.Equals(valueType.Identity) || binding.LeftType?.Equals(valueType) != true)
				return false;

			TypeSymbol? receiverType;
			if (aliases.TryGetValue(receiver.Name, out var alias))
			{
				if (!alias.Type.IsMutable || !owners.TryGetValue(alias.Owner.Name, out var activeOwner)
					|| !ReferenceEquals(activeOwner, alias.Owner))
					return false;

				receiverType = alias.Type.ReferencedType;
			}
			else if (owners.TryGetValue(receiver.Name, out var owner)
				&& context.VariableSymbols[owner] is { IsMutable: true } symbol)
			{
				receiverType = symbol.Type;
			}
			else
			{
				return false;
			}

			return receiverType is StructTypeSymbol structure && field.Owner.Equals(structure.Identity)
				&& field.Ordinal >= 0 && field.Ordinal < structure.Fields.Count
				&& !structure.Fields[field.Ordinal].IsCycleCut && structure.Fields[field.Ordinal].Type.Equals(valueType);
		}

		// Only actual selected arguments with scalar payloads or complete
		// local backing identity enter a closed safe non-retaining call.
		// Neither the signature nor a may-write summary alone authorizes it.
		bool IsBackingPreservingCall(CallExpressionSyntax call, TypeSymbol resultType)
		{
			if (context.GetCallSelection(call) is not { Kind: CallableKind.Free, ReceiverParameterCount: 0 } selection
				|| selection.IsNative || selection.IsDelegate || selection.IsVariadic || selection.Intrinsic is not null
				|| !selection.Signature.ReturnType.Equals(resultType.Identity)
				|| context.GetSelectedCallParameterTypes(call) is not { } types
				|| context.GetEffectiveCallArguments(call) is not { } operands
				|| selection.WrittenArgumentCount != operands.Count || selection.Arguments.Length != operands.Count
				|| types.Count != operands.Count)
				return false;

			for (var index = 0; index < operands.Count; index++)
			{
				var operand = operands[index];
				var type = types[index];
				var selected = selection.Arguments[index];
				if (selected.Default is not null || selected.ParameterOrdinal != index
					|| selected.Conversion is not { Source: { } source, Target: { } target } conversion
					|| !target.Equals(type.Identity))
					return false;

				if (type is not PointerTypeSymbol reference)
				{
					if (!IsControlScalar(type) || selected.PassingMode != HirPassingMode.Value
						|| conversion.Kind != CallArgumentConversionKind.Identity || !source.Equals(target)
						|| ScalarType(operand)?.Equals(type) != true)
						return false;

					continue;
				}

				if (!(IsControlScalar(reference.ReferencedType) || reference.ReferencedType is StructTypeSymbol structure
					&& !OwnershipTypeFacts.NeedsDestruction(structure, context)
					&& structure.Fields.All(field => !field.IsCycleCut && IsControlScalar(field.Type))))
					return false;

				if (selected.PassingMode != BindingContext.PassingMode(reference))
					return false;

				if (operand is BorrowExpressionSyntax { Expression: IdentifierExpressionSyntax name } borrow
					&& aliases.TryGetValue(name.Name, out var existing))
				{
					if (borrow.IsMutable != reference.IsMutable || !existing.Type.Equals(reference)
						|| conversion.Kind != CallArgumentConversionKind.Dereference
						|| !source.MatchesReference(target, borrow.IsMutable)
						|| ResolveReference(name, reference) is null)
						return false;
				}
				else if (conversion.Kind != CallArgumentConversionKind.Identity || !source.Equals(target)
					|| ResolveReference(operand, reference) is null)
				{
					return false;
				}
			}

			return getEffects().ProvesBackingPreservingCall(selection);
		}

		// Scalar control uses independent locals and selected builtin
		// operations. Initializers may additionally invoke closed scalar
		// calls at their current flow point. Loop conditions, increments
		// and replayable descriptor suffixes retain the call-free contract.
		TypeSymbol? ScalarType(ExpressionSyntax expression, bool allowCalls = false)
		{
			switch (expression)
			{
				case IntegerLiteralExpressionSyntax:
					return TypeSymbol.Int;
				case BooleanLiteralExpressionSyntax:
					return TypeSymbol.Bool;
				case IdentifierExpressionSyntax identifier:
					return scalarLocals.GetValueOrDefault(identifier.Name);
				case CallExpressionSyntax call when allowCalls:
				{
					var returnType = context.GetCallSelection(call)?.Signature.ReturnType;
					var type = TypeSymbol.Int.Identity.Equals(returnType) ? TypeSymbol.Int
						: TypeSymbol.Bool.Identity.Equals(returnType) ? TypeSymbol.Bool : null;
					return type is not null && IsBackingPreservingCall(call, type) ? type : null;
				}
				case BinaryExpressionSyntax binary:
					if (!context.ResolvedBinaryExpressions.TryGetValue(binary, out var binding) || !binding.IsSuccess
						|| binding.IsUserDefined || binding.LeftConversion is not { IsIdentity: true }
						|| binding.RightConversion is not { IsIdentity: true }
						|| binding.BuiltinOperatorKind is not (BuiltinBinaryOperatorKind.IntegerArithmetic
							or BuiltinBinaryOperatorKind.IntegerComparison or BuiltinBinaryOperatorKind.BooleanComparison
							or BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr)
						|| binding.LeftType is not { } left || binding.RightType is not { } right
						|| binding.ResultType is not { } result || !IsControlScalar(result)
						|| ScalarType(binary.Left, allowCalls)?.Equals(left) != true || ScalarType(binary.Right, allowCalls)?.Equals(right) != true)
						return null;

					return result;
				default:
					return null;
			}
		}

		// Splitting the immediately following pure descriptor read is safe
		// only when the original arms introduce no cleanup or other effects.
		bool IsDescriptorWriteOnly(SyntaxNode node)
		{
			return node switch
			{
				ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax slot } assignment }
					=> rebindable.ContainsKey(slot.Name) && context.ResolvedReferenceRebinds.Contains(assignment)
						|| IsDescriptorStore(assignment, slot.Name),
				ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: MemberAccessExpressionSyntax } projected }
					=> ProjectedStore(projected) is not null,
				BlockStatementSyntax { DeferredAction: null, IsFinallyExitCopy: false, StreamInterpolationSegmentCount: null } block
					=> block.Statements.All(IsDescriptorWriteOnly),
				_ => false
			};
		}

		// Only the selected builtin whole-local assignment may replace a
		// descriptor fact. A conversion, operator call or projected store
		// requires separate effect evidence.
		bool IsDescriptorStore(BinaryExpressionSyntax assignment, string name)
		{
			return writableDescriptors.TryGetValue(name, out var type) && IsSelectedStore(assignment, type);
		}

		// Only non-owning aggregate field values are admitted here. A
		// reference slot write or dereferenced receiver is a different
		// operation; do not mistake either for a direct aggregate store.
		(string Root, TypeSymbol Type, int[] Ordinals)? ProjectedStore(BinaryExpressionSyntax assignment)
		{
			var members = new List<MemberAccessExpressionSyntax>();
			var receiver = assignment.Left;
			while (receiver is MemberAccessExpressionSyntax member)
			{
				members.Add(member);
				receiver = member.Expression;
			}

			if (members.Count == 0 || receiver is not IdentifierExpressionSyntax root
				|| !writableDescriptors.TryGetValue(root.Name, out var type))
				return null;

			members.Reverse();
			var ordinals = new int[members.Count];
			for (var index = 0; index < members.Count; index++)
			{
				if (type is not StructTypeSymbol structure || OwnershipTypeFacts.NeedsDestruction(type, context)
					|| !context.ResolvedFieldPlaces.TryGetValue(members[index], out var field)
					|| !field.Owner.Equals(type.Identity) || field.Ordinal < 0 || field.Ordinal >= structure.Fields.Count
					|| structure.Fields[field.Ordinal].IsCycleCut || !structure.Fields[field.Ordinal].Type.Identity.Equals(field.Type))
					return null;

				type = structure.Fields[field.Ordinal].Type;
				ordinals[index] = field.Ordinal;
			}

			return type is StructTypeSymbol or UnionTypeSymbol && !OwnershipTypeFacts.NeedsDestruction(type, context)
				&& IsSelectedStore(assignment, type) ? (root.Name, type, ordinals) : null;
		}

		bool IsSelectedStore(BinaryExpressionSyntax assignment, TypeSymbol type)
		{
			return !context.ResolvedReferenceRebinds.Contains(assignment)
				&& context.ResolvedBinaryExpressions.TryGetValue(assignment, out var binding)
				&& binding.IsSuccess && binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.Assignment
				&& binding.LeftType?.Equals(type) == true && binding.RightType?.Equals(type) == true
				&& binding.LeftConversion is { IsIdentity: true } && binding.RightConversion is { IsIdentity: true };
		}

		// The same source return must have one exact allocation set per edge.
		// A terminating predecessor does not contribute to the join.
		// Disagreement forgets the slot's origin, but a later exact rebind
		// can establish it again. Never union distinct owner obligations.
		bool BindBranch(IfStatementSyntax branch, ReturnStatementSyntax? following = null, IdentifierExpressionSyntax? source = null, IReadOnlyList<SyntaxNode>? suffix = null)
		{
			var slots = rebindable.Keys.ToArray();
			var entry = Capture();
			var aggregateSlots = writableDescriptors.Keys.ToArray();
			var aggregateEntry = CaptureDescriptors();
			if (!BindExit(branch.ThenStatement))
				return false;

			var then = Capture();
			var thenDescriptors = CaptureDescriptors();
			var thenBackings = ReturnBackings(thenDescriptors);
			Restore(entry);
			RestoreDescriptors(aggregateEntry);
			if (branch.ElseClause is { } alternative && !BindExit(alternative.Body))
				return false;

			var otherwise = Capture();
			var elseDescriptors = CaptureDescriptors();
			var elseBackings = ReturnBackings(elseDescriptors);
			// Projected stores can change the exact whole set even when
			// the two entry sets were equal. Evaluate the entire suffix
			// before joining its component facts.
			if (following is not null && thenBackings is not null && elseBackings is not null
				&& (!thenBackings.SetEquals(elseBackings) || suffix?.Any(statement => statement is ExpressionStatementSyntax) == true))
			{
				return returns.TryAdd(following, new HeapReturnSelection(Order(thenBackings), Order(elseBackings))
				{
					SplitPredecessor = true,
					PredecessorStatements = suffix is null ? [] : Array.AsReadOnly(suffix.ToArray())
				});
			}

			var thenFallsThrough = !Terminates(branch.ThenStatement);
			var elseFallsThrough = branch.ElseClause is null || !Terminates(branch.ElseClause.Body);
			foreach (var slot in slots)
			{
				aliases.Remove(slot);
				if (thenFallsThrough && then.TryGetValue(slot, out var left)
					&& (!elseFallsThrough || otherwise.TryGetValue(slot, out var right) && left == right))
				{
					aliases.Add(slot, left);
				}
				else if (!thenFallsThrough && elseFallsThrough && otherwise.TryGetValue(slot, out var remaining))
				{
					aliases.Add(slot, remaining);
				}
			}

			foreach (var slot in aggregateSlots)
			{
				descriptors.Remove(slot);
				if (thenFallsThrough && thenDescriptors.TryGetValue(slot, out var left))
				{
					var joined = !elseFallsThrough ? left.Fact
						: elseDescriptors.TryGetValue(slot, out var right) ? left.Fact.Join(right.Fact) : null;
					if (joined is not null)
						descriptors.Add(slot, (left.Type, joined));
				}
				else if (!thenFallsThrough && elseFallsThrough && elseDescriptors.TryGetValue(slot, out var remaining))
				{
					descriptors.Add(slot, remaining);
				}
			}

			return true;

			HashSet<VariableDeclarationSyntax>? ReturnBackings(Dictionary<string, (TypeSymbol Type, DescriptorFact Fact)> beforeSuffix)
			{
				try
				{
					if (suffix is not null)
					{
						foreach (var statement in suffix.OfType<ExpressionStatementSyntax>())
						{
							// BindExit checks the exact selected field store and
							// its actual non-owning RHS on this alternative.
							if (!BindExit(statement))
								return null;
						}
					}

					var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
					return (source ?? following?.Expression) is { } expression && Collect(expression, callable.ReturnType, selected) ? selected : null;
				}
				finally
				{
					RestoreDescriptors(beforeSuffix);
				}
			}

			Dictionary<string, (TypeSymbol Type, DescriptorFact Fact)> CaptureDescriptors()
			{
				return aggregateSlots.Where(descriptors.ContainsKey).ToDictionary(slot => slot, slot => descriptors[slot], StringComparer.Ordinal);
			}

			void RestoreDescriptors(Dictionary<string, (TypeSymbol Type, DescriptorFact Fact)> facts)
			{
				foreach (var slot in aggregateSlots)
				{
					descriptors.Remove(slot);
					if (facts.TryGetValue(slot, out var origin))
						descriptors.Add(slot, origin);
				}
			}

			Dictionary<string, (VariableDeclarationSyntax Owner, PointerTypeSymbol Type)> Capture()
			{
				return slots.Where(aliases.ContainsKey).ToDictionary(slot => slot, slot => aliases[slot], StringComparer.Ordinal);
			}

			void Restore(Dictionary<string, (VariableDeclarationSyntax Owner, PointerTypeSymbol Type)> facts)
			{
				foreach (var slot in slots)
				{
					aliases.Remove(slot);
					if (facts.TryGetValue(slot, out var origin))
						aliases.Add(slot, origin);
				}
			}
		}

		static bool Terminates(SyntaxNode node)
		{
			return node switch
			{
				ReturnStatementSyntax => true,
				BlockStatementSyntax block => block.Statements.Any(Terminates),
				IfStatementSyntax { ElseClause: { } alternative } branch => Terminates(branch.ThenStatement) && Terminates(alternative.Body),
				_ => false
			};
		}

		// Repeated references transfer an allocation once; declaration
		// order is independent of the order of fields in the descriptor.
		IReadOnlyList<VariableDeclarationSyntax> Order(HashSet<VariableDeclarationSyntax> selected)
		{
			return Array.AsReadOnly(owners.Values.Where(selected.Contains).ToArray());
		}

		// Keep the allocation identity separate from the type of the
		// selected referent. Indirect and reference-bearing projections
		// cannot establish direct heap storage.
		(VariableDeclarationSyntax Owner, PointerTypeSymbol Type)? ResolveReference(ExpressionSyntax expression, PointerTypeSymbol reference)
		{
			if (expression is IdentifierExpressionSyntax alias && aliases.TryGetValue(alias.Name, out var retained)
				&& retained.Type.Equals(reference) && owners.TryGetValue(retained.Owner.Name, out var active)
				&& ReferenceEquals(active, retained.Owner))
				return retained;

			if (expression is not BorrowExpressionSyntax borrow || borrow.IsMutable != reference.IsMutable
				|| MovePathBuilder.TryBuild(borrow.Expression) is not { } path
				|| !owners.TryGetValue(path.Root, out var owner))
				return null;

			var referent = context.VariableSymbols[owner].Type;
			foreach (var projection in path.Steps)
			{
				if (projection.Kind != ProjectionStepKind.Field || referent is not StructTypeSymbol structure
					|| OwnershipTypeFacts.NeedsDestruction(structure, context)
					|| structure.FindField(projection.Name!) is not { IsCycleCut: false } field
					|| field.Type is PointerTypeSymbol)
					return null;

				referent = field.Type;
			}

			return referent.Equals(reference.ReferencedType) ? (owner, reference) : null;
		}

		bool Collect(ExpressionSyntax expression, TypeSymbol type, HashSet<VariableDeclarationSyntax> selected)
		{
			if (Describe(expression, type) is not { } fact)
				return false;

			selected.UnionWith(fact.Backings);
			return true;
		}

		DescriptorFact? Describe(ExpressionSyntax expression, TypeSymbol type)
		{
			// The selected default recipe for canonical nullable references
			// forms None, not a live reference with an unknown origin.
			if (expression is DefaultExpressionSyntax formation
				&& type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: true })
			{
				return context.ResolvedDefaultPlans.TryGetValue(formation, out var plan)
					&& plan.IsEligible && plan.Type.Equals(type) ? new DescriptorFact([]) : null;
			}

			if (expression is TernaryExpressionSyntax { Condition: IdentifierExpressionSyntax condition } conditional
				&& type is StructTypeSymbol or UnionTypeSymbol && parameters.Contains(condition.Name))
			{
				return Describe(conditional.ThenExpression, type) is { } then
					&& Describe(conditional.ElseExpression, type) is { } otherwise ? then.Join(otherwise) : null;
			}

			if (type is PointerTypeSymbol reference)
				return ResolveReference(expression, reference) is { } origin ? new DescriptorFact([origin.Owner]) : null;

			if (expression is IdentifierExpressionSyntax descriptor
				&& descriptors.TryGetValue(descriptor.Name, out var retained) && retained.Type.Equals(type))
			{
				return retained.Fact.Backings.All(owner => owners.TryGetValue(owner.Name, out var active) && ReferenceEquals(active, owner))
					? retained.Fact : null;
			}

			if (expression is StructInitializationExpressionSyntax aggregate)
			{
				if (type is StructTypeSymbol structure && !structure.HasDestructor
					&& context.ResolvedStructInitializers.TryGetValue(aggregate, out var fields)
					&& fields.Type.Equals(structure) && fields.Ordinals.Length == aggregate.Initializers.Count
					&& fields.Ordinals.Length == structure.Fields.Count)
				{
					var components = new Dictionary<int, DescriptorFact>();
					for (var index = 0; index < fields.Ordinals.Length; index++)
					{
						var ordinal = fields.Ordinals[index];
						var field = structure.Fields[ordinal];
						if (field.IsCycleCut || field.Type is PointerTypeSymbol { IsMutable: true }
							|| Describe(aggregate.Initializers[index].Expression, field.Type) is not { } value
							|| !components.TryAdd(ordinal, value))
							return null;
					}

					return DescriptorFact.Structure(components);
				}

				if (type is UnionTypeSymbol { IsUnsafe: false } union
					&& (!union.IsNpoEligible || union.IsCanonicalOption)
					&& aggregate.Initializers.Count == 1
					&& context.ResolvedTaggedInitializers.TryGetValue(aggregate.Initializers[0], out var variant)
					&& variant.Type.Equals(union))
				{
					// Tagged payload projections need active-variant evidence;
					// retain only the exact whole set at this boundary.
					return Describe(aggregate.Initializers[0].Expression, union.Fields[variant.Ordinal].Type) is { } payload
						? new DescriptorFact(payload.Backings) : null;
				}

				return null;
			}

			var independent = IsControlScalar(type) && ScalarType(expression)?.Equals(type) == true
				|| type.Equals(TypeSymbol.Void) && expression is VoidLiteralExpressionSyntax;
			return independent ? new DescriptorFact([]) : null;
		}
	}

	/// <summary>
	/// Only independent scalar control storage is admitted by the
	/// compatibility proof; reference-valued controls require effects.
	/// </summary>
	private static bool IsControlScalar(TypeSymbol type)
	{
		return type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.Bool);
	}
}
