using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Records how an effective generic argument was obtained without making its spelling part
/// of the canonical instance identity.
/// </summary>
internal enum GenericArgumentOrigin
{
	/// <summary>
	/// The caller supplied the generic argument explicitly in source.
	/// </summary>
	Explicit,

	/// <summary>
	/// Type inference derived the generic argument from the call arguments.
	/// </summary>
	Inferred,

	/// <summary>
	/// The declaration supplied the generic argument as a default.
	/// </summary>
	Defaulted
}

/// <summary>
/// The declaration-scoped default metadata of one parameter of an effective callable.
/// </summary>
/// <param name="ParameterOrdinal">
/// The ordinary parameter ordinal within the declaration.
/// </param>
/// <param name="ParameterName">
/// The declared parameter name.
/// </param>
/// <param name="Value">
/// The canonical bound value, or null while the default is dependent.
/// </param>
/// <param name="Type">
/// The effective parameter type.
/// </param>
/// <param name="DeclarationOrigin">
/// The stable declaration/parameter origin of the default.
/// </param>
/// <param name="IsDependent">
/// Whether the default still depends on an unresolved parameter.
/// </param>
/// <param name="DeclaringUnit">
/// The unit whose environment owns the declaration default.
/// </param>
internal sealed record EffectiveParameterDefault(
	int ParameterOrdinal,
	string ParameterName,
	BoundDefaultArgument? Value,
	TypeSymbol? Type,
	string DeclarationOrigin,
	bool IsDependent,
	CompilationUnitSyntax DeclaringUnit);

/// <summary>
/// The effective declaration, signature, defaults and obligations used for applicability
/// before any body is registered or demanded.
/// </summary>
internal sealed record EffectiveCallable(
	FunctionDeclarationSyntax Declaration,
	CompilationUnitSyntax DeclarationUnit,
	string DeclarationIdentity,
	ResolutionEnvironment DefinitionEnvironment,
	IReadOnlyList<TypeSymbol> EffectiveGenericArguments,
	IReadOnlyList<GenericArgumentOrigin> GenericArgumentOrigins,
	BindingContext.GenericSubstitution? Substitution,
	IReadOnlyList<ParameterSymbol> Parameters,
	TypeSymbol? ReturnType,
	int RequiredOrdinaryArity,
	int TotalOrdinaryArity,
	IReadOnlyList<EffectiveParameterDefault> Defaults,
	IReadOnlyList<BindingContext.GenericConstraintEvaluation> Obligations,
	FunctionSymbol? SelectedBody,
	string PolicyRevision);
