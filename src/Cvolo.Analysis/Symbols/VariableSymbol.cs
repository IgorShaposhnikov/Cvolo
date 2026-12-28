using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols;

/// <summary>
/// A local, parameter, or global variable binding together with its storage metadata.
/// </summary>
public sealed class VariableSymbol(string name, TypeSymbol type, bool isMutable) : Symbol(name)
{
	/// <summary>
	/// Declared type of the variable.
	/// </summary>
	public TypeSymbol Type { get; } = type;

	/// <summary>
	/// Selected structural members for this exact parameter binding. A same-spelled
	/// local or an unrelated value of the same concrete type does not inherit them.
	/// </summary>
	internal IReadOnlyList<(string Member, FunctionSymbol Implementation)> ProtocolWitnesses { get; init; } = [];

	/// <summary>
	/// The original checked requirements carried by this parameter, retained independently
	/// of materialized default implementations for nested specialization demands.
	/// </summary>
	internal IReadOnlyList<ProtocolConformanceEvidence> ProtocolProofs { get; init; } = [];

	/// <summary>
	/// Declaration slot of a struct field lifted into an extension's scope.
	/// Ordinary locals with the same name do not inherit this binding.
	/// </summary>
	internal (TypeIdentity Owner, TypeIdentity Type, int Ordinal)? ReceiverField { get; init; }

	/// <summary>
	/// Declaration slot of an enum variant lifted into an extension's scope.
	/// Ordinary locals with the same name do not inherit this binding.
	/// </summary>
	internal (TypeIdentity Owner, int Ordinal)? EnumVariant { get; init; }

	/// <summary>
	/// True when the binding can be assigned after initialization.
	/// </summary>
	public bool IsMutable { get; } = isMutable;
	/// <summary>
	/// Source-level `val` (distinct from a legacy bare typed declaration).
	/// </summary>
	public bool IsExplicitVal { get; set; }
	/// <summary>
	/// True when ownership of the current value has been moved elsewhere.
	/// </summary>
	public bool IsMoved { get; set; } = false;
	/// <summary>
	/// Lexical origin that introduced this binding.
	/// </summary>
	public OriginKind Origin { get; set; } = OriginKind.Local;
	/// <summary>
	/// True when the storage for this binding lives on the heap.
	/// </summary>
	public bool IsHeapAllocated { get; set; } = false;
	/// <summary>
	/// True when semantic analysis has proved the binding initialized before use.
	/// </summary>
	public bool IsInitialized { get; set; } = false;
	/// <summary>
	/// True when the binding is a module-level global.
	/// </summary>
	public bool IsGlobal { get; set; } = false;

	/// <summary>
	/// Declaration-bound static storage plan, required for defined globals
	/// after semantic validation. Foreign globals have no initializer.
	/// </summary>
	public StaticInitializerPlan? StaticInitializer
	{
		get => BoundStaticInitializer?.Plan;
	}

	/// <summary>
	/// Bound initializer syntax backing the static storage plan, when the global has one.
	/// </summary>
	internal HirGlobalInitializer? BoundStaticInitializer { get; set; }

	/// <summary>
	/// True when the variable stores an unsafe raw pointer.
	/// </summary>
	public bool IsRawPointer { get; set; } = false;
	/// <summary>
	/// The namespace that declared this global; null for the global (root) namespace.
	/// </summary>
	public string? DeclaringNamespace { get; set; }

	/// <summary>
	/// Fully-qualified name ("Ns.Sub.Name", or just "Name" for the root namespace).
	/// </summary>
	public string QualifiedGlobalName
	{
		get => string.IsNullOrEmpty(DeclaringNamespace) ? Name : $"{DeclaringNamespace}.{Name}";
	}

	/// <summary>
	/// True for imported foreign globals (from an extern block or standalone 'extern "C" global ...').
	/// Such globals reference external mutable data: the source treats them as read-only but they are
	/// NOT LLVM constants (no initializer is emitted; the symbol resolves at link time).
	/// </summary>
	public bool IsForeign { get; set; }

	/// <summary>
	/// Override for the native symbol name of a foreign global. Set by [ImportName]; when null the
	/// global's own Name is used as the native symbol.
	/// </summary>
	public string? ImportName { get; set; }

	/// <summary>
	/// Calling convention of the extern block or standalone foreign-global declaration ("C" or "system").
	/// Null for ordinary Cvolo globals.
	/// </summary>
	public string? CallingConvention { get; set; }

	/// <summary>
	/// Native library the foreign global binds to, from the enclosing extern block's [LibraryImport].
	/// </summary>
	public string? LibraryName { get; set; }

	/// <summary>
	/// Optional explicit Windows library path for this foreign global's native library.
	/// </summary>
	public string? WinPath { get; set; }

	/// <summary>
	/// Optional explicit Linux library path for this foreign global's native library.
	/// </summary>
	public string? LinuxPath { get; set; }

	/// <summary>
	/// Optional explicit macOS library path for this foreign global's native library.
	/// </summary>
	public string? MacPath { get; set; }
}
