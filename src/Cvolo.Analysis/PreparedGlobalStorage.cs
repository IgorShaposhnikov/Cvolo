using System.Collections.Immutable;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Static storage selection for the current managed executable product.
/// The initializer is the existing bound semantic plan, not an LLVM
/// constant or a second interpretation of the initializer expression.
/// </summary>
public sealed class PreparedGlobalStorage
{
	private readonly GlobalVariableDeclarationSyntax _declaration;
	private readonly VariableSymbol _symbol;
	private readonly CompilationUnitSyntax? _declaringUnit;
	private readonly HirGlobalInitializer? _boundInitializer;
	private readonly Visibility _visibility;
	private readonly string? _library;
	private readonly string? _callingConvention;
	private readonly (string? Windows, string? Linux, string? Mac) _libraryPaths;

	internal PreparedGlobalStorage(GlobalVariableDeclarationSyntax declaration, VariableSymbol symbol, HirGlobalStorage storage, bool definesStorage, bool externalLinkage, CompilationUnitSyntax? emissionUnit = null)
	{
		_declaration = declaration;
		_symbol = symbol;
		_declaringUnit = symbol.DeclaringUnit;
		EmissionUnit = emissionUnit;
		_boundInitializer = symbol.BoundStaticInitializer;
		Storage = storage;
		_visibility = symbol.Visibility;
		_library = symbol.LibraryName;
		_callingConvention = symbol.CallingConvention;
		_libraryPaths = (symbol.WinPath, symbol.LinuxPath, symbol.MacPath);
		QualifiedName = symbol.QualifiedGlobalName;
		ShortName = symbol.Name;
		NativeName = symbol.IsForeign ? symbol.ImportName ?? symbol.Name : QualifiedName;
		Type = symbol.Type;
		IsForeign = symbol.IsForeign;
		IsConstant = !symbol.IsForeign && !symbol.IsMutable;
		DefinesStorage = definesStorage;
		ExternalLinkage = externalLinkage;
	}

	public string QualifiedName { get; }
	public string ShortName { get; }
	public string NativeName { get; }
	public TypeSymbol Type { get; }
	public bool IsForeign { get; }
	public bool IsConstant { get; }
	public bool DefinesStorage { get; }
	public bool ExternalLinkage { get; }

	/// <summary>
	/// Exact semantic storage identity, including imported object linkage.
	/// </summary>
	internal HirGlobalStorage Storage { get; }
	internal CompilationUnitSyntax? EmissionUnit { get; }
	internal bool IsPublic => _visibility == Visibility.Public;
	internal HirGlobalInitializer? BoundInitializer => _boundInitializer;

