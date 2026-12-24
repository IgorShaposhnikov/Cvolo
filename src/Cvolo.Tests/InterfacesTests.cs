using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public abstract class InterfacesTestBase : CompilerTestBase
{
	// P7 hierarchy: InterfaceInheritance tests interface->interface inheritance;
	// InterfaceProtocolBase tests interface->protocol inheritance (structural members
	// through a nominally-dispatchable interface); InterfaceRequires tests a satisfied
	// requires-clause end to end.
}


public sealed class InterfacesTests : InterfacesTestBase
{
	[Theory]
	[InlineData("Conformance.cvl")]
	[InlineData("ConformanceMissingMember.cvl")]
	[InlineData("ConformanceUnknownInterface.cvl")]
	[InlineData("ValueDispatch.cvl")]
	[InlineData("ValueDispatchMultiple.cvl")]
	[InlineData("ValueDispatchNotConforming.cvl")]
	[InlineData("RefDispatch.cvl")]
	[InlineData("RefvarDispatch.cvl")]
	[InlineData("Integration.cvl")]
	[InlineData("UnresolvedConcreteFail.cvl")]
	// P7: colon inheritance, protocol-as-base, requires-clause (ok+fail) — must PARSE.
	[InlineData("InterfaceInheritance.cvl")]
	[InlineData("InterfaceProtocolBase.cvl")]
	[InlineData("InterfaceRequires.cvl")]
	[InlineData("InterfaceRequiresFail.cvl")]
	[InlineData("GenericConformanceDispatch.cvl")]
	[InlineData("GenericInterfaceHierarchy.cvl")]
	[InlineData("GenericInterfaceDispatchOwners.cvl")]
	[InlineData("GenericConformanceWrongSpecializationFail.cvl")]
	[InlineData("GenericInterfaceRequiresFail.cvl")]
	[InlineData("GenericConstraintWrongSpecializationFail.cvl")]
	[InlineData("GenericConformanceMissingMemberFail.cvl")]
	[InlineData("GenericInterfaceDispatchConstraintPass.cvl")]
	[InlineData("GenericInterfaceDispatchConstraintFail.cvl")]
	[InlineData("GenericInterfaceRequiresWrongSignatureFail.cvl")]
	[InlineData("GenericOwnerNonGenericInterface.cvl")]
	[InlineData("GenericInterfaceRequiresIndependentBindings.cvl")]
	[InlineData("CombinedGenericInterfaceAnnotation.cvl")]
	public void Parser_Interfaces_Should_Parse(string caseName)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(InterfacesTests).Assembly.Location)!;
		var fullPath = Path.Combine(assemblyDir, "TestCases", $"Interfaces/{caseName}");

		var project = CompilationProject.Load(fullPath);
		var parser = new AntlrSyntaxParser();

		foreach (var file in project.SourceFiles)
		{
			var sourceCode = File.ReadAllText(file);
			var context = new CompilationContext(sourceCode, file);
			var ast = parser.Parse(context);

			Assert.NotNull(ast);
			Assert.False(parser.Diagnostics.HasErrors, $"Expected parser to successfully parse '{caseName}'.");
		}
	}

}
