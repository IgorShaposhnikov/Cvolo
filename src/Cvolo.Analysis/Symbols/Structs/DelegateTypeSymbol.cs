using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// A nominal delegate type. A safe delegate is a two-word value
/// { invoke thunk pointer, context pointer }; a native delegate is a
/// single C function pointer. Only the safe family gets the uniform
/// thunk ABI (see the ''Safe Delegates &amp; Borrowed Closures'' increment).
/// Nominal identity is the defining declaration plus canonical type arguments;
/// two distinct declarations remain distinct types even with identical
/// signatures, so identity must never reduce to signature shape.
/// </summary>
public sealed class DelegateTypeSymbol : TypeSymbol
{
	/// <summary>
	/// The ABI size of a safe delegate value: two native words.
	/// </summary>
	public const int SafeDelegateWordCount = 2;

	/// <summary>
	/// The required uniform thunk signature parameter list (context pointer first).
	/// </summary>
	private static readonly string[] ThunkContextPrefix = ["void*"];

	private TypeSymbol _returnType;
	private IReadOnlyList<ParameterSymbol> _parameters;

	/// <summary>
	/// Dependent signatures read completed definition facts on demand. Publishing the type key
	/// does not require a concrete signature or runtime representation.
	/// </summary>
	internal Func<TypeSymbol>? ProjectOpenReturnType { get; init; }

	/// <summary>
	/// Dependent parameter list projected from the completed definition for open applications.
	/// </summary>
	internal Func<IReadOnlyList<ParameterSymbol>>? ProjectOpenParameters { get; init; }

	/// <summary>
	/// Return type of the delegate signature, projected from the definition for open applications.
	/// </summary>
	public TypeSymbol ReturnType
	{
		get => ProjectOpenReturnType is null ? _returnType : ProjectOpenReturnType();
	}

	/// <summary>
	/// Parameter list of the delegate signature, projected from the definition for open applications.
	/// </summary>
	public IReadOnlyList<ParameterSymbol> Parameters
	{
		get => ProjectOpenParameters is null ? _parameters : ProjectOpenParameters();
	}

	/// <summary>
	/// True for the 'unsafe "C"' native function-pointer family.
	/// </summary>
	public bool IsNative { get; }

	/// <summary>
	/// Calling convention name for native delegates (e.g. "C"), else null.
	/// </summary>
	public string? CallingConvention { get; }

	/// <summary>
	/// Generic parameter names for template declarations (empty for non-generic).
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; }

	/// <summary>
	/// Ordered bound arguments for a generic application; empty for a declaration.
	/// </summary>
	public IReadOnlyList<TypeSymbol> GenericTypeArguments { get; }

	/// <summary>
	/// True when this symbol is the uninstantiated generic template declaration.
	/// </summary>
	public bool IsTemplate => GenericParameters.Count > 0;

	/// <summary>
	/// True when this symbol is a fully-applied generic instantiation.
	/// </summary>
	public bool IsInstantiation
	{
		get
		{
			if (GenericTypeArguments.Count == 0)
				return false;

			return OpenApplication is null;
		}
	}

	/// <summary>
	/// Initializes a delegate signature and its generic application metadata.
	/// </summary>
	public DelegateTypeSymbol(
		string name,
		TypeSymbol returnType,
		IReadOnlyList<ParameterSymbol> parameters,
		IReadOnlyList<string> genericParameters,
		IReadOnlyList<TypeSymbol> genericTypeArguments,
		bool isNative,
		string? callingConvention, TypeIdentity? identity = null)
		: base(name, identity)
	{
		_returnType = returnType;
		_parameters = parameters;
		GenericParameters = genericParameters;
		GenericTypeArguments = Array.AsReadOnly(genericTypeArguments.ToArray());
		IsNative = isNative;
		CallingConvention = callingConvention;
	}

	/// <summary>
	/// Completes the signature of a placeholder registered by the declaration-order-independent
	/// type predeclaration pass. The instance keeps its nominal identity and the exact object
	/// references captured by forward resolution, so a mutually recursive delegate pair resolves
	/// without ever swapping the symbol out from under an existing reference.
	/// </summary>
	public void CompleteSignature(TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters)
	{
		_returnType = returnType;
		_parameters = parameters;
	}

	/// <summary>
	/// Formats the delegate type as its source-facing declaration spelling.
	/// </summary>
	public override string ToString()
	{
		return $"delegate {ReturnType.Name} {Name}";
	}

	/// <summary>
	/// Synthetic parameter list of the uniform thunk: (void* context, P...).
	/// </summary>
	public IReadOnlyList<TypeSymbol> ThunkParameterTypes
	{
		get
		{
			var parameterTypes = Parameters.Select(parameter => parameter.Type);

			return [new RawPointerTypeSymbol(TypeSymbol.Void), .. parameterTypes];
		}
	}
}