	/// <summary>
	/// Admit a static definition independently of function-local HIR
	/// storage shapes. The bound formation remains the value authority;
	/// only finite detached storage with exact physical receipts is
	/// supported here. No reference or resource proof is synthesized.
	/// </summary>
	internal bool SupportsDetachedStaticDefinition(PreparedPhysicalContracts physical)
	{
		if (!DefinesStorage || IsForeign || BoundInitializer is not { } initializer
			|| initializer.Storage != Storage || !initializer.MatchesStorage(Type, physical.Target.PointerBytes * 8)
			|| initializer.Callable is not null)
			return false;

		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return Visit(Type);

		bool Visit(TypeSymbol type)
		{
			if (type.Identity.IsDependent || !physical.TryGetStorage(type.Identity, out var receipt)
				|| !ReferenceEquals(receipt.Symbol, type) || receipt.Layout is not { } layout)
				return false;

			if (verified.Contains(type.Identity))
				return true;

			if (!active.Add(type.Identity))
				return false;

			var valid = ScalarPrimitiveFacts.IsScalar(type.Identity) || (type switch
			{
				EnumTypeSymbol enumeration => Visit(enumeration.StorageType),
				ArrayTypeSymbol { Size: > 0 } array => Visit(array.ElementType),
				StructTypeSymbol { IsLayoutComplete: true, HasDestructor: false, IsCanonicalFormatter: false } structure
					=> physical.TryGetStructFields(structure, out var fields)
						&& receipt.Structure is { } plan && plan.Size == layout.Size && plan.Alignment == layout.Alignment
						&& plan.Fields.Count == fields.Length && fields.All(field => Visit(field.Type)),
				UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: false, IsUnsafe: false, IsLayoutComplete: true } union
					=> receipt.Union is { Representation: UnionRepresentation.Tagged } && union.NoneVariant is not null
						&& union.Fields.All(field => field.IsVoidVariant || Visit(field.Type)),
				_ => false
			});

			active.Remove(type.Identity);
			if (valid)
				verified.Add(type.Identity);

			return valid;
		}
	}

	/// <summary>
	/// The foreign declaration is an interface, not a local definition.
	/// The physical consumer supports native object representations that
	/// agree with ordinary MIR storage. A top-level foreign boolean uses
	/// its dedicated byte load/store adapter.
	/// </summary>
	internal bool SupportsForeignTransport => IsForeign && !DefinesStorage && ExternalLinkage && !IsConstant
		&& BoundInitializer is null && Storage.IsForeign && Storage.Type.Equals(Type.Identity)
		&& Storage.ForeignLinkage is { } linkage && linkage.IsByteBoolean == Type.Identity.Equals(TypeSymbol.Bool.Identity)
		&& !string.IsNullOrEmpty(_library) && linkage.Library == _library && linkage.Symbol == NativeName
		&& linkage.CallingConvention == (_callingConvention ?? "C")
		&& NativeAbiRepresentability.IsNativeAbiRepresentable(Type, NativeAbiPosition.ForeignGlobalStorage)
		&& !NativeAbiSemanticSafety.ContainsResourceBearingValue(Type)
		&& SupportsNativeObject(Type, true);

	/// <summary>
	/// By-value nested boolean storage is not interchangeable with MIR
	/// boolean values. Preserve the existing native layout restriction
	/// instead of using an unchecked aggregate or pointer conversion.
	/// </summary>
	private static bool SupportsNativeObject(TypeSymbol type, bool root = false)
	{
		if (type.Identity.Equals(TypeSymbol.Bool.Identity))
			return root;

		if (Cvolo.Analysis.Semantics.ScalarPrimitiveFacts.IsScalar(type.Identity))
			return true;

		return type switch
		{
			RawPointerTypeSymbol => true,
			DelegateTypeSymbol { IsNative: true } => true,
			EnumTypeSymbol { HasExplicitStorageType: true } enumeration => SupportsNativeObject(enumeration.StorageType),
			ArrayTypeSymbol { Size: > 0 } array => SupportsNativeObject(array.ElementType),
			StructTypeSymbol { IsSequentialLayout: true, HasDestructor: false, IsLayoutComplete: true } structure
				=> structure.StorageFields.All(field => SupportsNativeObject(field.Type)),
			UnionTypeSymbol { IsUnsafe: true, IsLayoutComplete: true } union
				=> union.Fields.All(field => !field.IsVoidVariant && SupportsNativeObject(field.Type)),
			_ => false
		};
	}

	/// <summary>
	/// An archive-backed package API global is a declaration of the linked
	/// producer module's data object. The selected implementation, API
	/// fingerprint and prepared physical storage must all agree; unlike a
	/// foreign declaration, this storage has no native library binding.
	/// </summary>
	internal bool SupportsImportedPackageStorage(PreparedExecutableCompilation compilation)
	{
		return !DefinesStorage && !IsForeign && ExternalLinkage && IsPublic
			&& !Storage.IsForeign && Storage.Type.Equals(Type.Identity)
			&& Storage.IsMutable == _symbol.IsMutable && BoundInitializer is null
			&& compilation.TryGetExternalPackageAuthorization(EmissionUnit, out _)
			&& compilation.PhysicalContracts.TryGetStorage(Type.Identity, out var physical)
			&& ReferenceEquals(physical.Symbol, Type) && physical.Layout is not null;
	}

	/// <summary>
	/// A native object declaration has its own physical root even when
	/// no executable body references it. Require the existing native
	/// interface predicate and every embedded storage receipt. This does
	/// not extend the set of permitted operations on foreign places.
	/// </summary>
	internal bool SupportsIndependentForeignDeclaration(PreparedPhysicalContracts physical)
	{
		if (!SupportsForeignTransport)
			return false;

		foreach (var identity in ForeignObjectTypes())
		{
			if (!physical.TryGetStorage(identity, out var receipt) || receipt.Symbol is not { } symbol
				|| !symbol.Identity.Equals(identity) || receipt.Layout is not { } layout)
				return false;

			if (identity.Equals(Type.Identity) && !ReferenceEquals(symbol, Type))
				return false;

			if (symbol is StructTypeSymbol structure && (!physical.TryGetStructFields(structure, out var fields)
				|| receipt.Structure is not { } plan || plan.Fields.Count != fields.Length
				|| plan.Size != layout.Size || plan.Alignment != layout.Alignment))
				return false;

			if (symbol is UnionTypeSymbol && receipt.Union is not { Representation: UnionRepresentation.Raw })
				return false;
		}

		return true;
	}

	/// <summary>
	/// The exact by-value storage closure of this foreign declaration.
	/// Pointer pointees and callable signatures are not embedded fields.
	/// </summary>
	internal IEnumerable<TypeIdentity> ForeignObjectTypes()
	{
		if (!SupportsForeignTransport)
			yield break;

		var pending = new Stack<TypeSymbol>();
		var seen = new HashSet<TypeIdentity>();
		pending.Push(Type);
		while (pending.TryPop(out var type))
		{
			if (!seen.Add(type.Identity))
				continue;

			yield return type.Identity;
			switch (type)
			{
				case StructTypeSymbol structure:
					foreach (var field in structure.StorageFields)
					{
						pending.Push(field.Type);
					}

					break;

				case UnionTypeSymbol union:
					foreach (var field in union.Fields)
					{
						pending.Push(field.Type);
					}

					break;

				case ArrayTypeSymbol array:
					pending.Push(array.ElementType);
					break;

				case EnumTypeSymbol enumeration:
					pending.Push(enumeration.StorageType);
					break;
			}
		}
	}

	/// <summary>
	/// External declarations have no initializer demand in this module.
	/// A defined zero initializer remains distinct from an absent plan.
	/// </summary>
	public StaticInitializerPlan? Initializer => DefinesStorage ? _boundInitializer?.Plan : null;

	/// <summary>
	/// A different declaration, symbol, storage plan or linkage input
	/// cannot replace this prepared selection by matching its spelling.
	/// </summary>
	internal bool MatchesCurrent(GlobalVariableDeclarationSyntax declaration, VariableSymbol symbol)
	{
		return ReferenceEquals(_declaration, declaration) && ReferenceEquals(_symbol, symbol)
			&& ReferenceEquals(_declaringUnit, symbol.DeclaringUnit)
			&& ReferenceEquals(_boundInitializer, symbol.BoundStaticInitializer)
			&& ReferenceEquals(Type, symbol.Type) && _visibility == symbol.Visibility
			&& QualifiedName == symbol.QualifiedGlobalName && IsForeign == symbol.IsForeign
			&& Storage.IsMutable == symbol.IsMutable && _library == symbol.LibraryName && _callingConvention == symbol.CallingConvention
			&& _libraryPaths == (symbol.WinPath, symbol.LinuxPath, symbol.MacPath)
			&& IsConstant == (!symbol.IsForeign && !symbol.IsMutable)
			&& NativeName == (symbol.IsForeign ? symbol.ImportName ?? symbol.Name : symbol.QualifiedGlobalName);
	}

	/// <summary>
	/// Revalidates this frozen storage selection against the symbols it was
	/// originally captured from, without retaining live binder collections.
	/// </summary>
	internal bool MatchesCapturedCurrent()
	{
		return MatchesCurrent(_declaration, _symbol);
	}
}

