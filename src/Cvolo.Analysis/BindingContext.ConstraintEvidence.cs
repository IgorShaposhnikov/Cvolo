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
	private readonly Dictionary<FunctionSymbol, TypeIdentity> _selectedCallableIdentities = [with(ReferenceEqualityComparer.Instance)];
	private readonly Dictionary<FunctionDeclarationSyntax, TypeIdentity> _selectedDeclarationIdentities = [with(ReferenceEqualityComparer.Instance)];
	private readonly List<InterfaceConformanceExtension> _interfaceConformanceExtensions = [];
	private readonly Dictionary<FunctionDeclarationSyntax, (string Owner, CompilationUnitSyntax Unit)> _protocolDefaultOrigins = [with(ReferenceEqualityComparer.Instance)];
	private readonly Dictionary<(TypeIdentity Subject, FunctionDeclarationSyntax Declaration), FunctionSymbol> _protocolDefaultImplementations = [];
	private readonly HashSet<FunctionSymbol> _materializedProtocolImplementations = [with(ReferenceEqualityComparer.Instance)];

	/// <summary>
	/// Retains the exact selected callable, even when two symbols share a display signature.
	/// These tokens never cross the compilation universe boundary.
	/// </summary>
	internal TypeIdentity GetSelectedCallableIdentity(FunctionSymbol implementation)
	{
		if (!_selectedCallableIdentities.TryGetValue(implementation, out var identity))
		{
			identity = _typeUniverse.AllocateDeclaration(stableToken: CreateStableCallableToken(implementation));
			_selectedCallableIdentities.Add(implementation, identity);
		}

		return identity;
	}

	/// <summary>
	/// Derives a deterministic producer-scoped token for a selected callable. Names alone are not
	/// enough when overloads coexist, so the full declared signature participates.
	/// </summary>
	internal string CreateStableCallableToken(FunctionSymbol implementation)
	{
		var prefix = CreateStableProducerPrefix(implementation.DeclaringUnit, string.Empty);
		var signature = string.Join(",", implementation.Parameters.Select(parameter => parameter.Type.Name));

		return prefix + ":callable:" + implementation.CallableKind + ":" + implementation.Name
			+ ":" + implementation.ReturnType.Name + "(" + signature + ")";
	}

	/// <summary>
	/// Encodes either the resolved package producer or the source namespace as a stable prefix.
	/// No file path, allocation ordinal or process hash enters the token.
	/// </summary>
	internal string CreateStableProducerPrefix(CompilationUnitSyntax? unit, string qualifiedName)
	{
		if (TryGetPackageProducer(unit, out var producer))
			return "package:" + producer.PackageId + "@" + producer.Version;

		var unitNamespace = unit?.NamespaceDeclaration?.Name ?? string.Empty;
		var qualified = qualifiedName.Length > 0 ? qualifiedName : unitNamespace;

		return "namespace:" + unitNamespace + ":" + qualified;
	}

	/// <summary>
	/// Builds a stable declaration token for templates and declarations that lack a package key.
	/// </summary>
	internal string? CreateStableDeclarationToken(SyntaxNode declaration)
	{
		if (declaration is FunctionDeclarationSyntax function)
		{
			var unit = CurrentUnit ?? (_functionTemplateUnits.TryGetValue(function, out var templateUnit) ? templateUnit : null);
			var prefix = TryGetPackageProducer(unit, out var producer)
				? "package:" + producer.PackageId + "@" + producer.Version
				: "namespace:" + (unit?.NamespaceDeclaration?.Name ?? string.Empty);
			var parameters = string.Join(",", function.Parameters.Select(parameter => parameter.Type));

			return prefix + ":function:" + function.Name + "`" + function.GenericParameters.Count
				+ ":" + function.ReturnType + "(" + parameters + ")";
		}

		if (declaration is ProtocolMethodDeclarationSyntax protocolMethod)
		{
			var prefix = TryGetPackageProducer(CurrentUnit, out var producer)
				? "package:" + producer.PackageId + "@" + producer.Version
				: "namespace:" + (CurrentUnit?.NamespaceDeclaration?.Name ?? string.Empty);
			var parameters = string.Join(",", protocolMethod.Parameters.Select(parameter => parameter.Type));

			return prefix + ":protocol.member:" + protocolMethod.Name + ":" + protocolMethod.ReturnType + "(" + parameters + ")";
		}

		return null;
	}

	/// <summary>
	/// Stable snapshot token for a selected declaration that is not yet represented
	/// by a callable symbol. The token changes when a different declaration replaces it.
	/// </summary>
	private TypeIdentity GetSelectedDeclarationIdentity(FunctionDeclarationSyntax declaration)
	{
		if (!_selectedDeclarationIdentities.TryGetValue(declaration, out var identity))
		{
			var token = CreateStableDeclarationToken(declaration)
				?? "namespace:" + (RequireFunctionTemplateUnit(declaration).NamespaceDeclaration?.Name ?? string.Empty)
					+ ":declaration:" + declaration.Name + ":" + declaration.ReturnType + "("
					+ string.Join(",", declaration.Parameters.Select(parameter => parameter.Type)) + ")";
			identity = _typeUniverse.AllocateDeclaration(stableToken: token);
			_selectedDeclarationIdentities.Add(declaration, identity);
		}

		return identity;
	}

	/// <summary>
	/// Pairs a selected interface owner with the extension declaration that supplies its conformance members.
	/// </summary>
	private sealed record InterfaceConformanceExtension(
		TypeIdentity Owner,
		InterfaceTypeSymbol Interface,
		ExtensionDeclarationSyntax Extension,
		CompilationUnitSyntax? Unit,
		GenericSubstitution? Substitution);

	/// <summary>
	/// Retains the originating extension block for selected interface evidence.
	/// </summary>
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
			.Where(MatchesSelectedConformance)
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
						record.Unit,
						substitution);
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
			{
				ambiguous = true;
			}

			var chosen = candidates[0];
			var symbol = FindCurrentInterfaceImplementationSymbol(chosen.Record, chosen.Method, requirement, baseType)
				?? FindDeclaredExtensionSymbol(chosen.Method);
			var implementationIdentity = GetSelectedInterfaceMethodIdentity(chosen.Method, symbol, out var callableIdentity);
			var memberSignature = requirement.ReturnType!.Name + " " + requirement.Syntax.Name + "("
				+ string.Join(",", requirement.Parameters.Select(parameter => parameter!.Name)) + ")";
			exactSignature += "|" + memberSignature;
			selected.Add(new InterfaceMemberWitness(requirement.Syntax, chosen.Method, symbol, implementationIdentity, memberSignature, chosen.Record.Unit));
			var dependencyKey = iface.Name + ":" + requirement.Syntax.Name + ":"
				+ (symbol?.Name ?? chosen.Method.Name) + ":" + ConstraintSignature.Describe(requirement.ReturnType) + "("
				+ string.Join(",", requirement.Parameters.Select(parameter => parameter is null ? "?" : ConstraintSignature.Describe(parameter))) + ")";
			dependencies.Add(new ConstraintDependency(
				ConstraintDependencyKind.SelectedImplementation,
				dependencyKey,
				true,
				callableIdentity is null ? "declaration" : "symbol"));
		}

		var environmentKey = matchingRecords.Length > 0 && matchingRecords[0].Unit is { } unit
			? CreateResolutionEnvironment(unit).Key
			: CurrentResolution.Key;
		dependencies.Add(new ConstraintDependency(
			ConstraintDependencyKind.InterfaceConformance,
			"conformance.nominal:" + baseType.Name + ":" + exactSignature,
			true,
			"published"));
		dependencies.Add(new ConstraintDependency(
			ConstraintDependencyKind.ResolutionEnvironment,
			environmentKey,
			true,
			"interface.conformance.extension"));
		evidence = new InterfaceConformanceEvidence(
			baseType.Identity,
			iface.Identity,
			selected.AsReadOnly(),
			ambiguous,
			environmentKey,
			exactSignature,
			dependencies.AsReadOnly());

		return !ambiguous;

		// <summary>
		// Determines whether an extension record belongs to the selected interface
		// or one of its ancestors on the concrete base type.
		// </summary>
		bool MatchesSelectedConformance(InterfaceConformanceExtension record)
		{
			if (!record.Owner.Equals(baseType.Identity))
			{
				return false;
			}

			if (record.Interface.Identity.Equals(iface.Identity))
			{
				return true;
			}

			return GetInterfaceAncestors(record.Interface).Contains(iface.Identity);
		}
	}

	/// <summary>
	/// Returns the selected callable identity for a resolved implementation symbol,
	/// or the declaration identity when no resolved symbol exists.
	/// </summary>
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
			.Where(candidate => HasMatchingReturnType(candidate, requirement))
			.Where(candidate => HasMatchingParameterTypes(candidate, requirement))
			.Distinct()
			.ToArray();

		return candidates.Length == 1 ? candidates[0] : null;

		// <summary>
		// Determines whether the candidate return type matches the selected interface requirement.
		// </summary>
		static bool HasMatchingReturnType(FunctionSymbol candidate, BoundInterfaceMember requirement)
		{
			if (requirement.ReturnType is null)
			{
				return false;
			}

			return candidate.ReturnType.Identity.Equals(requirement.ReturnType.Identity);
		}

		// <summary>
		// Determines whether every required interface parameter matches the corresponding extension parameter.
		// </summary>
		static bool HasMatchingParameterTypes(FunctionSymbol candidate, BoundInterfaceMember requirement)
		{
			for (var index = 0; index < requirement.Parameters.Count; index++)
			{
				var parameter = requirement.Parameters[index];
				if (parameter is null)
				{
					return false;
				}

				if (index + 1 >= candidate.Parameters.Count)
				{
					return false;
				}

				if (!candidate.Parameters[index + 1].Type.Identity.Equals(parameter.Identity))
				{
					return false;
				}
			}

			return true;
		}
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

				result.Add(new HirConstraintWitness(
					proof.Subject,
					proof.Requirement,
					GetGenericOwner(witness.Requirement),
					GetSelectedCallableIdentity(selected),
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

	/// <summary>
	/// Returns the recorded lexical origin and owner label of a protocol default declaration.
	/// </summary>
	internal (string Owner, CompilationUnitSyntax Unit) GetProtocolDefaultOrigin(FunctionDeclarationSyntax declaration)
	{
		return _protocolDefaultOrigins[declaration];
	}

	/// <summary>
	/// Looks up an already materialized default implementation for a subject and declaration.
	/// </summary>
	internal bool TryGetProtocolDefaultImplementation(TypeSymbol subject, FunctionDeclarationSyntax declaration, out FunctionSymbol? symbol)
	{
		return _protocolDefaultImplementations.TryGetValue((subject.Identity, declaration), out symbol);
	}

	/// <summary>
	/// Records the symbol materialized for one protocol default implementation.
	/// </summary>
	internal void RegisterProtocolDefaultImplementation(TypeSymbol subject, FunctionDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_protocolDefaultImplementations.Add((subject.Identity, declaration), symbol);
		_materializedProtocolImplementations.Add(symbol);
	}

	/// <summary>
	/// Checks whether a protocol default implementation is already in the materialization registry.
	/// </summary>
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

		var facts = proof.Members
			.Select(CreateProofFact)
			.ToArray();

		var dependencies = (proof.Dependencies ?? [])
			.Concat([
				new ConstraintDependency(
					ConstraintDependencyKind.PositiveLookup,
					"protocol.requirement:" + requirementSignature,
					true,
					"dispatch"),
			])
			.Distinct()
			.ToArray();

		return new ConstraintEvidence(
			proof.Requirement,
			proof.Subject,
			requirementSignature,
			requirementSignature,
			CurrentResolution.Substitution.Key,
			proof.EnvironmentKey.Length > 0 ? proof.EnvironmentKey : CurrentResolution.Key,
			CurrentResolution.Key,
			"protocol.dispatch",
			"structural.protocol",
			facts,
			dependencies,
			["identity"],
			proof,
			null,
			[]);

		// <summary>
		// Captures one protocol member witness as a stable proof fact with its selected implementation name.
		// </summary>
		static ConstraintProofFact CreateProofFact(ProtocolMemberWitness witness)
		{
			var selectedName = witness.Implementation?.Name ?? witness.Default?.Name ?? witness.Requirement.Name;
			var selection = witness.Default is not null ? "selected default" : "selected implementation";

			return new ConstraintProofFact(
				"protocol.member",
				witness.Requirement.Name + ":" + selectedName,
				selection);
		}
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
					AppendStableIdentity(text, member.ImplementationIdentity);
				}
			}
		}

		return name + "$evidence$" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
	}

	/// <summary>
	/// Determines whether the evidence proof contains no protocol or interface member witnesses.
	/// </summary>
	private static bool IsWitnessFree(ConstraintEvidence proof)
	{
		if (proof.Protocol is { Members.Count: > 0 })
		{
			return false;
		}

		if (proof.Interface is { Members.Count: > 0 })
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Appends the stable linkage components of one protocol member witness to the evidence text.
	/// </summary>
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
			{
				AppendLinkageComponent(text, parameter.Type);
			}

			AppendProducer(text, origin.Unit);
			AppendStableIdentity(text, GetGenericOwner(fallback));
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
			AppendStableIdentity(text, GetSelectedCallableIdentity(implementation));
		}
	}

	/// <summary>
	/// Adds a stable external identity when the evidence participant has producer/declaration
	/// tokens. This keeps different selected witnesses distinct even when names coincide.
	/// </summary>
	private static void AppendStableIdentity(StringBuilder text, TypeIdentity? identity)
	{
		if (identity is not null && identity.TryGetExternalKey(out var key))
		{
			AppendLinkageComponent(text, "key:" + key);
		}
	}

	/// <summary>
	/// Appends the package producer components or the namespace spelling for a compilation unit.
	/// </summary>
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

	/// <summary>
	/// Appends one length-prefixed linkage component so concatenated tokens remain unambiguous.
	/// </summary>
	private static void AppendLinkageComponent(StringBuilder text, string value)
	{
		text.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value);
	}
}
