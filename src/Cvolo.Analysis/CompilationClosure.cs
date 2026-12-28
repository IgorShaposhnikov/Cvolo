using System.Collections.Immutable;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Full content identity of one source entry in the managed module closure.
/// </summary>
public sealed record CompilationSourceClosure(string FilePath, string ArtifactPath, SourceOrigin Origin, string ContentDigest);

/// <summary>
/// Full content and producer identity of one package entry in the managed module closure.
/// </summary>
public sealed record CompilationPackageClosure(string Kind, string PackageId, string Version, string? ArtifactFingerprint,
	string FilePath, string SourceDigest, string? Contracts, bool IsTemplate, string? Api, string? TemplateClosure,
	string? ImplementationRevision);

/// <summary>
/// Typed immutable schema for the complete managed compilation input closure.
/// Equality is structural over full content digests, source/package order and key manifests.
/// </summary>
public sealed record CompilationModuleClosure(int Version, CompilationTargetInput Target, CompilationSessionPolicy Policy,
	ImmutableArray<CompilationSourceClosure> Sources, ImmutableArray<CompilationPackageClosure> Packages,
	ImmutableArray<string> SourceKeys, ImmutableArray<string> PackageKeys, ImmutableArray<string> AdditionalInputKeys)
	: IStructuralInputValue;
