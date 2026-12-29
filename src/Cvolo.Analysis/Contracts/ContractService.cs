using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Contracts;

/// <summary>
/// The compiler's own contract conformance semantics, exposed for tooling. A type conforms to
/// an interface nominally and to a protocol structurally; neither relation can be re-derived from
/// the shape of a declaration, so callers ask here instead of matching member names by hand.
/// <para>
/// Conformance depends on the extension methods visible from a compilation unit, so a caller must
/// enter <see cref="BindingContext.EnterResolutionEnvironment(Cvolo.Core.AST.Base.CompilationUnitSyntax?, string?, Cvolo.Core.AST.Base.SyntaxNode?, BindingContext.GenericSubstitution?)"/>
/// for the unit that should see the candidate methods instead of mutating ambient state by hand.
/// </para>
/// </summary>
public sealed class ContractService
{
	// Each helper shares the active binding context and only centralizes conformance queries.
	private readonly InterfaceConformance _interfaces;
	private readonly ProtocolConformance _protocols;

	/// <summary>
	/// Creates a conformance service over the active binding context.
	/// </summary>
	/// <param name="context">
	/// The binding context whose visible conformance tables and resolution environment are queried.
	/// </param>
	public ContractService(BindingContext context)
	{
		_interfaces = new InterfaceConformance(context);
		_protocols = new ProtocolConformance(context, _interfaces);
	}

	/// <summary>
	/// Whether a concrete type satisfies a nominal interface.
	/// </summary>
	public bool ConformsToInterface(TypeSymbol type, InterfaceTypeSymbol interfaceType)
	{
		return _interfaces.Conforms(type, interfaceType);
	}

	/// <summary>
	/// Whether a concrete type satisfies a structural protocol.
	/// </summary>
	/// <param name="enforceWidthLock">
	/// Pass <see langword="false"/> for compile-time <c>where</c>-bound checks, which substitute
	/// the type argument first and then evaluate structural capability without the dispatch
	/// width-lock; pass <see langword="true"/> (the default) everywhere a value may flow into a
	/// protocol-typed slot.
	/// </param>
	public bool ConformsToProtocol(TypeSymbol type, ProtocolTypeSymbol protocol, bool enforceWidthLock = true)
	{
		return _protocols.Conforms(type, protocol, enforceWidthLock);
	}

	/// <summary>
	/// Resolves unique structural witnesses in the active declaration environment.
	/// </summary>
	internal bool TryResolveProtocolEvidence(
		TypeSymbol type,
		ProtocolTypeSymbol protocol,
		out ProtocolConformanceEvidence? evidence,
		bool enforceWidthLock = true)
	{
		return _protocols.TryResolveEvidence(type, protocol, enforceWidthLock, out evidence);
	}

	/// <summary>
	/// Resolves exact selected member bindings for a nominal interface conformance.
	/// </summary>
	internal bool TryResolveInterfaceEvidence(
		TypeSymbol type,
		InterfaceTypeSymbol interfaceType,
		out InterfaceConformanceEvidence? evidence)
	{
		return _interfaces.TryResolveEvidence(type, interfaceType, out evidence);
	}

	/// <summary>
	/// Whether more than one distinct method on the type could satisfy a protocol member, so the
	/// caller can report every legitimate candidate rather than silently picking one.
	/// </summary>
	public bool TryFindAmbiguousProtocolMember(
		TypeSymbol type,
		ProtocolTypeSymbol protocol,
		out string? memberName)
	{
		return _protocols.TryFindAmbiguousMember(type, protocol, out memberName);
	}
}
