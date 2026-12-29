using System.Text;

namespace Cvolo.Packaging;

/// <summary>
/// Deterministic framing for Sector 5 source. Each original project file is kept intact so
/// package-template consumers can parse files independently instead of treating a concatenated
/// multi-namespace buffer as one compilation unit. Older unframed Sector 5 payloads remain
/// readable as a single synthetic source file.
/// </summary>
public static class PackageSourceBundle
{
	/// <summary>
	/// Header that identifies a framed source bundle.
	/// </summary>
	private const string Header = "/* cvolo-source-bundle-v1 */\n";

	/// <summary>
	/// Prefix of each framed source file marker.
	/// </summary>
	private const string FilePrefix = "/* cvolo-source-file ";

	/// <summary>
	/// Suffix that closes each framed source file marker.
	/// </summary>
	private const string FileSuffix = " */\n";

	/// <summary>
	/// One source file preserved inside the framed source bundle.
	/// </summary>
	/// <param name="RelativePath">
	/// Project-relative path of the original source file.
	/// </param>
	/// <param name="Source">
	/// Original contents of the source file.
	/// </param>
	public sealed record SourceFile(string RelativePath, string Source);

	/// <summary>
	/// Builds a deterministic source bundle from the project source files.
	/// </summary>
	/// <param name="sourceFiles">
	/// Absolute source file paths to include in the bundle.
	/// </param>
	/// <param name="projectDirectory">
	/// Project directory used to derive stable relative paths.
	/// </param>
	/// <returns>
	/// The framed source bundle text.
	/// </returns>
	public static string Build(IReadOnlyList<string> sourceFiles, string projectDirectory)
	{
		ArgumentNullException.ThrowIfNull(sourceFiles);
		ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);

		var builder = new StringBuilder(Header);
		var orderedPaths = sourceFiles
			.OrderBy(sourcePath => Path.GetRelativePath(projectDirectory, sourcePath), StringComparer.Ordinal);

		foreach (var path in orderedPaths)
		{
			var relativePath = Path.GetRelativePath(projectDirectory, path).Replace('\\', '/');
			var source = File.ReadAllText(path);
			var encodedPath = Convert.ToBase64String(Encoding.UTF8.GetBytes(relativePath));
			builder.Append(FilePrefix)
				.Append(encodedPath)
				.Append(' ')
				.Append(source.Length)
				.Append(FileSuffix)
				.Append(source);
		}

		return builder.ToString();
	}

	/// <summary>
	/// Parses a framed Sector 5 source bundle into its original files.
	/// </summary>
	/// <param name="sourceBuffer">
	/// Framed source bundle text to parse.
	/// </param>
	/// <returns>
	/// The decoded source files in bundle order.
	/// </returns>
	public static IReadOnlyList<SourceFile> Parse(string sourceBuffer)
	{
		if (string.IsNullOrEmpty(sourceBuffer))
			return [];

		if (!sourceBuffer.StartsWith(Header, StringComparison.Ordinal))
		{
			var message = "Package Sector 5 source bundle uses an obsolete unframed format; rebuild the package with the current compiler.";

			throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
		}

		var files = new List<SourceFile>();
		var offset = Header.Length;

		while (offset < sourceBuffer.Length)
		{
			if (!sourceBuffer.AsSpan(offset).StartsWith(FilePrefix, StringComparison.Ordinal))
			{
				var message = "Package Sector 5 source bundle is malformed.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
			}

			var markerEnd = sourceBuffer.IndexOf(FileSuffix, offset, StringComparison.Ordinal);
			if (markerEnd < 0)
			{
				var message = "Package Sector 5 source bundle has an unterminated file header.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
			}

			var marker = sourceBuffer[(offset + FilePrefix.Length)..markerEnd];
			var separator = marker.LastIndexOf(' ');
			var invalidLengthMessage = "Package Sector 5 source bundle contains an invalid source length.";

			if (separator <= 0)
				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, invalidLengthMessage);

			if (!int.TryParse(marker[(separator + 1)..], out var sourceLength))
				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, invalidLengthMessage);

			if (sourceLength < 0)
				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, invalidLengthMessage);

			string relativePath;

			try
			{
				relativePath = Encoding.UTF8.GetString(Convert.FromBase64String(marker[..separator]));
			}
			catch (FormatException ex)
			{
				var message = "Package Sector 5 source bundle contains an invalid file path.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message, ex.Message);
			}

			var sourceStart = markerEnd + FileSuffix.Length;
			if (sourceLength > sourceBuffer.Length - sourceStart)
			{
				var message = "Package Sector 5 source bundle is truncated.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
			}

			files.Add(new SourceFile(relativePath, sourceBuffer.Substring(sourceStart, sourceLength)));
			offset = sourceStart + sourceLength;
		}

		return files;
	}
}
