using Xunit;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Serializes tests that redirect the process-wide console while unrelated tests run in parallel.
/// </summary>
[CollectionDefinition("Console capture", DisableParallelization = true)]
public sealed class ConsoleCaptureCollection;