using System.CommandLine;
using Cvolo.Drivers;

namespace Cvolo.Commands;

internal sealed class CheckCommand : Command
{
	private readonly ICompilerDriver _compilerDriver;

	public CheckCommand(ICompilerDriver compilerDriver) : base("check", "Runs syntactic parsing and binder-level semantic validations without compiling.")
	{
		_compilerDriver = compilerDriver;

		var pathArg = new Argument<string>("path") { Description = "The path to the Cvolo source file, directory, or .cvlproj file." };
		var legacyVisibilityOption = new Option<bool>("--legacy-visibility") { Description = "Disable the visibility system and treat all declarations as public (v0.2.0-alpha behavior)" };
		var strictOption = new Option<bool>("--strict-option") { Description = "Disable the '?' optional type syntax; require explicit Option<T> types" };
		var formatOption = new Option<string>("--format") { Description = "The format of the diagnostic output (text, json)." };
		var freestandingOption = new Option<bool>("--freestanding") { Description = "Check with only the Base SDK layer; System library dependencies are rejected." };
		var verifiedOption = new Option<bool>("--verified") { Description = "Require full verified MIR admission during semantic checking." };

		Add(pathArg);
		Add(legacyVisibilityOption);
		Add(strictOption);
		Add(formatOption);
		Add(freestandingOption);
		Add(verifiedOption);

		SetAction(parseResult =>
		{
			var formatVal = parseResult.GetValue(formatOption) ?? "text";

			var path = parseResult.GetValue(pathArg)!;
			var legacyVisibilityVal = parseResult.GetValue(legacyVisibilityOption);
			var strictOptionVal = parseResult.GetValue(strictOption);
			var freestandingVal = parseResult.GetValue(freestandingOption);
			var verifiedVal = parseResult.GetValue(verifiedOption);
			return _compilerDriver.Compile(path, llvmOnly: false, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true, legacyVisibility: legacyVisibilityVal, strictOption: strictOptionVal, format: formatVal, freestanding: freestandingVal, requireVerifiedModule: verifiedVal);
		});
	}
}
