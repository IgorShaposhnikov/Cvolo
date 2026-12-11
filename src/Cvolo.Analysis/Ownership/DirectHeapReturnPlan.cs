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
	/// The return immediately follows a branch containing only checked
	/// reference-slot rebindings or whole descriptor stores. Lower it on the original predecessors,
	/// rather than evaluating the branch condition a second time.
	/// </summary>
	public bool SplitPredecessor { get; init; }
}

/// <summary>
/// A bounded compatibility proof for direct unbound heap returns before
/// escaping backing is represented by HIR/MIR. Fresh objects in lexical
/// blocks, scalar literal initialization, exact reference slot rebindings,
/// scalar condition parameters and whole aggregate descriptor stores are admitted.
/// Direct field borrows retain the enclosing allocation, not a field-sized
/// allocation. Only active initializer fields contribute backing obligations.
/// Calls, referent mutation, repeated activation and captures remain opaque.
/// The selected declaration is the owner, not the reference result type.
/// </summary>
internal static class DirectHeapReturnPlan
{
	internal static IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? TryBind(BindingContext context, FunctionDeclarationSyntax function)
	{
		if (context.Diagnostics.HasErrors
			|| !context.DeclaredFunctionSymbols.TryGetValue(function, out var callable)
			|| callable.SafetyTier != SafetyTier.Unbound || callable.CallableKind != CallableKind.Free
			|| callable.ReturnType is not (PointerTypeSymbol or StructTypeSymbol or UnionTypeSymbol)
			|| callable.Parameters.Any(parameter => !parameter.Type.Equals(TypeSymbol.Bool)))
			return null;

		var parameters = callable.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
		var owners = new Dictionary<string, VariableDeclarationSyntax>(StringComparer.Ordinal);
		var aliases = new Dictionary<string, (VariableDeclarationSyntax Owner, PointerTypeSymbol Type)>(StringComparer.Ordinal);
		var rebindable = new Dictionary<string, PointerTypeSymbol>(StringComparer.Ordinal);
		var descriptors = new Dictionary<string, (TypeSymbol Type, HashSet<VariableDeclarationSyntax> Backings)>(StringComparer.Ordinal);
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

			if (local.Type is PointerTypeSymbol aliasType && !local.IsHeapAllocated)
			{
				if (declaration.Initializer is not { } operand
					|| ResolveReference(operand, aliasType) is not { } origin)
					return false;

				aliases.Add(declaration.Name, origin);
				if (local.IsMutable)
					rebindable.Add(declaration.Name, aliasType);

				return true;
			}

			if (!local.IsHeapAllocated && local.Type is StructTypeSymbol or UnionTypeSymbol
				&& !OwnershipTypeFacts.NeedsDestruction(local.Type, context) && declaration.Initializer is { } descriptor)
			{
				var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				if (!Collect(descriptor, local.Type, selected))
					return false;

				descriptors.Add(declaration.Name, (local.Type, selected));
				if (local.IsMutable)
					writableDescriptors.Add(declaration.Name, local.Type);

				return true;
			}

			if (declaration.Initializer is not HeapAllocationExpressionSyntax { Expression: StructInitializationExpressionSyntax initializer }
				|| !local.IsHeapAllocated || local.Type is not StructTypeSymbol structure
				|| structure.Fields.Any(field => field.IsCycleCut || !field.Type.Equals(TypeSymbol.Int))
				|| initializer.Initializers.Count != structure.Fields.Count
				|| !initializer.Initializers.Select(field => field.MemberName).ToHashSet(StringComparer.Ordinal)
					.SetEquals(structure.Fields.Select(field => field.Name))
				|| initializer.Initializers.Any(field => field.Expression is not IntegerLiteralExpressionSyntax))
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
						&& parameters.Contains(condition.Name)
						&& index + 1 < block.Statements.Count
						&& block.Statements[index + 1] is ReturnStatementSyntax { Expression: IdentifierExpressionSyntax result } returned
						&& (rebindable.ContainsKey(result.Name) || writableDescriptors.ContainsKey(result.Name))
						&& IsDescriptorWriteOnly(branch.ThenStatement)
						&& (branch.ElseClause is null || IsDescriptorWriteOnly(branch.ElseClause.Body)))
					{
						if (!BindBranch(branch, returned))
							return false;

						if (returns.ContainsKey(returned))
							index++;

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
					owners.Remove(name);
					aliases.Remove(name);
					rebindable.Remove(name);
					descriptors.Remove(name);
					writableDescriptors.Remove(name);
				}
			}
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
					var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
					if (!Collect(store.Right, type, selected))
						return false;

					// Replace the whole fact. Existing descriptor copies keep
					// their original set; no in-place mutation of a set.
					descriptors[target.Name] = (type, selected);
					return true;
				}

				case IfStatementSyntax { Condition: IdentifierExpressionSyntax condition } branch:
					return parameters.Contains(condition.Name) && BindBranch(branch);

				case BlockStatementSyntax { DeferredAction: null, IsFinallyExitCopy: false } block:
					return BindBlock(block);

				default:
					return false;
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
			return writableDescriptors.TryGetValue(name, out var type)
				&& !context.ResolvedReferenceRebinds.Contains(assignment)
				&& context.ResolvedBinaryExpressions.TryGetValue(assignment, out var binding)
				&& binding.IsSuccess && binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.Assignment
				&& binding.LeftType?.Equals(type) == true && binding.RightType?.Equals(type) == true
				&& binding.LeftConversion is { IsIdentity: true } && binding.RightConversion is { IsIdentity: true };
		}

		// The same source return must have one exact allocation set per edge.
		// A terminating predecessor does not contribute to the join.
		// Disagreement forgets the slot's origin, but a later exact rebind
		// can establish it again. Never union distinct owner obligations.
		bool BindBranch(IfStatementSyntax branch, ReturnStatementSyntax? following = null)
		{
			var slots = rebindable.Keys.ToArray();
			var entry = Capture();
			var aggregateSlots = writableDescriptors.Keys.ToArray();
			var aggregateEntry = CaptureDescriptors();
			if (!BindExit(branch.ThenStatement))
				return false;

			var then = Capture();
			var thenDescriptors = CaptureDescriptors();
			var thenBackings = ReturnBackings();
			Restore(entry);
			RestoreDescriptors(aggregateEntry);
			if (branch.ElseClause is { } alternative && !BindExit(alternative.Body))
				return false;

			var otherwise = Capture();
			var elseDescriptors = CaptureDescriptors();
			var elseBackings = ReturnBackings();
			if (following is not null && thenBackings is not null && elseBackings is not null
				&& !thenBackings.SetEquals(elseBackings))
			{
				return returns.TryAdd(following, new HeapReturnSelection(Order(thenBackings), Order(elseBackings)) { SplitPredecessor = true });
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
				if (thenFallsThrough && thenDescriptors.TryGetValue(slot, out var left)
					&& (!elseFallsThrough || elseDescriptors.TryGetValue(slot, out var right) && left.Backings.SetEquals(right.Backings)))
				{
					descriptors.Add(slot, left);
				}
				else if (!thenFallsThrough && elseFallsThrough && elseDescriptors.TryGetValue(slot, out var remaining))
				{
					descriptors.Add(slot, remaining);
				}
			}

			return true;

			HashSet<VariableDeclarationSyntax>? ReturnBackings()
			{
				var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				return following?.Expression is { } expression && Collect(expression, callable.ReturnType, selected) ? selected : null;
			}

			Dictionary<string, (TypeSymbol Type, HashSet<VariableDeclarationSyntax> Backings)> CaptureDescriptors()
			{
				return aggregateSlots.Where(descriptors.ContainsKey).ToDictionary(slot => slot, slot => descriptors[slot], StringComparer.Ordinal);
			}

			void RestoreDescriptors(Dictionary<string, (TypeSymbol Type, HashSet<VariableDeclarationSyntax> Backings)> facts)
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
			// The selected default recipe for canonical nullable references
			// forms None, not a live reference with an unknown origin.
			if (expression is DefaultExpressionSyntax formation
				&& type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: true })
				return context.ResolvedDefaultPlans.TryGetValue(formation, out var plan)
					&& plan.IsEligible && plan.Type.Equals(type);

			if (expression is TernaryExpressionSyntax { Condition: IdentifierExpressionSyntax condition } conditional
				&& type is StructTypeSymbol or UnionTypeSymbol && parameters.Contains(condition.Name))
			{
				var thenBackings = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				var elseBackings = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				if (!Collect(conditional.ThenExpression, type, thenBackings) || !Collect(conditional.ElseExpression, type, elseBackings)
					|| !thenBackings.SetEquals(elseBackings))
					return false;

				selected.UnionWith(thenBackings);
				return true;
			}

			if (type is PointerTypeSymbol reference)
			{
				if (ResolveReference(expression, reference) is not { } origin)
					return false;

				selected.Add(origin.Owner);
				return true;
			}

			if (expression is IdentifierExpressionSyntax descriptor
				&& descriptors.TryGetValue(descriptor.Name, out var retained) && retained.Type.Equals(type))
			{
				// A copied descriptor cannot extend the lifetime of a
				// backing whose lexical activation has already ended.
				if (retained.Backings.Any(owner => !owners.TryGetValue(owner.Name, out var active) || !ReferenceEquals(active, owner)))
					return false;

				selected.UnionWith(retained.Backings);
				return true;
			}

			if (expression is StructInitializationExpressionSyntax aggregate)
			{
				if (type is StructTypeSymbol structure && !structure.HasDestructor
					&& context.ResolvedStructInitializers.TryGetValue(aggregate, out var fields)
					&& fields.Type.Equals(structure) && fields.Ordinals.Length == aggregate.Initializers.Count
					&& fields.Ordinals.Length == structure.Fields.Count)
				{
					for (var index = 0; index < fields.Ordinals.Length; index++)
					{
						var field = structure.Fields[fields.Ordinals[index]];
						if (field.IsCycleCut || field.Type is PointerTypeSymbol { IsMutable: true }
							|| !Collect(aggregate.Initializers[index].Expression, field.Type, selected))
							return false;
					}

					return true;
				}

				if (type is UnionTypeSymbol { IsUnsafe: false } union
					&& (!union.IsNpoEligible || union.IsCanonicalOption)
					&& aggregate.Initializers.Count == 1
					&& context.ResolvedTaggedInitializers.TryGetValue(aggregate.Initializers[0], out var variant)
					&& variant.Type.Equals(union))
				{
					return Collect(aggregate.Initializers[0].Expression, union.Fields[variant.Ordinal].Type, selected);
				}

				return false;
			}

			return type.Equals(TypeSymbol.Int) && expression is IntegerLiteralExpressionSyntax
				|| type.Equals(TypeSymbol.Bool) && expression is BooleanLiteralExpressionSyntax
				|| type.Equals(TypeSymbol.Void) && expression is VoidLiteralExpressionSyntax;
		}
	}
}
