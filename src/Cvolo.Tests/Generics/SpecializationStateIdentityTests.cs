using Cvolo.Analysis;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Ensures that specialization body states belong to the bound callable rather
/// than its linkage spelling, and that actual generated bodies retain their symbols.
/// </summary>
public sealed class SpecializationStateIdentityTests : CompilerTestBase
{
	/// <summary>
	/// A rejected callable must not inherit the readiness of another callable merely
	/// because their emitted names coincide. A name-only compatibility query cannot
	/// uniquely identify either state in this fault-injection scenario.
	/// </summary>
	[Fact]
	public void EqualLinkageNamesDoNotShareBodyState()
	{
		var context = new BindingContext();
		var first = new FunctionSymbol("Shared.Read<int>", TypeSymbol.Int, []);
		var second = new FunctionSymbol(first.Name, TypeSymbol.Int, []);

		context.SetMonomorphizationState(first, MonomorphizationState.Ready);
		Assert.Equal(MonomorphizationState.Absent, context.GetMonomorphizationState(second));

		context.SetMonomorphizationState(second, MonomorphizationState.Rejected);
		Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(first));
		Assert.Equal(MonomorphizationState.Rejected, context.GetMonomorphizationState(second));
		Assert.False(context.IsMonomorphizationReady(first.Name));
		Assert.False(context.MonomorphizationStates.ContainsKey(first.Name));
	}

	/// <summary>
	/// Explicitly and alias-instantiated calls share the same validated symbol
	/// retained by the generated declaration, not an independently reconstructed
	/// name-keyed record.
	/// </summary>
	[Fact]
	public void GeneratedFreeFunctionsRetainTheirValidatedSymbols()
	{
		var (_, context) = AnalyzeProject("Generics/QualifiedSpecializationIdentity");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		foreach (var name in new[] { "Alpha.Read<int>", "Beta.Read<int>" })
		{
			var declaration = Assert.Single(context.MonomorphizedFunctionDecls.Where(decl => decl.Name == name));
			var symbol = context.GetGeneratedFunctionSymbol(declaration);

			Assert.Same(context.MonomorphizedFunctions[name], symbol);
			Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(symbol));
		}
	}

	/// <summary>
	/// A recursive caller may observe a provisional signature, but a state query
	/// must observe the later completion or rejection rather than its prior answer.
	/// </summary>
	[Theory]
	[InlineData(MonomorphizationState.Ready)]
	[InlineData(MonomorphizationState.Rejected)]
	public void SpecializationStateQueryTracksCompletion(MonomorphizationState finalState)
	{
		var context = new BindingContext();
		var symbol = new FunctionSymbol("Query.Read<int>", TypeSymbol.Int, []);
		Assert.Equal(MonomorphizationState.Absent, context.GetMonomorphizationState(symbol));

		context.SetMonomorphizationState(symbol, MonomorphizationState.Pending);
		Assert.Equal(MonomorphizationState.Pending, context.GetMonomorphizationState(symbol));
		var before = context.SemanticQueries.GetFamilyStatistics("specialization.state");
		Assert.Equal(MonomorphizationState.Pending, context.GetMonomorphizationState(symbol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("specialization.state").Hits > before.Hits);

		context.SetMonomorphizationState(symbol, finalState);
		Assert.Equal(finalState, context.GetMonomorphizationState(symbol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("specialization.state").Computations > before.Computations);
		Assert.Equal(finalState == MonomorphizationState.Ready, context.IsMonomorphizationReady(symbol.Name));
	}
	/// <summary>
	/// Deferred method bodies must preserve the originating demand chain, including
	/// recursive calls that each produce a new concrete generic argument.
	/// </summary>
	[Fact]
	public void ExpandingDeferredMethodDemandIsBounded()
	{
		var (_, context) = AnalyzeProject("Generics/Templates/ExpandingDeferredMethodDemandFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == Cvolo.Core.Diagnostics.DiagnosticIds.GenericSpecializationBudgetExceeded);
		var expanding = context.MonomorphizationStates.Where(entry => entry.Key.StartsWith("Box.Expand<", StringComparison.Ordinal)).ToArray();
		Assert.NotEmpty(expanding);
		Assert.All(expanding, entry => Assert.Equal(MonomorphizationState.Rejected, entry.Value));
		Assert.Equal(MonomorphizationState.Rejected, context.MonomorphizationStates["InvokeExpand<int>"]);
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates["Identity<int>"]);
		Assert.DoesNotContain(context.MonomorphizationStates.Values, state => state == MonomorphizationState.Pending);

		foreach (var declaration in context.MonomorphizedFunctionDecls.Cast<Cvolo.Core.AST.Base.SyntaxNode>().Concat(context.MonomorphizedExtensionDecls))
		{
			var symbol = context.GetGeneratedFunctionSymbol(declaration);
			if (context.GetMonomorphizationState(symbol) != MonomorphizationState.Rejected)
				continue;

			Assert.Null(context.GetHirBody(declaration));
			var rejected = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(HirUnavailableBodyKind.RejectedSpecialization, rejected.Kind);
		}
	}

	/// <summary>
	/// Finite mutual recursion between deferred method bodies needs one instance
	/// per concrete signature and does not inherit rejection from unrelated demands.
	/// </summary>
	[Fact]
	public void FiniteDeferredRecursionRetainsReadyInstances()
	{
		const string file = "Generics/Templates/FiniteDeferredRecursion.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		foreach (var name in new[] { "Box.Even<int>", "Box.Odd<int>" })
		{
			var symbol = context.MonomorphizedFunctions[name];
			Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(symbol));
			Assert.Single(context.MonomorphizedExtensionDecls.Where(declaration => ReferenceEquals(context.GetGeneratedFunctionSymbol(declaration), symbol)));
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FiniteDeferredRecursionExecutes(string optimization)
	{
		const string file = "Generics/Templates/FiniteDeferredRecursion.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("FiniteDeferredRecursion", "Generics/Templates");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Detailed lifecycle facts remain separately observable while compatibility projections
	/// preserve the established five-state vocabulary and state-query invalidation semantics.
	/// </summary>
	[Fact]
	public void LifecyclePublishesPerFactStatesWithCompatibilityProjection()
	{
		var context = new BindingContext();
		var symbol = new FunctionSymbol("Lifecycle.Read<int>", TypeSymbol.Int, []);
		var expected = new (MonomorphizationState Detailed, MonomorphizationState Compatible)[]
		{
			(MonomorphizationState.DefinitionRegistered, MonomorphizationState.Pending),
			(MonomorphizationState.SignatureComputing, MonomorphizationState.Pending),
			(MonomorphizationState.SignatureReady, MonomorphizationState.Pending),
			(MonomorphizationState.BodyComputing, MonomorphizationState.Pending),
			(MonomorphizationState.BodyBound, MonomorphizationState.Ready),
			(MonomorphizationState.Verified, MonomorphizationState.Ready),
			(MonomorphizationState.Failed, MonomorphizationState.Rejected),
			(MonomorphizationState.Cancelled, MonomorphizationState.Invalidated),
		};

		using var capture = context.SemanticQueries.BeginReadCapture();
		foreach (var (detailed, compatible) in expected)
		{
			context.SetMonomorphizationState(symbol, detailed);
			Assert.Equal(detailed, context.GetSpecializationLifecycle(symbol));
			Assert.Equal(compatible, context.GetMonomorphizationState(symbol));
		}

		var reads = capture.Complete();
		Assert.Contains(reads, read => read.Key is Cvolo.Analysis.Queries.QueryRequest { Name: "specialization.state" });
	}

	/// <summary>
	/// A cancelled instance is removed from the semantic and name caches so a later demand
	/// can register the same canonical instance without a duplicate-add failure.
	/// </summary>
	[Fact]
	public void CancelledCacheEntryIsDiscardedBeforeRetry()
	{
		var context = new BindingContext();
		var key = TypeIdentity.Constructed(TypeIdentity.NewDeclaration(), [TypeSymbol.Int]);
		var first = new FunctionSymbol("Cancel.Read<int>", TypeSymbol.Int, []);
		context.SetMonomorphizationState(first, MonomorphizationState.DefinitionRegistered);
		context.RegisterFunctionSpecialization(key, first);
		context.SetMonomorphizationState(first, MonomorphizationState.Cancelled);

		var template = new Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax(
			default, "int", "Read", ["T"], [], new Cvolo.Core.AST.Statements.BlockStatementSyntax(default, []));
		Assert.False(context.TryGetFunctionSpecialization(key, first.Name, template, out _));
		Assert.Equal(MonomorphizationState.Cancelled, context.GetSpecializationLifecycle(first));
		Assert.Equal(MonomorphizationState.Invalidated, context.GetMonomorphizationState(first));
		Assert.False(context.MonomorphizedFunctions.ContainsKey(first.Name));

		var other = new FunctionSymbol("Cancel.Read<int>", TypeSymbol.Int, []);
		context.RegisterFunctionSpecialization(key, other);
		Assert.Same(other, context.MonomorphizedFunctions[other.Name]);
		Assert.Throws<InvalidOperationException>(() => context.RegisterFunctionSpecialization(key, first));
	}

	/// <summary>
	/// A cancelled body validation rolls back the provisional publication and a later
	/// demand retries into a verified single instance without duplicate registration.
	/// </summary>
	[Fact]
	public void CancellationAndFailureIsolation()
	{
		var (units, context) = AnalyzeProject("Generics/FunctionGenericDefaultCall.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var template = context.GenericFunctionTemplates["Identity"];
		var call = FindCall(units!);
		var scope = new SymbolTable(context.Globals);
		var interfaces = new InterfaceConformance(context);
		var instantiator = new GenericFunctionInstantiator(context, interfaces,
			new ProtocolConformance(context, interfaces), new ProtocolDefaultMaterializer(context), (_, _, _) => { });
		var typeArguments = new TypeSymbol[] { TypeSymbol.Bool, context.StructTypes["MallocAllocator"] };

		FunctionSymbol? cancelled = null;
		var cancel = true;
		context.SpecializationBodyValidationObserver = symbol =>
		{
			if (cancel)
			{
				cancelled = symbol;
				throw new OperationCanceledException();
			}
		};

		var first = instantiator.PrepareGenericFunction(template, typeArguments, "Identity", call, scope);
		Assert.NotNull(first.Symbol);
		Assert.Throws<OperationCanceledException>(() => instantiator.CommitGenericFunction(first));
		Assert.Same(first.Symbol, cancelled);
		Assert.Equal(MonomorphizationState.Cancelled, context.GetSpecializationLifecycle(cancelled!));
		Assert.Equal(MonomorphizationState.Invalidated, context.GetMonomorphizationState(cancelled!));
		Assert.DoesNotContain(cancelled!.Name, context.MonomorphizedFunctions.Keys);

		cancel = false;
		var second = instantiator.PrepareGenericFunction(template, typeArguments, "Identity", call, scope);
		Assert.NotNull(second.Symbol);
		Assert.NotSame(first.Symbol, second.Symbol);
		var committed = instantiator.CommitGenericFunction(second);
		Assert.Same(second.Symbol, committed);
		Assert.Equal(MonomorphizationState.BodyBound, context.GetSpecializationLifecycle(committed!));
		context.PromoteValidatedSpecializations();
		Assert.Equal(MonomorphizationState.Verified, context.GetSpecializationLifecycle(committed!));
		Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(committed!));
		Assert.Same(committed, context.MonomorphizedFunctions[committed!.Name]);
		Assert.Single(context.MonomorphizedFunctionDecls.Where(declaration => declaration.Name == committed.Name));
	}

	private static CallExpressionSyntax FindCall(IReadOnlyList<Cvolo.Core.AST.Base.CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			var pending = new Stack<SyntaxNode>();
			pending.Push(unit);
			while (pending.TryPop(out var node))
			{
				if (node is CallExpressionSyntax call && call.FunctionName == "Identity")
					return call;

				foreach (var child in node.GetChildren())
					pending.Push(child);
			}
		}

		throw new InvalidOperationException("No call expression was found in the fixture.");
	}

	[Fact]
	public void SemanticSpecializationCacheUsesTypeIdentityKeyNotLinkageName()
	{
		var context = new BindingContext();
		var firstKey = TypeIdentity.Constructed(TypeIdentity.NewDeclaration(), [TypeSymbol.Int]);
		var secondKey = TypeIdentity.Constructed(TypeIdentity.NewDeclaration(), [TypeSymbol.Int]);
		var first = new FunctionSymbol("First.Read<int>", TypeSymbol.Int, []);
		var second = new FunctionSymbol("Second.Read<int>", TypeSymbol.Int, []);
		context.RegisterFunctionSpecialization(firstKey, first);
		context.RegisterFunctionSpecialization(secondKey, second);

		var template = new Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax(
			default, "int", "Read", ["T"], [], new Cvolo.Core.AST.Statements.BlockStatementSyntax(default, []));
		Assert.True(context.TryGetFunctionSpecialization(firstKey, "UnrelatedName<int>", template, out var selectedFirst));
		Assert.Same(first, selectedFirst);
		Assert.True(context.TryGetFunctionSpecialization(secondKey, "UnrelatedName<int>", template, out var selectedSecond));
		Assert.Same(second, selectedSecond);
		Assert.NotSame(selectedFirst, selectedSecond);
	}

	/// <summary>
	/// A failed callee invalidates its verified caller before module verification can admit it.
	/// </summary>
	[Fact]
	public void FailedDependencyInvalidatesCallerBeforeVerifiedModule()
	{
		var (_, context) = AnalyzeProject("Generics/Templates/ExpandingDeferredMethodDemandFail.cvl");
		var caller = context.MonomorphizedFunctions["InvokeExpand<int>"];
		context.SetMonomorphizationState(caller, MonomorphizationState.Verified);
		Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(caller));

		context.RejectSpecializationsWithFailedDependencies();
		Assert.Equal(MonomorphizationState.Rejected, context.GetMonomorphizationState(caller));
		Assert.True(MonomorphizationStateProjection.IsFailed(context.GetSpecializationLifecycle(caller)));
	}

	/// <summary>
	/// Finite recursive generic signatures are published independently from their
	/// bodies so mutual calls can resolve against ready instances exactly once.
	/// </summary>
	[Fact]
	public void GenericFunctionRecursiveSignature()
	{
		var (_, context) = AnalyzeProject("Generics/Templates/FiniteDeferredRecursion.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates["Box.Even<int>"]);
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates["Box.Odd<int>"]);
		Assert.Single(context.MonomorphizedExtensionDecls,
			declaration => context.GetGeneratedFunctionSymbol(declaration).Name == "Box.Even<int>");
		Assert.Single(context.MonomorphizedExtensionDecls,
			declaration => context.GetGeneratedFunctionSymbol(declaration).Name == "Box.Odd<int>");
	}

	/// <summary>
	/// Expanding recursive type demand is bounded with the deterministic budget
	/// diagnostic while unrelated finite instances remain ready.
	/// </summary>
	[Fact]
	public void RecursiveGenericTypeDemand()
	{
		var (_, context) = AnalyzeProject("Generics/Templates/ExpandingDeferredMethodDemandFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics,
			diagnostic => diagnostic.Id == Cvolo.Core.Diagnostics.DiagnosticIds.GenericSpecializationBudgetExceeded);
		Assert.Equal(MonomorphizationState.Rejected, context.MonomorphizationStates["InvokeExpand<int>"]);
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates["Identity<int>"]);
		Assert.DoesNotContain(context.MonomorphizationStates.Values, state => state == MonomorphizationState.Pending);
	}

}
