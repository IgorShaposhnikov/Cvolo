using Cvolo.Analysis;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// Emits an LLVM module representation for one verified module.
/// </summary>
public interface IEmitter
{
	/// <summary>
	/// Emits the verified module as LLVM IR.
	/// </summary>
	/// <param name="module">Verified module to emit.</param>
	/// <param name="context">Compilation context supplying diagnostics and configuration.</param>
	/// <param name="cancellationToken">Token that cancels emission.</param>
	/// <returns>
	/// The emitted LLVM IR text.
	/// </returns>
	public string Emit(VerifiedModule module, CompilationContext context, CancellationToken cancellationToken = default);
}
