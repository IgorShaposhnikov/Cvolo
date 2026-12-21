using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionSymbol, TypeIdentity> _selectedCallableIdentities = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionDeclarationSyntax, TypeIdentity> _selectedDeclarationIdentities = new(ReferenceEqualityComparer.Instance);
	private readonly List<InterfaceConformanceExtension> _interfaceConformanceExtensions = [];
	private readonly Dictionary<FunctionDeclarationSyntax, (string Owner, CompilationUnitSyntax Unit)> _protocolDefaultOrigins = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<(TypeIdentity Subject, FunctionDeclarationSyntax Declaration), FunctionSymbol> _protocolDefaultImplementations = [];
	private readonly HashSet<FunctionSymbol> _materializedProtocolImplementations = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Retains the exact selected callable, even when two symbols share a display signature.
	/// These tokens never cross the compilation universe boundary.
	/// </summary>
	internal TypeIdentity GetSelectedCallableIdentity(FunctionSymbol implementation)
	{
		if (!_selectedCallableIdentities.TryGetValue(implementation, out var identity))
		{
			identity = _typeUniverse.AllocateDeclaration();
			_selectedCallableIdentities.Add(implementation, identity);
		}

		return identity;
	}

	/// <summary>
	/// Stable snapshot token for a selected declaration that is not yet represented
	/// by a callable symbol. The token changes when a different declaration replaces it.
	/// </summary>
	private TypeIdentity GetSelectedDeclarationIdentity(FunctionDeclarationSyntax declaration)
	{
		if (!_selectedDeclarationIdentities.TryGetValue(declaration, out var identity))
		{
			identity = _typeUniverse.AllocateDeclaration();
			_selectedDeclarationIdentities.Add(declaration, identity);
		}

		return identity;
	}

	private sealed record InterfaceConformanceExtension(
		TypeIdentity Owner,
		InterfaceTypeSymbol Interface,
		ExtensionDeclarationSyntax Extension,
		CompilationUnitSyntax? Unit,
		GenericSubstitution? Substitution);

	/// <summary>Retains the originating extension block for selected interface evidence.</summary>
	private void RegisterInterfaceConformanceExtension(
		TypeSymbol owner,
		InterfaceTypeSymbol iface,
		ExtensionDeclarationSyntax extension,
		CompilationUnitSyntax? unit,
		GenericSubstitution? substitution)
	{
		_interfaceConformanceExtensions.Add(new InterfaceConformanceExtension(owner.Identity, iface, extension, unit, substitution));
	}

	/// <summary>
	/// Resolves concrete interface member selections for a published nominal
	/// conformance. Missing or conflicting selections fail closed.
	/// </summary>
	internal bool TryResolveInterfaceConformanceEvidence(TypeSymbol subject, InterfaceTypeSymbol iface, out InterfaceConformanceEvidence? evidence)
	{
		evidence = null;
		var baseType = subject is PointerTypeSymbol pointer ? pointer.ReferencedType : subject;
		if (!HasInterfaceConformance(baseType, iface))
			return false;

		var requirements = BindEffectiveInterfaceMembers(iface, baseType);
		var matchingRecords = _interfaceConformanceExtensions
			.Where(record => record.Owner.Equals(baseType.Identity)
				&& (record.Interface.Identity.Equals(iface.Identity)
					|| GetInterfaceAncestors(record.Interface).Contains(iface.Identity)))
			.ToArray();

		var selected = new List<InterfaceMemberWitness>();
		var ambiguous = false;
		var dependencies = new List<ConstraintDependency>();
		var exactSignature = ConstraintSignature.Describe(iface);

		foreach (var requirement in requirements)
		{
			var candidates = new List<(InterfaceConformanceExtension Record, FunctionDeclarationSyntax Method)>();
			foreach (var record in matchingRecords)
			{
				var substitution = record.Substitution ?? CreateEmptyGenericSubstitution(record.Extension);
				foreach (var method in record.Extension.Methods)
				{
					if (method.IsAssociated || method.GenericParameters.Count != 0)
						continue;

					var provided = BindInterfaceMember(
						new InterfaceMethodDeclarationSyntax(method.Span, method.ReturnType, method.Name, method.Parameters),
						record.Unit, substitution);

					if (!requirement.Matches(provided))
						continue;

					var current = FindCurrentInterfaceImplementationSymbol(record, method, requirement, baseType);
					var declared = FindDeclaredExtensionSymbol(method);
					var visibility = current?.Visibility ?? declared?.Visibility ?? method.Visibility;
					if (visibility < iface.Visibility)
						continue;

					candidates.Add((record, method));
				}
			}

			var distinct = candidates
				.GroupBy(candidate => GetSelectedInterfaceMethodIdentity(candidate.Method, FindDeclaredExtensionSymbol(candidate.Method), out _))
				.Select(group => group.First())
				.ToArray();

			if (distinct.Length == 0)
				return false;

			if (distinct.Length > 1)
				ambiguous = true;

			var chosen = candidates[0];
			var symbol = FindCurrentInterfaceImplementationSymbol(chosen.Record, chosen.Method, requirement, baseType)
				?? FindDeclaredExtensionSymbol(chosen.Method);
			var implementationIdentity = GetSelectedInterfaceMethodIdentity(chosen.Method, symbol, out var callableIdentity);
			var memberSignature = requirement.ReturnType!.Name + " " + requirement.Syntax.Name + "(" +
				string.Join(",", requirement.Parameters.Select(parameter => parameter!.Name)) + ")";
			exactSignature += "|" + memberSignature;
			selected.Add(new InterfaceMemberWitness(requirement.Syntax, chosen.Method, symbol, implementationIdentity, memberSignature, chosen.Record.Unit));
			var dependencyKey = iface.Name + ":" + requirement.Syntax.Name + ":" +
				(symbol?.Name ?? chosen.Method.Name) + ":" + ConstraintSignature.Describe(requirement.ReturnType) + "(" +
				string.Join(",", requirement.Parameters.Select(parameter => parameter is null ? "?" : ConstraintSignature.Describe(parameter))) + ")";
			dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.SelectedImplementation, dependencyKey, true,
				callableIdentity is null ? "declaration" : "symbol"));
		}

		var environmentKey = matchingRecords.Length > 0 && matchingRecords[0].Unit is { } unit
			? CreateResolutionEnvironment(unit).Key
			: CurrentResolution.Key;
		dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.InterfaceConformance,
			"conformance.nominal:" + baseType.Name + ":" + exactSignature, true, "published"));
		dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.ResolutionEnvironment, environmentKey, true,
			"interface.conformance.extension"));
		evidence = new InterfaceConformanceEvidence(baseType.Identity, iface.Identity, selected.AsReadOnly(), ambiguous,
			environmentKey, exactSignature, dependencies.AsReadOnly());
		return !ambiguous;
	}

	private TypeIdentity GetSelectedInterfaceMethodIdentity(FunctionDeclarationSyntax declaration, FunctionSymbol? symbol, out TypeIdentity? callableIdentity)
	{
		if (symbol is not null)
		{
			callableIdentity = GetSelectedCallableIdentity(symbol);
			return callableIdentity;
		}

		callableIdentity = null;
		return GetSelectedDeclarationIdentity(declaration);
	}

	/// <summary>
	/// Resolves the current callable symbol for a selected interface member. The
	/// recorded declaration remains the selection criterion, while a replaced
	/// overload symbol produces new evidence and a new specialization identity.
	/// </summary>
	private FunctionSymbol? FindCurrentInterfaceImplementationSymbol(InterfaceConformanceExtension record,
		FunctionDeclarationSyntax declaration, BoundInterfaceMember requirement, TypeSymbol baseType)
	{
		var candidates = GetExtensionMethodCandidates(baseType, record.Unit, declaration.Name)
			.Select(entry => entry.Function)
			.Where(candidate => candidate.Parameters.Count == requirement.Parameters.Count + 1)
			.Where(candidate => requirement.ReturnType is not null
				&& candidate.ReturnType.Identity.Equals(requirement.ReturnType.Identity))
			.Where(candidate => requirement.Parameters.Select((parameter, index) =>
					parameter is not null && index + 1 < candidate.Parameters.Count
					&& candidate.Parameters[index + 1].Type.Identity.Equals(parameter.Identity)).All(matches => matches))
			.Distinct()
			.ToArray();
		return candidates.Length == 1 ? candidates[0] : null;
	}

	/// <summary>
	/// Freezes the requirements whose already selected materialized witness
	/// was used by receiver overload selection. Default implementations are
	/// read from the existing materialization registry, never instantiated here.
	/// </summary>
	internal ImmutableArray<HirConstraintWitness> CaptureSelectedReceiverEvidence(VariableSymbol receiver, TypeSymbol subject, FunctionSymbol selected)
	{
		var result = ImmutableArray.CreateBuilder<HirConstraintWitness>();
		foreach (var proof in receiver.ProtocolProofs)
		{
			if (proof.IsAmbiguous || !proof.Subject.Equals(subject.Identity))
				continue;

			foreach (var witness in proof.Members)
			{
				var implementation = witness.Implementation;
				if (witness.Default is { } fallback)
				{
					TryGetProtocolDefaultImplementation(subject, fallback, out implementation);
				}

				if (!ReferenceEquals(implementation, selected))
					continue;

				result.Add(new HirConstraintWitness(proof.Subject, proof.Requirement,
					GetGenericOwner(witness.Requirement), GetSelectedCallableIdentity(selected),
					witness.Default is { } declaration ? GetGenericOwner(declaration) : null));
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Records the original declaration scope of a default, independent of the consumer
	/// that first demands it.
	/// </summary>
	internal void RegisterProtocolDefaultOrigin(FunctionDeclarationSyntax declaration, string owner, CompilationUnitSyntax unit)
	{
		_protocolDefaultOrigins.Add(declaration, (owner, unit));
	}

	internal (string Owner, CompilationUnitSyntax Unit) GetProtocolDefaultOrigin(FunctionDeclarationSyntax declaration)
	{
		return _protocolDefaultOrigins[declaration];
	}

	internal bool TryGetProtocolDefaultImplementation(TypeSymbol subject, FunctionDeclarationSyntax declaration, out FunctionSymbol? symbol)
	{
		return _protocolDefaultImplementations.TryGetValue((subject.Identity, declaration), out symbol);
	}

	internal void RegisterProtocolDefaultImplementation(TypeSymbol subject, FunctionDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_protocolDefaultImplementations.Add((subject.Identity, declaration), symbol);
		_materializedProtocolImplementations.Add(symbol);
	}

	internal bool IsMaterializedProtocolImplementation(FunctionSymbol symbol)
	{
		return _materializedProtocolImplementations.Contains(symbol);
	}

	/// <summary>
	/// Wraps one protocol conformance proof into the unified typed evidence model.
	/// </summary>
	internal ConstraintEvidence CreateProtocolConstraintEvidence(TypeSymbol subject, ProtocolConformanceEvidence proof)
	{
		var requirementSignature = proof.RequirementSignature.Length > 0
			? proof.RequirementSignature
			: proof.Requirement.ToDebugString();

		var facts = proof.Members.Select(witness =>
			new ConstraintProofFact("protocol.member",
				witness.Requirement.Name + ":" + (witness.Implementation?.Name ?? witness.Default?.Name ?? witness.Requirement.Name),
				witness.Default is not null ? "selected default" : "selected implementation")).ToArray();

		var dependencies = (proof.Dependencies ?? []).Concat([
			new ConstraintDependency(ConstraintDependencyKind.PositiveLookup,
				"protocol.requirement:" + requirementSignature, true, "dispatch"),
		]).Distinct().ToArray();

		return new ConstraintEvidence(proof.Requirement, proof.Subject, requirementSignature, requirementSignature,
			CurrentResolution.Substitution.Key, proof.EnvironmentKey.Length > 0 ? proof.EnvironmentKey : CurrentResolution.Key,
			CurrentResolution.Key, "protocol.dispatch", "structural.protocol", facts, dependencies,
			["identity"], proof, null, []);
	}

	/// <summary>
	/// Produces deterministic linkage for instances that depend on selected implementations.
	/// Unlike semantic identity this uses stable linkage spellings and producer identities,
	/// never arena ordinals, process hashes or the complete set of consumer imports.
	/// </summary>
	internal string GetEvidenceSpecializationName(string name, IReadOnlyList<ConstraintEvidence>? evidence)
	{
		if (evidence is null || evidence.Count == 0 || evidence.All(IsWitnessFree))
			return name;

		var text = new StringBuilder();
		foreach (var proof in evidence)
		{
			AppendLinkageComponent(text, proof.CanonicalRequirementId);
			AppendLinkageComponent(text, proof.ExactConstructedSignature);
			AppendLinkageComponent(text, proof.ProofOrigin);
			if (proof.Protocol is { } protocol)
			{
				AppendLinkageComponent(text, protocol.Members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

				foreach (var witness in protocol.Members)
				{
					AppendProtocolWitnessLinkage(text, witness);
				}
			}

			if (proof.Interface is { } interfaceProof)
			{
				AppendLinkageComponent(text, interfaceProof.Members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
				foreach (var member in interfaceProof.Members)
				{
					AppendLinkageComponent(text, "interface");
					AppendLinkageComponent(text, member.ExactSignature);
					AppendLinkageComponent(text, member.Symbol?.Name ?? member.Implementation.Name);
					AppendLinkageComponent(text, member.Implementation.ReturnType);

					foreach (var parameter in member.Implementation.Parameters)
					{
						AppendLinkageComponent(text, parameter.Type);
					}

					AppendProducer(text, member.Symbol?.DeclaringUnit ?? member.OriginUnit);
				}
			}
		}

		return name + "$evidence$" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
	}

	private static bool IsWitnessFree(ConstraintEvidence proof)
	{
		return proof.Protocol is not { Members.Count: > 0 } && proof.Interface is not { Members.Count: > 0 };
	}

	private void AppendProtocolWitnessLinkage(StringBuilder text, ProtocolMemberWitness witness)
	{
		AppendLinkageComponent(text, "requirement");
		AppendLinkageComponent(text, witness.Requirement.Name);
		AppendLinkageComponent(text, witness.Requirement.ReturnType);
		foreach (var parameter in witness.Requirement.Parameters)
		{
			AppendLinkageComponent(text, parameter.Type);
		}

		if (witness.Default is { } fallback)
		{
			var origin = GetProtocolDefaultOrigin(fallback);
			AppendLinkageComponent(text, "default");
			AppendLinkageComponent(text, origin.Owner);
			AppendLinkageComponent(text, fallback.Name);
			AppendLinkageComponent(text, fallback.ReturnType);
			foreach (var parameter in fallback.Parameters)
				AppendLinkageComponent(text, parameter.Type);

			AppendProducer(text, origin.Unit);
		}
		else
		{
			var implementation = witness.Implementation!;
			AppendLinkageComponent(text, "implementation");
			AppendLinkageComponent(text, implementation.Name);
			AppendLinkageComponent(text, implementation.ReturnType.Name);
			foreach (var parameter in implementation.Parameters)
			{
				AppendLinkageComponent(text, parameter.Type.Name);
			}

			AppendProducer(text, implementation.DeclaringUnit);
		}
	}

	private void AppendProducer(StringBuilder text, CompilationUnitSyntax? unit)
	{
		if (TryGetPackageProducer(unit, out var producer))
		{
			AppendLinkageComponent(text, producer.PackageId);
			AppendLinkageComponent(text, producer.Version);
		}
		else
		{
			AppendLinkageComponent(text, unit?.NamespaceDeclaration?.Name ?? string.Empty);
		}
	}

	private static void AppendLinkageComponent(StringBuilder text, string value)
	{
		text.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value);
	}
}
