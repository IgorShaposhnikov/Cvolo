using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Owns declaration-time destructor rules and the transitive cleanup-depth validation performed
/// after all type and extension symbols have been registered.
/// </summary>
internal sealed class DestructorValidator(BindingContext context)
{
	// Memory & Safety spec §2: the destructor nesting depth is capped. Dropping a value of a
	// deeply nested (by-value) move type would recurse once per nested owner; past this bound we
	// refuse to compile rather than risk unbounded cleanup recursion.
	private const int MaxDestructorNestingDepth = 1024;

	private const string CyclicDestructorDepthError = "Cyclic destructor nesting depth exceeded. Please use an arena allocator or manual cleanup.";

	/// <summary>
	/// Validates a destructor declaration before its ordinary extension-method symbol is built.
	/// The destructor name must match the extended type and each type may own only one destructor.
	/// </summary>
	public bool ValidateDeclaration(string extendedTypeName, TypeSymbol extendedType, FunctionDeclarationSyntax method)
	{
		if (method.Name[1..] != extendedTypeName)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Destructor name '{method.Name}' does not match extended type '{extendedTypeName}'.";
			context.Diagnostics.Report(
				currentFileContext,
				method.NameSpan,
				message,
				DiagnosticIds.DestructorNameDoesNotMatchExtendedType);

			return false;
		}

		if (context.Destructors.ContainsKey(extendedType.Identity))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Duplicate destructor definition for type '{extendedTypeName}'.";
			context.Diagnostics.Report(
				currentFileContext,
				method.NameSpan,
				message,
				DiagnosticIds.DuplicateDestructorDefinitionForType);

