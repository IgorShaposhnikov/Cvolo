using Cvolo.Analysis;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Emitter.LLVM;

public interface IEmitter
{
	public string Emit(VerifiedModule module, CompilationContext context, CancellationToken cancellationToken = default);
}
