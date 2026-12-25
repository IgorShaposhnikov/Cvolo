using System.Reflection;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Verifies the machine-checkable source-kind and generated-body coverage
/// ledger, explicit unknown-kind dispatch failure, and retirement ownership
/// of every executable resolved map.
/// </summary>
public sealed class HirSyntaxInventoryTests : CompilerTestBase
{
	private sealed class UnknownSyntaxNode(TextSpan span) : SyntaxNode(span)
	{
		public override SyntaxKind Kind => (SyntaxKind)int.MaxValue;

		public override IEnumerable<SyntaxNode> GetChildren() => [];
	}

	[Fact]
	public void ManifestCoversEverySyntaxKindAndConcreteSyntaxClassExactlyOnce()
	{
		var entries = HirSyntaxCoverageManifest.SyntaxKinds;
		Assert.NotEmpty(entries);
		Assert.Equal(entries.Length, entries.Select(entry => entry.Kind).Distinct().Count());
		Assert.Equal(
			Enum.GetValues<SyntaxKind>().OrderBy(kind => kind).ToArray(),
			entries.Select(entry => entry.Kind).OrderBy(kind => kind).ToArray());

		var concreteTypes = typeof(SyntaxNode).Assembly.GetTypes()
			.Where(type => !type.IsAbstract && typeof(SyntaxNode).IsAssignableFrom(type))
			.OrderBy(type => type.FullName, StringComparer.Ordinal)
			.ToArray();
		Assert.NotEmpty(concreteTypes);
		var listed = entries.SelectMany(entry => entry.SyntaxTypes).ToArray();
		Assert.Equal(listed.Length, listed.Distinct().Count());
		Assert.Equal(concreteTypes, listed.OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray());

		Assert.Equal(
			new[] { SyntaxKind.VariableAssignment, SyntaxKind.ExposeUsingDirective }.OrderBy(kind => kind).ToArray(),
			entries.Where(entry => entry.SyntaxTypes.IsEmpty).Select(entry => entry.Kind).OrderBy(kind => kind).ToArray());
	}

