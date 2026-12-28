using Cvolo.Analysis.HIR;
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
