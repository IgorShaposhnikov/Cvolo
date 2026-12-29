using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.Queries;

public sealed class TypeFactsQueryTests
{
	/// <summary>
	/// Already-published source slots cannot be used as fresh replay targets.
	/// The caller retains ordinary validation authority rather than silently
	/// replacing a local or materializing the same call defaults twice.
	/// </summary>
	[Fact]
	public void BodyBindingRejectsPreviouslyPublishedSyntaxSlots()
	{
		var binder = new Binder();
		var context = binder.Context;
		var unit = new AntlrSyntaxParser().Parse(new CompilationContext(
			"int QueryValue(int value = 2) { return value; } int main() { val value = QueryValue(); return value + 1; }", "BodySlots.cvl"))!;
		context.FileContexts[unit] = unit.Context;
		binder.Bind([unit]);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		context.CurrentUnit = unit;
		context.CurrentNamespace = null;

		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var local = Assert.Single(function.Body!.Statements.OfType<VariableDeclarationSyntax>());
		var call = Assert.IsType<CallExpressionSyntax>(local.Initializer);
		var symbol = context.VariableSymbols[local];
		var target = context.Facts.Calls[call];
		Assert.Equal(0, call.WrittenArgumentCount);
		Assert.Empty(call.Arguments);
		Assert.Equal(2UL, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(call))).Value);

		var invoked = false;
		Assert.False(ScalarBodyBindingQueries.TryBind(context, function, new SymbolTable(context.Globals), () => invoked = true, out var mode));
		Assert.Equal(BodyBindingMode.Ordinary, mode);
		Assert.False(invoked);
		Assert.Same(symbol, context.VariableSymbols[local]);
		Assert.Same(target, context.Facts.Calls[call]);
		Assert.Empty(call.Arguments);
		Assert.Equal(2UL, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(call))).Value);
	}

	/// <summary>
	/// A direct Binder client has no workspace package inputs. Its actual
	/// imported contracts and compilation options must still invalidate both
	/// completed body demands across independent binding universes.
	/// </summary>
	[Theory]
	[InlineData("abi")]
	[InlineData("strict")]
	[InlineData("package")]
	public void StandaloneBodyQueriesTrackRegisteredEnvironment(string changedInput)
	{
		(Binder Binder, QueryDependency Binding, QueryDependency Flow) Bind(QuerySnapshot queries, bool changed)
		{
			var binder = new Binder(queries);
			var context = binder.Context;
			context.SetProjectPackageModule("QueryConsumer", changed && changedInput == "package" ? "2.0.0" : "1.0.0");
			context.StrictOption = changed && changedInput == "strict";
			var parser = new AntlrSyntaxParser();
			var main = parser.Parse(new CompilationContext("int main() { return 0; }", "Main.cvl"))!;
			var producer = parser.Parse(new CompilationContext("namespace QueryProducer; public struct Payload { public int Value; }", "Producer.cvl") { Origin = SourceOrigin.Package })!;
			context.FileContexts[main] = main.Context;
			context.FileContexts[producer] = producer.Context;
			context.ExternalPackageUnits.Add(producer);
			context.RegisterPackageUnit(producer.Context, "QueryProducer", "1.0.0", "artifact");
			context.RegisterImportedAbiContracts(producer.Context, new Dictionary<string, string>
			{
				["contract"] = changed && changedInput == "abi" ? "changed" : "original"
			});

			binder.Bind([main, producer]);
			Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var binding = context.GetBodyBindingReads(function);
			var flow = context.GetBodyFlowAnalysis(function)!.Reads;
			foreach (var reads in new[] { binding, flow })
			{
				Assert.Contains(reads, read => read.Key is QueryInput<BodyEnvironmentInputs.BodyRegisteredContracts> { Name: "compilation.body-registered-contracts" });
			}

			return (binder, Assert.Single(binding, read => read.Key is QueryRequest { Name: "body.bind.scalar" }),
				Assert.Single(flow, read => read.Key is QueryRequest { Name: "body.flow.complete" }));
		}

		var original = new QuerySnapshot(new QueryInputs());
		var first = Bind(original, false);
		var same = Bind(original.ApplyChanges(new QueryInputs()), false);
		Assert.Same(first.Binding.Stamp, same.Binding.Stamp);
		Assert.Same(first.Flow.Stamp, same.Flow.Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = Bind(original.ApplyChanges(new QueryInputs(), mode), true);
			Assert.NotSame(first.Binding.Stamp, edited.Binding.Stamp);
			Assert.NotSame(first.Flow.Stamp, edited.Flow.Stamp);
			Assert.Equal(first.Binding.Key, edited.Binding.Key);
			Assert.Equal(first.Flow.Key, edited.Flow.Key);
		}

		GC.KeepAlive(first);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Changing a stored member to a reference changes ownership without demanding layout.
	/// </summary>
	[Fact]
	public void CopyPermissionTracksChangedFields()
	{
		var context = new BindingContext();
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		Assert.False(context.Classification.IsResourceMove(type));
		var before = context.SemanticQueries.Statistics;
		Assert.False(context.Classification.IsResourceMove(type));
		Assert.True(context.SemanticQueries.Statistics.Hits > before.Hits);

		type.PopulateFields([new StructFieldSymbol("Field", new PointerTypeSymbol(TypeSymbol.Int, isMutable: false))]);
		Assert.True(context.Classification.IsResourceMove(type));
		Assert.Equal(CopyKind.ResourceMove, context.Classification.Classify(type));
	}

	/// <summary>
	/// Reused defaultability facts are reattached to current symbols and formation contexts.
	/// </summary>
	[Fact]
	public void DefaultabilityReusesFactsWithoutRetainingSymbols()
	{
		var inputs = new QueryInputs();
		var first = new QuerySnapshot(inputs);
		var oldType = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var oldPlan = new DefaultabilityAnalyzer(first).GetDefaultPlan(oldType, GeneralFormationContext.Instance, SafetyTier.Unsafe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(oldPlan.IsEligible);

		var second = first.ApplyChanges(inputs);
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var formation = new EmbeddedFormationContext("current");
		var analyzer = new DefaultabilityAnalyzer(second);
		var plan = analyzer.GetDefaultPlan(type, formation, SafetyTier.Unsafe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(plan.IsEligible);
		Assert.Same(type, plan.Type);
		Assert.Same(formation, plan.Context);
		Assert.True(second.Statistics.Reuses > 0);

		type.HasDestructor = true;
		Assert.False(analyzer.GetDefaultPlan(type, formation, SafetyTier.Unsafe, cancellation: TestContext.Current.CancellationToken).IsEligible);
		type.HasDestructor = false;
		var imported = analyzer.GetDefaultPlan(type, formation, SafetyTier.Unsafe, _ => true, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(DefaultabilityState.Unverified, imported.State);
	}

	/// <summary>
	/// Storage changes affect size classification without changing ownership permission.
	/// </summary>
	[Fact]
	public void ClassificationTracksPhysicalStorageChanges()
	{
		var context = new BindingContext();
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		Assert.Equal(CopyKind.TrivialCopy, context.Classification.Classify(type, out var size));
		Assert.Equal(4L, size);

		type.PopulateFields([
			new StructFieldSymbol("A", TypeSymbol.Long),
			new StructFieldSymbol("B", TypeSymbol.Long),
			new StructFieldSymbol("C", TypeSymbol.Long)]);
		Assert.Equal(CopyKind.LargeCopy, context.Classification.Classify(type, out size));
		Assert.Equal(24L, size);
		Assert.False(context.Classification.IsResourceMove(type));
	}

	/// <summary>
	/// A negative nominal lookup is invalidated when a declaration appears. Cached
	/// selection indices always resolve against the currently registered type symbol.
	/// </summary>
	[Fact]
	public void NominalLookupTracksRegistrationAndReplacement()
	{
		var context = new BindingContext();
		Assert.Null(context.ResolveType("QueryNominal"));
		var first = new StructTypeSymbol("QueryNominal", []);
		context.StructTypes["QueryNominal"] = first;
		Assert.Same(first, context.ResolveType("QueryNominal"));

		var replacement = new StructTypeSymbol("QueryNominal", []);
		context.StructTypes["QueryNominal"] = replacement;
		Assert.Same(replacement, context.ResolveType("QueryNominal"));

		context.StructTypes.Remove("QueryNominal");
		Assert.Null(context.ResolveType("QueryNominal"));
	}

	/// <summary>
	/// Alias lookup observes a missing declaration, then the current target and its removal.
	/// Its result cannot retain syntax from the previous declaration.
	/// </summary>
	[Fact]
	public void AliasLookupTracksNegativeAndChangedDeclarations()
	{
		var context = new BindingContext();
		Assert.Null(context.ResolveType("QueryAlias"));
		context.TypeAliases["QueryAlias"] = new TypeAliasDeclarationSyntax(new TextSpan(0, 0), "QueryAlias", "int", []);
		Assert.Same(TypeSymbol.Int, context.ResolveType("QueryAlias"));

		var before = context.SemanticQueries.GetFamilyStatistics("lookup.type.alias");
		context.TypeAliases["QueryAlias"] = new TypeAliasDeclarationSyntax(new TextSpan(0, 0), "QueryAlias", "long", []);
		Assert.Same(TypeSymbol.Long, context.ResolveType("QueryAlias"));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("lookup.type.alias").Computations > before.Computations);

		context.TypeAliases.Remove("QueryAlias");
		Assert.Null(context.ResolveType("QueryAlias"));
	}

	/// <summary>
	/// Compound resolution follows the currently registered element, even when the
	/// spelling has not changed. No symbol from the old declaration is reused.
	/// </summary>
	[Fact]
	public void CompoundTypeTracksReplacementOfElement()
	{
		var context = new BindingContext();
		var original = new StructTypeSymbol("QueryElement", []);
		context.StructTypes["QueryElement"] = original;

		var pointer = Assert.IsType<RawPointerTypeSymbol>(context.ResolveType("QueryElement*"));
		Assert.Same(original, pointer.ElementType);
		Assert.Same(pointer, context.ResolveType("QueryElement*"));

		var replacement = new StructTypeSymbol("QueryElement", []);
		context.StructTypes["QueryElement"] = replacement;
		var current = Assert.IsType<RawPointerTypeSymbol>(context.ResolveType("QueryElement*"));
		Assert.Same(replacement, current.ElementType);
		Assert.NotSame(pointer, current);
		Assert.Same(original, pointer.ElementType);
		context.StructTypes.Remove("QueryElement");
		Assert.Null(context.ResolveType("QueryElement*"));
	}

	/// <summary>
	/// A previously absent nearer declaration invalidates a global lookup, while a
	/// hidden global declaration does not affect a successful local lookup.
	/// </summary>
	[Fact]
	public void NominalLookupTracksPriorityBucketsIndependently()
	{
		var context = new BindingContext();
		context.CurrentNamespace = "QueryNamespace";
		var global = new StructTypeSymbol("QueryPriority", []);
		context.StructTypes["QueryPriority"] = global;
		Assert.Same(global, context.ResolveType("QueryPriority"));

		var localName = context.GetMangledName("QueryPriority", "QueryNamespace");
		var local = new StructTypeSymbol(localName, []);
		context.StructTypes[localName] = local;
		Assert.Same(local, context.ResolveType("QueryPriority"));

		var before = context.SemanticQueries.GetFamilyStatistics("lookup.type.nominal");
		context.StructTypes.Remove("QueryPriority");
		Assert.Same(local, context.ResolveType("QueryPriority"));
		Assert.Equal(before.Computations, context.SemanticQueries.GetFamilyStatistics("lookup.type.nominal").Computations);

		context.StructTypes.Remove(localName);
		Assert.Null(context.ResolveType("QueryPriority"));
	}

	/// <summary>
	/// Namespace aliases observe an absent prefix and subsequent replacement without
	/// caching a rewritten source spelling across declaration changes.
	/// </summary>
	[Fact]
	public void NamespaceAliasLookupTracksChangedPrefix()
	{
		var context = new BindingContext();
		var unit = new AntlrSyntaxParser().Parse(new CompilationContext("int main() { return 0; }", "QueryAlias.cvl"))!;
		Assert.Equal("Native.Value", context.ExpandNamespaceAlias(unit, "Native.Value"));
		context.NamespaceAliases[unit.Context] = new Dictionary<string, UsingDirectiveSyntax>
		{
			["Native"] = new UsingDirectiveSyntax(new TextSpan(0, 0), "First", aliasName: "Native")
		};
		Assert.Equal("First.Value", context.ExpandNamespaceAlias(unit, "Native.Value"));

		context.NamespaceAliases[unit.Context]["Native"] = new UsingDirectiveSyntax(new TextSpan(0, 0), "Second", aliasName: "Native");
		Assert.Equal("Second.Value", context.ExpandNamespaceAlias(unit, "Native.Value"));
		context.NamespaceAliases[unit.Context].Clear();
		Assert.Equal("Native.Value", context.ExpandNamespaceAlias(unit, "Native.Value"));
	}

	/// <summary>
	/// Signature substitutions use the complete ordered argument spelling and may
	/// be reused without retaining a type symbol from the previous binding context.
	/// </summary>
	[Fact]
	public void SignatureSubstitutionUsesCurrentArguments()
	{
		var context = new BindingContext();
		var arguments = new Dictionary<string, TypeSymbol> { ["T"] = TypeSymbol.Int };
		Assert.Equal("Pair<int, int>", context.QuerySubstitutedSignature("Pair<T, T>", arguments));
		Assert.Equal("Pair<int, int>", context.QuerySubstitutedSignature("Pair<T, T>", arguments));
		Assert.Equal(1, context.SemanticQueries.GetFamilyStatistics("signature.substitution").Hits);

		arguments["T"] = TypeSymbol.Long;
		Assert.Equal("Pair<long, long>", context.QuerySubstitutedSignature("Pair<T, T>", arguments));
		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		Assert.Equal("Pair<long, long>", next.QuerySubstitutedSignature("Pair<T, T>", arguments));
		Assert.Equal(1, next.SemanticQueries.GetFamilyStatistics("signature.substitution").Reuses);
		GC.KeepAlive(context);
	}

	/// <summary>
	/// Contract dispatch substitutes constructed owner tokens literally, whereas
	/// ordinary signature substitution retains its original word-boundary semantics.
	/// The two policies must never share a cached answer.
	/// </summary>
	[Fact]
	public void ConstructedSignatureSubstitutionSeparatesPolicies()
	{
		var context = new BindingContext();
		var arguments = new Dictionary<string, TypeSymbol> { ["IContainer<int>"] = TypeSymbol.Int };
		Assert.Equal("ref IContainer<int>", context.QuerySubstitutedSignature("ref IContainer<int>", arguments));
		Assert.Equal("ref int", context.QuerySubstitutedSignature("ref IContainer<int>", arguments, matchConstructedTokens: true));
		Assert.Equal("ref int", context.QuerySubstitutedSignature("ref IContainer<int>", arguments, matchConstructedTokens: true));
		Assert.Equal(1, context.SemanticQueries.GetFamilyStatistics("signature.substitution").Hits);
	}

	/// <summary>
	/// Compile-time size queries depend on the physical shape, not the operand's
	/// spelling. An unchanged snapshot reuses the fact; field changes recompute it.
	/// </summary>
	[Fact]
	public void StorageConstantTracksLayoutChanges()
	{
		var first = new BindingContext();
		var type = new StructTypeSymbol("QueryStorage", [new StructFieldSymbol("A", TypeSymbol.Int)]);
		first.StructTypes[type.Name] = type;
		var expression = new SizeofExpressionSyntax(new TextSpan(0, 0), type.Name);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(expression, first, out var size, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4L, size);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		var current = new StructTypeSymbol(type.Name, [new StructFieldSymbol("A", TypeSymbol.Int)]);
		next.StructTypes[current.Name] = current;
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(expression, next, out size, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4L, size);
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("constant.storage").Reuses);

		current.PopulateFields([new StructFieldSymbol("A", TypeSymbol.Long)]);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(expression, next, out size, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(8L, size);
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("constant.storage").Computations);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(expression, first, out size, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4L, size);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// A real zero offset is a value. Invalid offsets and open layout
	/// obligations must not be cached as that value across revisions.
	/// </summary>
	[Fact]
	public void LayoutConstantDistinguishesZeroInvalidAndDependent()
	{
		var first = new BindingContext();
		var type = new StructTypeSymbol("QueryOffset", [new StructFieldSymbol("A", TypeSymbol.Int)]);
		first.StructTypes[type.Name] = type;
		var zero = new OffsetofExpressionSyntax(default, type.Name, [new OffsetofMemberSyntax("A", default)]);
		var missing = new OffsetofExpressionSyntax(default, type.Name, [new OffsetofMemberSyntax("B", default)]);

		var value = ConstantExpressionEvaluator.Evaluate(zero, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(0L, (long)Assert.IsType<IntegerConstant>(value.Value).Value);
		Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.Evaluate(missing, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.StructTypes[type.Name] = new StructTypeSymbol(type.Name, [new StructFieldSymbol("B", TypeSymbol.Long)]);
		var restored = ConstantExpressionEvaluator.Evaluate(missing, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(0L, (long)Assert.IsType<IntegerConstant>(restored.Value).Value);
		Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.Evaluate(zero, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);

		next.PushGenericScope("function", "LayoutOf", ["T"]);
		try
		{
			var open = new SizeofExpressionSyntax(default, "T");
			var dependent = ConstantExpressionEvaluator.EvaluateDefaultArgument(open, TypeSymbol.NUInt, next, cancellation: TestContext.Current.CancellationToken);
			Assert.Equal(next.ResolveType("T")!.Identity, Assert.IsType<ConstantDependent>(dependent.Value).Type);
		}
		finally
		{
			next.PopGenericScope();
		}

		var concrete = ConstantExpressionEvaluator.EvaluateDefaultArgument(new SizeofExpressionSyntax(default, "long"), TypeSymbol.NUInt, next, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(8L, (long)Assert.IsType<IntegerConstant>(concrete.Value).Value);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Code generation consumes only a published layout fact, even when an
	/// unbound expression could be evaluated in the current environment.
	/// </summary>
	[Fact]
	public void LayoutEmissionRequiresPublishedFact()
	{
		var context = new BindingContext();
		var type = new StructTypeSymbol("EmissionLayout", [new StructFieldSymbol("First", TypeSymbol.Int)]);
		context.StructTypes[type.Name] = type;

		var size = new SizeofExpressionSyntax(default, type.Name);
		var offset = new OffsetofExpressionSyntax(default, type.Name, [new OffsetofMemberSyntax("First", default)]);
		var sizeValue = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateLayout(size, context, type, cancellation: TestContext.Current.CancellationToken).Value);
		var offsetValue = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateLayout(offset, context, type, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(4L, (long)sizeValue.Value);
		Assert.Equal(0L, (long)offsetValue.Value);

		Assert.Throws<InvalidOperationException>(() => context.RequireLayoutConstant(size));
		Assert.Throws<InvalidOperationException>(() => context.RequireLayoutConstant(offset));
		Assert.Empty(context.Facts.LayoutConstants);

		context.FactsWriter.LayoutConstants.Add(size, (long)sizeValue.Value);
		context.FactsWriter.LayoutConstants.Add(offset, (long)offsetValue.Value);
		Assert.Equal(4L, context.RequireLayoutConstant(size));
		Assert.Equal(0L, context.RequireLayoutConstant(offset));

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		Assert.Throws<InvalidOperationException>(() => next.RequireLayoutConstant(size));
		Assert.Throws<InvalidOperationException>(() => next.RequireLayoutConstant(offset));
		GC.KeepAlive(context);
	}

	/// <summary>
	/// A new target revision cannot reuse the old native layout constant.
	/// </summary>
	[Fact]
	public void NativeLayoutConstantTracksTargetChanges()
	{
		var first = new BindingContext();
		first.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4));
		var expression = new SizeofExpressionSyntax(default, "nint");
		var firstResult = ConstantExpressionEvaluator.Evaluate(expression, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		var firstValue = Assert.IsType<IntegerConstant>(firstResult.Value);
		Assert.Equal(4L, (long)firstValue.Value);
		Assert.Equal(32, firstValue.Width);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		var nextResult = ConstantExpressionEvaluator.Evaluate(expression, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		var nextValue = Assert.IsType<IntegerConstant>(nextResult.Value);
		Assert.Equal(8L, (long)nextValue.Value);
		Assert.Equal(64, nextValue.Width);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// A by-value layout cycle is invalid, not a successful zero. Repairing
	/// the declaration in a new revision cannot reuse that invalid layout.
	/// </summary>
	[Fact]
	public void CyclicStorageConstantIsInvalidAndCanBeRepaired()
	{
		var first = new BindingContext();
		var recursive = new StructTypeSymbol("RecursiveStorage", []);
		recursive.PopulateFields([new StructFieldSymbol("Self", recursive)]);
		first.StructTypes[recursive.Name] = recursive;
		var expression = new SizeofExpressionSyntax(default, recursive.Name);

		Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.Evaluate(expression, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.StructTypes[recursive.Name] = new StructTypeSymbol(recursive.Name, [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		var repaired = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(expression, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(4L, (long)repaired.Value);
		Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.Evaluate(expression, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken).Value);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// A layout dependency can exhaust the query budget independently of
	/// the syntax evaluator. No partial root is published as a constant.
	/// </summary>
	[Fact]
	public void LayoutConstantQueryBudgetReturnsResourceLimit()
	{
		var snapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(1, 100));
		var context = new BindingContext(snapshot);
		var expression = new SizeofExpressionSyntax(default, "int");

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantResourceLimit>(result.Value);
		Assert.Equal(0L, snapshot.GetFamilyStatistics("constant.storage").Computations);

		var independent = ConstantExpressionEvaluator.Evaluate(new IntegerLiteralExpressionSyntax(default, 7), context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(7L, (long)Assert.IsType<IntegerConstant>(independent.Value).Value);
	}

	/// <summary>
	/// Cancelling a real nested storage reuse aborts the enclosing constant
	/// query without publishing its result. A fresh demand may reuse the
	/// completed child and produces the same independent expected size.
	/// </summary>
	[Fact]
	public void CancellationDuringStorageConstantReuseAbandonsRoot()
	{
		using var cancellation = new CancellationTokenSource();
		var first = new BindingContext(new QuerySnapshot(new QueryInputs(), observer: new CancelStorageReuseObserver(cancellation)));
		var expression = new SizeofExpressionSyntax(default, "long");
		var initial = ConstantExpressionEvaluator.Evaluate(expression, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(8L, (long)Assert.IsType<IntegerConstant>(initial.Value).Value);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		Assert.Throws<OperationCanceledException>(() => ConstantExpressionEvaluator.Evaluate(expression, next, IntegerConstantPolicy.NumericProbe, cancellation.Token));
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("layout.concrete").Reuses);
		Assert.Equal(0L, next.SemanticQueries.GetFamilyStatistics("constant.storage").Reuses);
		Assert.Equal(0L, next.SemanticQueries.GetFamilyStatistics("constant.storage").Computations);

		var retry = ConstantExpressionEvaluator.Evaluate(expression, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(8L, (long)Assert.IsType<IntegerConstant>(retry.Value).Value);
		GC.KeepAlive(first);
	}

	private sealed class CancelStorageReuseObserver(CancellationTokenSource cancellation) : ICompilerObserver
	{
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
			if (value.Outcome == "reuse" && value.Attributes?.Any(pair => pair.Key == "family" && pair.Value == "layout.concrete") == true)
				cancellation.Cancel();
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}
	}

	private sealed class CancelFamilyReuseObserver(CancellationTokenSource cancellation, string family) : ICompilerObserver
	{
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
			if (value.Outcome == "reuse" && value.Attributes?.Any(pair => pair.Key == "family" && pair.Value == family) == true)
			{
				cancellation.Cancel();
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}
	}

	/// <summary>
	/// ABI transport is recomputed when either storage shape or integer-class evidence
	/// changes, while unchanged revisions reuse physical transport without old symbols.
	/// </summary>
	[Fact]
	public void AbiTransportTracksStorageAndAggregateClass()
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var first = new QuerySnapshot(new QueryInputs());
		var oldType = new StructTypeSymbol("QueryAbi", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var oldService = new AbiPlanService(new TypeLayoutService(target, first));
		Assert.True(oldService.TryGetValue(oldType, AbiSignatureKind.Native, false, out var oldPlan));
		Assert.Equal(AbiPassingMode.IntegerAggregate, oldPlan.PassingMode);
		Assert.Equal(4, oldPlan.ObjectSize);

		var next = first.ApplyChanges(new QueryInputs());
		var current = new StructTypeSymbol(oldType.Name, [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var service = new AbiPlanService(new TypeLayoutService(target, next));
		Assert.True(service.TryGetValue(current, AbiSignatureKind.Native, false, out var plan));
		Assert.Same(current, plan.SemanticType);
		Assert.Equal(1L, next.GetFamilyStatistics("abi.native.aggregate").Reuses);

		current.PopulateFields([new StructFieldSymbol("Field", TypeSymbol.Float)]);
		Assert.False(service.TryGetValue(current, AbiSignatureKind.Native, false, out _));
		Assert.True(service.TryGetValue(current, AbiSignatureKind.Internal, false, out plan));
		Assert.Equal(4, plan.ObjectSize);

		current.PopulateFields([new StructFieldSymbol("Field", TypeSymbol.Long)]);
		Assert.True(service.TryGetValue(current, AbiSignatureKind.Native, false, out plan));
		Assert.Equal(8, plan.ObjectSize);
		Assert.Equal(64, plan.IntegerBits);
		Assert.Equal(4, oldPlan.ObjectSize);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Changing enum values or flags policy changes the corresponding constant
	/// even when the nominal type and number of variants stay unchanged.
	/// </summary>
	[Fact]
	public void EnumMetadataTracksValuesAndFlagsPolicy()
	{
		var context = new BindingContext();
		var variants = new List<EnumVariantSymbol> { new("A", 1), new("B", 3) };
		var type = new EnumTypeSymbol("QueryEnum", variants, TypeSymbol.Int);
		context.EnumTypes[type.Name] = type;
		var span = new TextSpan(0, 0);
		var maximum = new MemberAccessExpressionSyntax(span, new IdentifierExpressionSyntax(span, type.Name), "Max");
		var count = new MemberAccessExpressionSyntax(span, new IdentifierExpressionSyntax(span, type.Name), "Count");
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(maximum, context, out var value, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(3L, value);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out value, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(2L, value);

		type.IsFlags = true;
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out value, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(1L, value);
		variants[1] = new EnumVariantSymbol("B", 8);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(maximum, context, out value, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(8L, value);
		variants[1] = new EnumVariantSymbol("B", -1);
		Assert.False(ConstantExpressionEvaluator.TryEvaluateInteger(maximum, context, out _, cancellation: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// A ulong flag's high bit is atomic, not negative. Extents still reject
	/// a mathematical maximum that exceeds their checked signed range.
	/// </summary>
	[Fact]
	public void EnumMetadataUsesUnsignedStorage()
	{
		var context = new BindingContext();
		var enumeration = new EnumTypeSymbol("WideFlags", [new("Low", 1), new("High", long.MinValue), new("Both", long.MinValue + 1)], TypeSymbol.ULong)
		{
			IsFlags = true
		};
		context.EnumTypes[enumeration.Name] = enumeration;
		var count = new MemberAccessExpressionSyntax(default, new IdentifierExpressionSyntax(default, enumeration.Name), "Count");
		var maximum = new MemberAccessExpressionSyntax(default, new IdentifierExpressionSyntax(default, enumeration.Name), "Max");

		Assert.Equal(2, context.RequireEnumMetadata(enumeration, "Count"));
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out var extent, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(2L, extent);
		Assert.False(ConstantExpressionEvaluator.TryEvaluateInteger(maximum, context, out _, cancellation: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Direct enum metadata consumers must receive the same resource-limit
	/// outcome as expression evaluation, with cancellation kept external.
	/// </summary>
	[Fact]
	public void DirectEnumMetadataQueryReportsBudgetAndPreservesCancellation()
	{
		var snapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(MaxWork: 0));
		var context = new BindingContext(snapshot);
		var enumeration = new EnumTypeSymbol("BudgetEnum", [new("First", 1)], TypeSymbol.Int);

		var result = ConstantExpressionEvaluator.EvaluateEnumMetadata(enumeration, "Count", context, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantResourceLimit>(result.Value);
		Assert.Equal(0L, snapshot.GetFamilyStatistics("constant.enum.metadata").Computations);

		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.Throws<OperationCanceledException>(() => ConstantExpressionEvaluator.EvaluateEnumMetadata(enumeration, "Count", context, IntegerConstantPolicy.GlobalInitializer, cancellation.Token));
		Assert.Equal(0L, snapshot.GetFamilyStatistics("constant.enum.metadata").Computations);
	}

	/// <summary>
	/// The complete signature reuses its physical transport but attaches current
	/// nominal identities. A changed aggregate invalidates the signature.
	/// </summary>
	[Fact]
	public void AbiSignatureReusesTransportAndRemapsSemanticTypes()
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var first = new QuerySnapshot(new QueryInputs());
		var original = new StructTypeSymbol("Payload", [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		var service = new AbiPlanService(new TypeLayoutService(target, first));
		Assert.True(service.TryGetSignature(TypeSymbol.Int, [original], AbiSignatureKind.Native, "C", false, out var previous));
		Assert.Equal(4, previous.Parameters[0].ObjectSize);

		var next = first.ApplyChanges(new QueryInputs());
		var replacement = new StructTypeSymbol(original.Name, [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		var current = new AbiPlanService(new TypeLayoutService(target, next));
		Assert.True(current.TryGetSignature(TypeSymbol.Int, [replacement], AbiSignatureKind.Native, "C", false, out var reused));
		Assert.Same(replacement, reused.Parameters[0].SemanticType);
		Assert.Equal(1L, next.GetFamilyStatistics("abi.signature").Reuses);

		replacement.PopulateFields([new StructFieldSymbol("Value", TypeSymbol.Long)]);
		Assert.True(current.TryGetSignature(TypeSymbol.Int, [replacement], AbiSignatureKind.Native, "C", false, out var changed));
		Assert.Equal(8, changed.Parameters[0].ObjectSize);
		Assert.Equal(1L, next.GetFamilyStatistics("abi.signature").Computations);
		Assert.Equal(4, previous.Parameters[0].ObjectSize);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Complete signature substitution reuses a value-only plan, including exact
	/// argument slots and reference wrappers, across independent binding universes.
	/// </summary>
	[Fact]
	public void CallableSignaturePlanReusesExactArgumentSlots()
	{
		var first = new BindingContext();
		var original = new StructTypeSymbol("Payload", []);
		var args = new Dictionary<string, TypeSymbol> { ["T"] = original };
		var plan = first.QueryCallableSignature("T", ["ref T", "int"], args);
		Assert.Equal("T", plan.Return.Argument);
		Assert.Equal("Payload", plan.Return.Text);
		Assert.True(plan.Parameters[0].IsReference);
		Assert.Equal("Payload", plan.Parameters[0].Referent!.Text);
		Assert.Equal("T", plan.Parameters[0].Referent!.Argument);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		var current = new StructTypeSymbol("Payload", []);
		args["T"] = current;
		var reused = next.QueryCallableSignature("T", ["ref T", "int"], args);
		Assert.Same(plan, reused);
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("specialization.signature").Reuses);

		args["T"] = TypeSymbol.Long;
		var changed = next.QueryCallableSignature("T", ["ref T", "int"], args);
		Assert.Equal("long", changed.Return.Text);
		Assert.Equal("long", changed.Parameters[0].Referent!.Text);
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("specialization.signature").Computations);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Body-level flow plans preserve argument effects across revisions without
	/// retaining prior call nodes. A change of selected parameter mutability
	/// invalidates the plan even when arity and linkage spelling are identical.
	/// </summary>
	[Fact]
	public void BodyFlowPlansTrackChangedCallEffects()
	{
		var span = new TextSpan(0, 0);
		CallExpressionSyntax CreateCall()
		{
			return new CallExpressionSyntax(span, "Write", [], [new IntegerLiteralExpressionSyntax(span, 1)]);
		}

		var first = new BindingContext();
		var original = CreateCall();
		first.FactsWriter.Calls[original] = new FunctionSymbol("Write", TypeSymbol.Void, [new ParameterSymbol("value", TypeSymbol.Int)]);
		var oldPlan = BodyFlowQueries.Prepare(first, original)[original];
		Assert.False(oldPlan.IsMutableReference(0));

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		var current = CreateCall();
		next.FactsWriter.Calls[current] = new FunctionSymbol("Write", TypeSymbol.Void, [new ParameterSymbol("value", TypeSymbol.Int)]);
		var reused = BodyFlowQueries.Prepare(next, current)[current];
		Assert.Same(oldPlan, reused);
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("body.flow.call-plans").Reuses);

		next.FactsWriter.Calls[current] = new FunctionSymbol("Write", TypeSymbol.Void,
			[new ParameterSymbol("value", new PointerTypeSymbol(TypeSymbol.Int, isMutable: true))]);
		var changed = BodyFlowQueries.Prepare(next, current)[current];
		Assert.True(changed.IsMutableReference(0));
		Assert.False(changed.IsMutableReference(1));
		Assert.False(oldPlan.IsMutableReference(0));
		Assert.Equal(1L, next.SemanticQueries.GetFamilyStatistics("body.flow.call-plans").Computations);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Explicit argument positions exclude an extension receiver and the
	/// hidden delegate thunk context. Current signature changes invalidate
	/// the immutable effect plan without altering an older revision.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CallEffectsUseDeclaredArgumentPositions(bool isDelegate)
	{
		var span = new TextSpan(0, 0);
		CallExpressionSyntax CreateCall()
		{
			return new CallExpressionSyntax(span, "Invoke", [], [
				new IdentifierExpressionSyntax(span, "first"),
				new IdentifierExpressionSyntax(span, "second")
			]);
		}

		void Bind(BindingContext context, CallExpressionSyntax call, bool mutable)
		{
			var parameters = new ParameterSymbol[]
			{
				new("first", new PointerTypeSymbol(TypeSymbol.Int, mutable)),
				new("second", TypeSymbol.Int)
			};
			if (isDelegate)
			{
				context.FactsWriter.DelegateCalls[call] = new DelegateTypeSymbol("Invoke", TypeSymbol.Void, parameters, [], [], false, null);
			}
			else
			{
				context.FactsWriter.Calls[call] = new FunctionSymbol("Invoke", TypeSymbol.Void, [
					new ParameterSymbol("this", new PointerTypeSymbol(TypeSymbol.Int, false)), .. parameters
				])
				{ CallableKind = CallableKind.InstanceExtension };
			}
		}

		var first = new BindingContext();
		var original = CreateCall();
		Bind(first, original, true);
		var previous = BodyFlowQueries.GetCallPlan(first, original);
		Assert.True(previous.IsMutableReference(0));
		Assert.False(previous.IsMutableReference(1));

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		var current = CreateCall();
		Bind(next, current, true);
		Assert.Same(previous, BodyFlowQueries.GetCallPlan(next, current));

		Bind(next, current, false);
		var changed = BodyFlowQueries.GetCallPlan(next, current);
		Assert.NotSame(previous, changed);
		Assert.False(changed.IsMutableReference(0));
		Assert.False(changed.IsMutableReference(1));
		Assert.True(previous.IsMutableReference(0));
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Compound symbol interning must not add an arena-local query dependency
	/// to a reusable body. The element lookup and extent are still resolved
	/// before interning, including when a declaration is replaced.
	/// </summary>
	[Fact]
	public void CompoundInterningRetainsSemanticLookupDependencies()
	{
		var context = new BindingContext();
		var original = new StructTypeSymbol("QueryElement", []);
		context.StructTypes["QueryElement"] = original;

		using var reads = context.SemanticQueries.BeginReadCapture();
		var first = Assert.IsType<RawPointerTypeSymbol>(context.ResolveType("QueryElement*"));
		Assert.Same(first, context.ResolveType("QueryElement*"));
		var dependencies = reads.Complete();
		Assert.Contains(dependencies, dependency => dependency.Key is QueryRequest { Name: "lookup.type.nominal" });
		Assert.DoesNotContain(dependencies, dependency => dependency.Key is QueryRequest { Reusable: false });

		var replacement = new StructTypeSymbol("QueryElement", []);
		context.StructTypes["QueryElement"] = replacement;
		var current = Assert.IsType<RawPointerTypeSymbol>(context.ResolveType("QueryElement*"));
		Assert.Same(replacement, current.ElementType);
		Assert.NotSame(first, current);
		Assert.Same(original, first.ElementType);
	}

	/// <summary>
	/// Existing definition-only noalias proof depends on actual bound stores
	/// and current implementation, not only on the callable signature. The
	/// ABI consumer sees the current proof, without an inferred precondition.
	/// </summary>
	[Fact]
	public void DefinitionNoAliasTracksImplementationWithoutChangingSignature()
	{
		const string single = "void Write(refvar int first, refvar int second) { first = 1; } int main() { return 0; }";
		const string both = "void Write(refvar int first, refvar int second) { first = 1; second = 2; } int main() { return 0; }";
		const string unknown = "void Write(refvar int first, refvar int second) { first = second; } int main() { return 0; }";

		(FunctionSymbol Function, IReadOnlyList<AbiNoAliasPlan> Evidence) Bind(QuerySnapshot snapshot, string source)
		{
			var binder = new Binder(snapshot);
			var context = binder.Context;
			var unit = new AntlrSyntaxParser().Parse(new CompilationContext(source, "Effect.cvl"))!;
			context.FileContexts[unit] = unit.Context;
			binder.Bind([unit]);
			Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
			var symbol = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Write").Value;
			Assert.False(symbol.RequiresNoAliasPrecondition);
			return (symbol, new AbiPlanService(context.LayoutService).GetDefinitionNoAlias(symbol, null));
		}

		var original = new QuerySnapshot(new QueryInputs());
		var first = Bind(original, single);
		var evidence = Assert.Single(first.Evidence);
		Assert.Equal(1, evidence.Index);
		Assert.Equal(NoAliasEvidence.ProvenDefinition, evidence.Evidence);

		var unchanged = original.ApplyChanges(new QueryInputs());
		var reused = Bind(unchanged, single.Replace("return 0;", "return 1;", StringComparison.Ordinal));
		Assert.NotSame(first.Function, reused.Function);
		Assert.Equal(first.Evidence.ToArray(), reused.Evidence.ToArray());
		Assert.Equal(1, unchanged.GetFamilyStatistics("effect.noalias.definition").Reuses);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			foreach (var source in new[] { both, unknown })
			{
				var changed = original.ApplyChanges(new QueryInputs(), mode);
				var current = Bind(changed, source);
				Assert.Empty(current.Evidence);
				Assert.Equal(1, changed.GetFamilyStatistics("effect.noalias.definition").Computations);

				var restored = Bind(changed.ApplyChanges(new QueryInputs(), mode), single);
				Assert.Equal(first.Evidence.ToArray(), restored.Evidence.ToArray());
			}
		}

		Assert.Equal(NoAliasEvidence.ProvenDefinition, first.Function.GetNoAliasEvidence(first.Function.Parameters[0]));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Safe delegates are non-null values: plain/array/containing-struct defaults are
	/// rejected, while canonical Option None remains the approved optional form.
	/// Native delegate defaults remain unsafe-only.
	/// </summary>
	[Fact]
	public void DefaultabilityDelegateMatrix()
	{
		var safe = new DelegateTypeSymbol("Handler", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: false, callingConvention: null);
		var native = new DelegateTypeSymbol("Fn", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: true, callingConvention: "C");
		var analyzer = new DefaultabilityAnalyzer();

		var plain = analyzer.GetDefaultPlan(safe, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(plain.IsEligible);
		Assert.Equal(DefaultabilityState.Ineligible, plain.State);
		Assert.Contains("non-null", plain.Reason!, StringComparison.OrdinalIgnoreCase);

		var option = new UnionTypeSymbol("Option<Handler>", [new UnionFieldSymbol("None", TypeSymbol.Void, true), new UnionFieldSymbol("Some", safe, false)]);
		option.IsCanonicalOption = true;
		var optional = analyzer.GetDefaultPlan(option, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(optional.IsEligible);

		var array = new Cvolo.Analysis.Symbols.Collections.ArrayTypeSymbol(safe, 2);
		var arrayPlan = analyzer.GetDefaultPlan(array, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(arrayPlan.IsEligible);
		Assert.Contains("not defaultable", arrayPlan.Reason!, StringComparison.OrdinalIgnoreCase);

		var holder = new StructTypeSymbol("Holder", [new StructFieldSymbol("Callback", safe)]);
		var holderPlan = analyzer.GetDefaultPlan(holder, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(holderPlan.IsEligible);
		Assert.Contains("field 'Callback'", holderPlan.Reason!, StringComparison.OrdinalIgnoreCase);

		var nativeSafe = analyzer.GetDefaultPlan(native, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(nativeSafe.IsEligible);
		var nativeUnsafe = analyzer.GetDefaultPlan(native, GeneralFormationContext.Instance, SafetyTier.Unsafe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(nativeUnsafe.IsEligible);
	}

	/// <summary>
	/// The same source resolves against each explicit namespace/import environment without
	/// reusing a winner from another environment, and scoped operations restore the prior state.
	/// </summary>
	[Fact]
	public void ResolutionEnvironmentSeparatesNamespacesAndImports()
	{
		var parser = new AntlrSyntaxParser();
		var firstUnit = parser.Parse(new CompilationContext("namespace First;\nusing Alpha;\nint main() { return 0; }", "First.cvl"))!;
		var secondUnit = parser.Parse(new CompilationContext("namespace Second;\nusing Beta;\nint main() { return 0; }", "Second.cvl"))!;
		var context = new BindingContext();
		var alpha = new StructTypeSymbol("Alpha.Shared", []);
		var beta = new StructTypeSymbol("Beta.Shared", []);
		context.StructTypes["Alpha.Shared"] = alpha;
		context.StructTypes["Beta.Shared"] = beta;
		context.DeclaredNamespaces.Add("First");
		context.DeclaredNamespaces.Add("Second");

		var firstEnvironment = context.CreateResolutionEnvironment(firstUnit);
		var secondEnvironment = context.CreateResolutionEnvironment(secondUnit);
		Assert.Equal("First", firstEnvironment.Namespace);
		Assert.Contains("Alpha", firstEnvironment.Imports);
		Assert.NotEqual(firstEnvironment.Key, secondEnvironment.Key);

		using (context.EnterResolutionEnvironment(firstUnit))
		{
			Assert.Same(alpha, context.ResolveType("Shared"));
			Assert.Equal(firstEnvironment.Key, context.CurrentResolution.Key);
		}

		using (context.EnterResolutionEnvironment(secondUnit))
		{
			Assert.Same(beta, context.ResolveType("Shared"));
		}

		Assert.Null(context.CurrentUnit);
		Assert.Null(context.CurrentNamespace);
	}

	/// <summary>
	/// Negative imported lookups remain dependencies, and visibility/policy changes alter the
	/// explicit environment identity captured by later queries.
	/// </summary>
	[Fact]
	public void ResolutionEnvironmentTracksNegativeLookupAndPolicyIdentity()
	{
		var unit = new AntlrSyntaxParser().Parse(new CompilationContext(
			"namespace App;\nusing Alpha;\nint main() { return 0; }", "Negative.cvl"))!;
		var context = new BindingContext();
		context.DeclaredNamespaces.Add("App");
		var initial = context.CreateResolutionEnvironment(unit);

		using (context.EnterResolutionEnvironment(unit))
		{
			Assert.Null(context.ResolveType("Missing"));
			var before = context.SemanticQueries.GetFamilyStatistics("lookup.type.nominal").Computations;
			var added = new StructTypeSymbol("Alpha.Missing", []);
			context.StructTypes["Alpha.Missing"] = added;
			Assert.Same(added, context.ResolveType("Missing"));
			Assert.True(context.SemanticQueries.GetFamilyStatistics("lookup.type.nominal").Computations > before);
		}

		context.DeclaredNamespaces.Add("Additional");
		var visibilityChanged = context.CreateResolutionEnvironment(unit);
		Assert.NotEqual(initial.Key, visibilityChanged.Key);
		context.StrictOption = true;
		var policyChanged = context.CreateResolutionEnvironment(unit);
		Assert.NotEqual(visibilityChanged.Key, policyChanged.Key);
	}

	/// <summary>
	/// Layout and enum constants retain value-only facts across snapshots and
	/// recompute when their declarations change, with independent expectations.
	/// </summary>
	[Fact]
	public void ConstantFactsReuseAcrossSnapshotsOnlyForMatchingDeclarations()
	{
		var inputs = new QueryInputs();
		var first = new QuerySnapshot(inputs);
		var firstContext = new BindingContext(first);
		var enumVariants = new List<EnumVariantSymbol>
		{
			new("Low", 2),
			new("High", 5),
		};
		var enumeration = new EnumTypeSymbol("RevisionEnum", enumVariants, TypeSymbol.Int);
		firstContext.EnumTypes[enumeration.Name] = enumeration;
		var storage = new StructTypeSymbol("RevisionStorage", [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		firstContext.StructTypes[storage.Name] = storage;

		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(
			new SizeofExpressionSyntax(new TextSpan(0, 0), storage.Name), firstContext, out var firstSize, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4L, firstSize);
		var enumAccess = new MemberAccessExpressionSyntax(
			new TextSpan(0, 0), new IdentifierExpressionSyntax(new TextSpan(0, 0), enumeration.Name), "Max");
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(enumAccess, firstContext, out var firstMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(5L, firstMax);

		var second = first.ApplyChanges(inputs);
		var secondContext = new BindingContext(second);
		var reusedEnum = new EnumTypeSymbol("RevisionEnum",
			[new EnumVariantSymbol("Low", 2), new EnumVariantSymbol("High", 5)], TypeSymbol.Int);
		secondContext.EnumTypes[reusedEnum.Name] = reusedEnum;
		var reusedStorage = new StructTypeSymbol("RevisionStorage", [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		secondContext.StructTypes[reusedStorage.Name] = reusedStorage;
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(
			new SizeofExpressionSyntax(new TextSpan(0, 0), reusedStorage.Name), secondContext, out var reusedSize, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4L, reusedSize);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(
			new MemberAccessExpressionSyntax(
				new TextSpan(0, 0), new IdentifierExpressionSyntax(new TextSpan(0, 0), reusedEnum.Name), "Max"),
			secondContext, out var reusedMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(5L, reusedMax);
		Assert.True(second.GetFamilyStatistics("constant.storage").Reuses > 0);
		Assert.True(second.GetFamilyStatistics("constant.enum.metadata").Reuses > 0);

		var third = second.ApplyChanges(inputs);
		var thirdContext = new BindingContext(third);
		var changedEnum = new EnumTypeSymbol("RevisionEnum",
			[new EnumVariantSymbol("Low", 2), new EnumVariantSymbol("High", 8)], TypeSymbol.Int);
		thirdContext.EnumTypes[changedEnum.Name] = changedEnum;
		var changedStorage = new StructTypeSymbol("RevisionStorage", [new StructFieldSymbol("Value", TypeSymbol.Long)]);
		thirdContext.StructTypes[changedStorage.Name] = changedStorage;
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(
			new SizeofExpressionSyntax(new TextSpan(0, 0), changedStorage.Name), thirdContext, out var changedSize, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(8L, changedSize);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(
			new MemberAccessExpressionSyntax(
				new TextSpan(0, 0), new IdentifierExpressionSyntax(new TextSpan(0, 0), changedEnum.Name), "Max"),
			thirdContext, out var changedMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(8L, changedMax);
		Assert.True(third.GetFamilyStatistics("constant.storage").Computations > 0);
		Assert.True(third.GetFamilyStatistics("constant.enum.metadata").Computations > 0);
		GC.KeepAlive(firstContext);
		GC.KeepAlive(secondContext);
		GC.KeepAlive(thirdContext);
	}

	/// <summary>
	/// Cancellation during a dependent constant query reuse abandons the
	/// whole root rather than publishing a partial or default result.
	/// </summary>
	[Fact]
	public void CancellationDuringEnumMetadataReuseAbandonsDependentRoot()
	{
		using var cancellation = new CancellationTokenSource();
		var first = new QuerySnapshot(new QueryInputs(), observer: new CancelFamilyReuseObserver(cancellation, "constant.enum.metadata"));
		var firstContext = new BindingContext(first);
		var enumeration = new EnumTypeSymbol("CancelEnum", [new EnumVariantSymbol("First", 1)], TypeSymbol.Int);
		firstContext.EnumTypes[enumeration.Name] = enumeration;
		var member = new MemberAccessExpressionSyntax(
			new TextSpan(0, 0), new IdentifierExpressionSyntax(new TextSpan(0, 0), enumeration.Name), "Max");
		Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.EvaluateEnumMetadata(enumeration, "Max", firstContext, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken).Value);

		var second = first.ApplyChanges(new QueryInputs());
		var secondContext = new BindingContext(second);
		var reused = new EnumTypeSymbol("CancelEnum", [new EnumVariantSymbol("First", 1)], TypeSymbol.Int);
		secondContext.EnumTypes[reused.Name] = reused;
		Assert.Throws<OperationCanceledException>(() =>
			ConstantExpressionEvaluator.EvaluateEnumMetadata(reused, "Max", secondContext,
				IntegerConstantPolicy.GlobalInitializer, cancellation.Token));
		Assert.True(second.GetFamilyStatistics("constant.enum.metadata").Reuses > 0);
		Assert.Equal(0, second.GetFamilyStatistics("constant.enum.metadata").Computations);
		GC.KeepAlive(firstContext);
		GC.KeepAlive(member);
	}

	/// <summary>
	/// Defaultability resource limits and external cancellation remain explicit
	/// failures rather than producing an eligible default plan.
	/// </summary>
	[Fact]
	public void DefaultabilityBudgetAndCancellationStayExternal()
	{
		var type = new StructTypeSymbol("BudgetDefault", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var exhausted = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(MaxWork: 0));
		var analyzer = new DefaultabilityAnalyzer(exhausted);
		Assert.Throws<QueryBudgetExceededException>(() =>
			analyzer.GetDefaultPlan(type, GeneralFormationContext.Instance, SafetyTier.Unsafe, cancellation: TestContext.Current.CancellationToken));

		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var canceled = new QuerySnapshot(new QueryInputs());
		var canceledAnalyzer = new DefaultabilityAnalyzer(canceled);
		Assert.Throws<OperationCanceledException>(() =>
			canceledAnalyzer.GetDefaultPlan(type, GeneralFormationContext.Instance, SafetyTier.Unsafe,
				cancellation: cancellation.Token));
		Assert.Equal(0, canceled.GetFamilyStatistics("type.defaultability").Computations);
	}
}
