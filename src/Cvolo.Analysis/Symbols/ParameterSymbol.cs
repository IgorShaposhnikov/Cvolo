using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Symbols;

/// <summary>
/// A callable parameter binding with its type, optional default argument, and alias metadata.
/// </summary>
public sealed class ParameterSymbol(string name, TypeSymbol type, BoundDefaultArgument? defaultArgument = null) : Symbol(name)
{
	/// <summary>
	/// Resolved type of the parameter.
	/// </summary>
	public TypeSymbol Type { get; internal set; } = type;

	/// <summary>
	/// Span of the written parameter declaration in its defining source unit.
	/// Defaulted origins use this related span when an argument is omitted.
	/// </summary>
	internal TextSpan? DeclarationSpan { get; init; }

	/// <summary>
	/// Selected constraint proofs and their materialized members for this concrete
	/// parameter. Deferred body binding consumes these without repeating lookup.
	/// </summary>
	internal IReadOnlyList<ProtocolConformanceEvidence> ProtocolProofs { get; set; } = [];

	/// <summary>
	/// Structural members selected for this parameter's protocol requirements.
	/// </summary>
	internal IReadOnlyList<(string Member, FunctionSymbol Implementation)> ProtocolWitnesses { get; set; } = [];

	/// <summary>
	/// Intrinsic [NoAlias] applied directly to this parameter.
	/// </summary>
	public bool IsNoAlias { get; set; }

	/// <summary>
	/// A local body proof of the LLVM definition-level access contract, independent of explicit assertions.
	/// </summary>
	public bool HasProvenNoAlias { get; internal set; }

	/// <summary>
	/// The declaration-bound canonical default for an omitted ordinary argument. A receiver never
	/// carries one, and restricted parameter kinds are rejected before this is set.
	/// </summary>
	public BoundDefaultArgument? DefaultArgument { get; } = defaultArgument;

	/// <summary>
	/// True when an omitted argument can use the declaration-bound default.
	/// </summary>
	public bool HasDefault => DefaultArgument is not null;
}
