using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Identifies a phase of the complete ordinary body graph boundary.
/// </summary>
internal enum BodyGraphStage
{
	/// <summary>
	/// The body has been bound into a complete body result.
	/// </summary>
	Bind,

	/// <summary>
	/// The bound body has been lowered into typed MIR.
	/// </summary>
	Lower,

	/// <summary>
	/// The lowered body graph has been analyzed for effects and cleanup.
	/// </summary>
	Analyze,

	/// <summary>
	/// The analyzed body has been verified against accepted module proofs.
	/// </summary>
	Verify
}

/// <summary>
/// Identifies the declaration origin of a complete body graph result.
/// </summary>
internal enum BodyGraphBodyKind
{
	/// <summary>
	/// The body originates from a source declaration.
	/// </summary>
	Source,

	/// <summary>
	/// The body originates from a compiler-generated declaration.
	/// </summary>
	Generated,

	/// <summary>
	/// The body originates from a nested lambda expression inside another body.
	/// </summary>
	Lambda
}

/// <summary>
/// Publication status of a complete body graph result. Only complete accepted
/// results may publish <see cref="Success"/>.
/// </summary>
internal enum BodyGraphStatus
{
	/// <summary>
	/// The stage result is complete and accepted for publication.
	/// </summary>
	Success,

	/// <summary>
	/// The body has semantic diagnostics that reject it.
	/// </summary>
	SemanticError,

	/// <summary>
	/// The body depends on another body whose result is not yet established.
	/// </summary>
	Dependent,

	/// <summary>
	/// The body or stage lacks authoritative verified evidence.
	/// </summary>
	Unsupported
}

/// <summary>
/// Stable cross-snapshot identity of one source, generated or lambda body.
/// </summary>
internal sealed record BodyGraphKey(string FilePath, string CallableName, BodyGraphBodyKind Kind, int Ordinal);

/// <summary>
/// Value-only diagnostic projection carried by complete body graph results.
/// Absolute spans stay relative to the current source snapshot.
/// </summary>
internal sealed record BodyGraphDiagnostic(string FilePath, int Start, int Length, string Id, string Message, string Severity);

/// <summary>
/// Exact deterministic revision stamps for the body and the graph, effect and
/// ABI contracts consumed by later HIR, MIR and verified-module consumers.
/// </summary>
internal sealed record BodyGraphRevision(
	string Stage,
	string Body,
	string Graph,
	string Effect,
	string Abi,
	string Target,
	string Policy,
	string Package);

/// <summary>
/// Immutable inventory of the ordinary outputs observed while publishing a
/// complete body graph result. Digests cover rewritten/defaulted syntax, locals,
/// descriptors, contextual facts, constructor/try/ownership/safety registries,
/// generated declarations, diagnostics, HIR, MIR, effects and proofs.
/// </summary>
internal sealed record BodyGraphInventory(
	string DeclarationDigest,
	string SourceSyntaxDigest,
	string RewrittenSyntaxDigest,
	string ExecutionSyntaxDigest,
	string DefaultMetadataDigest,
	string LocalDescriptorsDigest,
	string BinaryDescriptorsDigest,
	string CallDescriptorsDigest,
	string ConversionDescriptorsDigest,
	string ContextualResultsDigest,
	string ConstructorDigest,
	string TryDigest,
	string OwnershipDigest,
	string SafetyDigest,
	string GeneratedDeclarationsDigest,
	string HirDigest,
	string MirDigest,
	string EffectDigest,
	string ProofDigest,
	int DiagnosticCount,
	int ErrorCount,
	int WarningCount,
	int LocalCount,
	int OperationCount,
	int ConstructorCount,
	int TryCount,
	int OwnershipCount,
	int GeneratedDeclarationCount)
{
	internal static BodyGraphInventory Empty { get; } = new(
		DeclarationDigest: string.Empty,
		SourceSyntaxDigest: string.Empty,
		RewrittenSyntaxDigest: string.Empty,
		ExecutionSyntaxDigest: string.Empty,
		DefaultMetadataDigest: string.Empty,
		LocalDescriptorsDigest: string.Empty,
		BinaryDescriptorsDigest: string.Empty,
		CallDescriptorsDigest: string.Empty,
		ConversionDescriptorsDigest: string.Empty,
		ContextualResultsDigest: string.Empty,
		ConstructorDigest: string.Empty,
		TryDigest: string.Empty,
		OwnershipDigest: string.Empty,
		SafetyDigest: string.Empty,
		GeneratedDeclarationsDigest: string.Empty,
		HirDigest: string.Empty,
		MirDigest: string.Empty,
		EffectDigest: string.Empty,
		ProofDigest: string.Empty,
		DiagnosticCount: 0,
		ErrorCount: 0,
		WarningCount: 0,
		LocalCount: 0,
		OperationCount: 0,
		ConstructorCount: 0,
		TryCount: 0,
		OwnershipCount: 0,
		GeneratedDeclarationCount: 0);
}

/// <summary>
/// Complete immutable body graph result. It contains only value data so the
/// query runtime can remap it across snapshots only after exact evidence
/// equality checks.
/// </summary>
internal sealed record BodyGraphResult(
	BodyGraphKey Key,
	BodyGraphStage Stage,
	BodyGraphStatus Status,
	BodyGraphRevision Revision,
	BodyGraphInventory Inventory,
	ImmutableArray<BodyGraphDiagnostic> Diagnostics,
	ImmutableArray<string> Reasons);

/// <summary>
/// Exact input identity for one stage of a body graph result.
/// </summary>
internal sealed record BodyGraphInput(
	BodyGraphStage Stage,
	string FilePath,
	string CallableName,
	BodyGraphBodyKind Kind,
	int Ordinal,
	string Specialization,
	bool Selected,
	string BodyDigest,
	string ShapeDigest,
	string Target,
	string Policy,
	string Package,
	string Graph,
	string Effect,
	string Abi);

/// <summary>
/// Immutable query and receipt adapter for the INC 11.5/11.6 authoritative
/// body pipeline (bound HIR, typed MIR, cleanup elaboration, verification and
/// the verified-module gate). The boundary never runs a second lowering
/// producer and never treats legacy syntax emission or a provisional graph as
/// verified. It publishes Success only when the authoritative producer supplied
/// the exact checked proof and graph revision for the requested stage; every
/// unavailable, stale or unverified result remains non-success.
/// </summary>
internal static partial class BodyGraphBoundary
{
	internal static readonly QueryDefinition<BodyGraphKey, BodyGraphResult> Bind =
		new("body.bind.complete", EvaluateBind, revisionIndependent: true);

	internal static readonly QueryDefinition<BodyGraphKey, BodyGraphResult> Lower =
		new("body.lower.complete", EvaluateLower, revisionIndependent: true);

