using System.CommandLine;
using Cvolo.Packaging;

namespace Cvolo.CLI.Packages;

/// <summary>
/// Command that verifies and installs a local package archive.
/// </summary>
public sealed class InstallCommand : Command
{
	/// <summary>
	/// Creates the install command with the installer used to verify and cache archives.
	/// </summary>
	/// <param name="installer">Package installer that validates and caches local archives.</param>
	public InstallCommand(PackageInstaller installer)
		: base("install", "Verify, thin for the host, and cache a local .cvlib archive.")
	{
		var path = new Argument<string>("path")
		{
			Description = "Local .cvlib archive."
		};
		Add(path);
		SetAction(parseResult => Install(parseResult));

		// <summary>
		// Verifies and installs the requested archive, reporting metadata or an error.
		// </summary>
		int Install(ParseResult parseResult)
		{
			try
			{
				var archivePath = parseResult.GetValue(path)!;
				var result = installer.InstallFromFile(archivePath);
				var installedMessage = result.AlreadyInstalled
					? "Already installed."
					: $"Installed {result.PackageId} {result.Version} → {result.OutputPath}";
				Console.WriteLine(installedMessage);
				Console.WriteLine($"  Source: {result.Source}");
				Console.WriteLine($"  Hash:   {result.ContentHash}");

				if (result.WasUnsigned)
				{
					var warningMessage = $"warning {PackageDiagnosticIds.UnsignedWarning}: Package '{result.PackageId}@{result.Version}' is unsigned; accepted because no trusted-key policy is configured.";
					Console.Error.WriteLine(warningMessage);
				}

				return 0;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"error: {ex.Message}");

				return 1;
			}
		}
	}
}
