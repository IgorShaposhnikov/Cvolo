using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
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
