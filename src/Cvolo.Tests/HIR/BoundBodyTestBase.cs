using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public abstract class BoundBodyTestBase : CompilerTestBase
{
	internal const string File = "DefaultFunctionParameters/ScalarBoundBody.cvl";

	internal static bool ContainsGeneratedOrigin(HirOrigin? origin, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return origin switch
		{
			HirGeneratedOrigin generated => generated.Purpose == purpose && generated.Role == role
				|| ContainsGeneratedOrigin(generated.TriggerOrigin, purpose, role),
			HirInstantiatedOrigin instantiated => ContainsGeneratedOrigin(instantiated.Definition, purpose, role)
				|| ContainsGeneratedOrigin(instantiated.DemandOrigin, purpose, role),
			_ => false
		};
	}

	internal sealed record UnknownOperation(HirOperationId Id, HirOrigin Origin) : HirOperation(Id, Origin);

}
