using System.IO;

namespace Cvolo.Tests.Shared;

/// <summary>
/// File-system cleanup helpers for tests. Native compilers and executed test binaries can
/// leave a just-closed executable temporarily locked by indexing or antivirus scanners, so
/// recursive cleanup retries briefly before surfacing the failure.
/// </summary>
public static class TestFileSystem
{
	public static void DeleteDirectory(string path)
	{
		if (!Directory.Exists(path))
			return;

		for (var attempt = 0; ; attempt++)
		{
			try
			{
				Directory.Delete(path, recursive: true);
				return;
			}
			catch (IOException) when (attempt < 20 && Directory.Exists(path))
			{
				Thread.Sleep(100);
			}
			catch (UnauthorizedAccessException) when (attempt < 20 && Directory.Exists(path))
			{
				Thread.Sleep(100);
			}
		}
	}
}
