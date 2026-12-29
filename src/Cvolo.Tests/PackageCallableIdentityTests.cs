using Cvolo.Analysis;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests;

/// <summary>
/// Exercises the actual declaration registrar with two independently resolved producers.
/// Before 0.0.21 the shared generic template slot could be overwritten by the second
/// package. The current source language cannot select either producer explicitly, so
/// the collision must be diagnosed rather than silently changing the selected body.
/// </summary>
public sealed class PackageCallableIdentityTests
{
	/// <summary>
	/// Evidence keys use stable producer and declaration tokens and validate across
	/// serialized package metadata without any arena ordinal.
	/// </summary>
	[Fact]
	public void StableExternalSpecializationKeyRoundtripAndValidation()
	{
		var universe = new TypeUniverse();
		var definition = universe.AllocateDeclaration(stableToken: "namespace:Demo:declaration:struct:Box");
		var instance = TypeIdentity.Constructed(definition, [TypeSymbol.Int]);
		var evidence = TypeIdentity.WithEvidence(instance, [TypeIdentity.ForStableToken("requirement:Demo.IValue")]);
		Assert.True(instance.TryGetExternalKey(out var instanceKey));
		Assert.True(evidence.TryGetExternalKey(out var evidenceKey));
		Assert.NotEqual(instanceKey, evidenceKey);
		Assert.True(TypeIdentity.ForStableToken("requirement:Demo.IValue").TryGetExternalKey(out var tokenKey));
		Assert.EndsWith(tokenKey, "type-key-v1:" + tokenKey);
		Assert.Contains("10:23:requirement:Demo.IValue", evidenceKey);
		Assert.True(TypeIdentity.TryValidateExternalKey(evidenceKey, out var error), error);
		Assert.DoesNotContain("#", evidenceKey);
		Assert.StartsWith("type-key-v1:", evidenceKey);

		var metadata = new PackageApiMetadata
		{
			Units = [],
			SpecializationEvidence = [new PackageSpecializationEvidence("Demo.Use<int>", evidenceKey)]
		};
		metadata.ValidateSpecializationEvidence();
		Assert.Contains("\"SpecializationEvidence\"", System.Text.Encoding.UTF8.GetString(metadata.Serialize()));

		var stale = new PackageApiMetadata
		{
			EvidenceSchemaVersion = 2,
			SpecializationEvidence = [new PackageSpecializationEvidence("Demo.Use<int>", evidenceKey)]
		};
		Assert.Throws<PackageException>(() => stale.ValidateSpecializationEvidence());
		var incompatible = new PackageApiMetadata
		{
			SpecializationEvidence = [new PackageSpecializationEvidence("Demo.Use<int>", evidenceKey, SchemaVersion: 0)]
		};
		Assert.Throws<PackageException>(() => incompatible.ValidateSpecializationEvidence());
		var malformed = new PackageApiMetadata
		{
			SpecializationEvidence = [new PackageSpecializationEvidence("Demo.Use<int>", "type-key-v1:99:0:")]
		};
		Assert.Throws<PackageException>(() => malformed.ValidateSpecializationEvidence());
	}

	/// <summary>
	/// Reversing the import order must not turn an ambiguous callable into a successful
	/// lookup or replace the first published declaration before reporting the error.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void GenericTemplateCollisionIsDiagnosedInBothImportOrders(bool reverse)
	{
		var binder = new Binder();
		var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestCases", "Generics", "PackageTemplateCollision.cvl"));
		var physics = ParseProducer(binder, source, "Physics.Engine");
		var graphics = ParseProducer(binder, source, "Graphics.Engine");

		CompilationUnitSyntax[] units = reverse ? [graphics, physics] : [physics, graphics];
		binder.Bind(units);

		Assert.True(binder.Diagnostics.HasErrors);
		var diagnostic = Assert.Single(binder.Diagnostics.Diagnostics, diagnostic =>
			diagnostic.Id == DiagnosticIds.DuplicateDefinitionOf && diagnostic.Message.Contains("Shared.Read", StringComparison.Ordinal));
		Assert.Contains("Physics.Engine", diagnostic.Message);
		Assert.Contains("Graphics.Engine", diagnostic.Message);
		Assert.Same(units[0], binder.Context.SymbolUnits["Shared.Read"]);
		Assert.Same(units[0].NamespaceDeclaration!.Members.Single(), binder.Context.GenericFunctionTemplates["Shared.Read"]);
	}

