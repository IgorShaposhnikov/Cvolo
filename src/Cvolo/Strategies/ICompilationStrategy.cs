using Cvolo.Projects;

namespace Cvolo.Strategies;

/// <summary>
/// Executes one compilation and linking strategy for an LLVM IR module.
/// </summary>
public interface ICompilationStrategy
{
	/// <summary>
	/// Runs the strategy for the generated module and returns the process exit code.
	/// </summary>
	int Execute(string llPath, CompilationProject project, string? linkerPath, string? linkerName, string optLevel = "Os", bool verbose = false, IEnumerable<NativeLinkInput>? nativeLibraries = null, string? targetOs = null, string? nativeTargetLabel = null, IEnumerable<string>? additionalInputs = null, DebugLinkOptions? debug = null);
}
