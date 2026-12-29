using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Shield around any observer implementation: no exception escapes into
/// business logic — including while a compiler lock is held — and no lock order can be
/// affected because the wrapper itself takes no locks.
/// </summary>
public sealed class GuardedCompilerObserver : ICompilerObserver
{
	/// <summary>
	/// Wrapped observer that receives forwarded calls.
	/// </summary>
	private readonly ICompilerObserver _inner;

	/// <summary>
	/// Number of exceptions caught from the wrapped observer.
	/// </summary>
	private long _faults;

	/// <summary>
	/// Wraps an inner observer so every call is shielded from escaping exceptions.
	/// </summary>
	public GuardedCompilerObserver(ICompilerObserver inner)
	{
		ArgumentNullException.ThrowIfNull(inner);

		_inner = inner;
	}

	/// <summary>
	/// Number of swallowed observer faults exposed as a health metric.
	/// </summary>
	public long Faults
	{
		get => Interlocked.Read(ref _faults);
	}

	/// <summary>
	/// Forwards the mode/detail gate to the inner observer and returns false while
	/// counting the fault if the inner call throws.
	/// </summary>
	public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
	{
		try
		{
			return _inner.IsEnabled(kind, detail);
		}
		catch (Exception)
		{
			Interlocked.Increment(ref _faults);

			return false;
		}
	}

	/// <summary>
	/// Forwards operation creation and falls back to the noop scope while counting the
	/// fault if the inner observer throws.
	/// </summary>
	public IOperationScope BeginOperation(in OperationStart start)
	{
		try
		{
			return _inner.BeginOperation(start);
		}
		catch (Exception)
		{
			Interlocked.Increment(ref _faults);

			return NoopOperationScope.Instance;
		}
	}

	/// <summary>
	/// Forwards one event to the inner observer and swallows and counts any exception.
	/// </summary>
	public void Emit(in CompilerEvent value)
	{
		try
		{
			_inner.Emit(value);
		}
		catch (Exception)
		{
			Interlocked.Increment(ref _faults);
		}
	}

	/// <summary>
	/// Forwards one lifecycle event to the inner observer under the same exception shield
	/// and fault accounting as normal emission.
	/// </summary>
	public void EmitLifecycle(in CompilerEvent value)
	{
		try
		{
			_inner.EmitLifecycle(value);
		}
		catch (Exception)
		{
			Interlocked.Increment(ref _faults);
		}
	}
}
