using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Contains observer failures at the host reporting boundary. Observability
/// may record or drop telemetry, but it must never change semantic results,
/// cancel a query, or publish partial facts.
/// </summary>
internal static class ObserverGuard
{
	/// <summary>
	/// Wraps an observer so telemetry failures cannot escape into semantic execution.
	/// </summary>
	/// <param name="observer">
	/// The observer to guard.
	/// </param>
	/// <returns>
	/// The original observer when it is a no-op or already guarded; otherwise a guarded wrapper.
	/// </returns>
	internal static ICompilerObserver Safe(this ICompilerObserver observer)
	{
		ArgumentNullException.ThrowIfNull(observer);

		if (ReferenceEquals(observer, NoopCompilerObserver.Instance) || observer is GuardedObserver)
		{
			return observer;
		}

		return new GuardedObserver(observer);
	}

	/// <summary>
	/// Contains observer exceptions at every callback boundary.
	/// </summary>
	/// <param name="inner">
	/// The observer whose calls are contained.
	/// </param>
	private sealed class GuardedObserver(ICompilerObserver inner) : ICompilerObserver
	{
		/// <summary>
		/// Queries the wrapped observer for enabled events, treating failures as disabled.
		/// </summary>
		/// <param name="kind">
		/// The event kind being queried.
		/// </param>
		/// <param name="detail">
		/// The requested diagnostic detail level.
		/// </param>
		/// <returns>
		/// <see langword="true"/> when the wrapped observer reports the event enabled; otherwise
		/// <see langword="false"/>.
		/// </returns>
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

		/// <summary>
		/// Starts an operation on the wrapped observer, falling back to a no-op scope on failure.
		/// </summary>
		/// <param name="start">
		/// The operation metadata passed to the wrapped observer.
		/// </param>
		/// <returns>
		/// The wrapped operation scope, or <see cref="NoopScope.Instance"/> when the observer fails.
		/// </returns>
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

		/// <summary>
		/// Emits an event while containing any observer failure.
		/// </summary>
		/// <param name="value">
		/// The event to emit.
		/// </param>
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

		/// <summary>
		/// Emits a lifecycle event while containing any observer failure.
		/// </summary>
		/// <param name="value">
		/// The lifecycle event to emit.
		/// </param>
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

	/// <summary>
	/// A scope returned when event observation is disabled or an observer fails to start one.
	/// </summary>
	private sealed class NoopScope : IOperationScope
	{
		/// <summary>
		/// The shared no-op scope instance.
		/// </summary>
		internal static readonly NoopScope Instance = new();

		/// <summary>
		/// Gets an empty operation identifier.
		/// </summary>
		public string OperationId
		{
			get => string.Empty;
		}

		/// <summary>
		/// Gets a value indicating that the no-op operation is already complete.
		/// </summary>
		public bool IsCompleted
		{
			get => true;
		}

		/// <summary>
		/// Accepts completion metadata without recording it.
		/// </summary>
		/// <param name="outcome">
		/// The operation outcome.
		/// </param>
		/// <param name="reason">
		/// An optional reason for the outcome.
		/// </param>
		/// <param name="elapsedUs">
		/// An optional elapsed duration in microseconds.
		/// </param>
		/// <param name="attributes">
		/// Optional operation attributes.
		/// </param>
		public void Complete(
			string outcome,
			string? reason = null,
			long? elapsedUs = null,
			IReadOnlyList<KeyValuePair<string, string>>? attributes = null)
		{
		}

		/// <summary>
		/// Releases the no-op scope without performing cleanup.
		/// </summary>
		public void Dispose()
		{
		}
	}
}