	internal static readonly QueryDefinition<BodyGraphKey, BodyGraphResult> Analyze =
		new("body.analyze.complete", EvaluateAnalyze, revisionIndependent: true);

	internal static readonly QueryDefinition<BodyGraphKey, BodyGraphResult> Verify =
		new("body.verify.complete", EvaluateVerify, revisionIndependent: true);

	/// <summary>
	/// Returns the query definition for a stage.
	/// </summary>
	internal static QueryDefinition<BodyGraphKey, BodyGraphResult> Definition(BodyGraphStage stage)
	{
		return stage switch
		{
			BodyGraphStage.Bind => Bind,
			BodyGraphStage.Lower => Lower,
			BodyGraphStage.Analyze => Analyze,
			BodyGraphStage.Verify => Verify,
			_ => throw new ArgumentOutOfRangeException(nameof(stage))
		};
	}

	/// <summary>
	/// Requires the complete result for a stage and records the exact query
	/// dependency on the current snapshot.
	/// </summary>
	internal static BodyGraphResult Require(QueryContext query, BodyGraphStage stage, BodyGraphKey key)
	{
		return query.Require(Definition(stage), key);
	}

	/// <summary>
	/// Requires the exact revision receipt for a stage for later graph,
	/// effect or ABI consumers.
	/// </summary>
	internal static BodyGraphRevision RequireRevision(QueryContext query, BodyGraphStage stage, BodyGraphKey key)
	{
		return Require(query, stage, key).Revision;
	}

	/// <summary>
	/// Publishes complete bind-stage results for every source, generated and
	/// lambda body observed by the completed Binder passes.
	/// </summary>
	internal static void PublishBoundBodies(BindingContext context)
	{
		var snapshot = context.SemanticQueries;
		var revisions = BodyEnvironmentInputs.ReadRevisions(snapshot);
		var keys = BuildKeys(context);

		foreach (var pair in OrderKeys(keys))
		{
			var declaration = pair.Key;
			var key = pair.Value;
			var specialization = context.GetBodyGraphSpecialization(declaration) ?? string.Empty;
			var selected = !context.IsBodyGraphExternal(declaration);
			var input = CreateInput(context, key, declaration, BodyGraphStage.Bind, revisions, specialization, selected);
			snapshot.SetBindingInput(Input(BodyGraphStage.Bind, key), input);

			var seeds = new List<QueryDependency>();

			if (declaration is FunctionDeclarationSyntax function)
			{
				seeds.AddRange(context.GetBodyBindingReads(function));

				if (context.GetBodyFlowAnalysis(function) is { } flow)
				{
					seeds.AddRange(flow.Reads);
				}
			}

			var result = BuildResult(
				context,
				BodyGraphStage.Bind,
				key,
				declaration,
				entry: null,
				input,
				revisions,
				inspection: null,
				proofLookup: null,
				verifiedGraphs: null);
			var reads = ComposePreparedReads(snapshot, BodyGraphStage.Bind, key, seeds);
			RecordPublishedResult(context, BodyGraphStage.Bind, key, declaration, input, result);
			snapshot.GetPreparedResult(Bind, key, result, ToQueryStatus(result.Status), reads);
		}
	}

	/// <summary>
	/// Publishes complete lower-stage and analyze-stage results from the exact
	/// executable body inventory produced by the existing lowering pipeline.
	/// </summary>
	internal static void PublishExecutableBodies(
		BindingContext context,
		PreparedMirInspection inspection,
		ImmutableArray<PreparedBodyEntry> inventory)
	{
		var snapshot = context.SemanticQueries;
		var revisions = BodyEnvironmentInputs.ReadRevisions(snapshot);
		var keys = BuildKeys(context);
		var entries = MapInventory(context, keys, inventory);
		var ordered = OrderKeys(keys).ToList();

		foreach (var pair in ordered)
		{
			PublishExecutableStage(context, snapshot, inspection, entries, revisions, BodyGraphStage.Lower, pair, proofLookup: null, verifiedGraphs: null);
		}

		foreach (var pair in ordered)
		{
			PublishExecutableStage(context, snapshot, inspection, entries, revisions, BodyGraphStage.Analyze, pair, proofLookup: null, verifiedGraphs: null);
		}
	}

	/// <summary>
	/// Publishes verified-stage results after the existing verified-module
	/// admission has accepted the exact final graphs and effect closure.
	/// </summary>
	internal static void PublishVerifiedBodies(
		PreparedExecutableCompilation preparation,
		MirScalarModulePlan plan,
		IEnumerable<PreparedMirProof> proofs)
	{
		var context = preparation.Context;
		var snapshot = context.SemanticQueries;
		var revisions = BodyEnvironmentInputs.ReadRevisions(snapshot);
		var keys = BuildKeys(context);
		var entries = MapInventory(context, keys, preparation.Bodies);
		var proofLookup = new Dictionary<MirBody, PreparedMirProof>(ReferenceEqualityComparer.Instance);

		foreach (var proof in proofs)
		{
			proofLookup[proof.Graph] = proof;
		}

		var verifiedGraphs = new HashSet<MirBody>(ReferenceEqualityComparer.Instance);

		foreach (var body in plan.Bodies)
		{
			verifiedGraphs.Add(body.Graph);
		}

		foreach (var pair in OrderKeys(keys))
		{
			PublishExecutableStage(context, snapshot, inspection: null, entries, revisions, BodyGraphStage.Verify, pair, proofLookup, verifiedGraphs);
		}
	}

	/// <summary>
	/// Publishes one executable stage result for a body key using the supplied
	/// body inventory, proof lookup, and verified graph set.
	/// </summary>
	private static void PublishExecutableStage(
		BindingContext context,
		QuerySnapshot snapshot,
		PreparedMirInspection? inspection,
		IReadOnlyDictionary<BodyGraphKey, PreparedBodyEntry> entries,
		BodyGraphEnvironmentRevisions revisions,
		BodyGraphStage stage,
		KeyValuePair<SyntaxNode, BodyGraphKey> pair,
		IReadOnlyDictionary<MirBody, PreparedMirProof>? proofLookup,
		IReadOnlySet<MirBody>? verifiedGraphs)
	{
		var declaration = pair.Key;
		var key = pair.Value;
		entries.TryGetValue(key, out var entry);
		var specialization = context.GetBodyGraphSpecialization(declaration) ?? string.Empty;
		var selected = entry?.Selected ?? false;
		var input = CreateInput(context, key, declaration, stage, revisions, specialization, selected);
		snapshot.SetBindingInput(Input(stage, key), input);
		var result = BuildResult(
			context,
			stage,
			key,
			declaration,
			entry,
			input,
			revisions,
			inspection,
			proofLookup,
			verifiedGraphs);
		var reads = ComposePreparedReads(snapshot, stage, key, seeds: null);
		RecordPublishedResult(context, stage, key, declaration, input, result);
		snapshot.GetPreparedResult(Definition(stage), key, result, ToQueryStatus(result.Status), reads);
	}

