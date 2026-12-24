using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class InterfacesRejectionTests : InterfacesTestBase
{
	[Theory]
	[InlineData("ConformanceMissingMember", "Type 'Point' does not implement member 'int Value()' required by interface 'IWidget'.")]
	[InlineData("ConformanceUnknownInterface", "Unknown interface 'IMissingInterface' in conformance declaration. Only an interface can be named here.")]
	[InlineData("ConformanceProtocolTarget", "Extension block cannot implement protocol 'IProtocolOnly': protocols are satisfied structurally, so only an interface can be named in a conformance declaration.")]
	[InlineData("ConformanceNonInterfaceTarget", "'Widget' is not an interface; only an interface can be named in a conformance declaration.")]
	[InlineData("ValueDispatchNotConforming", "Type 'Foo' does not conform to interface 'IWidget' for parameter 'w'")]
	[InlineData("UnresolvedConcreteFail", "Interface parameter 'w' of function 'Draw' cannot be resolved to a concrete conforming type; argument is abstract interface type 'IWidget'")]
	// P7: requires-clause rejection — enforced eagerly when Btn registers IButton
	// without also conforming to IWidget.
	[InlineData("InterfaceRequiresFail", "does not satisfy the requires-clause 'IWidget' of interface 'IButton'")]
	[InlineData("GenericConformanceWrongSpecializationFail", "Type 'Storage<int>' does not conform to interface 'IStorage<long>' for parameter 'storage'")]
	[InlineData("GenericInterfaceRequiresFail", "Type 'Novel' does not satisfy the requires-clause 'ITagged<int>' of interface 'IBook<int>'")]
	[InlineData("GenericConstraintWrongSpecializationFail", "Type 'Novel' does not satisfy required constraint 'IBook<int>' for type parameter 'B'")]
	[InlineData("GenericConformanceMissingMemberFail", "Type 'Storage<int>' does not implement member 'void Set(int)' required by interface 'IStorage<int>'")]
	[InlineData("GenericInterfaceDispatchConstraintFail", "Type 'Other' does not satisfy required constraint 'IValue<int>' for type parameter 'B'")]
	[InlineData("GenericInterfaceRequiresWrongSignatureFail", "Type 'Novel' does not satisfy the requires-clause 'ITagged<int>' of interface 'IBook<int>'")]
	public void Interfaces_Rejections(string caseName, string expectedError)
	{
		var fileName = $"Interfaces/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

}

