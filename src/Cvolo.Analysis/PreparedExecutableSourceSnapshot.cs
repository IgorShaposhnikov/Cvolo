using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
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
	private readonly ImmutableDictionary<CompilationUnitSyntax, CompilationContext> _files;
	private readonly ImmutableDictionary<CompilationUnitSyntax, UnitPolicy> _policies;
	private readonly ImmutableHashSet<CompilationUnitSyntax> _templates;
	private readonly ImmutableDictionary<MirBody, MirDebugDeclaration> _declarations;
	private readonly Lazy<MirDebugSources> _debugSources;

	internal PreparedExecutableSourceSnapshot(BindingContext context, ImmutableArray<CompilationUnitSyntax> units,
		ImmutableArray<PreparedFunctionBody> functions, ImmutableArray<PreparedFunctionSignature> signatures,
		ImmutableArray<PreparedGlobalStorage> globals, PreparedDependencyGraph dependencies)
	{
		_files = context.FileContexts.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
		_templates = context.PackageTemplateUnits.ToImmutableHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		var selectedUnits = _files.Keys.Concat(units).Concat(functions.Select(function => function.Unit))
			.Concat(signatures.Select(signature => signature.Unit).OfType<CompilationUnitSyntax>())
			.Concat(globals.Select(global => global.EmissionUnit).OfType<CompilationUnitSyntax>())
			.Concat(context.ExternalPackageUnits).Concat(_templates)
			.Distinct<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		_policies = selectedUnits.ToImmutableDictionary(unit => unit, unit => UnitPolicy.Capture(context, unit),
			(IEqualityComparer<CompilationUnitSyntax>)ReferenceEqualityComparer.Instance);
		var sources = units.Select(unit => _files[unit]).ToImmutableArray();
		_debugSources = new Lazy<MirDebugSources>(() => new MirDebugSources(sources));

		var declarations = ImmutableDictionary.CreateBuilder<MirBody, MirDebugDeclaration>(ReferenceEqualityComparer.Instance);
		foreach (var root in dependencies.Roots)
		{
			if (root.Graph is not { } graph || declarations.ContainsKey(graph))
				continue;

			var definition = root.Definition;
			declarations.Add(graph, new MirDebugDeclaration(definition.Body.Name,
				new HirOrigin(definition.Unit.Context.FilePath, definition.Body.NameSpan)));
		}

		_declarations = declarations.ToImmutable();
	}

	internal bool TryGetFile(CompilationUnitSyntax unit, out CompilationContext file)
	{
		return _files.TryGetValue(unit, out file!);
	}

	internal bool HasLocalImplementation(CompilationUnitSyntax unit)
	{
		return _policies.TryGetValue(unit, out var policy) && policy.LocalImplementation;
	}

	internal bool IsDeferred(CompilationUnitSyntax unit)
	{
		return _policies.TryGetValue(unit, out var policy) && policy.Deferred;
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
		return _files.Count == context.FileContexts.Count
			&& _files.All(pair => ReferenceEquals(pair.Value, context.FileContexts.GetValueOrDefault(pair.Key)))
			&& _templates.SetEquals(context.PackageTemplateUnits)
			&& _policies.All(pair => pair.Value == UnitPolicy.Capture(context, pair.Key));
	}

	private sealed record UnitPolicy(bool Deferred, bool LocalImplementation, SourceOrigin Origin)
	{
		internal static UnitPolicy Capture(BindingContext context, CompilationUnitSyntax unit)
		{
			return new UnitPolicy(context.IsDeferredImplementation(unit), context.HasLocalEffectImplementation(unit), unit.Context.Origin);
		}
	}
}
