using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Contains observer failures at the host reporting boundary. Observability
/// may record or drop telemetry, but it must never change semantic results,
/// cancel a query, or publish partial facts.
/// </summary>
internal static class ObserverGuard
{
	internal static ICompilerObserver Safe(this ICompilerObserver observer)
	{
		ArgumentNullException.ThrowIfNull(observer);
		if (ReferenceEquals(observer, NoopCompilerObserver.Instance) || observer is GuardedObserver)
		{
			return observer;
		}

		return new GuardedObserver(observer);
	}

	private sealed class GuardedObserver(ICompilerObserver inner) : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			try
			{
				return inner.IsEnabled(kind, detail);
			}
			catch
			{
				return false;
			}
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			try
			{
				return inner.BeginOperation(start);
			}
			catch
			{
				return NoopScope.Instance;
			}
		}

		public void Emit(in CompilerEvent value)
		{
			try
			{
				inner.Emit(value);
			}
			catch
			{
				// Observer failures are contained and never alter semantic results.
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
			try
			{
				inner.EmitLifecycle(value);
			}
			catch
			{
				// Observer failures are contained and never alter semantic results.
			}
		}
	}

	private sealed class NoopScope : IOperationScope
	{
		internal static readonly NoopScope Instance = new();

		public string OperationId => string.Empty;
		public bool IsCompleted => true;

		public void Complete(string outcome, string? reason = null, long? elapsedUs = null,
			IReadOnlyList<KeyValuePair<string, string>>? attributes = null)
		{
		}

		public void Dispose()
		{
		}
	}
}
