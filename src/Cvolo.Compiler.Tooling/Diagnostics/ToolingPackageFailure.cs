namespace Cvolo.Compiler.Tooling;

/// <summary>
/// A project-level package failure or a package blocked by an unavailable dependency.
/// A null code denotes a blocked dependent rather than a direct package validation error.
/// </summary>
public sealed record ToolingPackageFailure(string PackageId, string Version, string? Code, string Message, string? Detail);
