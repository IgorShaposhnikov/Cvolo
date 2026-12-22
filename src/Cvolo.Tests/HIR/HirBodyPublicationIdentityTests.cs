using System.Reflection;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Resolution;
using Cvolo.Core.AST.Declarations;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Verifies immutable canonical body metadata, closed operation descriptors,
/// scope and source-map integrity, publication provenance and non-executable
/// recovery or dependent results.
/// </summary>
public sealed class HirBodyPublicationIdentityTests : CompilerTestBase
{
	private sealed record UnknownOperation(HirOperationId Id, HirOrigin Origin) : HirOperation(Id, Origin);

	[Fact]
	public void ConcreteBodyExposesCanonicalIdentityEnvironmentScopeAndCatalogMetadata()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(HirBodyStatus.ValidConcrete, body.Status);
		Assert.Empty(body.DiagnosticReferences);
		Assert.True(body.BodyInstanceId.Snapshot.IsSame(context.SnapshotRevision));
		Assert.True(body.BodyInstanceId.Ordinal >= 0);
		Assert.NotNull(body.EnvironmentId);
		Assert.True(body.EnvironmentId!.Snapshot.IsSame(context.SnapshotRevision));
		Assert.False(string.IsNullOrWhiteSpace(body.EnvironmentId.ResolutionKey));
		Assert.NotNull(body.DeclarationEnvironment);
		Assert.Equal(body.Substitution.Key, body.EnvironmentId.SubstitutionKey);
		Assert.Equal(body.Substitution.Key, body.DeclarationEnvironment!.Substitution.Key);
		Assert.NotNull(body.BodyOrigin);

		Assert.Equal(body.Signature.Parameters.Length, body.Parameters.Length);
		Assert.Equal(body.Parameters, body.ScopeTree[0].Parameters);
		Assert.Null(body.ScopeTree[0].Parent);
		Assert.Equal(body.Root.Id, body.ScopeTree[0].Region);
		Assert.Equal(body.ScopeTree.Length, body.ScopeTree.Select(scope => scope.Id).Distinct().Count());

		var localIds = body.Locals.Select(local => local.Id).ToHashSet();
		var scopedLocals = body.ScopeTree.SelectMany(scope => scope.Locals).ToArray();
		Assert.Equal(localIds.Count, scopedLocals.Length);
		Assert.Equal(localIds, scopedLocals.ToHashSet());
		for (var index = 0; index < body.Parameters.Length; index++)
		{
			Assert.Equal(new HirLocalId(body.Revision, index), body.Parameters[index]);
			Assert.True(body.Locals[index].IsParameter);
		}

