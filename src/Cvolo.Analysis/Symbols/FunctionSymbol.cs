using Cvolo.Analysis.Builtins;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Symbols;

/// <summary>
/// How a function callable is reached. This is the authoritative source of truth for
/// receiver-backedness; the synthetic parameter-0 named "this" is only an implementation detail
/// used for instance code generation.
/// </summary>
public enum CallableKind
{
	/// <summary>
	/// A plain function with no receiver (top-level, extern block, expose block, ...).
	/// </summary>
	Free,

	/// <summary>
	/// An extension block member written without a leading dot. Receives a synthetic 'this'
	/// parameter at index 0 and is called through a value: <c>value.Method()</c>.
	/// </summary>
	InstanceExtension,

	/// <summary>
	/// An extension block member written with a leading dot ('.Method'). Has no receiver at all
	/// and is called through its owner type: <c>Type.Method()</c>.
	/// </summary>
	Associated
}

/// <summary>
/// Independent sources of a definition-level LLVM noalias attribute.
/// </summary>
/// <remarks>
/// Values combine to record every evidence source that justifies the emitted attribute.
/// </remarks>
[Flags]
public enum NoAliasEvidence
{
	/// <summary>
	/// No noalias evidence was collected for the parameter.
	/// </summary>
	None = 0,

	/// <summary>
	/// An explicit source or intrinsic noalias assertion covers the parameter.
	/// </summary>
	ExplicitAssertion = 1,

	/// <summary>
	/// A local body proof establishes the definition-level noalias contract.
	/// </summary>
	ProvenDefinition = 2
}

