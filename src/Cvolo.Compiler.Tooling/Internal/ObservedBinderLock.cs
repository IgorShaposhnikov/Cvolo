using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Test-facing alias for the shared host observation gate. Production code
/// uses <see cref="HostObservationGate"/> directly so this historic helper
/// retains no production references.
/// </summary>
internal static class ObservedBinderLock
{
	/// <summary>
	/// Runs <paramref name="body"/> through the shared host observation gate.
	/// </summary>
	internal static T Run<T>(ICompilerObserver observer, object gate, string stage, Func<T> body)
	{
		return HostObservationGate.Run(observer, gate, stage, body);
	}
}
