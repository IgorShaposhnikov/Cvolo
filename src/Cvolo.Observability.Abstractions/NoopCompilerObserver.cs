namespace Cvolo.Observability.Abstractions;

/// <summary>
/// Default observer (§30): every call is a no-op, nothing is allocated, nothing is
/// computed. Standalone Tooling consumers without a runtime/writer keep working
/// unchanged (§29, §39).
/// </summary>
public sealed class NoopCompilerObserver : ICompilerObserver
{
	/// <summary>
	/// Shared stateless observer instance used when observability is disabled.
	/// </summary>
	public static NoopCompilerObserver Instance { get; } = new();

	/// <summary>
	/// Prevents external construction so only the shared instance is used.
	/// </summary>
	private NoopCompilerObserver()
	{
	}

	/// <summary>
	/// Reports that no event kind or diagnostic detail is enabled.
	/// </summary>
	public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
	{
		return false;
	}

	/// <summary>
	/// Returns the shared no-op operation scope.
	/// </summary>
	public IOperationScope BeginOperation(in OperationStart start)
	{
		return NoopOperationScope.Instance;
	}

	/// <summary>
	/// Ignores one emitted event.
	/// </summary>
	public void Emit(in CompilerEvent value)
	{
	}

	/// <summary>
	/// Ignores one emitted lifecycle event.
	/// </summary>
	public void EmitLifecycle(in CompilerEvent value)
	{
	}
}