	[Fact]
	public void ManifestRowsDeclareCompleteProducerLoweringVerifierFixtureAndNegativeEvidence()
	{
		foreach (var entry in HirSyntaxCoverageManifest.SyntaxKinds)
		{
			Assert.True(Enum.IsDefined(entry.Role), $"Unknown role for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.Producer), $"Missing producer for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.Operation), $"Missing operation for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.Consumer), $"Missing consumer for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.MirLowering), $"Missing MIR lowering for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.VerifierRule), $"Missing verifier rule for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.PositiveFixture), $"Missing fixture for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.NegativeTest), $"Missing negative test for {entry.Kind}.");
			Assert.True(File.Exists(Cvolo.Tests.Shared.TestCases.PathOf(entry.PositiveFixture)),
				$"Missing fixture '{entry.PositiveFixture}' for {entry.Kind}.");
			AssertNegativeTestExists(entry.NegativeTest);
		}
	}

	[Fact]
	public void UnknownSyntaxKindFailsExplicitExecutableDispatch()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var builder = new ScalarHirBuilder(context, "SyntheticUnknownKind.cvl");
		var unknown = new UnknownSyntaxNode(new TextSpan(0, 1));
		var error = Assert.Throws<InvalidOperationException>(() => builder.BindStatement(unknown));
		Assert.Contains("unknown SyntaxKind", error.Message, StringComparison.Ordinal);
		Assert.Contains("BindStatement", error.Message, StringComparison.Ordinal);
		Assert.Contains(nameof(UnknownSyntaxNode), error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void GeneratedBodyLedgerCoversAllGeneratedBoundaries()
	{
		var entries = HirGeneratedBodyLedger.Entries;
		Assert.Equal(
			Enum.GetValues<HirGeneratedBodyKind>().OrderBy(kind => kind).ToArray(),
			entries.Select(entry => entry.Kind).OrderBy(kind => kind).ToArray());
		Assert.Equal(entries.Length, entries.Select(entry => entry.Kind).Distinct().Count());
		foreach (var entry in entries)
		{
			Assert.False(string.IsNullOrWhiteSpace(entry.Producer), $"Missing producer for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.Operation), $"Missing operation for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.Consumer), $"Missing consumer for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.MirLowering), $"Missing MIR lowering for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.VerifierRule), $"Missing verifier rule for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.PositiveFixture), $"Missing fixture for {entry.Kind}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.NegativeTest), $"Missing negative test for {entry.Kind}.");
			Assert.True(File.Exists(Cvolo.Tests.Shared.TestCases.PathOf(entry.PositiveFixture)),
				$"Missing fixture '{entry.PositiveFixture}' for {entry.Kind}.");
			AssertNegativeTestExists(entry.NegativeTest);
			if (entry.Purpose is not null || entry.Role is not null)
			{
				Assert.True(entry.Purpose is not null && Enum.IsDefined(entry.Purpose.Value), $"Missing purpose for {entry.Kind}.");
				Assert.True(entry.Role is not null && Enum.IsDefined(entry.Role.Value), $"Missing role for {entry.Kind}.");
			}
		}

		var (_, constructorContext) = AnalyzeProject("Generics/GenericConstructor.cvl");
		Assert.False(constructorContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, constructorContext.Diagnostics.Diagnostics));
		var generatedConstructor = Assert.Single(constructorContext.MonomorphizedExtensionDecls.OfType<ConstructorDeclarationSyntax>());
		var constructorBody = Assert.IsType<HirBody>(constructorContext.GetHirBody(generatedConstructor));
		Assert.NotNull(constructorBody.ConstructorOwner);
		Assert.True(ContainsGeneratedOrigin(constructorBody.Root.Origin,
			HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody));

		var (_, destructorContext) = AnalyzeProject("Generics/BoundGeneratedDestructor.cvl");
		Assert.False(destructorContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, destructorContext.Diagnostics.Diagnostics));
		var generatedDestructor = Assert.Single(destructorContext.MonomorphizedExtensionDecls.OfType<FunctionDeclarationSyntax>(),
			declaration => destructorContext.Destructors.Values.Any(symbol =>
				ReferenceEquals(symbol, destructorContext.GetGeneratedFunctionSymbol(declaration))));
		var destructorBody = Assert.IsType<HirBody>(destructorContext.GetHirBody(generatedDestructor));
		Assert.NotNull(destructorBody.DestructorOwner);
		Assert.True(ContainsGeneratedOrigin(destructorBody.Root.Origin,
			HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody));

		var (operatorUnits, operatorContext) = AnalyzeProject("BinaryBinding/Operators/BoundOperatorBody.cvl");
		Assert.False(operatorContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, operatorContext.Diagnostics.Diagnostics));
		var operatorExtension = Assert.Single(SingleUnit(operatorUnits!, "BoundOperatorBody.cvl").Members.OfType<ExtensionDeclarationSyntax>());
		Assert.NotEmpty(operatorExtension.Operators);
		foreach (var declaration in operatorExtension.Operators)
		{
			var body = Assert.IsType<HirBody>(operatorContext.GetHirBody(declaration));
			Assert.True(ContainsGeneratedOrigin(body.Root.Origin,
				HirGeneratedPurpose.OperatorBody, HirGeneratedRole.OperatorBody));
		}

		var (_, lambdaContext) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(lambdaContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, lambdaContext.Diagnostics.Diagnostics));
		var lambdaImplementations = lambdaContext.DeclaredFunctionSymbols.Keys
			.Select(declaration => lambdaContext.GetHirBody(declaration))
			.OfType<HirBody>()
			.SelectMany(body => body.Operations.OfType<HirLambda>())
			.Select(lambda => lambda.Implementation)
			.ToArray();
		Assert.NotEmpty(lambdaImplementations);
		Assert.All(lambdaImplementations, implementation =>
		{
			Assert.True(HirVerifier.IsValid(implementation));
			Assert.True(ContainsGeneratedOrigin(implementation.LambdaOrigin,
				HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody));
		});

		var (_, delegateContext) = AnalyzeProject("Delegates/BoundDelegateCalls.cvl");
		Assert.False(delegateContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, delegateContext.Diagnostics.Diagnostics));
		var delegateDeclaration = Assert.Single(delegateContext.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var delegateBody = Assert.IsType<HirBody>(delegateContext.GetHirBody(delegateDeclaration));
		var creation = Assert.Single(delegateBody.Operations.OfType<HirFunctionDelegate>());
		Assert.NotNull(creation.Thunk.ForwardingThunk);
		Assert.True(HirOrigin.IsGeneratedFrom(creation.Thunk.Root.Origin, creation.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));

		var (globalUnits, globalContext) = AnalyzeProject("Objects/BoundGlobalPlaces.cvl");
		Assert.False(globalContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, globalContext.Diagnostics.Diagnostics));
		var globalDeclaration = Assert.Single(Descendants<GlobalVariableDeclarationSyntax>(SingleUnit(globalUnits!, "BoundGlobalPlaces.cvl")));
		var initializer = Assert.IsType<HirGlobalInitializer>(globalContext.GetHirGlobalInitializer(globalDeclaration));
		Assert.True(ContainsGeneratedOrigin(initializer.Origin,
			HirGeneratedPurpose.GlobalInitializer, HirGeneratedRole.StaticInitializer));

		var (exportUnits, exportContext) = AnalyzeProject("ExposeExtern/ExposeLinkage.cvl");
		Assert.False(exportContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, exportContext.Diagnostics.Diagnostics));
		var exported = Descendants<ExposeExternBlockSyntax>(SingleUnit(exportUnits!, "ExposeLinkage.cvl")).SelectMany(block => block.Functions).ToArray();
		Assert.NotEmpty(exported);
		Assert.All(exported, declaration =>
		{
			var body = Assert.IsType<HirBody>(exportContext.GetHirBody(declaration));
			Assert.NotNull(body.NativeExport);
		});

		var (_, specializationContext) = AnalyzeProject("Generics/BoundGenericBodies.cvl");
		Assert.False(specializationContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, specializationContext.Diagnostics.Diagnostics));
		var specializations = specializationContext.MonomorphizedFunctionDecls.Cast<SyntaxNode>()
			.Concat(specializationContext.MonomorphizedExtensionDecls)
			.ToArray();
		Assert.NotEmpty(specializations);
		Assert.Contains(specializations, declaration => specializationContext.GetHirBodyResult(declaration) is HirConcreteBody);

		var (_, cleanupContext) = AnalyzeProject("BinaryBinding/Operators/BoundOperatorBody.cvl");
		var cleanupBody = Assert.IsType<HirBody>(cleanupContext.GetHirBody(
			Assert.Single(cleanupContext.DeclaredFunctionSymbols.Keys, function => function.Name == "CheckEnums")));
		Assert.NotEmpty(cleanupBody.Operations.OfType<HirDiscard>());
	}

	[Fact]
	public void ResolvedMapsAreEnumeratedWithExplicitRetirementGate()
	{
		var entries = HirResolvedMapLedger.Entries;
		Assert.NotEmpty(entries);
		Assert.Equal(entries.Length, entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count());
		var properties = typeof(BindingContext).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.Select(property => property.Name)
			.Where(name => name.StartsWith("Resolved", StringComparison.Ordinal))
			.OrderBy(name => name, StringComparer.Ordinal)
			.ToArray();
		Assert.Empty(properties);
		Assert.DoesNotContain(typeof(BindingContext).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
			field => field.Name.StartsWith("Resolved", StringComparison.Ordinal));
		foreach (var entry in entries)
		{
			Assert.True(Enum.IsDefined(entry.Disposition), $"Unknown disposition for {entry.Name}.");
			Assert.Equal(HirResolvedMapDisposition.RetirementGate, entry.Disposition);
			Assert.False(string.IsNullOrWhiteSpace(entry.HirReplacement), $"Missing replacement for {entry.Name}.");
			Assert.False(string.IsNullOrWhiteSpace(entry.Owner), $"Missing owner for {entry.Name}.");
		}
	}

	[Fact]
	public void RecoveryAndDependentBodiesNeverExposeExecutableOperations()
	{
		var (units, context) = AnalyzeProject("Generics/BoundRecoveryBodies.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		var unit = SingleUnit(units!, "BoundRecoveryBodies.cvl");
		var declarations = Descendants<FunctionDeclarationSyntax>(unit).ToDictionary(function => function.Name);
		foreach (var name in new[] { "InvalidBoundBody", "UninitializedBoundBody" })
		{
			var unavailable = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declarations[name]));
			Assert.Equal(HirUnavailableBodyKind.Recovery, unavailable.Kind);
			Assert.NotEmpty(unavailable.Diagnostics);
			Assert.Null(context.GetHirBody(declarations[name]));
		}

		var dependent = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declarations["BoundRecoveryIdentity"]));
		Assert.Equal(HirUnavailableBodyKind.Dependent, dependent.Kind);
		Assert.Null(context.GetHirBody(declarations["BoundRecoveryIdentity"]));
		var concrete = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declarations["ValidBoundBody"]));
		Assert.Equal(HirBodyStatus.ValidConcrete, concrete.Body.Status);
		Assert.True(HirVerifier.IsValid(concrete.Body));
		Assert.All(concrete.Body.Operations, operation =>
		{
			Assert.True(HirOperationCatalog.TryGetDescriptor(operation.GetType(), out var descriptor));
			Assert.True(HirOperationCatalog.IsWellFormed(descriptor));
			Assert.NotEqual(HirBodyStatus.Recovery, concrete.Body.Status);
		});
	}

	private static void AssertNegativeTestExists(string reference)
	{
		var parts = reference.Split('.');
		Assert.Equal(2, parts.Length);
		var type = typeof(HirSyntaxInventoryTests).Assembly.GetTypes()
			.SingleOrDefault(candidate => candidate.Name == parts[0]);
		Assert.NotNull(type);
		var method = type!.GetMethod(parts[1], BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public);
		Assert.NotNull(method);
		var isTest = method!.GetCustomAttributes(typeof(FactAttribute), inherit: true).Length != 0
			|| method.GetCustomAttributes(typeof(TheoryAttribute), inherit: true).Length != 0;
		Assert.True(isTest, $"Negative reference '{reference}' is not a test method.");
	}

	private static bool ContainsGeneratedOrigin(HirOrigin? origin, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return origin switch
		{
			HirGeneratedOrigin generated => generated.Purpose == purpose && generated.Role == role
				|| ContainsGeneratedOrigin(generated.TriggerOrigin, purpose, role),
			HirInstantiatedOrigin instantiated => ContainsGeneratedOrigin(instantiated.Definition, purpose, role)
				|| ContainsGeneratedOrigin(instantiated.DemandOrigin, purpose, role),
			HirDefaultedOrigin defaulted => ContainsGeneratedOrigin(defaulted.ParameterOrigin, purpose, role)
				|| ContainsGeneratedOrigin(defaulted.CallOrigin, purpose, role),
			_ => false
		};
	}

	private static CompilationUnitSyntax SingleUnit(IReadOnlyList<CompilationUnitSyntax> units, string fileName)
	{
		return Assert.Single(units, unit => Path.GetFileName(unit.Context.FilePath) == fileName);
	}

	private static IEnumerable<T> Descendants<T>(SyntaxNode node) where T : SyntaxNode
	{
		if (node is T match)
			yield return match;

		foreach (var child in node.GetChildren())
		{
			foreach (var nested in Descendants<T>(child))
				yield return nested;
		}
	}
}