	/// <summary>
	/// A captured package input is not replaceable by another bitcode
	/// digest with the same producer identity and metadata.
	/// </summary>
	[Fact]
	public void PreparedImportsRejectChangedImplementation()
	{
		var context = new BindingContext();
		var input = new PackageImplementationInput("Physics", "1.0.0", "archive", "implementation", context.Target.Triple, context.Target.PointerBytes);
		context.RegisterPackageImplementation(input);
		var snapshot = context.CapturePreparedImports();
		snapshot.ValidateImplementations([input]);
		Assert.Throws<InvalidOperationException>(() => context.RegisterPackageImplementation(input with { TargetTriple = "different-target" }));
		Assert.Throws<InvalidOperationException>(() => snapshot.ValidateImplementations([input, input]));
		Assert.Throws<InvalidOperationException>(() => snapshot.ValidateImplementations([input with { BitcodeFingerprint = "other" }]));
		Assert.Throws<InvalidOperationException>(() => snapshot.ValidateImplementations([]));
		Assert.Throws<InvalidOperationException>(() => context.RegisterPackageImplementation(input with { BitcodeFingerprint = "other" }));
		Assert.True(snapshot.MatchesCurrent(context));
		context.RegisterPackageImplementation(input with { PackageId = "Graphics" });
		Assert.False(snapshot.MatchesCurrent(context));
	}

	/// <summary>
	/// Equivalent registrations in independent sessions share an
	/// environment key. A substituted implementation or changed
	/// authorization cannot inherit that key merely by preserving ABI.
	/// </summary>
	[Fact]
	public void BodyEnvironmentIncludesExactPackageImplementation()
	{
		var first = new BindingContext();
		var second = new BindingContext();
		var substituted = new BindingContext();
		var input = new PackageImplementationInput("Physics", "1.0.0", "archive", "bitcode", first.Target.Triple, first.Target.PointerBytes);
		first.RegisterPackageImplementation(input);
		second.RegisterPackageImplementation(input);
		substituted.RegisterPackageImplementation(input with { BitcodeFingerprint = "other" });

		var baseline = first.CaptureRegisteredBodyEnvironment();
		Assert.Equal(baseline, second.CaptureRegisteredBodyEnvironment());
		Assert.NotEqual(baseline, substituted.CaptureRegisteredBodyEnvironment());
		var abi = new Dictionary<string, string>();
		var structures = new Dictionary<string, PackageStructInterface>();
		first.RegisterAuthorizedPackage(new PackageArtifactAuthorization(input, "api-one", abi, [], structures));
		second.RegisterAuthorizedPackage(new PackageArtifactAuthorization(input, "api-two", abi, [], structures));
		Assert.NotEqual(baseline, first.CaptureRegisteredBodyEnvironment());
		Assert.NotEqual(first.CaptureRegisteredBodyEnvironment(), second.CaptureRegisteredBodyEnvironment());
	}

	/// <summary>
	/// Metadata registration owns an immutable copy, and changes to the
	/// public unit ownership map cannot reuse a preparation's provenance.
	/// </summary>
	[Fact]
	public void PreparedImportsCaptureUnitOwnershipAndAbiMetadata()
	{
		var context = new BindingContext();
		var unit = new CompilationContext("", "package.cvl");
		context.RegisterPackageUnit(unit, "Physics", "1.0.0", "archive");
		var contracts = new Dictionary<string, string> { ["call"] = "abi" };
		context.RegisterImportedAbiContracts(unit, contracts);
		var snapshot = context.CapturePreparedImports();
		contracts["call"] = "substituted";
		Assert.Equal("abi", snapshot.AbiContracts[unit]["call"]);
		Assert.True(snapshot.MatchesCurrent(context));
		context.UnitPackageIds[unit] = "Graphics";
		Assert.False(snapshot.MatchesCurrent(context));
	}

	/// <summary>
	/// A type alias collision across independent producers must name both package origins
	/// and retain the first canonical declaration rather than silently replacing it.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DuplicateAliasAcrossProducersIsDiagnosedInBothImportOrders(bool reverse)
	{
		var binder = new Binder();
		const string source = """
			namespace Shared;
			alias Value = int;
			""";
		var physics = ParseProducer(binder, source, "Physics.Engine");
		var graphics = ParseProducer(binder, source, "Graphics.Engine");

		CompilationUnitSyntax[] units = reverse ? [graphics, physics] : [physics, graphics];
		binder.Bind(units);

		Assert.True(binder.Diagnostics.HasErrors);
		var diagnostic = Assert.Single(binder.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.DuplicateTypeAlias);
		Assert.Contains("Value", diagnostic.Message);
		Assert.Contains("Physics.Engine", diagnostic.Message);
		Assert.Contains("Graphics.Engine", diagnostic.Message);
		Assert.Same(units[0].NamespaceDeclaration!.Members.Single(), binder.Context.TypeAliases["Shared.Value"]);
	}

