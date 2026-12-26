using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Layout;
using Cvolo.Observability.Abstractions;
using Cvolo.Packaging;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Acceptance evidence for semantic query behavior through real tooling
/// sessions: call-graph edits, dynamic target replacement, alias and extension
/// environments, default metadata, declaration shapes, target layouts, cycle
/// diagnostics, and demand-order stability.
/// </summary>
public sealed class SemanticAcceptanceTests
{
	/// <summary>
	/// Captured external units fail closed when specialization evidence has a stale schema
	/// or a malformed external key, rather than silently admitting the package snapshot.
	/// </summary>
	[Fact]
	public void CapturedSpecializationEvidenceFailsClosed()
	{
		var validKey = MakeEvidenceKey();
		Assert.True(Cvolo.Analysis.Symbols.Base.TypeIdentity.TryValidateExternalKey(validKey, out var error), error);

		var invalid = CreateCaptureWithEvidence(new Dictionary<string, string> { ["Demo.Use<int>"] = "type-key-v1:99:0:" }, 1);
		var failed = Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(invalid));
		Assert.Contains("invalid specialization evidence", failed.Reason, StringComparison.Ordinal);

		var stale = CreateCaptureWithEvidence(new Dictionary<string, string> { ["Demo.Use<int>"] = validKey }, 2);
		var staleResult = Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(stale));
		Assert.Contains("specialization evidence schema version", staleResult.Reason, StringComparison.Ordinal);

		var accepted = CreateCaptureWithEvidence(new Dictionary<string, string> { ["Demo.Use<int>"] = validKey }, 1);
		Assert.IsType<BuildResult.Ready>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(accepted));
	}

	private static string MakeEvidenceKey()
	{
		var universe = new Cvolo.Analysis.Symbols.Base.TypeUniverse();
		var definition = universe.AllocateDeclaration(stableToken: "namespace:Demo:declaration:function:Identity");
		var instance = Cvolo.Analysis.Symbols.Base.TypeIdentity.Constructed(definition, [Cvolo.Analysis.Symbols.Base.TypeSymbol.Int]);
		var evidence = Cvolo.Analysis.Symbols.Base.TypeIdentity.WithEvidence(instance,
			[Cvolo.Analysis.Symbols.Base.TypeIdentity.ForStableToken("requirement:Demo.IValue")]);
		Assert.True(evidence.TryGetExternalKey(out var key));
		return key;
	}

	private static FrozenUniverseCapture CreateCaptureWithEvidence(IReadOnlyDictionary<string, string> keys, int schemaVersion)
	{
		const string source = "namespace Demo;\npublic int Identity<T>(T value) { return 0; }\n";
		var external = new CapturedExternalUnit(
			"<package:Demo@1.0.0:0>",
			source,
			CapturedExternalUnitKind.ExternalPackageApi,
			"Demo",
			"1.0.0",
			SpecializationEvidenceKeys: keys,
			SpecializationEvidenceSchemaVersion: schemaVersion,
			GenericMetadata: new Dictionary<string, CapturedGenericMetadata>
			{
				["function|Demo|Identity|T|T"] = new CapturedGenericMetadata(
					"function|Demo|Identity|T|T",
					"function",
					"Demo",
					"Identity",
					["T"],
					new Dictionary<string, IReadOnlyList<string>>(),
					new Dictionary<string, string>()),
			});
		return new FrozenUniverseCapture(
			FrozenUniverseCapture.CurrentSchemaVersion,
			"C:\\test\\Fixture.cvlproj",
			"host",
			[],
			[],
			[external],
			[],
			[],
			"test-digest");
	}

	/// <summary>
	/// Editing a shared leaf in a real call diamond invalidates every transitive
	/// caller, preserves an unrelated body revision, and reports reuse and
	/// computation events for the complete body graph.
	/// </summary>
	[Fact]
	public void DiamondCallGraphUpdatesUneditedRootAndPreservesUnrelatedReuse()
	{
		const string source = """
			int Leaf(int value) { return value + 1; }
			int Left(int value) { return Leaf(value) + 1; }
			int Right(int value) { return Leaf(value) + 2; }
			int Root(int value) { return Left(value) + Right(value); }
			int Unrelated() { return 7; }
			int main() { return Root(1); }
			""";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");

		var leaf = ReadBoundBody(original, "Leaf");
		var left = ReadBoundBody(original, "Left");
		var right = ReadBoundBody(original, "Right");
		var root = ReadBoundBody(original, "Root");
		var unrelated = ReadBoundBody(original, "Unrelated");
		foreach (var result in new[] { leaf, left, right, root, unrelated })
		{
			Assert.Equal(BodyGraphStatus.Success, result.Status);
			Assert.False(string.IsNullOrEmpty(result.Inventory.HirDigest));
		}

		var context = original.GetAnalysis().BinderContext!;
		var mainDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var mainHir = Assert.IsType<HirBody>(context.GetHirBody(mainDeclaration));
		Assert.True(HirVerifier.IsValid(mainHir));
		Assert.Contains(context.GetBodyBindingReads(mainDeclaration), read => read.Key is QueryRequest { Name: "call.resolve.visible" });
		Assert.Empty(original.GetDocument(documentId).GetDiagnostics());
		var initialComputed = observer.Count(BodyGraphBoundary.Bind.Name, "computed");
		var initialReuse = observer.Count(BodyGraphBoundary.Bind.Name, "reuse");

		const string editedSource = "int Leaf(int value) { return value + 2; }\nint Left(int value) { return Leaf(value) + 1; }\nint Right(int value) { return Leaf(value) + 2; }\nint Root(int value) { return Left(value) + Right(value); }\nint Unrelated() { return 7; }\nint main() { return Root(1); }\n";
		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var leafAfter = ReadBoundBody(edited, "Leaf");
		var leftAfter = ReadBoundBody(edited, "Left");
		var rightAfter = ReadBoundBody(edited, "Right");
		var rootAfter = ReadBoundBody(edited, "Root");
		var unrelatedAfter = ReadBoundBody(edited, "Unrelated");

		Assert.NotEqual(leaf.Revision.Graph, leafAfter.Revision.Graph);
		Assert.NotEqual(left.Revision.Effect, leftAfter.Revision.Effect);
		Assert.NotEqual(right.Revision.Effect, rightAfter.Revision.Effect);
		Assert.NotEqual(root.Revision.Effect, rootAfter.Revision.Effect);
		Assert.Equal(unrelated.Revision, unrelatedAfter.Revision);
		Assert.Equal(unrelated.Inventory, unrelatedAfter.Inventory);
		var editedMainHir = edited.GetHirDump(documentId);
		Assert.NotEmpty(editedMainHir);
		Assert.All(editedMainHir, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Text)));
		Assert.Empty(edited.GetDocument(documentId).GetDiagnostics());

		var statistics = edited.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name);
		Assert.True(statistics.Computations > 0);
		Assert.True(statistics.Reuses > 0);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > initialComputed);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > initialReuse);
		Assert.Equal(leaf.Revision.Graph, ReadBoundBody(original, "Leaf").Revision.Graph);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Editing one document creates a distinct HIR snapshot revision while
	/// the old snapshot keeps its validated origin chain and dump. Remapping
	/// the old written origin produces a new chain without mutating the old one.
	/// </summary>
	[Fact]
	public void SnapshotEditKeepsHirOriginRevisionsIsolatedAndRemappable()
	{
		const string source = "int Add(int value, int step = 2) { return value + step; }\nint main() { return Add(1) - 3; }\n";
		const string editedSource = "int Add(int value, int step = 4) { return value + step; }\nint main() { return Add(1) - 5; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var originalContext = original.GetAnalysis().BinderContext!;
		var originalMain = Assert.Single(originalContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var originalBody = Assert.IsType<HirBody>(originalContext.GetHirBody(originalMain));
		Assert.True(HirVerifier.IsValid(originalBody));
		var originalWritten = Assert.IsType<HirWrittenOrigin>(originalBody.SourceExtent);
		Assert.NotEmpty(original.GetHirDump(documentId));

		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var editedContext = edited.GetAnalysis().BinderContext!;
		var editedMain = Assert.Single(editedContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var editedBody = Assert.IsType<HirBody>(editedContext.GetHirBody(editedMain));
		Assert.True(HirVerifier.IsValid(editedBody));
		var editedWritten = Assert.IsType<HirWrittenOrigin>(editedBody.SourceExtent);
		Assert.False(originalContext.SnapshotRevision.IsSame(editedContext.SnapshotRevision));
		Assert.False(originalWritten.Revision.IsSame(editedWritten.Revision));
		Assert.False(HirVerifier.IsValid(editedBody with
		{
			Root = editedBody.Root with { Origin = originalBody.Root.Origin }
		}));

		var remapped = Assert.IsType<HirWrittenOrigin>(originalWritten.Remap(
			originalContext.SnapshotRevision, editedContext.SnapshotRevision));
		Assert.Equal(originalWritten.DocumentId, remapped.DocumentId);
		Assert.Equal(originalWritten.Span, remapped.Span);
		Assert.True(remapped.Revision.IsSame(editedContext.SnapshotRevision));
		Assert.True(originalWritten.Revision.IsSame(originalContext.SnapshotRevision));
		Assert.Null(originalWritten.Remap(editedContext.SnapshotRevision, originalContext.SnapshotRevision));
		Assert.NotEmpty(original.GetHirDump(documentId));
		Assert.NotEmpty(edited.GetHirDump(documentId));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Replacing a selected call target in a real workspace removes the old
	/// callee from invalidation: a later edit to the old callee leaves the new
	/// caller body revision and inventory reused.
	/// </summary>
	[Fact]
	public void DynamicCallReplacementStopsOldTargetInvalidation()
	{
		const string source = """
			int Old(int value) { return value + 1; }
			int New(int value) { return value + 10; }
			int Caller() { return Old(2); }
			int main() { return Caller(); }
			""";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");

		var originalCaller = ReadBoundBody(original, "Caller");
		var originalContext = original.GetAnalysis().BinderContext!;
		Assert.Contains(originalContext.Facts.Calls, pair => pair.Key.FunctionName == "Old");
		Assert.DoesNotContain(originalContext.Facts.Calls, pair => pair.Key.FunctionName == "New");

		const string replacedSource = """
			int Old(int value) { return value + 1; }
			int New(int value) { return value + 10; }
			int Caller() { return New(2); }
			int main() { return Caller(); }
			""";
		var replaced = original.WithDocument(documentId, SourceText.From(replacedSource), QueryCacheMode.Warm);
		var replacedCaller = ReadBoundBody(replaced, "Caller");
		var replacedContext = replaced.GetAnalysis().BinderContext!;
		Assert.Contains(replacedContext.Facts.Calls, pair => pair.Key.FunctionName == "New");
		Assert.DoesNotContain(replacedContext.Facts.Calls, pair => pair.Key.FunctionName == "Old");
		Assert.Equal(BodyGraphStatus.Success, replacedCaller.Status);
		Assert.NotEqual(originalCaller.Revision.Graph, replacedCaller.Revision.Graph);
		Assert.Empty(replaced.GetDocument(documentId).GetDiagnostics());
		var computedBeforeOldEdit = observer.Count(BodyGraphBoundary.Bind.Name, "computed");
		var reuseBeforeOldEdit = observer.Count(BodyGraphBoundary.Bind.Name, "reuse");
		var replacedReuses = replaced.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Reuses;

		const string oldEditedSource = """
			int Old(int value) { return value + 5; }
			int New(int value) { return value + 10; }
			int Caller() { return New(2); }
			int main() { return Caller(); }
			""";
		var afterOldEdit = replaced.WithDocument(documentId, SourceText.From(oldEditedSource), QueryCacheMode.Warm);
		var callerAfter = ReadBoundBody(afterOldEdit, "Caller");
		var oldAfter = ReadBoundBody(afterOldEdit, "Old");
		var mainAfter = ReadBoundBody(afterOldEdit, "main");
		Assert.Equal(replacedCaller.Revision, callerAfter.Revision);
		Assert.Equal(replacedCaller.Inventory, callerAfter.Inventory);
		Assert.NotEqual(ReadBoundBody(replaced, "Old").Revision.Graph, oldAfter.Revision.Graph);
		Assert.Equal(ReadBoundBody(replaced, "main").Revision, mainAfter.Revision);
		Assert.True(afterOldEdit.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Reuses > replacedReuses);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > reuseBeforeOldEdit);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > computedBeforeOldEdit);
		Assert.Equal(originalCaller.Revision, ReadBoundBody(original, "Caller").Revision);
		Assert.Empty(afterOldEdit.GetDocument(documentId).GetDiagnostics());
		var callerHir = Assert.IsType<HirBody>(afterOldEdit.GetAnalysis().BinderContext!.GetHirBody(Assert.Single(afterOldEdit.GetAnalysis().BinderContext!.DeclaredFunctionSymbols.Keys, function => function.Name == "Caller")));
		Assert.True(HirVerifier.IsValid(callerHir));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Retargeting a namespace alias invalidates the consumer call identity and
	/// publishes changed HIR and body graph revisions while exposing alias work.
	/// </summary>
	[Fact]
	public void AliasTargetEditInvalidatesCallerResolutionAndHir()
	{
		const string main = "using Alias = First;\nnamespace App;\nint main() { return Alias.Pick(); }\n";
		using var fixture = TempProject.Create(
			("Main.cvl", main),
			("First.cvl", "namespace First;\npublic int Pick() { return 1; }\n"),
			("Second.cvl", "namespace Second;\npublic int Pick() { return 2; }\n"));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		Assert.Empty(original.GetDocument(documentId).GetDiagnostics());

		var originalBody = ReadBoundBody(original, "main");
		var originalContext = original.GetAnalysis().BinderContext!;
		var originalMain = Assert.Single(originalContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var originalHirBody = Assert.IsType<HirBody>(originalContext.GetHirBody(originalMain));
		Assert.True(HirVerifier.IsValid(originalHirBody));
		var originalHir = Assert.Single(originalHirBody.Operations.OfType<HirCall>());
		var originalComputed = observer.Count("lookup.namespace.alias", "computed");

		const string editedSource = "using Alias = Second;\nnamespace App;\nint main() { return Alias.Pick(); }\n";
		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		Assert.Empty(edited.GetDocument(documentId).GetDiagnostics());
		var editedBody = ReadBoundBody(edited, "main");
		var editedContext = edited.GetAnalysis().BinderContext!;
		var editedMain = Assert.Single(editedContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var editedHirBody = Assert.IsType<HirBody>(editedContext.GetHirBody(editedMain));
		Assert.True(HirVerifier.IsValid(editedHirBody));
		var editedHir = Assert.Single(editedHirBody.Operations.OfType<HirCall>());

		Assert.NotEqual(originalHir.Signature.Callable, editedHir.Signature.Callable);
		Assert.NotEqual(originalBody.Revision.Graph, editedBody.Revision.Graph);
		Assert.Contains(editedContext.GetBodyBindingReads(editedMain), read => read.Key is QueryRequest { Name: "lookup.namespace.alias" });
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("lookup.namespace.alias").Computations > 0);
		Assert.True(observer.Count("lookup.namespace.alias", "computed") > originalComputed);
		var unchanged = edited.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var reusedBody = ReadBoundBody(unchanged, "main");
		Assert.Equal(editedBody.Revision, reusedBody.Revision);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("lookup.namespace.alias").Reuses > 0);
		Assert.True(observer.Count("lookup.namespace.alias", "reuse") > 0);
		Assert.Equal(originalBody.Revision, ReadBoundBody(original, "main").Revision);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Removing an extension method invalidates the real consumer body graph and
	/// reports a diagnostic; restoring it clears the diagnostic and reuses the
	/// unchanged revision while emitting query work events.
	/// </summary>
	[Fact]
	public void ExtensionRemovalAndRestorationInvalidatesCallerBinding()
	{
		const string source = """
			public struct Value { public int X; }
			public extension Value { public int Read() { return X; } }
			int main() { val Value value = Value { X: 2 }; return value.Read(); }
			""";
		const string withoutExtension = """
			public struct Value { public int X; }
			int main() { val Value value = Value { X: 2 }; return value.Read(); }
			""";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		Assert.Empty(original.GetDocument(documentId).GetDiagnostics());
		var originalBody = ReadBoundBody(original, "main");
		var originalContext = original.GetAnalysis().BinderContext!;
		var originalMain = Assert.Single(originalContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		Assert.Contains(originalContext.GetBodyBindingReads(originalMain), read => read.Key is QueryRequest { Name: "lookup.member.visible" });
		Assert.True(HirVerifier.IsValid(Assert.IsType<HirBody>(originalContext.GetHirBody(originalMain))));

		var removed = original.WithDocument(documentId, SourceText.From(withoutExtension), QueryCacheMode.Warm);
		var removedDiagnostics = removed.GetDocument(documentId).GetDiagnostics();
		Assert.NotEmpty(removedDiagnostics);
		Assert.NotEqual(originalBody.Revision.Graph, ReadBoundBody(removed, "main").Revision.Graph);
		Assert.True(removed.SemanticQueries.GetFamilyStatistics("lookup.member.visible").Computations > 0);
		Assert.True(removed.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
		var computedBeforeRestore = observer.Count(BodyGraphBoundary.Bind.Name, "computed");

		var restored = removed.WithDocument(documentId, SourceText.From(source), QueryCacheMode.Warm);
		Assert.Empty(restored.GetDocument(documentId).GetDiagnostics());
		var restoredBody = ReadBoundBody(restored, "main");
		Assert.NotEqual(BodyGraphStatus.SemanticError, restoredBody.Status);
		Assert.Equal(originalBody.Status, restoredBody.Status);
		Assert.Equal(originalBody.Revision.Graph, restoredBody.Revision.Graph);
		var restoredContext = restored.GetAnalysis().BinderContext!;
		var restoredMain = Assert.Single(restoredContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		Assert.Contains(restoredContext.GetBodyBindingReads(restoredMain), read => read.Key is QueryRequest { Name: "lookup.member.visible" });
		Assert.True(HirVerifier.IsValid(Assert.IsType<HirBody>(restoredContext.GetHirBody(restoredMain))));
		Assert.True(restored.SemanticQueries.GetFamilyStatistics("lookup.member.visible").Computations > 0);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > computedBeforeRestore);

		var reuseBeforeUnchanged = observer.Count(BodyGraphBoundary.Bind.Name, "reuse");
		var unchanged = restored.WithDocument(documentId, SourceText.From(source), QueryCacheMode.Warm);
		Assert.Empty(unchanged.GetDocument(documentId).GetDiagnostics());
		var unchangedBody = ReadBoundBody(unchanged, "main");
		Assert.Equal(restoredBody.Status, unchangedBody.Status);
		Assert.Equal(restoredBody.Revision.Graph, unchangedBody.Revision.Graph);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Reuses > 0);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > reuseBeforeUnchanged);
		Assert.Empty(original.GetDocument(documentId).GetDiagnostics());
		GC.KeepAlive(original);
		GC.KeepAlive(restored);
	}

	/// <summary>
	/// A callee default metadata edit changes the unedited caller's effective
	/// argument and HIR default operation while unchanged revisions reuse and
	/// report both reuse and computation events.
	/// </summary>
	[Fact]
	public void DefaultMetadataChangeUpdatesCallerHirAndReuseEvents()
	{
		const string main = "int main() { return Read(); }";
		const string library = "int Read(int value = 5) { return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var libraryId = project.GetDocumentId("Lib.cvl");

		(HirBody Body, HirCall Call, HirDefault Default) ReadCaller(ProjectSnapshot snapshot, string expected)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var entry = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "Read");
			Assert.Equal(expected, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(entry.Key))).Value.ToString());
			var body = Assert.IsType<HirBody>(context.GetHirBody(function));
			Assert.True(HirVerifier.IsValid(body));
			var call = Assert.IsType<HirCall>(context.GetHirCall(entry.Key));
			var omitted = Assert.IsType<HirDefault>(body.GetOperation(Assert.Single(call.Arguments)));
			Assert.Equal(expected, omitted.Value.Value);
			return (body, call, omitted);
		}

		var initial = ReadCaller(original, "5");
		var initialBinding = ReadBoundBody(original, "main");
		Assert.Equal(5UL, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(original.GetAnalysis().BinderContext!.GetEffectiveCallArguments(Assert.Single(original.GetAnalysis().BinderContext!.Facts.Calls, pair => pair.Key.FunctionName == "Read").Key))).Value);
		var computedBefore = observer.Count("call.defaults", "computed");
		var reuseBefore = observer.Count("call.defaults", "reuse");

		var unchanged = original.WithDocument(libraryId, SourceText.From(library), QueryCacheMode.Warm);
		var unchangedCall = ReadCaller(unchanged, "5");
		Assert.Equal(initial.Default.Value, unchangedCall.Default.Value);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("call.defaults").Reuses > 0);
		Assert.True(observer.Count("call.defaults", "reuse") > reuseBefore);

		var edited = original.WithDocument(libraryId, SourceText.From(library.Replace("= 5", "= 7", StringComparison.Ordinal)), QueryCacheMode.Warm);
		var editedCall = ReadCaller(edited, "7");
		var editedBinding = ReadBoundBody(edited, "main");
		Assert.NotSame(initial.Call, editedCall.Call);
		Assert.NotEqual(initial.Default.Value, editedCall.Default.Value);
		Assert.NotEqual(initialBinding.Revision.Graph, editedBinding.Revision.Graph);
		Assert.NotEqual(initialBinding.Inventory.DefaultMetadataDigest, editedBinding.Inventory.DefaultMetadataDigest);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("call.defaults").Computations > 0);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
		Assert.True(observer.Count("call.defaults", "computed") > computedBefore);
		Assert.Equal("5", ReadCaller(original, "5").Default.Value.Value);
		Assert.Empty(original.GetDocument(libraryId).GetDiagnostics());
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Changing canonical floating bits or enum identity in imported default
	/// metadata invalidates the caller body graph and default metadata digest.
	/// </summary>
	[Fact]
	public void CanonicalDefaultMetadataChangesInvalidateCallerDigestAndBodyGraph()
	{
		const string consumer = "using Defaults;\nint main() { return TakeFloat() + TakeMode(); }\n";
		var legacy = ExternalPackageToolingFixture.Create(consumer, DefaultMetadata("-0", "80000000", enumIdentity: null), "Defaults", "1.0.0");
		var enumIdentity = EnumIdentityOf(legacy.Snapshot);
		var originalMetadata = DefaultMetadata("-0", "80000000", enumIdentity);
		var (original, document) = ExternalPackageToolingFixture.Create(consumer, originalMetadata, "Defaults", "1.0.0");
		var initialBody = ReadBoundBody(original, "main");

		var changedFloatMetadata = DefaultMetadata("0", "00000000", enumIdentity);
		var changedFloat = RebuildWithMetadata(original, document, changedFloatMetadata, "1.0.0");
		var changedFloatBody = ReadBoundBody(changedFloat, "main");
		Assert.NotEqual(initialBody.Revision.Graph, changedFloatBody.Revision.Graph);
		Assert.NotEqual(initialBody.Inventory.DefaultMetadataDigest, changedFloatBody.Inventory.DefaultMetadataDigest);

		var legacyNext = ExternalPackageToolingFixture.Create(consumer, DefaultMetadata("-0", "80000000", enumIdentity: null), "Defaults", "2.0.0");
		var nextIdentity = EnumIdentityOf(legacyNext.Snapshot);
		Assert.NotEqual(enumIdentity, nextIdentity);
		var changedEnumMetadata = DefaultMetadata("-0", "80000000", nextIdentity);
		var changedEnum = RebuildWithMetadata(original, document, changedEnumMetadata, "2.0.0");
		var changedEnumBody = ReadBoundBody(changedEnum, "main");
		Assert.NotEqual(initialBody.Revision.Graph, changedEnumBody.Revision.Graph);
		Assert.NotEqual(initialBody.Inventory.DefaultMetadataDigest, changedEnumBody.Inventory.DefaultMetadataDigest);
		GC.KeepAlive(original);
		GC.KeepAlive(legacy.Snapshot);
		GC.KeepAlive(legacyNext.Snapshot);
	}

	private static ProjectSnapshot RebuildWithMetadata(
		ProjectSnapshot original,
		DocumentSnapshot document,
		PackageApiMetadata metadata,
		string version)
	{
		var (fresh, _) = ExternalPackageToolingFixture.Create(document.Text.ToString(), metadata, "Defaults", version);
		return ProjectSnapshot.CreateOwned(
			original.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = document },
			fresh.ExternalUnits.ToArray(),
			previous: original,
			queryMode: QueryCacheMode.Warm);
	}

	private static string EnumIdentityOf(ProjectSnapshot snapshot)
	{
		var context = snapshot.GetAnalysis().BinderContext!;
		var enumType = context.EnumTypes["Defaults.Mode"];
		Assert.True(enumType.Identity.TryGetExternalKey(out var identity));
		return identity;
	}

	private static PackageApiMetadata DefaultMetadata(string floatValue, string floatBits, string? enumIdentity)
	{
		return new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Defaults",
					Enums =
					[
						new PackageApiEnum
						{
							Name = "Mode",
							StorageType = "ulong",
							Variants =
							[
								new PackageApiEnumVariant
								{
									Name = "High",
									Value = new PackageApiEnumExpression
									{
										Kind = "integer",
										IntegerValue = 9223372036854775808UL,
										IntegerType = "ulong"
									}
								}
							]
						}
					],
					Functions =
					[
						new PackageApiFunction
						{
							Name = "TakeFloat",
							ReturnType = "int",
							Parameters =
							[
								new PackageApiParameter("float", "value", new PackageApiParameterDefault("Floating", "float", floatValue)
								{
									FloatingBits = floatBits
								})
							]
						},
						new PackageApiFunction
						{
							Name = "TakeMode",
							ReturnType = "int",
							Parameters =
							[
								new PackageApiParameter("Defaults.Mode", "value", new PackageApiParameterDefault("EnumValue", "Defaults.Mode", "High", "Defaults.Mode")
								{
									EnumIdentity = enumIdentity,
									EnumBits = enumIdentity is null ? null : "8000000000000000"
								})
							]
						}
					]
				}
			]
		};
	}

	/// <summary>
	/// Adding a field to a struct declaration changes the physical layout, the
	/// dependent body graph, and the HIR output while a repeated demand reuses
	/// the completed layout with matching events.
	/// </summary>
	[Fact]
	public void DeclarationShapeEditUpdatesLayoutGraphAndHirEvents()
	{
		const string source = "public struct Header { public int Length; }\nint Read(Header header) { return header.Length; }\nint main() { return 0; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var originalLayout = original.GetTypeLayoutAtPosition(documentId, source.IndexOf("Header", StringComparison.Ordinal));
		Assert.NotNull(originalLayout);
		Assert.Equal(4L, originalLayout!.Size);
		var originalBody = ReadBoundBody(original, "Read");
		var originalHirText = string.Join("\n", original.GetHirDump(documentId).Select(entry => entry.Text));
		Assert.Contains("HIR body ", originalHirText);
		var computedBefore = observer.Count("layout", "computed");
		var reuseBefore = observer.Count("layout", "reuse");

		const string editedSource = "public struct Header { public int Length; public int Width; }\nint Read(Header header) { return header.Length; }\nint main() { return 0; }\n";
		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var editedLayout = edited.GetTypeLayoutAtPosition(documentId, editedSource.IndexOf("Header", StringComparison.Ordinal));
		Assert.NotNull(editedLayout);
		Assert.True(editedLayout!.Size > originalLayout.Size);
		var editedBody = ReadBoundBody(edited, "Read");
		Assert.Equal(BodyGraphStatus.Success, editedBody.Status);
		Assert.NotEqual(originalBody.Revision.Graph, editedBody.Revision.Graph);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("layout").Computations > 0);
		Assert.True(observer.Count("layout", "computed") > computedBefore);
		var editedHir = Assert.IsType<HirBody>(edited.GetAnalysis().BinderContext!.GetHirBody(Assert.Single(edited.GetAnalysis().BinderContext!.DeclaredFunctionSymbols.Keys, function => function.Name == "Read")));
		Assert.True(HirVerifier.IsValid(editedHir));
		Assert.NotEqual(originalBody.Inventory.HirDigest, editedBody.Inventory.HirDigest);
		var unchanged = edited.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var reusedLayout = unchanged.GetTypeLayoutAtPosition(documentId, editedSource.IndexOf("Header", StringComparison.Ordinal));
		Assert.NotNull(reusedLayout);
		Assert.Equal(editedLayout.Size, reusedLayout!.Size);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("layout").Reuses > 0);
		Assert.True(observer.Count("layout", "reuse") > reuseBefore);
		Assert.Equal(4L, original.GetTypeLayoutAtPosition(documentId, source.IndexOf("Header", StringComparison.Ordinal))!.Size);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Persisted target layouts match tooling layout results for wide and narrow
	/// targets, target edits change the consumer body revision and keep the old
	/// snapshot isolated, and reuse plus computation counters and events agree.
	/// </summary>
	[Fact]
	public void PackageTargetLayoutParityAndTargetEditIsolationWithCountersAndEvents()
	{
		const string source = "using Layout;\nint ReadWidth() { return 0; }\nint main() { var Data data; return 0; }\n";
		const string wide = "x86_64-pc-linux-gnu";
		const string narrow = "i686-pc-linux-gnu";
		var fields = new[]
		{
			new PackageApiStructField("byte", "Kind", Visibility.Public),
			new PackageApiStructField("nint", "Word", Visibility.Public),
			new PackageApiStructField("byte", "Flags", Visibility.Public),
		};
		var identity = PackageApiMetadata.ComputeStructFingerprint("Data", null, fields, Array.Empty<string>());
		var widePlan = new StructLayoutPlan("Layout.Data", wide, 8, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 8, 8, 8),
			new StructLayoutField("Flags", "byte", 2, 2, 16, 1, 1),
		], 24, 8, 10,
		[
			new TypeLayoutPaddingInfo(1, 7, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(17, 7, TypeLayoutPaddingKind.Tail),
		]);
		var narrowPlan = new StructLayoutPlan("Layout.Data", narrow, 4, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 4, 4, 4),
			new StructLayoutField("Flags", "byte", 2, 2, 8, 1, 1),
		], 12, 4, 6,
		[
			new TypeLayoutPaddingInfo(1, 3, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(9, 3, TypeLayoutPaddingKind.Tail),
		]);
		var metadata = ExternalPackageToolingFixture.NormalizeMetadata(new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Layout",
					Structs = [new PackageApiStruct { Name = "Data", Fields = fields }]
				}
			],
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = wide,
					PointerBytes = 8,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					StructLayouts = [PackageStructLayout.From("Layout.Data", identity, widePlan)]
				},
				new PackageApiTargetLayout
				{
					Target = narrow,
					PointerBytes = 4,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					StructLayouts = [PackageStructLayout.From("Layout.Data", identity, narrowPlan)]
				}
			]
		});
		var (wideSnapshot, document) = ExternalPackageToolingFixture.Create(
			source,
			metadata,
			"Layout",
			targetDisplay: wide,
			pointerBytes: 8,
			target: new WorkspaceSemanticInputs.TargetInput(wide, 8));
		var observer = new SemanticQueryEventObserver();
		var wideLayout = wideSnapshot.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(wideLayout);
		Assert.Equal(wide, wideLayout!.TargetDisplay);
		Assert.Equal(24L, wideLayout.Size);
		var wideBody = BindBody(wideSnapshot, "ReadWidth");
		Assert.Equal(BodyGraphStatus.Success, wideBody.Status);
		var wideCurrent = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
		var unchangedWide = ProjectSnapshot.CreateOwned(
			wideSnapshot.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = wideCurrent },
			wideSnapshot.ExternalUnits.ToArray(),
			previous: wideSnapshot,
			observer: observer,
			queryMode: QueryCacheMode.Warm,
			target: new WorkspaceSemanticInputs.TargetInput(wide, 8));
		var reusedWideLayout = unchangedWide.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(reusedWideLayout);
		Assert.Equal(wideLayout.Size, reusedWideLayout!.Size);
		Assert.True(unchangedWide.SemanticQueries.GetFamilyStatistics("layout").Reuses > 0);
		Assert.True(observer.Count("layout", "reuse") > 0);
		var computedBeforeNarrow = observer.Count("layout", "computed");

		var narrowUnits = ExternalPackageToolingFixture.CreateUnits("Layout", "1.0.0", metadata, narrow, 4)
			.Select(unit => unit with { ArtifactFingerprint = "narrow-acceptance-layout" })
			.ToArray();
		var narrowSnapshot = ProjectSnapshot.CreateOwned(
			wideSnapshot.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null) },
			narrowUnits,
			previous: wideSnapshot,
			observer: observer,
			queryMode: QueryCacheMode.Warm,
			target: new WorkspaceSemanticInputs.TargetInput(narrow, 4));
		var narrowLayout = narrowSnapshot.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(narrowLayout);
		Assert.Equal(narrow, narrowLayout!.TargetDisplay);
		Assert.Equal(12L, narrowLayout.Size);
		Assert.Equal(new long[] { 0, 4, 8 }, narrowLayout.Members.Select(member => member.Offset));
		Assert.True(narrowSnapshot.SemanticQueries.GetFamilyStatistics("layout").Computations > 0);
		Assert.True(observer.Count("layout", "computed") > computedBeforeNarrow);
		Assert.Empty(narrowSnapshot.GetDocument(document.Id).GetDiagnostics());
		Assert.Equal(24L, wideSnapshot.GetTypeLayoutBySubject(document.Id, "Data")!.Size);
		Assert.NotSame(
			wideSnapshot.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp,
			narrowSnapshot.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp);

		var narrowBody = BindBody(narrowSnapshot, "ReadWidth");
		Assert.Equal(BodyGraphStatus.Success, narrowBody.Status);
		Assert.NotEqual(wideBody.Revision.Target, narrowBody.Revision.Target);
		Assert.NotEqual(wideBody.Revision.Graph, narrowBody.Revision.Graph);
		Assert.NotEqual(wideBody.Revision.Abi, narrowBody.Revision.Abi);
		Assert.False(string.IsNullOrEmpty(narrowBody.Inventory.HirDigest));

		var persistedWide = Assert.Single(metadata.ResolveStructLayouts(wide, 8)).Value;
		var persistedNarrow = Assert.Single(metadata.ResolveStructLayouts(narrow, 4)).Value;
		Assert.Equal(persistedWide.Size, wideLayout.Size);
		Assert.Equal(persistedWide.Alignment, wideLayout.Alignment);
		Assert.Equal(persistedNarrow.Size, narrowLayout.Size);
		Assert.Equal(persistedNarrow.Alignment, narrowLayout.Alignment);
		Assert.Equal(
			persistedWide.Fields.OrderBy(field => field.DeclarationIndex).Select(field => field.Offset),
			wideLayout.Members.Select(member => member.Offset));
		Assert.Equal(
			persistedNarrow.Fields.OrderBy(field => field.DeclarationIndex).Select(field => field.Offset),
			narrowLayout.Members.Select(member => member.Offset));
		var unchangedNarrow = narrowSnapshot.WithDocument(document.Id, document.Text, QueryCacheMode.Warm);
		var reusedNarrow = unchangedNarrow.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(reusedNarrow);
		Assert.Equal(narrowLayout.Size, reusedNarrow!.Size);
		Assert.True(unchangedNarrow.SemanticQueries.GetFamilyStatistics("layout").Reuses > 0);
		Assert.True(observer.Count("layout", "reuse") > 0);
		GC.KeepAlive(wideSnapshot);
		GC.KeepAlive(narrowSnapshot);
		GC.KeepAlive(unchangedWide);
	}

	/// <summary>
	/// Pointer recursion and finite generic recursion bind as legal cyclic
	/// declarations, while alias and by-value layout cycles report the exact
	/// diagnostic identifiers and explanatory messages to the consumer.
	/// </summary>
	[Fact]
	public void LegalPointerAndGenericCyclesBindWhileIllegalCyclesReportDiagnostics()
	{
		const string pointerSource = """
			namespace Fwd;
			public struct A { public B* Other; }
			public struct B { public A* Other; }
			int main() { return 0; }
			""";
		using var pointerFixture = TempProject.Create(("Main.cvl", pointerSource));
		var pointerProject = CvoloWorkspace.Create().OpenProject(pointerFixture.ProjectFilePath);
		var pointerSnapshot = pointerProject.InitialSnapshot;
		var pointerDocument = pointerProject.GetDocumentId("Main.cvl");
		Assert.DoesNotContain(pointerSnapshot.GetDocument(pointerDocument).GetDiagnostics(), diagnostic => diagnostic.Severity == Cvolo.Compiler.Tooling.DiagnosticSeverity.Error);
		var pointerLayout = pointerSnapshot.GetTypeLayoutAtPosition(pointerDocument, pointerSource.IndexOf("struct A", StringComparison.Ordinal) + "struct ".Length);
		Assert.NotNull(pointerLayout);
		Assert.Equal(IntPtr.Size, pointerLayout!.Size);
		GC.KeepAlive(pointerSnapshot);

		const string genericSource = """
			struct Box { }
			extension Box
			{
			    bool .Even<T>(int value)
			    {
			        if (value == 0) { return true; }
			        return Box.Odd<T>(value - 1);
			    }
			    bool .Odd<T>(int value)
			    {
			        if (value == 0) { return false; }
			        return Box.Even<T>(value - 1);
			    }
			}
			int main() { return Box.Even<int>(8) && Box.Odd<int>(7) ? 0 : 1; }
			""";
		using var genericFixture = TempProject.Create(("Main.cvl", genericSource));
		var genericProject = CvoloWorkspace.Create().OpenProject(genericFixture.ProjectFilePath);
		Assert.DoesNotContain(genericProject.InitialSnapshot.GetDocument(genericProject.GetDocumentId("Main.cvl")).GetDiagnostics(), diagnostic => diagnostic.Severity == Cvolo.Compiler.Tooling.DiagnosticSeverity.Error);

		using var aliasFixture = TempProject.Create(
			("FirstAlias.cvl", "namespace Fwd;\nalias X = Y;\n"),
			("SecondAlias.cvl", "namespace Fwd;\nalias Y = X;\nint main() { return 0; }\n"));
		var aliasProject = CvoloWorkspace.Create().OpenProject(aliasFixture.ProjectFilePath);
		var aliasSnapshot = aliasProject.InitialSnapshot;
		var aliasDiagnostics = aliasSnapshot.GetDocument(aliasProject.GetDocumentId("FirstAlias.cvl")).GetDiagnostics()
			.Concat(aliasSnapshot.GetDocument(aliasProject.GetDocumentId("SecondAlias.cvl")).GetDiagnostics())
			.ToArray();
		var aliasDiagnostic = Assert.Single(aliasDiagnostics, diagnostic => diagnostic.Id == "CVL1201");
		Assert.Contains("Cyclic type alias detected", aliasDiagnostic.Message, StringComparison.Ordinal);
		Assert.False(string.IsNullOrWhiteSpace(aliasDiagnostic.Message));
		GC.KeepAlive(aliasSnapshot);

		const string byValueSource = "namespace Fwd;\npublic struct A { public A Value; }\nint main() { return 0; }\n";
		using var byValueFixture = TempProject.Create(("Main.cvl", byValueSource));
		var byValueProject = CvoloWorkspace.Create().OpenProject(byValueFixture.ProjectFilePath);
		var byValueDiagnostics = byValueProject.InitialSnapshot.GetDocument(byValueProject.GetDocumentId("Main.cvl")).GetDiagnostics();
		var byValueDiagnostic = Assert.Single(byValueDiagnostics, diagnostic => diagnostic.Id == "CVL4181");
		Assert.Contains("contains itself by value", byValueDiagnostic.Message, StringComparison.Ordinal);
		Assert.Contains("pointer or reference field", byValueDiagnostic.Message, StringComparison.Ordinal);
	}

	/// <summary>
	/// Reversing which document and body a consumer demands first leaves the
	/// published HIR dumps, diagnostics, and body revisions identical.
	/// </summary>
	[Fact]
	public void DocumentHirAndDiagnosticsAreStableAcrossDemandOrder()
	{
		const string main = "int main() { return Helper(); }\n";
		const string library = "int Helper() { return 4; }\n";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");

		var forward = original.WithDocument(mainId, SourceText.From(main), QueryCacheMode.Warm);
		var mainDumpForward = forward.GetHirDump(mainId).ToArray();
		var libraryDumpForward = forward.GetHirDump(libraryId).ToArray();
		var mainBodyForward = ReadBoundBody(forward, "main");
		var helperBodyForward = ReadBoundBody(forward, "Helper");
		var mainDiagnosticsForward = forward.GetDocument(mainId).GetDiagnostics().ToArray();
		var libraryDiagnosticsForward = forward.GetDocument(libraryId).GetDiagnostics().ToArray();

		var reverse = original.WithDocument(libraryId, SourceText.From(library), QueryCacheMode.Warm);
		var helperBodyReverse = ReadBoundBody(reverse, "Helper");
		var libraryDumpReverse = reverse.GetHirDump(libraryId).ToArray();
		var libraryDiagnosticsReverse = reverse.GetDocument(libraryId).GetDiagnostics().ToArray();
		var mainBodyReverse = ReadBoundBody(reverse, "main");
		var mainDumpReverse = reverse.GetHirDump(mainId).ToArray();
		var mainDiagnosticsReverse = reverse.GetDocument(mainId).GetDiagnostics().ToArray();

		Assert.Equal(mainDumpForward.Select(entry => (entry.DisplayName, entry.Text)), mainDumpReverse.Select(entry => (entry.DisplayName, entry.Text)));
		Assert.Equal(libraryDumpForward.Select(entry => (entry.DisplayName, entry.Text)), libraryDumpReverse.Select(entry => (entry.DisplayName, entry.Text)));
		Assert.Equal(mainBodyForward.Revision, mainBodyReverse.Revision);
		Assert.Equal(mainBodyForward.Inventory, mainBodyReverse.Inventory);
		Assert.Equal(helperBodyForward.Revision, helperBodyReverse.Revision);
		Assert.Equal(helperBodyForward.Inventory, helperBodyReverse.Inventory);
		Assert.Equal(mainDiagnosticsForward, mainDiagnosticsReverse);
		Assert.Equal(libraryDiagnosticsForward, libraryDiagnosticsReverse);
		Assert.Equal(forward.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations, reverse.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations);
		Assert.NotEmpty(forward.GetHirDump(mainId));
		Assert.Single(mainDumpForward);
		GC.KeepAlive(original);
		GC.KeepAlive(forward);
		GC.KeepAlive(reverse);
	}

	/// <summary>
	/// Reads the published bind-stage body graph result for one declared
	/// function and asserts its physical graph key exists.
	/// </summary>
	private static BodyGraphResult ReadBoundBody(ProjectSnapshot snapshot, string name)
	{
		var context = snapshot.GetAnalysis().BinderContext!;
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => string.Equals(function.Name, name, StringComparison.Ordinal));
		var key = BodyGraphBoundary.GetBodyGraphKey(context, declaration);
		Assert.True(BodyGraphBoundary.TryGetPublishedResult(context, BodyGraphStage.Bind, key, out var result));
		Assert.NotNull(result);
		return result!;
	}

	/// <summary>
	/// Reads a bind-stage body graph result by name for layout-oriented assertions.
	/// </summary>
	private static BodyGraphResult BindBody(ProjectSnapshot snapshot, string name)
	{
		return ReadBoundBody(snapshot, name);
	}

	/// <summary>
	/// Captures completed semantic query events by family and outcome.
	/// </summary>
	/// <summary>
	/// Independent tooling workspaces and observer settings produce identical
	/// normalized HIR/MIR dump text and shared target/policy/revision identity.
	/// </summary>
	[Fact]
	public void DumpsRemainStableAcrossIndependentWorkspacesAndObservers()
	{
		const string source = "int Compute(int value, int extra = 5) { return value + extra; }\nint main() { return Compute(1); }\n";
		using var firstFixture = TempProject.Create(("Main.cvl", source));
		using var secondFixture = TempProject.Create(("Main.cvl", source));
		var first = CvoloWorkspace.Create().OpenProject(firstFixture.ProjectFilePath).InitialSnapshot;
		var second = CvoloWorkspace.Create(new SemanticQueryEventObserver()).OpenProject(secondFixture.ProjectFilePath).InitialSnapshot;
		Assert.Equal(first.GetHirDump(first.DocumentIds[0]).Select(entry => entry.Text),
			second.GetHirDump(second.DocumentIds[0]).Select(entry => entry.Text));
		Assert.Equal(first.GetMirDump(first.DocumentIds[0]).Select(entry => entry.Text),
			second.GetMirDump(second.DocumentIds[0]).Select(entry => entry.Text));
		Assert.All(first.GetMirDump(first.DocumentIds[0]), entry =>
		{
			Assert.Contains("status=verified concrete=true verified=true", entry.Text, StringComparison.Ordinal);
			Assert.Contains("target=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("policy-revision=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("revision=", entry.Text, StringComparison.Ordinal);
		});
	}

	/// <summary>
	/// Shared semantic publication identity reaches deterministic tooling dumps
	/// without changing the selected target or policy facts.
	/// </summary>
	[Fact]
	public void ToolingDumpsReportSharedTargetPolicyAndRevisionIdentity()
	{
		const string source = "int Compute(int value, int extra = 5) { return value + extra; }\nint main() { return Compute(1); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var first = snapshot.GetMirDump(documentId);
		var second = snapshot.GetMirDump(documentId);
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
		Assert.All(first, entry =>
		{
			Assert.Contains("status=verified concrete=true verified=true", entry.Text, StringComparison.Ordinal);
			Assert.Contains("target=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("policy-revision=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("revision=", entry.Text, StringComparison.Ordinal);
		});
		Assert.Equal(
			snapshot.GetAnalysis().SemanticSnapshot!.Policy.StrictOption,
			false);
	}

	private sealed class SemanticQueryEventObserver : ICompilerObserver
	{
		private readonly List<(string Family, string Outcome)> _completed = [];

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Event != "semantic.query.completed")
			{
				return;
			}

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
			{
				return;
			}

			lock (_completed)
			{
				_completed.Add((family, value.Outcome ?? string.Empty));
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}

		public int Count(string family, string outcome)
		{
			lock (_completed)
			{
				return _completed.Count(item => item.Family == family && item.Outcome == outcome);
			}
		}
	}
}