		Assert.Equal(body.Operations.Length, body.SourceMap.Length);
		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			var entry = body.SourceMap[index];
			Assert.Equal(new HirSourceOriginId(body.Revision, index), entry.Id);
			Assert.Equal(operation.Id, entry.Operation);
			Assert.Same(operation.Origin, entry.Origin);
			Assert.Equal(entry.Id, operation.OriginId);
			Assert.True(HirOperationCatalog.TryGetDescriptor(operation.GetType(), out var descriptor));
			Assert.True(HirOperationCatalog.IsWellFormed(descriptor));
			Assert.Equal(descriptor.ResultCategory, operation.ValueCategory);
			Assert.Equal(descriptor.DischargePhase, operation.DischargePhase);
			Assert.Equal(descriptor.RequiredObligations, operation.RequiredObligations);
			Assert.NotEmpty(operation.RequiredObligations);
			Assert.Equal(body.AllowsUnsafe ? HirSafetyContext.CheckedUnsafe : HirSafetyContext.CheckedSafe,
				operation.SafetyContext);
		}

		var catalog = context.HirPublicationState;
		Assert.True(catalog.TryGetPublished(declaration, out var published));
		Assert.Same(body, published.Body);
		Assert.Equal(body.Signature.Callable, published.Identity.Callable);
		Assert.Equal(body.EnvironmentId, published.Identity.Environment);
		Assert.Same(body.Revision, published.Identity.Revision);

		var operationTypes = typeof(HirOperation).Assembly.GetTypes()
			.Where(type => !type.IsAbstract && type.IsSubclassOf(typeof(HirOperation))).ToArray();
		Assert.NotEmpty(operationTypes);
		Assert.All(operationTypes, type =>
		{
			Assert.True(HirOperationCatalog.TryGetDescriptor(type, out var descriptor), $"Missing descriptor for {type.Name}.");
			Assert.True(HirOperationCatalog.IsWellFormed(descriptor), $"Malformed descriptor for {type.Name}.");
		});
		Assert.False(HirOperationCatalog.TryGetDescriptor(typeof(UnknownOperation), out _));
	}

	[Fact]
	public void VerifierRejectsMissingMalformedOrMismatchedCanonicalMetadata()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var first = body.Operations[0];
		var differentSubstitution = new GenericSubstitutionIdentity(
		[
			new GenericParameterBinding("parameter:0", "argument:0", "T")
		], []);
		Assert.NotEqual(body.Substitution.Key, differentSubstitution.Key);

		Assert.False(HirVerifier.IsValid(body with { BodyInstanceId = new HirBodyInstanceId(context.SnapshotRevision, -1) }));
		Assert.False(HirVerifier.IsValid(body with { EnvironmentId = null }));
		Assert.False(HirVerifier.IsValid(body with { EnvironmentId = body.EnvironmentId! with { ResolutionKey = string.Empty } }));
		Assert.False(HirVerifier.IsValid(body with { EnvironmentId = body.EnvironmentId! with { SubstitutionKey = differentSubstitution.Key } }));
		Assert.False(HirVerifier.IsValid(body with { DeclarationEnvironment = body.DeclarationEnvironment! with { Substitution = differentSubstitution } }));
		Assert.False(HirVerifier.IsValid(body with { Substitution = differentSubstitution }));
		Assert.False(HirVerifier.IsValid(body with { Status = HirBodyStatus.Dependent }));
		Assert.False(HirVerifier.IsValid(body with { Status = HirBodyStatus.Recovery }));
		Assert.False(HirVerifier.IsValid(body with
		{
			DiagnosticReferences = [new HirRecoveryDiagnostic(body.Root.Origin, "CVL0001", "Retained binding error.")]
		}));
		Assert.False(HirVerifier.IsValid(body with { SourceMap = [] }));

		Assert.False(HirVerifier.IsValid(ReplaceOperation(body, first with { RequiredObligations = [] })));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(body, first with { SafetyContext = HirSafetyContext.Unset })));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(body, first with
		{
			SafetyContext = body.AllowsUnsafe ? HirSafetyContext.CheckedSafe : HirSafetyContext.CheckedUnsafe
		})));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(body, first with { ValueCategory = HirValueCategory.Unset })));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(body, first with { DischargePhase = HirDischargePhase.Unset })));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(body, first with { OriginId = new HirSourceOriginId(body.Revision, 99) })));
		Assert.False(HirVerifier.IsValid(body with
		{
			SourceMap = body.SourceMap.SetItem(0, body.SourceMap[0] with { Operation = new HirOperationId(body.Revision, 1) })
		}));

		var unknown = new UnknownOperation(first.Id, first.Origin)
		{
			ValueCategory = first.ValueCategory,
			SafetyContext = first.SafetyContext,
			RequiredObligations = first.RequiredObligations,
			DischargePhase = first.DischargePhase,
			OriginId = first.OriginId
		};
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(first.Id.Ordinal, unknown) }));

		Assert.True(HirOperationCatalog.TryGetDescriptor(first.GetType(), out var descriptor));
		Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { ResultCategory = HirValueCategory.Unset }));
		Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { RequiredObligations = [] }));
		Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { LoweringHandler = " " }));
		Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { StructuralVerifier = null! }));
		Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { MirConstructionRule = " " }));
		Assert.False(HirOperationCatalog.IsWellFormed(descriptor with { RequiredAnalysisObligation = "" }));
	}

	[Fact]
	public void VerifierRejectsDuplicateMissingForeignAndInconsistentIdentities()
	{
		var (_, firstContext) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var (_, secondContext) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var firstDeclaration = Assert.Single(firstContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var secondDeclaration = Assert.Single(secondContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var firstBody = Assert.IsType<HirBody>(firstContext.GetHirBody(firstDeclaration));
		var secondBody = Assert.IsType<HirBody>(secondContext.GetHirBody(secondDeclaration));
		Assert.True(HirVerifier.IsValid(firstBody));
		Assert.True(HirVerifier.IsValid(secondBody));
		Assert.NotEqual(firstBody.Revision, secondBody.Revision);

		Assert.False(HirVerifier.IsValid(firstBody with
		{
			Operations = firstBody.Operations.SetItem(firstBody.Operations.Length - 1, firstBody.Operations[0])
		}));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			Operations = firstBody.Operations.RemoveAt(firstBody.Operations.Length - 1)
		}));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			Locals = firstBody.Locals.SetItem(1, firstBody.Locals[1] with { Id = firstBody.Locals[0].Id })
		}));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			Root = firstBody.Root with { Id = new HirRegionId(firstBody.Revision, 1) }
		}));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			Root = firstBody.Root with { Id = new HirRegionId(new HirBodyRevision(), 0) }
		}));

		var root = firstBody.ScopeTree[0];
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			ScopeTree = firstBody.ScopeTree.SetItem(0, root with { Parent = root.Id })
		}));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			ScopeTree = firstBody.ScopeTree.SetItem(0, root with { Locals = [.. root.Locals, root.Locals[0]] })
		}));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			ScopeTree = firstBody.ScopeTree.SetItem(0, root with { Locals = root.Locals.RemoveAt(root.Locals.Length - 1) })
		}));
		Assert.False(HirVerifier.IsValid(firstBody with { ScopeTree = [] }));
		Assert.False(HirVerifier.IsValid(firstBody with { Parameters = [] }));

		var localOperation = firstBody.Operations.First(operation => operation is HirLocalPlace or HirDeclaration);
		HirOperation foreignLocal = localOperation switch
		{
			HirLocalPlace place => place with { Local = secondBody.Locals[0].Id },
			HirDeclaration declaration => declaration with { Local = secondBody.Locals[0].Id },
			_ => throw new InvalidOperationException("Unexpected local operation.")
		};
		Assert.False(HirVerifier.IsValid(ReplaceOperation(firstBody, foreignLocal)));
		Assert.False(HirVerifier.IsValid(firstBody with
		{
			SourceMap = firstBody.SourceMap.SetItem(0, firstBody.SourceMap[0] with { Origin = secondBody.Root.Origin })
		}));

		var (_, firstForeachContext) = AnalyzeProject("ForEach/BoundStructuralForeach.cvl");
		var (_, secondForeachContext) = AnalyzeProject("ForEach/BoundStructuralForeach.cvl");
		var firstForeachDeclaration = Assert.Single(firstForeachContext.DeclaredFunctionSymbols.Keys,
			candidate => candidate.Name == "SumBoundStructuralForeach");
		var secondForeachDeclaration = Assert.Single(secondForeachContext.DeclaredFunctionSymbols.Keys,
			candidate => candidate.Name == "SumBoundStructuralForeach");
		var firstForeach = Assert.IsType<HirBody>(firstForeachContext.GetHirBody(firstForeachDeclaration));
		var secondForeach = Assert.IsType<HirBody>(secondForeachContext.GetHirBody(secondForeachDeclaration));
		var loop = Assert.Single(firstForeach.Operations.OfType<HirForeach>());
		Assert.False(HirVerifier.IsValid(ReplaceOperation(firstForeach, loop with { LoopScope = secondForeach.Root.Id })));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(firstForeach, loop with { LoopScope = firstForeach.Root.Id })));
		Assert.False(HirVerifier.IsValid(ReplaceOperation(firstForeach, loop with { Body = secondForeach.Root })));
	}

	[Fact]
	public void GeneratedAndSpecializedBodiesRetainDistinctImmutablePublicationIdentity()
	{
		var (_, lambdaContext) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(lambdaContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, lambdaContext.Diagnostics.Diagnostics));
		var lambdaDeclaration = Assert.Single(lambdaContext.DeclaredFunctionSymbols.Keys,
			candidate => candidate.Name == "NoCapture");
		var lambdaBody = Assert.IsType<HirBody>(lambdaContext.GetHirBody(lambdaDeclaration));
		Assert.True(HirVerifier.IsValid(lambdaBody));
		var lambda = Assert.Single(lambdaBody.Operations.OfType<HirLambda>());
		var implementation = lambda.Implementation;
		Assert.True(HirVerifier.IsValid(implementation));
		var request = Assert.Single(lambdaBody.GeneratedBodyRequests);
		Assert.Equal(implementation.BodyInstanceId, request.InstanceId);
		Assert.NotEqual(lambdaBody.BodyInstanceId, implementation.BodyInstanceId);
		Assert.Equal(implementation.Signature.Callable, request.Callable);
		Assert.Equal(HirGeneratedPurpose.LambdaBody, request.Purpose);
		Assert.Equal(HirGeneratedRole.ClosureBody, request.Role);
		Assert.Same(implementation.LambdaOrigin, request.Origin);
		Assert.Equal(lambdaBody.EnvironmentId, implementation.EnvironmentId);
		Assert.NotSame(lambdaBody.Revision, implementation.Revision);
		Assert.Equal(lambdaBody.DeclarationEnvironment, implementation.DeclarationEnvironment);

		var (_, constructorContext) = AnalyzeProject("Generics/GenericConstructor.cvl");
		Assert.False(constructorContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, constructorContext.Diagnostics.Diagnostics));
		var constructor = Assert.Single(constructorContext.MonomorphizedExtensionDecls.OfType<ConstructorDeclarationSyntax>());
		var constructorBody = Assert.IsType<HirBody>(constructorContext.GetHirBody(constructor));
		Assert.True(HirVerifier.IsValid(constructorBody));
		Assert.Equal(HirBodyStatus.ValidConcrete, constructorBody.Status);
		Assert.Equal(constructorBody.Substitution.Key, constructorBody.EnvironmentId!.SubstitutionKey);

		var (_, specializationContext) = AnalyzeProject("Generics/BoundGenericBodies.cvl");
		Assert.False(specializationContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, specializationContext.Diagnostics.Diagnostics));
		var callerDeclaration = Assert.Single(specializationContext.DeclaredFunctionSymbols.Keys,
			candidate => candidate.Name == "Calculate");
		var callerBody = Assert.IsType<HirBody>(specializationContext.GetHirBody(callerDeclaration));
		var call = callerBody.Operations.OfType<HirCall>().First();
		var specializedDeclaration = Assert.Single(specializationContext.MonomorphizedFunctionDecls,
			candidate => specializationContext.GetSelectedCallableIdentity(
				specializationContext.GetGeneratedFunctionSymbol(candidate)).Equals(call.Signature.Callable));
		var specializedBody = Assert.IsType<HirBody>(specializationContext.GetHirBody(specializedDeclaration));
		Assert.True(HirVerifier.IsValid(specializedBody));
		Assert.NotEqual(callerBody.BodyInstanceId, specializedBody.BodyInstanceId);
		Assert.Equal(specializedBody.Substitution.Key, specializedBody.EnvironmentId!.SubstitutionKey);
		Assert.Equal(specializedBody.Substitution.Key, specializedBody.DeclarationEnvironment!.Substitution.Key);
		Assert.NotSame(callerBody.Revision, specializedBody.Revision);

		var (_, secondContext) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var secondDeclaration = Assert.Single(secondContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var secondBody = Assert.IsType<HirBody>(secondContext.GetHirBody(secondDeclaration));
		var remapped = Assert.IsType<HirWrittenOrigin>(lambdaBody.SourceExtent!.Remap(
			lambdaContext.SnapshotRevision, secondContext.SnapshotRevision));
		Assert.True(remapped.Revision.IsSame(secondContext.SnapshotRevision));
		Assert.NotEqual(lambdaBody.BodyInstanceId, secondBody.BodyInstanceId);
		Assert.NotEqual(lambdaBody.EnvironmentId, secondBody.EnvironmentId);
		Assert.Same(lambdaBody.EnvironmentId, lambdaContext.GetHirBody(lambdaDeclaration)!.EnvironmentId);
		Assert.Equal(lambdaBody.BodyInstanceId, lambdaBody.BodyInstanceId);
	}

	[Fact]
	public void RecoveryAndDependentResultsRemainNonExecutableAndProjectionsAreProvenanced()
	{
		var (units, context) = AnalyzeProject("Generics/BoundRecoveryBodies.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		var unit = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<Cvolo.Core.AST.Base.CompilationUnitSyntax>>(units),
			candidate => Path.GetFileName(candidate.Context.FilePath) == "BoundRecoveryBodies.cvl");
		var declarations = unit.Members.OfType<FunctionDeclarationSyntax>().ToDictionary(function => function.Name);
		var recovery = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declarations["InvalidBoundBody"]));
		Assert.Equal(HirBodyStatus.Recovery, recovery.Status);
		Assert.NotEmpty(recovery.Diagnostics);
		Assert.Null(context.GetHirBody(declarations["InvalidBoundBody"]));
		Assert.False(context.HirPublicationState.Contains(declarations["InvalidBoundBody"]));

		var dependent = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declarations["BoundRecoveryIdentity"]));
		Assert.Equal(HirBodyStatus.Dependent, dependent.Status);
		Assert.Null(context.GetHirBody(declarations["BoundRecoveryIdentity"]));
		Assert.False(context.HirPublicationState.Contains(declarations["BoundRecoveryIdentity"]));

		Assert.False(typeof(HirUnavailableBody).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.Any(property => property.PropertyType == typeof(HirBody) || property.PropertyType == typeof(HirOperation)
				|| property.PropertyType == typeof(System.Collections.Generic.IEnumerable<HirOperation>)));

		var validBody = Assert.IsType<HirBody>(context.GetHirBody(declarations["ValidBoundBody"]));
		Assert.Equal(HirBodyStatus.ValidConcrete, validBody.Status);
		Assert.True(context.HirPublicationState.TryGetPublished(declarations["ValidBoundBody"], out var publishedValid));
		Assert.Same(validBody, publishedValid.Body);
		var mainBody = Assert.IsType<HirBody>(context.GetHirBody(declarations["main"]));
		Assert.True(context.HirPublicationState.TryGetPublished(declarations["main"], out var publishedMain));
		Assert.Same(mainBody, publishedMain.Body);
		Assert.Equal(mainBody.Signature.Callable, publishedMain.Identity.Callable);
		Assert.Equal(mainBody.EnvironmentId, publishedMain.Identity.Environment);
		Assert.Same(mainBody.Revision, publishedMain.Identity.Revision);
		var callSyntax = Assert.Single(context.ResolvedCalls.Keys, call =>
			call.Span.Start >= declarations["main"].Span.Start && call.FunctionName == "ValidBoundBody");
		var projected = context.GetHirCall(callSyntax);
		Assert.NotNull(projected);
		Assert.Same(mainBody.GetOperation(projected!.Id), projected);
		Assert.Same(publishedMain.Body.GetOperation(projected.Id), projected);

		var contextFields = typeof(BindingContext).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		Assert.DoesNotContain(contextFields, field => field.Name is "_hirBodies" or "_hirCalls");
		var publicationField = Assert.Single(contextFields, field => field.Name == "_hirPublications");
		Assert.Equal(typeof(HirPublicationCatalog), publicationField.FieldType);
		Assert.Null(typeof(BindingContext).GetProperty("HirBodies", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
	}

	private static HirBody ReplaceOperation(HirBody body, HirOperation operation)
	{
		return body with { Operations = body.Operations.SetItem(operation.Id.Ordinal, operation) };
	}
}
