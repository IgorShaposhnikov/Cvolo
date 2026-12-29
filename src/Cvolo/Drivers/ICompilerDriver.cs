namespace Cvolo.Drivers;

/// <summary>
/// Defines the core contract for orchestrating the compilation, semantic analysis, code-generation, and execution stages.
/// </summary>
public interface ICompilerDriver
{
	/// <summary>
	/// Compiles a Cvolo source file, folder, or project into target LLVM IR and executable binaries.
	/// </summary>
	/// <param name="path">
	/// The input path containing Cvolo source files (.cv, .cvl) or a .cvlproj project file.
	/// </param>
	/// <param name="llvmOnly">
	/// If set to <c>true</c>, exits immediately after generating the textual .ll IR file without linking.
	/// </param>
	/// <param name="isShared">
	/// If set to <c>true</c>, compiles the target project as a shared library (.dll/.so) instead of a console executable.
	/// </param>
	/// <param name="emitIr">
	/// If set to <c>true</c>, prints the finalized LLVM IR representation directly to stdout.
	/// </param>
	/// <param name="optLevel">
	/// The compiler optimization level profile (O0, O1, O2, O3, Os, Oz, Og).
	/// </param>
	/// <param name="checkOnly">
	/// If set to <c>true</c>, terminates immediately after the Binder passes, skipping code generation and linking.
	/// </param>
	/// <param name="runAfterCompile">
	/// If set to <c>true</c>, programmatically executes the compiled binary immediately upon success.
	/// </param>
	/// <param name="verbose">
	/// If set to <c>true</c>, prints detailed compiler instrumentation, targets, and linkage diagnostic details.
	/// </param>
	/// <param name="emitLowered">
	/// If set to <c>true</c>, prints the compiler-lowered (desugared) Cvolo source directly to stdout and exits early.
	/// It is a projection of facts selected by the shared binding pipeline, not a second semantic authority.
	/// </param>
	/// <param name="emitHir">
	/// If set to <c>true</c>, prints deterministic HIR operation and origin inspection dumps from the shared managed
	/// binding publication to stdout without native code generation.
	/// </param>
	/// <param name="emitMir">
	/// If set to <c>true</c>, prints deterministic verified/recovery MIR inspection dumps from the shared managed
	/// publication to stdout without requiring LLVM or linking.
	/// </param>
	/// <param name="emitCfg">
	/// If set to <c>true</c>, prints deterministic MIR control-flow blocks, labeled edges, effects and cleanup
	/// obligations to stdout without requiring LLVM or linking.
	/// </param>
	/// <param name="noWarn">
	/// Comma-separated diagnostic ids (e.g. "CVL1001") whose warnings are suppressed.
	/// </param>
	/// <param name="suppressWarnings">
	/// If set to <c>true</c>, all warnings are suppressed from output (used by <c>run</c> by default).
	/// </param>
	/// <param name="legacyVisibility">
	/// If set to <c>true</c>, disables the visibility system and treats all declarations as public
	/// (restores v0.2.0-alpha behavior).
	/// </param>
	/// <param name="strictOption">
	/// If set to <c>true</c>, disables the '?' optional type syntax and requires explicit `Option&lt;T&gt;` types.
	/// </param>
	/// <param name="noTbaa">
	/// If set to <c>true</c>, disables generation of `!tbaa` alias-analysis metadata nodes.
	/// </param>
	/// <param name="targetOs">
	/// Target OS for native library resolution (host, windows, linux, macos). Controls which
	/// win:/linux:/mac: [LibraryImport] path is forwarded to the linker.
	/// </param>
	/// <param name="checkedFfiBounds">
	/// If set to <c>true</c>, generates explicit null-check prologues in expose extern functions for debug builds.
	/// </param>
	/// <param name="configuration">
	/// Build configuration controlling bin/obj output roots (Debug or Release).
	/// </param>
	/// <param name="useProjectReferencePackages">
	/// Consume prebuilt ProjectReference .cvlib artifacts instead of source-merging referenced projects.
	/// </param>
	/// <param name="freestanding">
	/// Compile with only the Base SDK layer, rejecting System library dependencies.
	/// </param>
	/// <param name="debug">
	/// When <c>true</c>, emit debug information into the IR and ask the linker to
	/// produce debug symbols (a <c>.pdb</c> on Windows, DWARF on ELF, a <c>.dSYM</c> on macOS).
	/// </param>
	/// <param name="requireVerifiedModule">
	/// Require exact verified MIR admission and emission; reject unsupported operations instead of using the compatibility backend.
	/// </param>
	/// <param name="format">
	/// Selects the diagnostic output transport.
	/// <c>"text"</c> (default) emits human-readable ANSI-colored diagnostics on stderr,
	/// preserving the interactive compiler UX. Unknown values fall back to <c>"text"</c>.
	/// </param>
	/// <returns>
	/// The exit status code of the compilation pass (0 for success, non-zero for failures).
	/// </returns>
	int Compile(string path, bool llvmOnly, bool isShared, bool emitIr, string optLevel, bool checkOnly = false, bool runAfterCompile = false, bool verbose = false, bool emitLowered = false, string? noWarn = null, bool suppressWarnings = false, bool legacyVisibility = false, bool strictOption = false, bool noTbaa = false, string? targetOs = null, bool checkedFfiBounds = false, string format = "text", string configuration = "Debug", bool useProjectReferencePackages = false, bool freestanding = false, bool debug = false, bool requireVerifiedModule = false, bool emitHir = false, bool emitMir = false, bool emitCfg = false, string? defaultAllocator = null, string? panicHandler = null);
}
