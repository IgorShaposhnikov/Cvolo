using System.CommandLine;
using Cvolo.Drivers;

namespace Cvolo.Commands;

/// <summary>
/// Configures the <c>check</c> command that runs parsing and binder-level semantic validation.
/// </summary>
internal sealed class CheckCommand : Command
{
	/// <summary>
	/// Compiler driver used to run the check-only compilation path.
	/// </summary>
	private readonly ICompilerDriver _compilerDriver;

	/// <summary>
	/// Creates the check command and registers its argument, options, and action.
	/// </summary>
	public CheckCommand(ICompilerDriver compilerDriver)
		: base("check", "Runs syntactic parsing and binder-level semantic validations without compiling.")
	{
		_compilerDriver = compilerDriver;

		var pathArg = new Argument<string>("path") { Description = "The path to the Cvolo source file, directory, or .cvlproj file." };
		var legacyVisibilityOption = new Option<bool>("--legacy-visibility") { Description = "Disable the visibility system and treat all declarations as public (v0.2.0-alpha behavior)" };
		var strictOption = new Option<bool>("--strict-option") { Description = "Disable the '?' optional type syntax; require explicit Option<T> types" };
		var formatOption = new Option<string>("--format") { Description = "The format of the diagnostic output (text, json)." };
		var freestandingOption = new Option<bool>("--freestanding") { Description = "Check with only the Base SDK layer; System library dependencies are rejected." };
		var emitHirOption = new Option<bool>("--emit-hir") { Description = "Print deterministic bound HIR operation and origin dumps to stdout without native code generation" };
		var emitMirOption = new Option<bool>("--emit-mir") { Description = "Print deterministic verified/recovery MIR inspection dumps to stdout without requiring LLVM" };
		var emitCfgOption = new Option<bool>("--emit-cfg") { Description = "Print deterministic MIR control-flow blocks, labeled edges, effects and cleanup obligations to stdout" };
		var defaultAllocatorOption = new Option<string>("--default-allocator") { Description = "Fully-qualified default allocator provider symbol; overridden by .cvlproj <DefaultAllocator>." };
		var panicHandlerOption = new Option<string>("--panic-handler") { Description = "Fully-qualified panic handler provider symbol; overridden by .cvlproj <PanicHandler>." };
		// Legacy module boundary is retired; executable checking is always verified.

		Add(pathArg);
		Add(legacyVisibilityOption);
		Add(strictOption);
		Add(formatOption);
		Add(freestandingOption);
		Add(emitHirOption);
		Add(emitMirOption);
		Add(emitCfgOption);
		Add(defaultAllocatorOption);
		Add(panicHandlerOption);

		SetAction(ExecuteCheckCommand);

		// <summary>
		// Isolates the command action from option registration and forwards parsed values to the driver.
		// </summary>
		int ExecuteCheckCommand(ParseResult parseResult)
		{
			var formatVal = parseResult.GetValue(formatOption) ?? "text";

			var path = parseResult.GetValue(pathArg)!;
			var legacyVisibilityVal = parseResult.GetValue(legacyVisibilityOption);
			var strictOptionVal = parseResult.GetValue(strictOption);
			var freestandingVal = parseResult.GetValue(freestandingOption);
			var emitHirVal = parseResult.GetValue(emitHirOption);
			var emitMirVal = parseResult.GetValue(emitMirOption);
			var emitCfgVal = parseResult.GetValue(emitCfgOption);
			var defaultAllocatorVal = parseResult.GetValue(defaultAllocatorOption);
			var panicHandlerVal = parseResult.GetValue(panicHandlerOption);
			var verifiedVal = false;

			return _compilerDriver.Compile(
				path,
				llvmOnly: false,
				isShared: false,
				emitIr: false,
				optLevel: "O0",
				checkOnly: true,
				legacyVisibility: legacyVisibilityVal,
				strictOption: strictOptionVal,
				format: formatVal,
				freestanding: freestandingVal,
				requireVerifiedModule: verifiedVal,
				emitHir: emitHirVal,
				emitMir: emitMirVal,
				emitCfg: emitCfgVal,
				defaultAllocator: defaultAllocatorVal,
				panicHandler: panicHandlerVal);
		}
	}
}