public sealed partial class BindingContext
{
	/// <summary>
	/// Selects global storage for the retained isolated emitter entry.
	/// Production clients use the overload with exact unit reconstruction.
	/// </summary>
	public ImmutableArray<PreparedGlobalStorage> PrepareGlobalStorage(IReadOnlySet<string>? definedGlobalNames = null)
	{
		return PrepareGlobalStorage(definedGlobalNames, [], []);
	}

	/// <summary>
	/// Resolves actual module definition demand before native emission.
	/// Source symbols keep their declaration unit when executable source
	/// expansion replaces containers; use the exact pairing for membership
	/// and origin rather than treating the old unit as a new definition.
	/// </summary>
	internal ImmutableArray<PreparedGlobalStorage> PrepareGlobalStorage(IReadOnlySet<string>? definedGlobalNames,
		IReadOnlyList<CompilationUnitSyntax> sourceUnits, IReadOnlyList<CompilationUnitSyntax> executionUnits)
	{
		var units = new Dictionary<CompilationUnitSyntax, CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		for (var index = 0; index < sourceUnits.Count; index++)
		{
			units.Add(sourceUnits[index], executionUnits[index]);
		}

		var result = ImmutableArray.CreateBuilder<PreparedGlobalStorage>(GlobalVariables.Count);
		foreach (var (declaration, symbol) in GlobalVariables)
		{
			var source = symbol.DeclaringUnit;
			var execution = source is null ? null : units.GetValueOrDefault(source, source);
			var imported = source is not null && ExternalPackageUnits.Contains(source)
				|| execution is not null && ExternalPackageUnits.Contains(execution);
			var storage = GetHirGlobalStorage(symbol)
				?? throw new InvalidOperationException($"Global '{symbol.QualifiedGlobalName}' has no registered storage identity.");
			var definesStorage = !symbol.IsForeign && !imported
				&& (definedGlobalNames is null || definedGlobalNames.Contains(symbol.QualifiedGlobalName));

			if (definesStorage)
			{
				var initializer = symbol.BoundStaticInitializer;
				if (initializer is null || !initializer.MatchesStorage(symbol.Type, Target.PointerBytes * 8)
					|| initializer.Storage != storage)
					throw new InvalidOperationException($"Global '{symbol.QualifiedGlobalName}' has no matching bound static initializer.");
			}

			var sdk = execution is not null && FileContexts.TryGetValue(execution, out var file)
				&& file.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
			var externalLinkage = !definesStorage || sdk || definedGlobalNames is not null && symbol.Visibility == Visibility.Public;
			result.Add(new PreparedGlobalStorage(declaration, symbol, storage, definesStorage, externalLinkage, execution));
		}

		return result.ToImmutable();
	}
}