	/// <summary>
	/// Evaluates the bind-stage complete result for a body key without a parent dependency.
	/// </summary>
	private static BodyGraphResult EvaluateBind(QueryContext query, BodyGraphKey key)
	{
		return EvaluateStage(query, BodyGraphStage.Bind, key, parent: null);
	}

	/// <summary>
	/// Evaluates the lower-stage complete result and requires the bind-stage result.
	/// </summary>
	private static BodyGraphResult EvaluateLower(QueryContext query, BodyGraphKey key)
	{
		return EvaluateStage(query, BodyGraphStage.Lower, key, Bind);
	}

	/// <summary>
	/// Evaluates the analyze-stage complete result and requires the lower-stage result.
	/// </summary>
	private static BodyGraphResult EvaluateAnalyze(QueryContext query, BodyGraphKey key)
	{
		return EvaluateStage(query, BodyGraphStage.Analyze, key, Lower);
	}

	/// <summary>
	/// Evaluates the verify-stage complete result and requires the analyze-stage result.
	/// </summary>
	private static BodyGraphResult EvaluateVerify(QueryContext query, BodyGraphKey key)
	{
		return EvaluateStage(query, BodyGraphStage.Verify, key, Analyze);
	}

	/// <summary>
	/// Evaluates one stage result against its recorded input, revision stamps, and parent stage.
	/// </summary>
	private static BodyGraphResult EvaluateStage(
		QueryContext query,
		BodyGraphStage stage,
		BodyGraphKey key,
		QueryDefinition<BodyGraphKey, BodyGraphResult>? parent)
	{
		var revisions = BodyEnvironmentInputs.RequireRevisions(query);
		var input = query.Read(Input(stage, key));
		if (input is null)
		{
			query.SetStatus(QueryResultStatus.Unsupported);

			return CreateUnsupportedResult(stage, key, revisions, "stage-input-absent");
		}

		BodyGraphResult result;

		try
		{
			result = query.ReadPrepared<BodyGraphResult>();
		}
		catch (PreparedQueryUnavailableException)
		{
			query.SetStatus(QueryResultStatus.Unsupported);

			return CreateUnsupportedResult(stage, key, revisions, "prepared-result-unavailable");
		}

		if (parent is not null)
		{
			_ = query.Require(parent, key);
		}

		if (!MatchesStageInput(stage, key, result, input, revisions))
		{
			query.SetStatus(QueryResultStatus.Unsupported);

			return CreateUnsupportedResult(stage, key, revisions, "stale-stage-revision");
		}

		return result;
	}

	/// <summary>
	/// Checks that a stage result matches its key, stage, input digests, and current
	/// environment revisions.
	/// </summary>
	private static bool MatchesStageInput(
		BodyGraphStage stage,
		BodyGraphKey key,
		BodyGraphResult result,
		BodyGraphInput input,
		BodyGraphEnvironmentRevisions revisions)
	{
		if (result.Key != key)
			return false;

		if (result.Stage != stage)
			return false;

		if (result.Revision.Stage != stage.ToString())
			return false;

		if (result.Revision.Body != input.BodyDigest)
			return false;

		if (result.Revision.Target != input.Target)
			return false;

		if (result.Revision.Policy != input.Policy)
			return false;

		if (result.Revision.Package != input.Package)
			return false;

		if (result.Revision.Abi != input.Abi)
			return false;

		if (input.Target != revisions.Target)
			return false;

		if (input.Policy != revisions.Policy)
			return false;

		if (input.Package != revisions.Package)
			return false;

		if (input.Abi != revisions.Abi)
			return false;

		return !string.IsNullOrEmpty(result.Revision.Graph);
	}

	/// <summary>
	/// Creates the query input describing the recorded input for one body stage.
	/// </summary>
	private static QueryInput<BodyGraphInput?> Input(BodyGraphStage stage, BodyGraphKey key)
	{
		var name = stage switch
		{
			BodyGraphStage.Bind => "body.bind.complete-input",
			BodyGraphStage.Lower => "body.lower.complete-input",
			BodyGraphStage.Analyze => "body.analyze.complete-input",
			BodyGraphStage.Verify => "body.verify.complete-input",
			_ => throw new ArgumentOutOfRangeException(nameof(stage))
		};

		return new QueryInput<BodyGraphInput?>(name, key);
	}

	/// <summary>
	/// Builds body graph keys for all source, generated, and nested lambda
	/// declarations in the binding context.
	/// </summary>
	internal static Dictionary<SyntaxNode, BodyGraphKey> BuildKeys(BindingContext context)
	{
		var map = new Dictionary<SyntaxNode, BodyGraphKey>(ReferenceEqualityComparer.Instance);

		foreach (var pair in context.GetBodyGraphSourceDeclarations())
		{
			var declaration = pair.Key;
			if (map.ContainsKey(declaration))
				continue;

			var key = new BodyGraphKey(
				context.GetBodyGraphFilePath(declaration) ?? string.Empty,
				context.GetBodyGraphCallableName(declaration),
				BodyGraphBodyKind.Source,
				0);
			map[declaration] = key;
			RegisterLambdas(declaration, map, key);
		}

		foreach (var pair in context.GetBodyGraphGeneratedDeclarations())
		{
			var declaration = pair.Key;
			if (map.ContainsKey(declaration))
				continue;

			var key = new BodyGraphKey(
				context.GetBodyGraphFilePath(declaration) ?? string.Empty,
				context.GetBodyGraphCallableName(declaration),
				BodyGraphBodyKind.Generated,
				0);
			map[declaration] = key;
			RegisterLambdas(declaration, map, key);
		}

		return map;
	}

	/// <summary>
	/// Registers nested lambda declarations below a root declaration with stable
	/// traversal ordinals.
	/// </summary>
	private static void RegisterLambdas(SyntaxNode root, Dictionary<SyntaxNode, BodyGraphKey> map, BodyGraphKey rootKey)
	{
		var ordinal = 0;
		Walk(root);

		// <summary>
		// Recursively records each nested lambda declaration in traversal order.
		// </summary>
		void Walk(SyntaxNode node)
		{
			foreach (var child in node.GetChildren())
			{
				if (child is LambdaExpressionSyntax)
				{
					map[child] = new BodyGraphKey(rootKey.FilePath, rootKey.CallableName + "$lambda", BodyGraphBodyKind.Lambda, ordinal);
					ordinal++;
				}

				Walk(child);
			}
		}
	}