/// <summary>
/// A callable declaration with its resolved signature, receiver kind, and native binding metadata.
/// </summary>
public sealed class FunctionSymbol(
	string name,
	TypeSymbol returnType,
	IReadOnlyList<ParameterSymbol> parameters,
	bool isExtern = false,
	bool isVariadic = false) : Symbol(name)
{
	/// <summary>
	/// Declared return type of the callable.
	/// </summary>
	public TypeSymbol ReturnType { get; } = returnType;

	/// <summary>
	/// Parameter list including any synthetic receiver parameter.
	/// </summary>
	public IReadOnlyList<ParameterSymbol> Parameters { get; } = parameters;

	/// <summary>
	/// True when the callable is declared without a Cvolo body.
	/// </summary>
	public bool IsExtern { get; } = isExtern;

	/// <summary>
	/// True when the callable accepts a trailing variadic argument list.
	/// </summary>
	public bool IsVariadic { get; } = isVariadic;

	/// <summary>
	/// True when this callable was declared with the <c>builtin</c> modifier and has no
	/// executable body of its own.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// Catalog identity for a builtin callable. Distinct overloads carry distinct ids;
	/// <see cref="BuiltinId.Unknown"/> means the callable is not cataloged.
	/// </summary>
	public BuiltinId BuiltinId { get; set; } = BuiltinId.Unknown;

	/// <summary>
	/// How this callable is reached. Defaults to <see cref="CallableKind.Free"/>; extension
	/// registration sets <see cref="CallableKind.InstanceExtension"/> or
	/// <see cref="CallableKind.Associated"/>.
	/// </summary>
	public CallableKind CallableKind { get; set; } = CallableKind.Free;

	/// <summary>
	/// True when the callable takes a receiver (instance extension method).
	/// </summary>
	public bool IsInstanceExtension => CallableKind == CallableKind.InstanceExtension;

	/// <summary>
	/// True when the callable is receiverless and called through its owner type.
	/// </summary>
	public bool IsAssociated => CallableKind == CallableKind.Associated;

	/// <summary>
	/// Index of the first declared (non-receiver) parameter. Constructors and instance extensions
	/// carry a synthetic parameter named "this" at index 0.
	/// </summary>
	public int DeclaredParameterStart
	{
		get
		{
			if (Parameters.Count == 0)
				return 0;

			return string.Equals(Parameters[0].Name, "this", StringComparison.Ordinal) ? 1 : 0;
		}
	}

	/// <summary>
	/// Declared parameters after any synthetic receiver.
	/// </summary>
	public IReadOnlyList<ParameterSymbol> DeclaredParameters
	{
		get => Parameters
			.Skip(DeclaredParameterStart)
			.ToArray();
	}

	/// <summary>
	/// How many declared ordinary arguments the callable accepts in full.
	/// </summary>
	public int TotalDeclaredParameterCount => Parameters.Count - DeclaredParameterStart;

	/// <summary>
	/// How many declared ordinary arguments must be written explicitly.
	/// </summary>
	public int RequiredParameterCount
	{
		get
		{
			var count = 0;
			for (var index = DeclaredParameterStart; index < Parameters.Count; index++)
			{
				if (Parameters[index].HasDefault)
					break;

				count++;
			}

			return count;
		}
	}

	/// <summary>
	/// True when a call with the given declared argument count can omit trailing defaults.
	/// </summary>
	public bool IsApplicableWithDeclaredArgumentCount(int writtenDeclaredArguments)
	{
		if (writtenDeclaredArguments < RequiredParameterCount)
			return false;

		return writtenDeclaredArguments <= TotalDeclaredParameterCount;
	}

	/// <summary>
	/// Canonical defaults that must be appended for the given declared argument count.
	/// </summary>
	public IEnumerable<BoundDefaultArgument> OmittedDefaults(int writtenDeclaredArguments)
	{
		for (var index = DeclaredParameterStart + writtenDeclaredArguments; index < Parameters.Count; index++)
		{
			var defaultArgument = Parameters[index].DefaultArgument;
			if (defaultArgument is null)
				yield break;

			yield return defaultArgument;
		}
	}

	/// <summary>
	/// Intrinsic [UnsafeBody] marker - SafetyPass treats the body as unsafe (consumed by the unmanaged milestone).
	/// </summary>
	public bool IsUnsafeBody { get; set; }

	/// <summary>
	/// Intrinsic [NoAlias] marker - emitter attaches LLVM noalias to reference params (unbound/unsafe tiers).
	/// </summary>
	public bool IsNoAlias { get; set; }

	/// <summary>
	/// Whether the given parameter receives an explicit LLVM noalias promise.
	/// Shared by call-site validation and LLVM emission so a newly supported
	/// pointer kind cannot silently bypass the unsafe precondition.
	/// </summary>
	public bool EmitsNoAliasFor(ParameterSymbol parameter)
	{
		if (!IsNoAlias && !parameter.IsNoAlias)
			return false;

		return parameter.Type is (PointerTypeSymbol or RawPointerTypeSymbol);
	}

	/// <summary>
	/// Returns the evidence for the emitted definition attribute without turning an inferred
	/// guarantee into an unsafe source-level calling precondition.
	/// </summary>
	public NoAliasEvidence GetNoAliasEvidence(ParameterSymbol parameter)
	{
		var evidence = EmitsNoAliasFor(parameter) ? NoAliasEvidence.ExplicitAssertion : NoAliasEvidence.None;

		if (parameter.HasProvenNoAlias)
		{
			evidence |= NoAliasEvidence.ProvenDefinition;
		}

		return evidence;
	}

	/// <summary>
	/// An explicit noalias pointer promise is an unsafe calling precondition,
	/// including when the function body is hidden behind [UnsafeBody].
	/// </summary>
	public bool RequiresNoAliasPrecondition
	{
		get => Parameters.Any(EmitsNoAliasFor);
	}

	/// <summary>
	/// Target LLVM intrinsic name when decorated with [Intrinsic("llvm.name")].
	/// </summary>
	public string? IntrinsicName { get; set; }

	/// <summary>
	/// Warning ids suppressed via [SuppressWarning("id")] on this declaration.
	/// </summary>
	public List<string> SuppressedWarnings { get; } = [];

	/// <summary>
	/// Safety tier: Safe (default), Unbound, or Unsafe. Set from function modifier or [UnsafeBody] attribute.
	/// </summary>
	public SafetyTier SafetyTier { get; set; }

	/// <summary>
	/// Intrinsic [MustUse] marker — callers must not discard the returned value.
	/// </summary>
	public bool IsMustUse { get; set; }

	/// <summary>
	/// Optional diagnostic message shown when a must-use result is discarded.
	/// </summary>
	public string? MustUseMessage { get; set; }

	/// <summary>
	/// Intrinsic [Inline] marker - emitter attaches LLVM 'alwaysinline' to the function.
	/// </summary>
	public bool IsInline { get; set; }

	/// <summary>
	/// Intrinsic [NeverInline] marker - emitter attaches LLVM 'noinline' to the function.
	/// </summary>
	public bool IsNeverInline { get; set; }

	/// <summary>
	/// Override for the native symbol name used by the linker. Set by [ImportName] on extern block functions.
	/// When null, the function's own Name is used as the native symbol.
	/// </summary>
	public string? ImportName { get; set; }

	/// <summary>
	/// The library name from [LibraryImport] on the enclosing extern block, propagated to all functions inside.
	/// </summary>
	public string? LibraryName { get; set; }

	/// <summary>
	/// Platform-specific library path overrides from [LibraryImport] on the enclosing extern block.
	/// </summary>
	public string? WinPath { get; set; }

	/// <summary>
	/// Linux library path override from the enclosing extern block.
	/// </summary>
	public string? LinuxPath { get; set; }

	/// <summary>
	/// macOS library path override from the enclosing extern block.
	/// </summary>
	public string? MacPath { get; set; }

	/// <summary>
	/// Calling convention from the extern block ("C" or "system"). Null defaults to "C".
	/// </summary>
	public string? CallingConvention { get; set; }

	/// <summary>
	/// True when this function lives inside an `expose extern` block and receives a synthesized export alias.
	/// </summary>
	public bool IsExported { get; set; }

	/// <summary>
	/// True when this symbol is a monomorphized interface or protocol
	/// dispatch specialization whose contract reference parameter was
	/// substituted with a concrete type.
	/// </summary>
	internal bool IsContractDispatchSpecialization { get; init; }

	/// <summary>
	/// True for functions declared with a native-ABI calling convention slot: 'unsafe "C"' / 'unsafe "system"'
	/// before the return type. The implementation is Cvolo, but the signature follows the native ABI and its
	/// address can be taken as a callback (see NativeDelegateTypeSymbol / &Function).
	/// </summary>
	public bool IsNativeAbi { get; set; }

	/// <summary>
	/// Native symbol name used by the export alias. Set by [ExposeName]; defaults to the source function name.
	/// </summary>
	public string? ExposeName { get; set; }
}

/// <summary>
/// An extension block member that declares its own type parameters, captured before parameter and
/// return types are resolved because those types may name the method's type parameters. A call site
/// substitutes concrete type arguments, then a <see cref="FunctionSymbol"/> is registered on the owner's
/// associated or instance overload table, mirroring how an ordinary generic function is instantiated.
/// </summary>
/// <param name="Method">
/// The source declaration, still generic.
/// </param>
/// <param name="OwnerType">
/// The resolved extended type, used as the receiver type for instance forms.
/// </param>
/// <param name="BaseMangledName">
/// The <c>Namespace.Type.Member</c> key of the owning overload table.
/// </param>
public sealed record GenericExtensionMethodTemplate(
	FunctionDeclarationSyntax Method,
	TypeSymbol OwnerType,
	string BaseMangledName)
{
	/// <summary>
	/// Source compilation unit that declared the extension method, when available.
	/// </summary>
	public CompilationUnitSyntax? DeclaringUnit { get; init; }

	/// <summary>
	/// Already bound owner parameters, independent of the method's own generic parameters.
	/// </summary>
	internal BindingContext.GenericSubstitution? OwnerSubstitution { get; init; }
}
