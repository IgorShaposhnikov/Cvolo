using System.Collections.Immutable;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Source registration and implementation authority for one managed
/// preparation. Deferred SDK input never becomes a local definition
/// just because a consumer has its source text. Debug metadata uses
/// the same immutable source coordinates as executable admission.
/// </summary>
internal sealed class PreparedExecutableSourceSnapshot
{
	/// <summary>
	/// Registered file contexts keyed by exact compilation unit identity.
	/// </summary>
	private readonly ImmutableDictionary<CompilationUnitSyntax, CompilationContext> _files;

	/// <summary>
	/// Implementation-scope policies captured for each selected unit.
	/// </summary>
	private readonly ImmutableDictionary<CompilationUnitSyntax, UnitPolicy> _policies;

	/// <summary>
	/// Package template units excluded from ordinary implementation authority.
	/// </summary>
	private readonly ImmutableHashSet<CompilationUnitSyntax> _templates;

	/// <summary>
	/// Debug declarations keyed by exact MIR body identity.
	/// </summary>
	private readonly ImmutableDictionary<MirBody, MirDebugDeclaration> _declarations;

	/// <summary>
	/// Lazily created debug source catalog for the registered units.
	/// </summary>
	private readonly Lazy<MirDebugSources> _debugSources;

	/// <summary>
	/// Captures source registrations, per-unit implementation policies, and
	/// debug declarations from one managed preparation.
	/// </summary>
	internal PreparedExecutableSourceSnapshot(BindingContext context, ImmutableArray<CompilationUnitSyntax> units,
		ImmutableArray<PreparedFunctionBody> functions, ImmutableArray<PreparedFunctionSignature> signatures,
		ImmutableArray<PreparedGlobalStorage> globals, PreparedDependencyGraph dependencies)
	{
		_files = context.FileContexts.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
		_templates = context.PackageTemplateUnits.ToImmutableHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		var selectedUnits = _files.Keys
			.Concat(units)
			.Concat(functions.Select(function => function.Unit))
			.Concat(signatures.Select(signature => signature.Unit).OfType<CompilationUnitSyntax>())
			.Concat(globals.Select(global => global.EmissionUnit).OfType<CompilationUnitSyntax>())
			.Concat(context.ExternalPackageUnits)
			.Concat(_templates)
			.Distinct<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		_policies = selectedUnits.ToImmutableDictionary(
			unit => unit,
			unit => UnitPolicy.Capture(context, unit),
			(IEqualityComparer<CompilationUnitSyntax>)ReferenceEqualityComparer.Instance);
		var sources = units
			.Select(unit => _files[unit])
			.ToImmutableArray();
		_debugSources = new Lazy<MirDebugSources>(() => new MirDebugSources(sources));

		var declarations = ImmutableDictionary.CreateBuilder<MirBody, MirDebugDeclaration>(ReferenceEqualityComparer.Instance);

		foreach (var root in dependencies.Roots)
		{
			if (root.Graph is not { } graph)
				continue;

			if (declarations.ContainsKey(graph))
				continue;

			var definition = root.Definition;
			declarations.Add(
				graph,
				new MirDebugDeclaration(
					definition.Body.Name,
					context.WrittenOrigin(definition.Unit.Context.FilePath, definition.Body.NameSpan)));
		}

		_declarations = declarations.ToImmutable();
	}

	/// <summary>
	/// Looks up the registered file context for an exact compilation unit.
	/// </summary>
	internal bool TryGetFile(CompilationUnitSyntax unit, out CompilationContext file)
	{
		return _files.TryGetValue(unit, out file!);
	}

	/// <summary>
	/// Checks whether a unit's captured policy grants it local implementation
	/// authority in this preparation.
	/// </summary>
	internal bool HasLocalImplementation(CompilationUnitSyntax unit)
	{
		if (!_policies.TryGetValue(unit, out var policy))
			return false;

		return policy.LocalImplementation;
	}

	/// <summary>
	/// Checks whether a unit's captured policy defers its implementation to
	/// another compilation product.
	/// </summary>
	internal bool IsDeferred(CompilationUnitSyntax unit)
	{
		if (!_policies.TryGetValue(unit, out var policy))
			return false;

		return policy.Deferred;
	}

	/// <summary>
	/// Generated bodies use their own graph origin; a source callable
	/// uses the declaration name and span captured during preparation.
	/// </summary>
	internal MirDebugBody CaptureDebug(MirBody graph)
	{
		return _debugSources.Value.Capture(graph, _declarations.GetValueOrDefault(graph));
	}

	/// <summary>
	/// Reject changes to registered source identities and implementation
	/// scope before any physical consumer changes its native module.
	/// </summary>
	internal bool MatchesCurrent(BindingContext context)
	{
		if (_files.Count != context.FileContexts.Count)
			return false;

		var filesMatch = _files.All(pair => ReferenceEquals(pair.Value, context.FileContexts.GetValueOrDefault(pair.Key)));
		if (!filesMatch)
			return false;

		if (!_templates.SetEquals(context.PackageTemplateUnits))
			return false;

		var policiesMatch = _policies.All(pair => pair.Value == UnitPolicy.Capture(context, pair.Key));

		return policiesMatch;
	}

	/// <summary>
	/// Captured implementation-scope policy for one source unit.
	/// </summary>
	private sealed record UnitPolicy(bool Deferred, bool LocalImplementation, SourceOrigin Origin)
	{
		/// <summary>
		/// Captures the current deferred and local implementation state of a unit
		/// so later context changes can be detected.
		/// </summary>
		internal static UnitPolicy Capture(BindingContext context, CompilationUnitSyntax unit)
		{
			return new UnitPolicy(context.IsDeferredImplementation(unit), context.HasLocalEffectImplementation(unit), unit.Context.Origin);
		}
	}
}
