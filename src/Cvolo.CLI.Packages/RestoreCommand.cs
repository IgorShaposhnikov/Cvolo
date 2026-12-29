using System.CommandLine;
using Cvolo.Packaging;

namespace Cvolo.CLI.Packages;

/// <summary>
/// Command that restores project package dependencies from local feeds and lock files.
/// </summary>
public sealed class RestoreCommand : Command
{
	/// <summary>
	/// Service used to restore package dependencies.
	/// </summary>
	private readonly PackageRestoreService _restoreService;

	/// <summary>
	/// Resolves the current working directory for manifest discovery.
	/// </summary>
	private readonly Func<string> _workingDirectory;

	/// <summary>
	/// Writer that receives restore summaries.
	/// </summary>
	private readonly TextWriter _stdout;

	/// <summary>
	/// Writer that receives restore errors.
	/// </summary>
	private readonly TextWriter _stderr;

	/// <summary>
	/// Creates a restore command that uses the standard console streams.
	/// </summary>
	/// <param name="restoreService">Service used to restore package dependencies.</param>
	public RestoreCommand(PackageRestoreService restoreService)
		: this(restoreService, Directory.GetCurrentDirectory, Console.Out, Console.Error)
	{
	}

	/// <summary>
	/// Creates a restore command with explicit working-directory and output dependencies.
	/// </summary>
	/// <param name="restoreService">Service used to restore package dependencies.</param>
	/// <param name="workingDirectory">Returns the current working directory.</param>
	/// <param name="stdout">Writer that receives restore summaries.</param>
	/// <param name="stderr">Writer that receives restore errors.</param>
	public RestoreCommand(
		PackageRestoreService restoreService,
		Func<string> workingDirectory,
		TextWriter stdout,
		TextWriter stderr)
		: base("restore", "Restore project package dependencies from local feeds and cvolo.lock.json.")
	{
		_restoreService = restoreService ?? throw new ArgumentNullException(nameof(restoreService));
		_workingDirectory = workingDirectory ?? throw new ArgumentNullException(nameof(workingDirectory));
		_stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
		_stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));

		SetAction(_ => Run());
	}

	/// <summary>
	/// Restores dependencies for the current project and reports the result.
	/// </summary>
	/// <returns>
	/// Zero on success; otherwise one.
	/// </returns>
	private int Run()
	{
		try
		{
			var manifest = ProjectManifest.Load(_workingDirectory());
			var result = _restoreService.Restore(manifest);
			var lockMessage = result.LockFileUpdated
				? $"Restored {manifest.PackageId}: updated {Path.GetFileName(result.LockFilePath)}."
				: $"Restored {manifest.PackageId}: lock file is up to date.";
			_stdout.WriteLine(lockMessage);
			_stdout.WriteLine($"  Installed: {result.InstalledPackages}");
			_stdout.WriteLine($"  Cached:    {result.CachedPackages}");

			return 0;
		}
		catch (PackageException ex)
		{
			_stderr.WriteLine($"error: {ex.Message}");

			if (ex.Detail is not null)
			{
				_stderr.WriteLine(ex.Detail);
			}

			return 1;
		}
		catch (Exception ex)
		{
			_stderr.WriteLine($"error: {ex.Message}");

			return 1;
		}
	}
}
