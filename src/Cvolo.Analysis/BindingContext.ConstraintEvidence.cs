using System.Collections.Immutable;
using System.Security.Cryptography;
using Cvolo.Analysis.HIR;
using System.Text;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionSymbol, TypeIdentity> _selectedCallableIdentities = new(ReferenceEqualityComparer.Instance);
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
					TryGetProtocolDefaultImplementation(subject, fallback, out implementation);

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
	/// Produces deterministic linkage for instances that depend on selected implementations.
	/// Unlike semantic identity this uses stable linkage spellings and producer identities,
	/// never arena ordinals, process hashes or the complete set of consumer imports.
	/// </summary>
	internal string GetEvidenceSpecializationName(string name, IReadOnlyList<ProtocolConformanceEvidence>? evidence)
	{
		if (evidence is null || evidence.All(proof => proof.Members.Count == 0))
			return name;

		var text = new StringBuilder();
		foreach (var proof in evidence)
		{
			AppendLinkageComponent(text, proof.Members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
			foreach (var witness in proof.Members)
			{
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
					AppendProducer(text, implementation.DeclaringUnit);
				}
			}
		}

		return name + "$evidence$" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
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
