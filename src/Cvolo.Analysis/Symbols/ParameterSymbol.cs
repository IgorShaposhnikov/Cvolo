using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols;

public sealed class ParameterSymbol(string name, TypeSymbol type, BoundDefaultArgument? defaultArgument = null) : Symbol(name)
{
	public TypeSymbol Type { get; internal set; }

	/// <summary>
	/// Selected constraint proofs and their materialized members for this concrete
	/// parameter. Deferred body binding consumes these without repeating lookup.
	/// </summary>
	internal IReadOnlyList<ProtocolConformanceEvidence> ProtocolProofs { get; set; } = [];
	internal IReadOnlyList<(string Member, FunctionSymbol Implementation)> ProtocolWitnesses { get; set; } = []; = type;

	/// <summary>Intrinsic [NoAlias] applied directly to this parameter.</summary>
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

	public bool HasDefault => DefaultArgument is not null;
}
