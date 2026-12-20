using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Tests.Packaging;

public sealed class CompilationSessionReuseTests
{
	/// <summary>
	/// The packaging compilation session consumes the production module-closure query.
	/// An unchanged source revision returns the same result through reuse and emits the
	/// runtime reuse event, while a changed source recomputes and emits a computed event.
	/// </summary>
	[Fact]
	public void CompilationSessionReusesModuleClosureResultAndEmitsObservabilityEvents()
	{
		const string family = "compilation.module-closure.read";
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", "int main() { return 0; }", SourceOrigin.Project),
		};
		var observer = new SemanticQueryEventObserver();
		using var first = CompilationSession.Create(target, sources, [], policy, observer: observer);
		var originalClosure = CompilationSession.ReadModuleClosure(first.Snapshot);
		Assert.Contains("\"Version\":2", originalClosure, StringComparison.Ordinal);
		Assert.Equal(1, first.Snapshot.GetFamilyStatistics(family).Computations);
		var computedEvents = observer.Count(family, "computed");

		using var unchanged = CompilationSession.Create(target, sources, [], policy, previous: first, observer: observer);
		var reusedClosure = CompilationSession.ReadModuleClosure(unchanged.Snapshot);
		Assert.Equal(originalClosure, reusedClosure);
		Assert.Equal(1, unchanged.Snapshot.GetFamilyStatistics(family).Reuses);
		Assert.Equal(0, unchanged.Snapshot.GetFamilyStatistics(family).Computations);
		Assert.True(observer.Count(family, "reuse") > 0);

		var changedSources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", "int main() { return 1; }", SourceOrigin.Project),
		};
		using var changed = CompilationSession.Create(target, changedSources, [], policy, previous: unchanged, observer: observer);
		var changedClosure = CompilationSession.ReadModuleClosure(changed.Snapshot);
		Assert.NotEqual(originalClosure, changedClosure);
		Assert.Equal(0, changed.Snapshot.GetFamilyStatistics(family).Reuses);
		Assert.Equal(1, changed.Snapshot.GetFamilyStatistics(family).Computations);
		Assert.True(observer.Count(family, "computed") > computedEvents);
		GC.KeepAlive(first);
		GC.KeepAlive(unchanged);
	}

	private sealed class SemanticQueryEventObserver : ICompilerObserver
	{
		private readonly List<(string Family, string Outcome)> _completed = [];

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Event != "semantic.query.completed")
				return;

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
				return;

			lock (_completed)
			{
				_completed.Add((family, value.Outcome ?? string.Empty));
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}

		public int Count(string family, string outcome)
		{
			lock (_completed)
			{
				return _completed.Count(item => item.Family == family && item.Outcome == outcome);
			}
		}
	}
}
