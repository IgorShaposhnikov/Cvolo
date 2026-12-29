using System.CommandLine;
using Cvolo.CLI.Packages;

namespace Cvolo.Commands;

/// <summary>
/// Root CLI command that registers the build, run, check, clean, and package subcommands.
/// </summary>
internal sealed class CvoloRootCommand : RootCommand
{
	/// <summary>
	/// Creates the root command and attaches all subcommands exposed by the CLI.
	/// </summary>
	public CvoloRootCommand(
		BuildCommand buildCommand,
		NewCommand newCommand,
		RunCommand runCommand,
		CheckCommand checkCommand,
		CleanCommand cleanCommand,
		RestoreCommand restoreCommand,
		PackCommand packCommand,
		PkgCommand pkgCommand)
		: base("Cvolo Compiler - compiles C# syntax elegance to native optimized machine binaries.")
	{
		Add(buildCommand);
		Add(newCommand);
		Add(runCommand);
		Add(checkCommand);
		Add(cleanCommand);
		Add(restoreCommand);
		Add(packCommand);
		Add(pkgCommand);
	}
}