	/// <summary>
	/// Indexes the prepared body inventory by the body graph keys resolved for
	/// each declaration.
	/// </summary>
	private static IReadOnlyDictionary<BodyGraphKey, PreparedBodyEntry> MapInventory(
		BindingContext context,
		IReadOnlyDictionary<SyntaxNode, BodyGraphKey> keys,
		IEnumerable<PreparedBodyEntry> inventory)
	{
		var result = new Dictionary<BodyGraphKey, PreparedBodyEntry>();

		foreach (var entry in inventory)
		{
			var key = ResolveKey(context, keys, entry.Declaration, entry.Kind);
			result[key] = entry;
		}

		return result;
	}

	/// <summary>
	/// Resolves the body graph key for a prepared body declaration, falling back
	/// to a declaration-derived key when it was not recorded in the map.
	/// </summary>
	private static BodyGraphKey ResolveKey(
		BindingContext context,
		IReadOnlyDictionary<SyntaxNode, BodyGraphKey> keys,
		SyntaxNode declaration,
		PreparedBodyKind kind)
	{
		if (keys.TryGetValue(declaration, out var key))
			return key;

		var bodyKind = kind switch
		{
			PreparedBodyKind.Generated => BodyGraphBodyKind.Generated,
			PreparedBodyKind.Lambda => BodyGraphBodyKind.Lambda,
			_ => BodyGraphBodyKind.Source
		};

		return new BodyGraphKey(
			context.GetBodyGraphFilePath(declaration) ?? string.Empty,
			context.GetBodyGraphCallableName(declaration),
			bodyKind,
			0);
	}

	/// <summary>
	/// Orders body graph keys deterministically by path, callable name, kind,
	/// ordinal, and source position.
	/// </summary>
	private static IReadOnlyList<KeyValuePair<SyntaxNode, BodyGraphKey>> OrderKeys(IReadOnlyDictionary<SyntaxNode, BodyGraphKey> keys)
	{
		return keys
			.OrderBy(pair => pair.Value.FilePath, StringComparer.Ordinal)
			.ThenBy(pair => pair.Value.CallableName, StringComparer.Ordinal)
			.ThenBy(pair => pair.Value.Kind)
			.ThenBy(pair => pair.Value.Ordinal)
			.ThenBy(pair => pair.Key.Span.Start)
			.ToList();
	}

	/// <summary>
	/// Creates the immutable input identity for one body stage from its syntax,
	/// shape, and current environment revisions.
	/// </summary>
	private static BodyGraphInput CreateInput(
		BindingContext context,
		BodyGraphKey key,
		SyntaxNode declaration,
		BodyGraphStage stage,
		BodyGraphEnvironmentRevisions revisions,
		string specialization,
		bool selected)
	{
		var syntaxText = PrintSyntax(declaration);
		var bodyDigest = Hash($"body|{key.FilePath}|{key.CallableName}|{key.Kind}|{key.Ordinal}|{syntaxText}");
		var shapeDigest = Hash(
			$"shape|{syntaxText}|{ShapeSummary(context)}|{revisions.Target}|{revisions.Policy}|{revisions.Package}|{revisions.Graph}|{revisions.Effect}|{revisions.Abi}");

		return new BodyGraphInput(
			stage,
			key.FilePath,
			key.CallableName,
			key.Kind,
			key.Ordinal,
			specialization,
			selected,
			bodyDigest,
			shapeDigest,
			revisions.Target,
			revisions.Policy,
			revisions.Package,
			revisions.Graph,
			revisions.Effect,
			revisions.Abi);
	}

	/// <summary>
	/// Builds the complete body graph result, inventory, revision stamps, and reasons
	/// for one body stage.
	/// </summary>
	private static BodyGraphResult BuildResult(
		BindingContext context,
		BodyGraphStage stage,
		BodyGraphKey key,
		SyntaxNode declaration,
		PreparedBodyEntry? entry,
		BodyGraphInput input,
		BodyGraphEnvironmentRevisions revisions,
		PreparedMirInspection? inspection,
		IReadOnlyDictionary<MirBody, PreparedMirProof>? proofLookup,
		IReadOnlySet<MirBody>? verifiedGraphs)
	{
		var diagnostics = CollectDiagnostics(context, key.FilePath, declaration);
		var hasErrors = diagnostics.Any(diagnostic => string.Equals(diagnostic.Severity, nameof(DiagnosticSeverity.Error), StringComparison.Ordinal));
		var external = context.IsBodyGraphExternal(declaration);
		var withdrawnTransfer = HasWithdrawnTransfer(context, declaration);
		var hirResult = entry?.Hir ?? context.GetHirBodyResult(declaration);
		var mirLowered = entry?.Mir as MirLoweredBody;
		PreparedMirProof? proof = null;
		var mirBody = mirLowered?.Body;
		if (mirBody is not null)
		{
			if (proofLookup is not null)
			{
				proofLookup.TryGetValue(mirBody, out proof);
			}
			else if (inspection is not null)
			{
				proof = inspection.FindCheckedProof(mirBody);
			}
		}

		var status = ClassifyStatus(stage, context, entry, hirResult, hasErrors, external, mirLowered, proof, verifiedGraphs);
		if (withdrawnTransfer && status == BodyGraphStatus.Success)
		{
			status = BodyGraphStatus.Unsupported;
		}

		var inventory = CreateInventory(context, key, declaration, entry, hirResult, proof, diagnostics, revisions, stage);
		var transitiveEffectDigest = TransitiveEffectDigest(context, declaration, key);
		var bodyEffectRevision = Hash($"{revisions.Effect}|{transitiveEffectDigest}");
		var graphDigest = Hash(
			$"{stage}|{input.BodyDigest}|{input.ShapeDigest}|{revisions.Graph}|{bodyEffectRevision}|{inventory.DefaultMetadataDigest}|{inventory.HirDigest}|{inventory.MirDigest}|{inventory.EffectDigest}|{inventory.ProofDigest}");
		var revision = new BodyGraphRevision(
			stage.ToString(),
			input.BodyDigest,
			graphDigest,
			bodyEffectRevision,
			revisions.Abi,
			revisions.Target,
			revisions.Policy,
			revisions.Package);
		var reasons = BuildReasons(stage, status, hirResult, entry, proof, hasErrors, external);

		return new BodyGraphResult(
			key,
			stage,
			status,
			revision,
			inventory,
			diagnostics.ToImmutableArray(),
			reasons.ToImmutableArray());
	}