	/// <summary>
	/// Foreign fixed-name extern declarations from independent producers cannot silently
	/// share one binding; the lookup collision is diagnosed with both package IDs.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DuplicateExternAcrossProducersIsDiagnosedInBothImportOrders(bool reverse)
	{
		var binder = new Binder();
		const string source = """
			namespace Shared;
			extern int SharedNative(int value);
			""";
		var physics = ParseProducer(binder, source, "Physics.Engine");
		var graphics = ParseProducer(binder, source, "Graphics.Engine");

		CompilationUnitSyntax[] units = reverse ? [graphics, physics] : [physics, graphics];
		binder.Bind(units);

		Assert.True(binder.Diagnostics.HasErrors);
		var diagnostic = Assert.Single(binder.Diagnostics.Diagnostics, diagnostic =>
			diagnostic.Id == DiagnosticIds.DuplicateDefinitionOf && diagnostic.Message.Contains("SharedNative", StringComparison.Ordinal));
		Assert.Contains("Physics.Engine", diagnostic.Message);
		Assert.Contains("Graphics.Engine", diagnostic.Message);
		Assert.Same(units[0], binder.Context.Globals.Lookup("SharedNative")!.DeclaringUnit);
	}

	/// <summary>
	/// Identical ordinary function signatures from independent producers are a diagnosed
	/// lookup collision, not a replacement or a second canonical definition.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DuplicateFunctionAcrossProducersIsDiagnosedInBothImportOrders(bool reverse)
	{
		var binder = new Binder();
		const string source = """
			namespace Shared;
			int Read(int value) { return value; }
			""";
		var physics = ParseProducer(binder, source, "Physics.Engine");
		var graphics = ParseProducer(binder, source, "Graphics.Engine");

		CompilationUnitSyntax[] units = reverse ? [graphics, physics] : [physics, graphics];
		binder.Bind(units);

		Assert.True(binder.Diagnostics.HasErrors);
		var diagnostic = Assert.Single(binder.Diagnostics.Diagnostics, diagnostic =>
			diagnostic.Id == DiagnosticIds.DuplicateDefinitionOfFunctionWithAMatchingParameterSignature);
		Assert.Contains("Physics.Engine", diagnostic.Message);
		Assert.Contains("Graphics.Engine", diagnostic.Message);
		var retained = Assert.Single(binder.Context.OverloadedFunctions["Shared.Read"]);
		Assert.Same(units[0], retained.DeclaringUnit);
	}

	/// <summary>
	/// Overload candidates with different parameter signatures remain distinct even when
	/// they originate from independent producers; signature uniqueness is not declared
	/// globally across unrelated overloads.
	/// </summary>
	[Fact]
	public void DistinctOverloadCandidatesRemainDistinctAcrossProducers()
	{
		var binder = new Binder();
		var physics = ParseProducer(binder, """
			namespace Shared;
			int Measure(int value) { return value; }
			""", "Physics.Engine");
		var graphics = ParseProducer(binder, """
			namespace Shared;
			int Measure(long value) { return 1; }
			""", "Graphics.Engine");

		binder.Bind([physics, graphics]);

		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var candidates = binder.Context.OverloadedFunctions["Shared.Measure"];
		Assert.Equal(2, candidates.Count);
		Assert.NotSame(candidates[0], candidates[1]);
		Assert.NotEqual(candidates[0].DeclaringUnit, candidates[1].DeclaringUnit);
	}

	/// <summary>
	/// Two imported namespaces exposing the same alias short name are ambiguous. The lookup
	/// returns no alias instead of selecting one by using-directive order.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void AmbiguousImportedAliasesAreNotSelectedByUsingOrder(bool reverse)
	{
		var parser = new AntlrSyntaxParser();
		var usingBlock = reverse
			? "using Beta;\nusing Alpha;\n"
			: "using Alpha;\nusing Beta;\n";
		var source = new CompilationContext(usingBlock + "int main() { return 0; }", "consumer.cvl");
		var unit = parser.Parse(source)!;
		Assert.False(parser.Diagnostics.HasErrors, string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics));

		var context = new BindingContext();
		context.FileContexts.Add(unit, source);
		context.CurrentUnit = unit;
		context.TypeAliases["Alpha.SharedValue"] = new Cvolo.Core.AST.Declarations.TypeAliasDeclarationSyntax(default, "SharedValue", "int", []);
		context.TypeAliases["Beta.SharedValue"] = new Cvolo.Core.AST.Declarations.TypeAliasDeclarationSyntax(default, "SharedValue", "long", []);

