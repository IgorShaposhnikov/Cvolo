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
using Cvolo.Core.Layout;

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

	/// <summary>
	/// Captures the immutable semantic plan and linkage facts for one global
	/// variable before emission.
	/// </summary>
	internal PreparedGlobalStorage(
		GlobalVariableDeclarationSyntax declaration,
		VariableSymbol symbol,
		HirGlobalStorage storage,
		bool definesStorage,
		bool externalLinkage,
		CompilationUnitSyntax? emissionUnit = null)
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

	/// <summary>
	/// Fully qualified source name of the global variable.
	/// </summary>
	public string QualifiedName { get; }

	/// <summary>
	/// Unqualified source name of the global variable.
	/// </summary>
	public string ShortName { get; }

	/// <summary>
	/// Symbol name used by the native or imported object linkage.
	/// </summary>
	public string NativeName { get; }

	/// <summary>
	/// Bound semantic type of the global variable.
	/// </summary>
	public TypeSymbol Type { get; }

	/// <summary>
	/// Whether the global is a foreign declaration rather than a local definition.
	/// </summary>
	public bool IsForeign { get; }

	/// <summary>
	/// Whether the global is a non-foreign immutable binding.
	/// </summary>
	public bool IsConstant { get; }

	/// <summary>
	/// Whether this module emits storage for the global.
	/// </summary>
	public bool DefinesStorage { get; }

	/// <summary>
	/// Whether the global has external linkage in the emitted module.
	/// </summary>
	public bool ExternalLinkage { get; }

	/// <summary>
	/// Exact semantic storage identity, including imported object linkage.
	/// </summary>
	internal HirGlobalStorage Storage { get; }

	/// <summary>
	/// Emission unit paired with the global, or null for isolated emission.
	/// </summary>
	internal CompilationUnitSyntax? EmissionUnit { get; }

	/// <summary>
	/// Whether the global declaration is public.
	/// </summary>
	internal bool IsPublic => _visibility == Visibility.Public;

	/// <summary>
	/// Bound static initializer captured with the global symbol, if present.
	/// </summary>
	internal HirGlobalInitializer? BoundInitializer
	{
		get => _boundInitializer;
	}

	/// <summary>
	/// Admit a static definition independently of function-local HIR
	/// storage shapes. The bound formation remains the value authority;
	/// only finite detached storage with exact physical receipts is
	/// supported here. No reference or resource proof is synthesized.
	/// </summary>
	internal bool SupportsDetachedStaticDefinition(PreparedPhysicalContracts physical)
	{
		if (!DefinesStorage)
			return false;

		if (IsForeign)
			return false;

		if (BoundInitializer is not { } initializer)
			return false;

		if (initializer.Storage != Storage)
			return false;

		if (!initializer.MatchesStorage(Type, physical.Target.PointerBytes * 8))
			return false;

		if (initializer.Callable is not null)
			return false;

		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();

		return Visit(Type);

		// <summary>
		// Recursively checks detached storage receipts and rejects cycles while
		// memoizing already verified type identities.
		// </summary>
		bool Visit(TypeSymbol type)
		{
			if (type.Identity.IsDependent)
				return false;

			if (!physical.TryGetStorage(type.Identity, out var receipt))
				return false;

			if (!ReferenceEquals(receipt.Symbol, type))
				return false;

			if (receipt.Layout is not { } layout)
				return false;

			if (verified.Contains(type.Identity))
				return true;

			if (!active.Add(type.Identity))
				return false;

			var valid = ScalarPrimitiveFacts.IsScalar(type.Identity);
			if (!valid)
			{
				if (type is EnumTypeSymbol enumeration)
				{
					valid = Visit(enumeration.StorageType);
				}
				else if (type is ArrayTypeSymbol { Size: > 0 } array)
				{
					valid = Visit(array.ElementType);
				}
				else if (type is StructTypeSymbol { IsLayoutComplete: true, HasDestructor: false, IsCanonicalFormatter: false } structure)
				{
					valid = SupportsDetachedStruct(structure, receipt, layout);
				}
				else if (type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: false, IsUnsafe: false, IsLayoutComplete: true } union)
				{
					valid = SupportsDetachedUnion(union, receipt);
				}
			}

			active.Remove(type.Identity);

			if (valid)
			{
				verified.Add(type.Identity);
			}

			return valid;
		}

		// <summary>
		// Validates a detached struct layout plan and recursively admits every field type.
		// </summary>
		bool SupportsDetachedStruct(StructTypeSymbol structure, PreparedStorageReceipt receipt, TypeLayout layout)
		{
			if (!physical.TryGetStructFields(structure, out var fields))
				return false;

			if (receipt.Structure is not { } plan)
				return false;

			if (plan.Size != layout.Size || plan.Alignment != layout.Alignment)
				return false;

			if (plan.Fields.Count != fields.Length)
				return false;

			return fields.All(field => Visit(field.Type));
		}

		// <summary>
		// Validates a tagged option union structure and visits every non-void variant type.
		// </summary>
		bool SupportsDetachedUnion(UnionTypeSymbol union, PreparedStorageReceipt receipt)
		{
			if (receipt.Union is not { Representation: UnionRepresentation.Tagged })
				return false;

			if (union.NoneVariant is null)
				return false;

			return union.Fields.All(field => field.IsVoidVariant || Visit(field.Type));
		}
	}

	/// <summary>
	/// The foreign declaration is an interface, not a local definition.
	/// The physical consumer supports native object representations that
	/// agree with ordinary MIR storage. A top-level foreign boolean uses
	/// its dedicated byte load/store adapter.
	/// </summary>
	internal bool SupportsForeignTransport
	{
		get => IsForeignTransportSupported();
	}

	/// <summary>
	/// Checks the exact foreign transport contract, including storage linkage,
	/// byte-boolean representation, and native ABI representability.
	/// </summary>
	private bool IsForeignTransportSupported()
	{
		if (!IsForeign)
			return false;

		if (DefinesStorage)
			return false;

		if (!ExternalLinkage)
			return false;

		if (IsConstant)
			return false;

		if (BoundInitializer is not null)
			return false;

		if (!Storage.IsForeign)
			return false;

		if (!Storage.Type.Equals(Type.Identity))
			return false;

		if (Storage.ForeignLinkage is not { } linkage)
			return false;

		if (linkage.IsByteBoolean != Type.Identity.Equals(TypeSymbol.Bool.Identity))
			return false;

		if (string.IsNullOrEmpty(_library))
			return false;

		if (linkage.Library != _library)
			return false;

		if (linkage.Symbol != NativeName)
			return false;

		if (linkage.CallingConvention != (_callingConvention ?? "C"))
			return false;

		if (!NativeAbiRepresentability.IsNativeAbiRepresentable(Type, NativeAbiPosition.ForeignGlobalStorage))
		{
			return false;
		}

		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(Type))
			return false;

		return SupportsNativeObject(Type, true);
	}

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

		if (type is RawPointerTypeSymbol)
			return true;

		if (type is DelegateTypeSymbol { IsNative: true })
			return true;

		if (type is EnumTypeSymbol { HasExplicitStorageType: true } enumeration)
			return SupportsNativeObject(enumeration.StorageType);

		if (type is ArrayTypeSymbol { Size: > 0 } array)
			return SupportsNativeObject(array.ElementType);

		if (type is StructTypeSymbol { IsSequentialLayout: true, HasDestructor: false, IsLayoutComplete: true } structure)
		{
			return structure.StorageFields.All(field => SupportsNativeObject(field.Type));
		}

		if (type is UnionTypeSymbol { IsUnsafe: true, IsLayoutComplete: true } union)
			return union.Fields.All(field => !field.IsVoidVariant && SupportsNativeObject(field.Type));

		return false;
	}

	/// <summary>
	/// An archive-backed package API global is a declaration of the linked
	/// producer module's data object. The selected implementation, API
	/// fingerprint and prepared physical storage must all agree; unlike a
	/// foreign declaration, this storage has no native library binding.
	/// </summary>
	internal bool SupportsImportedPackageStorage(PreparedExecutableCompilation compilation)
	{
		if (DefinesStorage)
			return false;

		if (IsForeign)
			return false;

		if (!ExternalLinkage)
			return false;

		if (!IsPublic)
			return false;

		if (Storage.IsForeign)
			return false;

		if (!Storage.Type.Equals(Type.Identity))
			return false;

		if (Storage.IsMutable != _symbol.IsMutable)
			return false;

		if (BoundInitializer is not null)
			return false;

		if (!compilation.TryGetExternalPackageAuthorization(EmissionUnit, out _))
			return false;

		if (!compilation.PhysicalContracts.TryGetStorage(Type.Identity, out var physical))
			return false;

		if (!ReferenceEquals(physical.Symbol, Type))
			return false;

		return physical.Layout is not null;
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
			if (!physical.TryGetStorage(identity, out var receipt))
				return false;

			if (receipt.Symbol is not { } symbol)
				return false;

			if (!symbol.Identity.Equals(identity))
				return false;

			if (receipt.Layout is not { } layout)
				return false;

			if (identity.Equals(Type.Identity) && !ReferenceEquals(symbol, Type))
				return false;

			if (symbol is StructTypeSymbol structure)
			{
				if (!physical.TryGetStructFields(structure, out var fields))
					return false;

				if (receipt.Structure is not { } plan)
					return false;

				if (plan.Fields.Count != fields.Length)
					return false;

				if (plan.Size != layout.Size || plan.Alignment != layout.Alignment)
					return false;
			}

			if (symbol is UnionTypeSymbol && receipt.Union is not { Representation: UnionRepresentation.Raw })
			{
				return false;
			}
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
		if (!ReferenceEquals(_declaration, declaration))
			return false;

		if (!ReferenceEquals(_symbol, symbol))
			return false;

		if (!ReferenceEquals(_declaringUnit, symbol.DeclaringUnit))
			return false;

		if (!ReferenceEquals(_boundInitializer, symbol.BoundStaticInitializer))
			return false;

		if (!ReferenceEquals(Type, symbol.Type))
			return false;

		if (_visibility != symbol.Visibility)
			return false;

		if (QualifiedName != symbol.QualifiedGlobalName)
			return false;

		if (IsForeign != symbol.IsForeign)
			return false;

		if (Storage.IsMutable != symbol.IsMutable)
			return false;

		if (_library != symbol.LibraryName)
			return false;

		if (_callingConvention != symbol.CallingConvention)
			return false;

		if (_libraryPaths != (symbol.WinPath, symbol.LinuxPath, symbol.MacPath))
			return false;

		if (IsConstant != (!symbol.IsForeign && !symbol.IsMutable))
			return false;

		return NativeName == (symbol.IsForeign ? symbol.ImportName ?? symbol.Name : symbol.QualifiedGlobalName);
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
			var imported = source is not null && ExternalPackageUnits.Contains(source);
			if (!imported)
			{
				imported = execution is not null && ExternalPackageUnits.Contains(execution);
			}

			var storage = GetHirGlobalStorage(symbol)
				?? throw new InvalidOperationException($"Global '{symbol.QualifiedGlobalName}' has no registered storage identity.");
			var definesStorage = IsDefinedGlobal(symbol, imported, definedGlobalNames);
			if (definesStorage)
			{
				var initializer = symbol.BoundStaticInitializer;
				var message = $"Global '{symbol.QualifiedGlobalName}' has no matching bound static initializer.";

				if (initializer is null)
					throw new InvalidOperationException(message);

				if (!HasMatchingStorage(initializer, symbol, storage, Target.PointerBytes * 8))
					throw new InvalidOperationException(message);
			}

			var sdk = IsSdkUnit(execution);
			var externalLinkage = HasExternalLinkage(definesStorage, sdk, definedGlobalNames, symbol);
			result.Add(new PreparedGlobalStorage(
				declaration,
				symbol,
				storage,
				definesStorage,
				externalLinkage,
				execution));
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Checks whether a global symbol is a local definition admitted by the
	/// selected global-name filter.
	/// </summary>
	private static bool IsDefinedGlobal(VariableSymbol symbol, bool imported, IReadOnlySet<string>? definedGlobalNames)
	{
		if (symbol.IsForeign || imported)
			return false;

		if (definedGlobalNames is null)
			return true;

		return definedGlobalNames.Contains(symbol.QualifiedGlobalName);
	}

	/// <summary>
	/// Checks whether a bound static initializer matches the global type and
	/// registered storage identity for the target pointer width.
	/// </summary>
	private static bool HasMatchingStorage(HirGlobalInitializer initializer, VariableSymbol symbol,
		HirGlobalStorage storage, int pointerBits)
	{
		if (!initializer.MatchesStorage(symbol.Type, pointerBits))
			return false;

		return initializer.Storage == storage;
	}

	/// <summary>
	/// Resolves whether an execution unit belongs to the base or system SDK
	/// using the prepared file context map.
	/// </summary>
	private bool IsSdkUnit(CompilationUnitSyntax? execution)
	{
		if (execution is null)
			return false;

		if (!FileContexts.TryGetValue(execution, out var file))
			return false;

		return file.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
	}

	/// <summary>
	/// Checks whether a global needs external linkage because it is not locally
	/// defined, belongs to an SDK unit, or is public in filtered preparation.
	/// </summary>
	private static bool HasExternalLinkage(bool definesStorage, bool sdk,
		IReadOnlySet<string>? definedGlobalNames, VariableSymbol symbol)
	{
		if (!definesStorage)
			return true;

		if (sdk)
			return true;

		if (definedGlobalNames is null)
			return false;

		return symbol.Visibility == Visibility.Public;
	}
}