	/// <summary>
	/// Checks whether a function body requested only binding or flow plan inputs
	/// without the corresponding completed scalar body input.
	/// </summary>
	private static bool HasWithdrawnTransfer(BindingContext context, SyntaxNode declaration)
	{
		if (declaration is not FunctionDeclarationSyntax { HasBody: true } function)
			return false;

		var bindingReads = context.GetBodyBindingReads(function);
		var bindingRequested = bindingReads.Any(read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		var bindingPlanOnly = bindingReads.Any(read => ScalarBodyBindingQueries.IsPlanInput(read.Key));
		if (!bindingRequested && bindingPlanOnly)
			return true;

		var flow = context.GetBodyFlowAnalysis(function);
		if (flow is null)
			return false;

		var flowRequested = flow.Reads.Any(read => read.Key is QueryRequest { Name: "body.flow.complete" });
		var flowPlanOnly = flow.Reads.Any(read => ClosedBodyFlowQueries.IsPlanInput(read.Key));

		if (flowRequested)
			return false;

		return flowPlanOnly;
	}

	/// <summary>
	/// Summarizes struct and union field shapes observed by the binding context.
	/// </summary>
	private static string ShapeSummary(BindingContext context)
	{
		var builder = new StringBuilder();

		foreach (var pair in context.StructTypes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
		{
			builder.Append("struct:").Append(pair.Key).Append('{');

			foreach (var field in pair.Value.Fields)
			{
				builder.Append(field.Name).Append(':').Append(field.Type.Name).Append(';');
			}

			builder.Append('}');
		}

		foreach (var pair in context.UnionTypes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
		{
			builder.Append("union:").Append(pair.Key).Append('{');

			foreach (var field in pair.Value.Fields)
			{
				builder.Append(field.Name).Append(':').Append(field.Type.Name).Append(';');
			}

			builder.Append('}');
		}

		return builder.ToString();
	}

	/// <summary>
	/// Computes the deterministic digest of declarations transitively referenced by
	/// the body and its connected callees.
	/// </summary>
	private static string TransitiveEffectDigest(BindingContext context, SyntaxNode declaration, BodyGraphKey key)
	{
		var declarations = new Dictionary<string, List<SyntaxNode>>(StringComparer.Ordinal);

		foreach (var pair in context.GetBodyGraphSourceDeclarations())
		{
			Register(pair.Key);
		}

		foreach (var pair in context.GetBodyGraphGeneratedDeclarations())
		{
			Register(pair.Key);
		}

		var visited = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
		var digests = new List<string>();
		visited.Add(declaration);
		Collect(declaration);
		digests.Sort(StringComparer.Ordinal);

		return Hash(string.Join("|", digests));

		// <summary>
		// Adds a declaration to the name index used to discover transitive references.
		// </summary>
		void Register(SyntaxNode candidate)
		{
			var name = SourceName(candidate);
			if (!declarations.TryGetValue(name, out var list))
			{
				list = [];
				declarations.Add(name, list);
			}

			list.Add(candidate);
		}

		// <summary>
		// Walks declarations referenced by the current body and records each newly
		// reached declaration digest in discovery order.
		// </summary>
		void Collect(SyntaxNode current)
		{
			var text = PrintSyntax(current);
			var ownName = SourceName(current);
			HashSet<string>? identifiers = null;

			foreach (var pair in declarations)
			{
				if (string.Equals(pair.Key, ownName, StringComparison.Ordinal))
					continue;

				if (!ContainsIdentifier(text, pair.Key, ref identifiers))
					continue;

				foreach (var callee in pair.Value)
				{
					var isNewCallee = visited.Add(callee);
					if (!isNewCallee)
						continue;

					digests.Add($"{pair.Key}:{Hash(PrintSyntax(callee))}");
					Collect(callee);
				}
			}
		}
	}

	/// <summary>
	/// Resolves the source name used to index a declaration for transitive references.
	/// </summary>
	private static string SourceName(SyntaxNode declaration)
	{
		return declaration is FunctionDeclarationSyntax function
			? function.Name
			: declaration.GetType().Name;
	}

	/// <summary>
	/// Summarizes effective call arguments and defaults found while walking a declaration.
	/// </summary>
	private static string DefaultMetadataSummary(BindingContext context, SyntaxNode declaration)
	{
		var builder = new StringBuilder();
		Walk(declaration);

		return builder.ToString();

		// <summary>
		// Appends effective call argument and default fingerprints for each nested call expression.
		// </summary>
		void Walk(SyntaxNode node)
		{
			foreach (var child in node.GetChildren())
			{
				if (child is CallExpressionSyntax call)
				{
					builder.Append("call:");

					foreach (var argument in context.GetEffectiveCallArguments(call))
					{
						builder.Append(PrintSyntax(argument)).Append(',');
					}

					builder.Append(':').Append(Fingerprint(context.GetSelectedCallDefaults(call))).Append(';');
				}

				Walk(child);
			}
		}
	}

	/// <summary>
	/// Checks whether a body text contains a candidate declaration name as a whole
	/// identifier, caching the token set built for each scanned body.
	/// </summary>
	private static bool ContainsIdentifier(string text, string name, ref HashSet<string>? identifiers)
	{
		// Identifier names can be answered from one token set built per scanned body,
		// avoiding a full substring scan for every candidate declaration.
		var plainIdentifier = name.Length > 0;

		foreach (var value in name)
		{
			if (!IsIdentifierChar(value))
			{
				plainIdentifier = false;

				break;
			}
		}

		if (!plainIdentifier)
			return ContainsIdentifier(text, name);

		if (identifiers is null)
		{
			identifiers = new HashSet<string>(StringComparer.Ordinal);
			var start = -1;

			for (var index = 0; index < text.Length; index++)
			{
				if (!IsIdentifierChar(text[index]))
				{
					if (start >= 0)
					{
						identifiers.Add(text[start..index]);
						start = -1;
					}

					continue;
				}

				if (start < 0)
				{
					start = index;
				}
			}

			if (start >= 0)
			{
				identifiers.Add(text[start..]);
			}
		}

		return identifiers.Contains(name);
	}

	/// <summary>
	/// Checks whether a body text contains a candidate name bounded by non-identifier
	/// characters.
	/// </summary>
	private static bool ContainsIdentifier(string text, string name)
	{
		var index = 0;

		while (true)
		{
			index = text.IndexOf(name, index, StringComparison.Ordinal);

			if (index < 0)
				break;

			var before = index == 0 || !IsIdentifierChar(text[index - 1]);
			var end = index + name.Length;
			var after = end >= text.Length || !IsIdentifierChar(text[end]);
			if (before && after)
				return true;

			index = end;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a character can participate in an identifier name.
	/// </summary>
	private static bool IsIdentifierChar(char value)
	{
		if (char.IsLetterOrDigit(value))
			return true;

		return value == '_';
	}

	/// <summary>
	/// Classifies the publication status for one body stage from binding errors,
	/// selection, lowered MIR, proof, and verified graph evidence.
	/// </summary>
	private static BodyGraphStatus ClassifyStatus(
		BodyGraphStage stage,
		BindingContext context,
		PreparedBodyEntry? entry,
		HirBodyResult? hirResult,
		bool hasErrors,
		bool external,
		MirLoweredBody? mirLowered,
		PreparedMirProof? proof,
		IReadOnlySet<MirBody>? verifiedGraphs)
	{
		var bindStatus = ClassifyBindStatus(hirResult, hasErrors, external);
		if (stage == BodyGraphStage.Bind)
			return bindStatus;

		if (entry is null)
			return bindStatus == BodyGraphStatus.Success ? BodyGraphStatus.Unsupported : bindStatus;

		if (!entry.Selected)
		{
			if (bindStatus == BodyGraphStatus.SemanticError || bindStatus == BodyGraphStatus.Dependent)
				return bindStatus;

			return external ? BodyGraphStatus.Unsupported : BodyGraphStatus.Dependent;
		}

		if (bindStatus != BodyGraphStatus.Success)
			return bindStatus;

		if (mirLowered is null)
			return BodyGraphStatus.Unsupported;

		var proofValid = proof is not null && proof.MatchesGraph();
		if (!proofValid)
			return BodyGraphStatus.Unsupported;

		if (stage == BodyGraphStage.Lower)
			return BodyGraphStatus.Success;

		if (stage == BodyGraphStage.Analyze)
		{
			var effectsApply = proof!.Effects is null || proof.Effects.AppliesTo(proof.Source);

			return effectsApply ? BodyGraphStatus.Success : BodyGraphStatus.Unsupported;
		}

		if (stage == BodyGraphStage.Verify)
		{
			var verified = verifiedGraphs is not null && verifiedGraphs.Contains(mirLowered.Body);

			return verified ? BodyGraphStatus.Success : BodyGraphStatus.Unsupported;
		}

		return BodyGraphStatus.Unsupported;
	}

	/// <summary>
	/// Classifies the bind-stage status from semantic errors, external body
	/// markers, and the bound HIR result.
	/// </summary>
	private static BodyGraphStatus ClassifyBindStatus(HirBodyResult? hirResult, bool hasErrors, bool external)
	{
		if (hasErrors)
			return BodyGraphStatus.SemanticError;

		if (external)
			return BodyGraphStatus.Unsupported;

		return hirResult switch
		{
			HirConcreteBody => BodyGraphStatus.Success,
			HirUnavailableBody unavailable => unavailable.Kind switch
			{
				HirUnavailableBodyKind.Dependent or HirUnavailableBodyKind.RejectedSpecialization => BodyGraphStatus.Dependent,
				HirUnavailableBodyKind.Recovery => BodyGraphStatus.SemanticError,
				_ => BodyGraphStatus.Unsupported
			},
			_ => BodyGraphStatus.Unsupported
		};
	}

	/// <summary>
	/// Collects and deterministically orders diagnostics inside a declaration's
	/// source span for one file path.
	/// </summary>
	private static List<BodyGraphDiagnostic> CollectDiagnostics(BindingContext context, string filePath, SyntaxNode declaration)
	{
		var result = new List<BodyGraphDiagnostic>();

		if (string.IsNullOrEmpty(filePath))
			return result;

		foreach (var diagnostic in context.Diagnostics.Diagnostics)
		{
			var sameFile = string.Equals(diagnostic.Context.FilePath, filePath, StringComparison.Ordinal);
			var withinDeclaration = diagnostic.Span.Start >= declaration.Span.Start && diagnostic.Span.End <= declaration.Span.End;
			if (!sameFile || !withinDeclaration)
				continue;

			result.Add(new BodyGraphDiagnostic(
				diagnostic.Context.FilePath,
				diagnostic.Span.Start,
				diagnostic.Span.End - diagnostic.Span.Start,
				diagnostic.Id,
				diagnostic.Message,
				diagnostic.Severity.ToString()));
		}

		return result
			.OrderBy(diagnostic => diagnostic.Start)
			.ThenBy(diagnostic => diagnostic.Length)
			.ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
			.ThenBy(diagnostic => diagnostic.Message, StringComparer.Ordinal)
			.ToList();
	}

	/// <summary>
	/// Builds the immutable inventory of syntax, facts, diagnostics, HIR, MIR,
	/// effects, and proofs observed for one body stage.
	/// </summary>
	private static BodyGraphInventory CreateInventory(
		BindingContext context,
		BodyGraphKey key,
		SyntaxNode declaration,
		PreparedBodyEntry? entry,
		HirBodyResult? hirResult,
		PreparedMirProof? proof,
		IReadOnlyList<BodyGraphDiagnostic> diagnostics,
		BodyGraphEnvironmentRevisions revisions,
		BodyGraphStage stage)
	{
		var syntaxText = PrintSyntax(declaration);
		var hirBody = (hirResult as HirConcreteBody)?.Body;
		var mirBody = (entry?.Mir as MirLoweredBody)?.Body;
		var hirDescriptor = hirResult is null ? "none" : Fingerprint(hirResult);
		var mirDescriptor = entry?.Mir is null ? "none" : Fingerprint(entry.Mir);
		var effectDescriptor = proof is null ? "none" : proof.Effects is null ? "no-effects" : Fingerprint(proof.Effects);
		var proofDescriptor = proof is null ? "none" : Fingerprint(proof);
		var declarationDigest = Hash("declaration|" + syntaxText);
		var sourceSyntaxDigest = Hash($"source|{key.FilePath}|{syntaxText}");
		var rewrittenSyntaxDigest = Hash($"rewritten|{revisions.Graph}|{syntaxText}|{hirDescriptor}");
		var executionSyntaxDigest = Hash($"execution|{revisions.Graph}|{mirDescriptor}");
		var defaultMetadataDigest = Hash($"defaults|{DefaultMetadataSummary(context, declaration)}");
		var localDescriptorDigest = DescribeLocals(hirBody);
		var binaryDescriptorDigest = DescribeOperations(hirBody, "binary", IsBinaryOrUnaryOperationName);
		var callDescriptorDigest = DescribeOperations(hirBody, "call", IsCallOrInvokeOperationName);
		var conversionDescriptorDigest = DescribeOperations(hirBody, "conversion", IsConversionOperationName);
		var contextualDescriptorDigest = DescribeOperations(hirBody, "contextual", IsContextualOperationName);
		var constructorDescriptorDigest = Hash($"constructors|{syntaxText}|{hirDescriptor}|{mirDescriptor}");
		var tryDescriptorDigest = Hash($"try|{syntaxText}|{mirDescriptor}");
		var ownershipDescriptorDigest = Hash($"ownership|{mirDescriptor}");
		var safetyDescriptorDigest = Hash($"safety|{syntaxText}|{hirDescriptor}|{mirDescriptor}");
		var generatedDescriptorDigest = Hash(
			$"generated|{context.GetBodyGraphGeneratedSummary()}|{entry?.Kind}|{key.Kind}|{entry?.Specialization}|{key.CallableName}");
		var generatedCount = key.Kind == BodyGraphBodyKind.Generated || entry?.Kind == PreparedBodyKind.Generated ? 1 : 0;
		var errorCount = diagnostics.Count(diagnostic => string.Equals(diagnostic.Severity, nameof(DiagnosticSeverity.Error), StringComparison.Ordinal));
		var warningCount = diagnostics.Count - errorCount;
		var localCount = hirBody?.Locals.Length ?? 0;
		var operationCount = hirBody?.Operations.Length ?? 0;
		var constructorCount = declaration is ConstructorDeclarationSyntax ? 1 : 0;
		var tryCount = CountSyntaxNodes(declaration, IsTrySyntaxName);
		var ownershipCount = mirBody is null ? 0 : 1;

		return new BodyGraphInventory(
			declarationDigest,
			sourceSyntaxDigest,
			rewrittenSyntaxDigest,
			executionSyntaxDigest,
			defaultMetadataDigest,
			localDescriptorDigest,
			binaryDescriptorDigest,
			callDescriptorDigest,
			conversionDescriptorDigest,
			contextualDescriptorDigest,
			constructorDescriptorDigest,
			tryDescriptorDigest,
			ownershipDescriptorDigest,
			safetyDescriptorDigest,
			generatedDescriptorDigest,
			hirResult is null ? "none" : Hash("hir|" + hirDescriptor),
			entry?.Mir is null ? "none" : Hash("mir|" + mirDescriptor),
			proof is null ? "none" : Hash("effect|" + effectDescriptor),
			proof is null ? "none" : Hash("proof|" + proofDescriptor),
			diagnostics.Count,
			errorCount,
			warningCount,
			localCount,
			operationCount,
			constructorCount,
			tryCount,
			ownershipCount,
			generatedCount);
	}

	/// <summary>
	/// Describes the serially fingerprinted local declarations of a HIR body.
	/// </summary>
	private static string DescribeLocals(HirBody? body)
	{
		if (body is null)
			return Hash("locals|none");

		return Hash("locals|" + Fingerprint(body.Locals));
	}

	/// <summary>
	/// Describes operations matching a category predicate, falling back to the full
	/// body operation list when no operation matches.
	/// </summary>
	private static string DescribeOperations(HirBody? body, string label, Func<string, bool> predicate)
	{
		if (body is null)
			return Hash(label + "|none");

		var operations = body.Operations
			.Where(operation => predicate(operation.GetType().Name))
			.Cast<object>()
			.ToArray();
		var matched = Fingerprint(operations);

		if (operations.Length == 0)
		{
			matched = Fingerprint(body.Operations);
		}

		return Hash(label + "|" + matched);
	}

	/// <summary>
	/// Counts syntax nodes below a declaration whose runtime type name matches the predicate.
	/// </summary>
	private static int CountSyntaxNodes(SyntaxNode declaration, Func<string, bool> predicate)
	{
		var count = 0;
		Walk(declaration);

		// <summary>
		// Recursively counts matching nodes in the declaration subtree.
		// </summary>
		void Walk(SyntaxNode node)
		{
			foreach (var child in node.GetChildren())
			{
				if (predicate(child.GetType().Name))
				{
					count++;
				}

				Walk(child);
			}
		}

		return count;
	}

	/// <summary>
	/// Checks whether an operation type name represents a binary or unary operation.
	/// </summary>
	private static bool IsBinaryOrUnaryOperationName(string name)
	{
		if (name.Contains("Binary", StringComparison.Ordinal))
			return true;

		return name.Contains("Unary", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether an operation type name represents a call or delegate invocation.
	/// </summary>
	private static bool IsCallOrInvokeOperationName(string name)
	{
		if (name.Contains("Call", StringComparison.Ordinal))
			return true;

		return name.Contains("Invoke", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether an operation type name represents a value conversion.
	/// </summary>
	private static bool IsConversionOperationName(string name)
	{
		if (name.Contains("Convert", StringComparison.Ordinal))
			return true;

		if (name.Contains("Cast", StringComparison.Ordinal))
			return true;

		return name.Contains("Coerce", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether an operation type name represents a contextual default or lambda operation.
	/// </summary>
	private static bool IsContextualOperationName(string name)
	{
		if (name.Contains("Default", StringComparison.Ordinal))
			return true;

		if (name.Contains("Context", StringComparison.Ordinal))
			return true;

		return name.Contains("Lambda", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a syntax type name represents try, catch, or defer syntax.
	/// </summary>
	private static bool IsTrySyntaxName(string name)
	{
		if (name.Contains("Try", StringComparison.Ordinal))
			return true;

		if (name.Contains("Catch", StringComparison.Ordinal))
			return true;

		return name.Contains("Defer", StringComparison.Ordinal);
	}

	/// <summary>
	/// Builds the ordered explanatory reasons for a complete or non-success body
	/// stage result.
	/// </summary>
	private static List<string> BuildReasons(
		BodyGraphStage stage,
		BodyGraphStatus status,
		HirBodyResult? hirResult,
		PreparedBodyEntry? entry,
		PreparedMirProof? proof,
		bool hasErrors,
		bool external)
	{
		var reasons = new List<string>();

		if (status == BodyGraphStatus.Success)
		{
			reasons.Add(stage.ToString().ToLowerInvariant() + "-complete");

			return reasons;
		}

		if (hasErrors)
		{
			reasons.Add("body-errors");
		}

		if (external)
		{
			reasons.Add("external-body");
		}

		if (hirResult is HirUnavailableBody unavailable)
		{
			reasons.Add("hir-" + unavailable.Kind.ToString().ToLowerInvariant());
		}

		if (hirResult is null)
		{
			reasons.Add("missing-hir-result");
		}

		if (entry is not null && !entry.Selected)
		{
			reasons.Add("body-not-selected");
		}

		if (entry?.Mir is null)
		{
			reasons.Add("missing-mir-result");
		}
		else if (entry.Mir is not MirLoweredBody)
		{
			reasons.Add("mir-unavailable");
		}

		if (proof is null && entry?.Mir is MirLoweredBody)
		{
			reasons.Add("missing-mir-proof");
		}
		else if (proof is not null && !proof.MatchesGraph())
		{
			reasons.Add("stale-mir-proof");
		}

		if (reasons.Count == 0)
		{
			reasons.Add(stage.ToString().ToLowerInvariant() + "-unavailable");
		}

		return reasons;
	}

	/// <summary>
	/// Creates a non-success body graph result carrying the supplied unsupported reason.
	/// </summary>
	private static BodyGraphResult CreateUnsupportedResult(
		BodyGraphStage stage,
		BodyGraphKey key,
		BodyGraphEnvironmentRevisions revisions,
		string reason)
	{
		var revision = new BodyGraphRevision(
			stage.ToString(),
			Hash("unsupported|" + key.FilePath + "|" + key.CallableName + "|" + key.Kind + "|" + key.Ordinal),
			revisions.Graph,
			revisions.Effect,
			revisions.Abi,
			revisions.Target,
			revisions.Policy,
			revisions.Package);

		return new BodyGraphResult(
			key,
			stage,
			BodyGraphStatus.Unsupported,
			revision,
			BodyGraphInventory.Empty,
			ImmutableArray<BodyGraphDiagnostic>.Empty,
			ImmutableArray.Create(reason));
	}

	/// <summary>
	/// Maps a body graph status to the prepared query result status.
	/// </summary>
	private static QueryResultStatus ToQueryStatus(BodyGraphStatus status)
	{
		return status switch
		{
			BodyGraphStatus.Success => QueryResultStatus.Success,
			BodyGraphStatus.SemanticError => QueryResultStatus.SemanticError,
			BodyGraphStatus.Dependent => QueryResultStatus.Dependent,
			_ => QueryResultStatus.Unsupported
		};
	}

	/// <summary>
	/// Composes the query read set for one body stage from environment reads, the
	/// recorded stage input, and optional body seeds.
	/// </summary>
	private static IReadOnlyList<QueryDependency> ComposePreparedReads(
		QuerySnapshot snapshot,
		BodyGraphStage stage,
		BodyGraphKey key,
		IEnumerable<QueryDependency>? seeds)
	{
		var reads = new Dictionary<object, QueryDependency>();

		foreach (var dependency in BodyEnvironmentInputs.CapturePreparedReads(snapshot))
		{
			if (!reads.ContainsKey(dependency.Key))
			{
				reads[dependency.Key] = dependency;
			}
		}

		var input = Input(stage, key);
		if (snapshot.Inputs.TryRead(input, out var inputEntry))
		{
			reads[input] = new QueryDependency(input, inputEntry.Stamp);
		}

		if (seeds is not null)
		{
			foreach (var dependency in seeds)
			{
				if (!snapshot.IsCurrentObservation(dependency))
					continue;

				if (reads.TryGetValue(dependency.Key, out var existing))
				{
					if (!ReferenceEquals(existing.Stamp, dependency.Stamp))
						continue;

					continue;
				}

				reads[dependency.Key] = dependency;
			}
		}

		return reads.Values.ToArray();
	}

	/// <summary>
	/// Prints syntax text for a declaration, falling back to its runtime type name
	/// when source printing fails.
	/// </summary>
	private static string PrintSyntax(SyntaxNode declaration)
	{
		try
		{
			return global::Cvolo.Core.AST.CvoloSourcePrinter.Print(declaration);
		}
		catch (Exception)
		{
			return declaration.GetType().Name;
		}
	}

	/// <summary>
	/// Computes the content digest for a text input.
	/// </summary>
	private static string Hash(string value)
	{
		return CompilationInputDomain.ContentDigest(value);
	}

	/// <summary>
	/// Serializes an object graph into a deterministic fingerprint while guarding
	/// against reference cycles.
	/// </summary>
	private static string Fingerprint(object? value)
	{
		var active = new HashSet<object>(ReferenceEqualityComparer.Instance);

		return Describe(value, 0, active);
	}

	/// <summary>
	/// Produces a deterministic textual description of a value graph for fingerprinting.
	/// </summary>
	private static string Describe(object? value, int depth, HashSet<object> active)
	{
		if (value is null)
			return "null";

		if (value is string text)
			return "s:" + text;

		if (value is Type runtimeType)
			return "type:" + runtimeType.FullName;

		if (value is Enum enumValue)
			return enumValue.GetType().Name + "." + enumValue;

		if (value.GetType().IsPrimitive || value is decimal or Guid or DateTime or DateTimeOffset)
			return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

		if (value is SyntaxNode syntax)
			return "syntax:" + PrintSyntax(syntax);

		var valueType = value.GetType();
		var valueNamespace = valueType.Namespace;
		var isSymbolReference = IsSymbolReference(value, valueNamespace);
		if (isSymbolReference)
		{
			var nameProperty = valueType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);

			return "symbol:" + valueType.Name + ":" + (nameProperty?.GetValue(value) as string ?? string.Empty);
		}

		if (depth > 12)
			return "depth:" + valueType.Name;

		if (value is IEnumerable enumerable)
		{
			var track = !valueType.IsValueType;
			if (track)
			{
				var isNewValue = active.Add(value);
				if (!isNewValue)
					return "cycle";
			}

			var builder = new StringBuilder("seq[");
			var first = true;

			foreach (var elementValue in enumerable)
			{
				if (!first)
				{
					builder.Append(',');
				}

				first = false;
				builder.Append(Describe(elementValue, depth + 1, active));
			}

			builder.Append(']');

			if (track)
			{
				active.Remove(value);
			}

			return builder.ToString();
		}

		var isReference = !valueType.IsValueType;
		if (isReference)
		{
			var isNewValue = active.Add(value);
			if (!isNewValue)
				return "cycle";
		}

		var properties = valueType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
			.OrderBy(property => property.Name, StringComparer.Ordinal)
			.ToArray();
		var fields = properties.Length == 0
			? valueType.GetFields(BindingFlags.Public | BindingFlags.Instance)
				.OrderBy(field => field.Name, StringComparer.Ordinal)
				.ToArray()
			: [];
		var builderObject = new StringBuilder(valueType.Name).Append('{');

		foreach (var property in properties)
		{
			builderObject.Append(property.Name).Append('=');
			AppendMember(builderObject, () => property.GetValue(value), depth, active);
			builderObject.Append(';');
		}

		foreach (var field in fields)
		{
			builderObject.Append(field.Name).Append('=');
			AppendMember(builderObject, () => field.GetValue(value), depth, active);
			builderObject.Append(';');
		}

		builderObject.Append('}');

		if (isReference)
		{
			active.Remove(value);
		}

		return builderObject.ToString();
	}

	/// <summary>
	/// Checks whether a value is a symbol reference from the analysis symbol namespace,
	/// excluding bound default arguments that are fingerprinted structurally.
	/// </summary>
	private static bool IsSymbolReference(object value, string? valueNamespace)
	{
		if (value is Cvolo.Analysis.Symbols.BoundDefaultArgument)
			return false;

		if (valueNamespace is null)
			return false;

		return valueNamespace.StartsWith("Cvolo.Analysis.Symbols", StringComparison.Ordinal);
	}

	/// <summary>
	/// Appends one described member value, recording the failure marker when reading fails.
	/// </summary>
	private static void AppendMember(StringBuilder builder, Func<object?> read, int depth, HashSet<object> active)
	{
		try
		{
			builder.Append(Describe(read(), depth + 1, active));
		}
		catch (Exception)
		{
			builder.Append('!');
		}
	}
}