			return false;
		}

		return true;
	}

	/// <summary>
	/// Records the successfully registered destructor symbol for later cleanup and depth analysis.
	/// </summary>
	public void Register(TypeSymbol extendedType, FunctionSymbol symbol)
	{
		context.RegisterDestructor(extendedType, symbol);
	}

	/// <summary>
	/// Checks nominal cleanup roots after declaration registration, then
	/// rechecks the final child authority and concrete generic roots after
	/// body validation. A generic application can first appear inside a
	/// function body and need not be reachable from a nominal struct.
	/// </summary>
	public void ValidateDepth(IEnumerable<CompilationUnitSyntax> units, bool checkedBodies = false)
	{
		var constructed = checkedBodies
			? context.GetConstructedAggregateTypes().ToLookup(type => type.Identity.ConstructedDefinition)
			: null;
		var checkedTypes = new HashSet<TypeIdentity>();
		var cleanupCache = new Dictionary<TypeIdentity, bool>();

		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				TypeSymbol? definition;
				int arity;
				switch (member)
				{
					case StructDeclarationSyntax structure:
						definition = context.StructTypes.GetValueOrDefault(
							context.GetMangledName(structure.Name, context.CurrentNamespace));
						arity = structure.GenericParameters.Count;

						break;

					case UnionDeclarationSyntax { IsUnsafe: false } union:
						definition = context.UnionTypes.GetValueOrDefault(
							context.GetMangledName(union.Name, context.CurrentNamespace));
						arity = union.GenericParameters.Count;

						break;

					default:
						continue;
				}

				if (definition is null)
					continue;

				if (arity == 0)
				{
					CheckDepth(definition, member);
				}
				else if (constructed is not null)
				{
					foreach (var concrete in constructed[definition.Identity])
					{
						CheckDepth(concrete, member);
					}
				}
			}
		}

		// <summary>
		// Validates cleanup depth for one type identity and reports the declaration when the bound is exceeded.
		// </summary>
		void CheckDepth(TypeSymbol type, SyntaxNode declaration)
		{
			if (!checkedTypes.Add(type.Identity))
				return;

			if (type.Identity.IsDependent)
				return;

			if (type.OpenApplication is not null)
				return;

			if (type is (StructTypeSymbol { IsLayoutComplete: false }
				or UnionTypeSymbol { IsLayoutComplete: false }))
			{
				return;
			}

			var depth = DestructorDepth(type, new HashSet<TypeIdentity>(), checkedBodies, cleanupCache);
			if (depth <= MaxDestructorNestingDepth)
				return;

			var message = type.Identity.ConstructedDefinition is not null
				? $"{CyclicDestructorDepthError} Concrete type: '{type.Name}'."
				: CyclicDestructorDepthError;
			var file = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(file, declaration.Span, message, DiagnosticIds.CyclicDestructorDepthError);
		}
	}

	/// <summary>
	/// Returns whether dropping <paramref name="type"/> performs user-visible cleanup either
	/// directly or through an owned aggregate field. Pointer and primitive/type-parameter values
	/// do not contribute owned cleanup.
	/// </summary>
	private bool DestructorNeedsCleanup(TypeSymbol type, Dictionary<TypeIdentity, bool> cache)
	{
		// Only cache queries started with an empty active path. A recursive
		// probe can be cut by a cycle and is not a context-free result.
		if (cache.TryGetValue(type.Identity, out var cached))
			return cached;

		var needsCleanup = DestructorNeedsCleanup(type, new HashSet<TypeIdentity>());
		cache.Add(type.Identity, needsCleanup);

		return needsCleanup;
	}

	/// <summary>
	/// Aggregate payload graphs may be cyclic by value across declaration units, so the walk carries
	/// the active aggregate path. A type already on that path contributes no further cleanup and the
	/// branch is cut, which keeps the probe terminating instead of recursing until the stack is
	/// exhausted. Semantic identities distinguish declarations even when their names coincide.
	/// </summary>
	private bool DestructorNeedsCleanup(TypeSymbol type, HashSet<TypeIdentity> active)
	{
		switch (type)
		{
			case ArrayTypeSymbol arrayType:
				return DestructorNeedsCleanup(arrayType.ElementType, active);

			case SliceTypeSymbol sliceType:
				return DestructorNeedsCleanup(sliceType.ElementType, active);

			case StructTypeSymbol structType:
				if (HasOwnDestructor(structType))
					return true;

				if (!active.Add(structType.Identity))
					return false;

				var structOwned = structType.Fields.Any(field => DestructorNeedsCleanup(field.Type, active));
				active.Remove(structType.Identity);

				return structOwned;

			case UnionTypeSymbol unionType:
				if (!active.Add(unionType.Identity))
					return false;

				var unionOwned = unionType.Fields.Any(field => !field.IsVoidVariant && DestructorNeedsCleanup(field.Type, active));
				active.Remove(unionType.Identity);

				return unionOwned;

			default:
				return false;
		}
	}

	/// <summary>
	/// Returns whether the struct has an explicitly registered destructor that owns cleanup for its
	/// complete payload.
	/// </summary>
	private bool HasOwnDestructor(StructTypeSymbol structType)
	{
		return context.Destructors.ContainsKey(structType.Identity);
	}

	/// <summary>
	/// Computes the maximum cleanup-recursion depth reachable from <paramref name="type"/> through
	/// owned fields. A custom destructor is a base case only while its
	/// legacy payload responsibility is retained. For an eligible empty
	/// local body the P02 epilogue also descends into its children. After
	/// body validation, the same walk uses the checked child authority.
	/// The path set is a defensive cycle guard.
	/// </summary>
	private int DestructorDepth(TypeSymbol type, HashSet<TypeIdentity> path, bool checkedBodies, Dictionary<TypeIdentity, bool> cleanupCache)
	{
		if (type is ArrayTypeSymbol arrayType)
		{
			if (!DestructorNeedsCleanup(arrayType.ElementType, cleanupCache))
				return 0;

			if (!path.Add(type.Identity))
				return 0;

			var depth = 1 + DestructorDepth(arrayType.ElementType, path, checkedBodies, cleanupCache);
			path.Remove(type.Identity);

			return depth;
		}

		if (type is SliceTypeSymbol sliceType)
		{
			if (!DestructorNeedsCleanup(sliceType.ElementType, cleanupCache))
				return 0;

			if (!path.Add(type.Identity))
				return 0;

			var depth = 1 + DestructorDepth(sliceType.ElementType, path, checkedBodies, cleanupCache);
			path.Remove(type.Identity);

			return depth;
		}

		if (type is UnionTypeSymbol unionType)
		{
			var variants = unionType.Fields
				.Where(field => !field.IsVoidVariant && DestructorNeedsCleanup(field.Type, cleanupCache))
				.ToList();
			if (variants.Count == 0)
				return 0;

			if (!path.Add(type.Identity))
				return 0;

			var depth = 1 + variants.Max(field =>
				DestructorDepth(field.Type, path, checkedBodies, cleanupCache));
			path.Remove(type.Identity);

			return depth;
		}

		if (type is StructTypeSymbol structType)
		{
			// This includes prospective empty bodies before validation and uses
			// the actual admitted authority after nonempty bodies are checked.
			if (context.Destructors.TryGetValue(structType.Identity, out var destructor))
			{
				var descendsIntoChildren = checkedBodies
					? context.HasCheckedDestructorChildren(destructor)
					: context.IsEmptyLocalDestructor(destructor);
				if (!descendsIntoChildren)
					return 0;
			}

			var fields = structType.Fields
				.Where(field => DestructorNeedsCleanup(field.Type, cleanupCache))
				.ToList();
			if (fields.Count == 0)
				return 0;

			if (!path.Add(type.Identity))
				return 0;

			var depth = 1 + fields.Max(field =>
				DestructorDepth(field.Type, path, checkedBodies, cleanupCache));
			path.Remove(type.Identity);

			return depth;
		}

		return 0;
	}
}
