using Cvolo.Analysis.Passes.Declaration;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Orders the declaration passes that register aliases, types, contracts,
/// functions, globals, and extensions before later semantic validation runs.
/// </summary>
public sealed class DeclarationPass(BindingContext context)
{
	private readonly TypeAliasValidator _aliases = new(context);
	private readonly TypeDeclarationRegistrar _types = new(context);
	private readonly ContractHierarchyLinker _contracts = new(context);
	private readonly EmbedLinker _embeds = new(context);
	private readonly EmbeddedMethodPromoter _embeddedMethods = new(context);
	private readonly DestructorValidator _destructors = new(context);
	private readonly GenericDefaultConstraintValidator _genericDefaults = new(context);
	private readonly GenericDefaultCopyValidator _genericDefaultCopies = new(context);
	private readonly FunctionDeclarationRegistrar _functions = new(context);
	private readonly GlobalVariableRegistrar _globals = new(context);
	private readonly ExposeUsingValidator _exposeUsings = new(context);
	private readonly NamespaceAliasValidator _namespaceAliases = new(context);
	private readonly NativeAbiPostDeclarationValidator _nativeAbiPost = new(context);
	private readonly BuiltinValidator _builtins = new(context);
	private ExtensionRegistrar? _extensions;

	/// <summary>
	/// Lazily creates the extension declaration registrar after the first
	/// extension declaration is encountered.
	/// </summary>
	private ExtensionRegistrar Extensions
	{
		get => _extensions ??= new(context, _functions, _destructors);
	}

	/// <summary>
	/// The compiler's built-in attribute names, without the optional <c>Attribute</c> suffix, in
	/// declaration order. Tooling surfaces use this forwarding property to preserve the existing
	/// <see cref="DeclarationPass"/> API while attribute semantics live in <see cref="AttributeValidator"/>.
	/// </summary>
	public static IReadOnlyCollection<string> IntrinsicAttributeNames
	{
		get => AttributeValidator.IntrinsicAttributeNames;
	}

	/// <summary>
	/// Executes the ordered declaration passes over every compilation unit,
	/// preserving namespace context while each declaration is registered.
	/// </summary>
	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		_builtins.Validate(units);
		_exposeUsings.Process(units);
		_namespaceAliases.Register(units);

		// Pass 0a-pre: Register all type aliases before any type/field/parameter resolution
		// so struct fields and function signatures may reference them. Names are reserved
		// now; underlying types are validated eagerly in Pass 0a-post (below).
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var aliasMembers = context.CurrentNamespace is not null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in aliasMembers)
			{
				if (member is TypeAliasDeclarationSyntax aliasDeclaration)
				{
					_aliases.Declare(aliasDeclaration);
				}
			}
		}

		// Pass 0a-A (identity): publish the nominal identity of every Struct/Union/Interface/
		// Protocol/Enum/Delegate across all files before any of them resolves a named type.
		// Nothing below this pass may depend on unit enumeration order: a field, variant, or
		// signature may name a type declared in any unit, forward or backward.
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			_types.PredeclareTypes(unit);
		}

		// Pass 0a-B (storage): resolve struct fields and union variants into the published
		// identities. Each declaration is completed under the lexical context of the unit that
		// declared it, and the placeholder object is populated in place so references captured
		// during forward resolution stay valid.
		_types.CompleteStorage();

		// Pass 0a-C (headers): resolve delegate signatures and protocol canonical members. This
		// runs after storage because delegate native-ABI and provenance rules inspect aggregate
		// contents transitively.
		_types.CompleteHeaders();

		// Pass 0a-post: Eagerly validate every type alias now that all real type names are
		// registered — alias-vs-type conflicts, unresolvable targets (CVL1200), alias cycles
		// (CVL1201), and aliases in `where` constraints (CVL1202).
		_aliases.Validate(units);

		// Pass 0b: Link contract hierarchy (`:` base clauses) after every raw contract symbol exists.
		_contracts.Link(units);

		// Pass 0c: Link `struct T embed Base` clauses — validate the embedded type,
		// detect cycles/generics, and rebuild struct symbols with the embedded
		// fields flattened at the FRONT of their layout.
		_embeds.Link(units);

		// Pass 1: Register all Function/Extern signatures across all files.
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = unit.NamespaceDeclaration is not null ? unit.NamespaceDeclaration.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is FunctionDeclarationSyntax function)
				{
					_functions.DeclareFunction(function);
				}
				else if (member is ExternDeclarationSyntax externDeclaration)
				{
					_functions.DeclareExternFunction(externDeclaration);
				}
				else if (member is ExternBlockSyntax externBlock)
				{
					_functions.DeclareExternBlock(externBlock);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					_functions.DeclareExposeExternBlock(exportBlock);
				}
				else if (member is ExtensionDeclarationSyntax extensionDeclaration)
				{
					Extensions.Declare(extensionDeclaration);
				}
				else if (member is GlobalVariableDeclarationSyntax globalDeclaration)
				{
					_globals.Declare(globalDeclaration);
				}
			}
		}

		// Pass 1.1: interface conformances are staged until every requires-clause can be proved
		// against the complete set of extensions, independent of declaration order.
		context.PublishPendingInterfaceConformances();

		// Pass 1.25: namespace alias targets are now checkable against every registry. An imported
		// namespace is frequently implied only by the symbols beneath it (a package-rehydrated
		// namespace holding no declaration of its own), so this must run after Pass 1.
		_namespaceAliases.ValidateTargets(units);

		// Pass 1.3: extension destructors are now known; revalidate native ABI resource ownership.
		_nativeAbiPost.Validate();

		// Pass 1.5: Promote embedded-type extension methods onto every struct that
		// embeds them — `w.TakeDamage(20)` on a struct that `embed`s BaseEntity
		// resolves BaseEntity's extension with the outer struct as `this`.
		_embeddedMethods.Promote(units);

		// Pass 2: Enforce the destructor nesting-depth limit (Memory & Safety §2). Run after every
		// struct symbol (embeds included) is fully materialized so the transitive ownership graph
		// is complete.
		_destructors.ValidateDepth(units);

		// Pass 2.5: Validate that default generic parameter types satisfy their `where X : T`
		// constraints (CVL1042). This must run AFTER Pass 1 registers extension methods —
		// structural protocol conformance is proven by the presence of the extended methods
		// on the concrete type — so it cannot live inside Pass 0a's DeclareStruct.
		_genericDefaultCopies.Validate(units);
		_genericDefaults.Validate(units);
	}
}