		Assert.Null(context.ResolveType("SharedValue"));
	}

	[Fact]
	public void GenericMetadataValidationRejectsMalformedAndConflictingDeclarations()
	{
		var valid = new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Demo",
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Identity",
							ReturnType = "T",
							GenericParameters = ["T"],
							GenericParameterDefaults = new Dictionary<string, string> { ["T"] = "int" },
							Parameters = [new PackageApiParameter("T", "value")]
						}
					]
				}
			]
		};
		Assert.Single(valid.CreateCompilationUnits("Demo", "1.0.0", cancellation: TestContext.Current.CancellationToken));

		var unknownDefault = new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Bad",
							GenericParameters = ["T"],
							GenericParameterDefaults = new Dictionary<string, string> { ["U"] = "int" },
							Parameters = []
						}
					]
				}
			]
		};
		var exception = Assert.Throws<PackageException>(() => unknownDefault.CreateCompilationUnits("Demo", "1.0.0", cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);

		var conflicting = new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Demo",
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Identity",
							ReturnType = "T",
							GenericParameters = ["T"],
							GenericParameterConstraints = new Dictionary<string, List<string>> { ["T"] = ["IValue"] },
							Parameters = [new PackageApiParameter("T", "value")]
						}
					]
				},
				new PackageApiUnit
				{
					Namespace = "Demo",
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Identity",
							ReturnType = "T",
							GenericParameters = ["T"],
							GenericParameterConstraints = new Dictionary<string, List<string>> { ["T"] = ["IOther"] },
							Parameters = [new PackageApiParameter("T", "value")]
						}
					]
				}
			]
		};
		Assert.Throws<PackageException>(() => conflicting.CreateCompilationUnits("Demo", "1.0.0", cancellation: TestContext.Current.CancellationToken));
	}

	[Fact]
	public void TemplateReferencesMatchNestedContractArguments()
	{
		var contracts = new HashSet<string>(StringComparer.Ordinal) { "IProto", "Outer.IProto" };

		Assert.False(PackageTemplateSource.ReferencesContract("Box<int>", contracts));
		Assert.True(PackageTemplateSource.ReferencesContract("Box<refvar Outer.IProto>", contracts));
		Assert.True(PackageTemplateSource.ReferencesContract("IProto*", contracts));
		Assert.True(PackageTemplateSource.ReferencesContract("refvar Box<Box<IProto>>", contracts));
	}

	[Fact]
	public void SameTypeArgumentsWithDifferentWitnessesHaveDistinctEvidenceKeys()
	{
		var universe = new TypeUniverse();
		var definition = universe.AllocateDeclaration(stableToken: "namespace:Demo:declaration:function:Use");
		var instance = TypeIdentity.Constructed(definition, [TypeSymbol.Int]);
		var first = TypeIdentity.WithEvidence(instance, [TypeIdentity.ForStableToken("requirement:Demo.IAlpha")]);
		var second = TypeIdentity.WithEvidence(instance, [TypeIdentity.ForStableToken("requirement:Demo.IBeta")]);

		Assert.True(first.TryGetExternalKey(out var firstKey));
		Assert.True(second.TryGetExternalKey(out var secondKey));
		Assert.NotEqual(firstKey, secondKey);
		Assert.True(TypeIdentity.TryValidateExternalKey(firstKey, out var firstError), firstError);
		Assert.True(TypeIdentity.TryValidateExternalKey(secondKey, out var secondError), secondError);

		var metadata = new PackageApiMetadata
		{
			SpecializationEvidence =
			[
				new PackageSpecializationEvidence("Demo.Use<int>#alpha", firstKey),
				new PackageSpecializationEvidence("Demo.Use<int>#beta", secondKey),
			]
		};
		metadata.ValidateSpecializationEvidence();
		Assert.Equal(2, metadata.GetSpecializationEvidenceKeys().Count);
	}

	/// <summary>
	/// Parses identical valid source into separate units and binds each to its own verified
	/// producer identity, rather than deriving a package from its namespace or file name.
	/// </summary>
	private static CompilationUnitSyntax ParseProducer(Binder binder, string source, string packageId)
	{
		var context = new CompilationContext(source, packageId + ".cvl");
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(context)!;
		Assert.False(parser.Diagnostics.HasErrors);
		binder.Context.FileContexts.Add(unit, context);
		binder.Context.RegisterPackageUnit(context, packageId, "1.0.0", packageId);
		return unit;
	}
}
