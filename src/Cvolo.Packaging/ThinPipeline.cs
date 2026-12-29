using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cvolo.Core.Packages;
using NSec.Cryptography;

namespace Cvolo.Packaging;

/// <summary>
/// Writes a thin archive that keeps only the selected target slice and requested metadata.
/// </summary>
public static class ThinPipeline
{
	/// <summary>
	/// Writes a single-target archive with optional source and binary payloads removed.
	/// </summary>
	/// <param name="archive">
	/// The verified source archive to thin.
	/// </param>
	/// <param name="triple">
	/// The host triple of the one slice kept in the output.
	/// </param>
	/// <param name="outputPath">
	/// The destination archive path.
	/// </param>
	/// <param name="key">
	/// The signing key used for the output archive.
	/// </param>
	/// <param name="stripSource">
	/// Removes the source sector when <see langword="true"/>.
	/// </param>
	/// <param name="stripBinaries">
	/// Removes the binaries sector when <see langword="true"/>.
	/// </param>
	public static void Write(CvlArchive archive, string triple, string outputPath, Key key, bool stripSource = false, bool stripBinaries = false)
	{
		var slice = archive.Manifest.Slices.SingleOrDefault(s => s.Triple == triple);
		if (slice is null)
		{
			var missingSliceMessage = $"No slice for host triple '{triple}'.";

			throw new PackageException(CvlFormatDiagnosticIds.MissingTargetSlice, missingSliceMessage);
		}

		if (slice.Sector2.Length == 0 && slice.Sector3.Length == 0)
		{
			var missingArtifactsMessage = $"Host slice for '{triple}' has no compiled artifacts.";

			throw new PackageException(CvlFormatDiagnosticIds.MissingTargetSlice, missingArtifactsMessage);
		}

		WriteCore(archive, triple, outputPath, key, slice, stripSource, stripBinaries);
	}

	/// <summary>
	/// Rebuilds the metadata sectors for one slice and writes the thinned archive.
	/// </summary>
	/// <param name="archive">
	/// The verified source archive.
	/// </param>
	/// <param name="triple">
	/// The host triple of the selected slice.
	/// </param>
	/// <param name="outputPath">
	/// The destination archive path.
	/// </param>
	/// <param name="key">
	/// The signing key used for the output archive.
	/// </param>
	/// <param name="slice">
	/// The selected slice entry, or null when only an empty shell is written.
	/// </param>
	/// <param name="stripSource">
	/// Removes the source sector when <see langword="true"/>.
	/// </param>
	/// <param name="stripBinaries">
	/// Removes the binaries sector when <see langword="true"/>.
	/// </param>
	private static void WriteCore(CvlArchive archive, string triple, string outputPath, Key key, CvlSliceEntry? slice, bool stripSource, bool stripBinaries)
	{
		var payload = archive.GetSectorPayload(1);
		var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(payload));
		var manifest = JsonNode.Parse(payload.Slice(4, length))!.AsObject();
		var sliceEntries = new[]
		{
			new CvlSliceEntry(triple, new(0, slice?.Sector2.Length ?? 0), new(0, slice?.Sector3.Length ?? 0))
		};
		manifest["Slices"] = JsonSerializer.SerializeToNode(sliceEntries);
		var json = JsonSerializer.SerializeToUtf8Bytes(manifest);
		var metadataObject = JsonNode.Parse(payload[(4 + length)..])?.AsObject();
		if (metadataObject?["TargetLayouts"] is JsonArray targetLayouts)
		{
			var matchingLayouts = targetLayouts
				.Where(entry => string.Equals(entry?["Target"]?.GetValue<string>(), triple, StringComparison.Ordinal))
				.ToArray();
			metadataObject["TargetLayouts"] = JsonSerializer.SerializeToNode(matchingLayouts);
		}

		var trailing = metadataObject is null ? [] : JsonSerializer.SerializeToUtf8Bytes(metadataObject);
		var metadata = new byte[4 + json.Length + trailing.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(metadata, (uint)json.Length);
		json.CopyTo(metadata, 4);
		trailing.CopyTo(metadata.AsSpan(4 + json.Length));
		var writer = new CvlArchiveWriter
		{
			CompilerToolchainVersion = archive.Header.CompilerToolchainVersion,
			IntendedLlvmBackendVersion = archive.Header.IntendedLlvmBackendVersion
		};
		writer.SetSector(1, metadata);
		writer.SetSector(2, slice is null ? [] : Extract(archive, 2, slice.Sector2));
		writer.SetSector(3, slice is null ? [] : Extract(archive, 3, slice.Sector3));

		for (var sector = 4; sector <= archive.Sectors.Count; sector++)
		{
			if (ShouldStripSector(sector))
			{
				writer.SetSector(sector, Array.Empty<byte>());

				continue;
			}

			writer.SetSector(sector, archive.GetSectorPayload(sector).ToArray());
		}

		writer.Write(outputPath, key);

		// <summary>
		// Reports whether the sector holds optional metadata excluded by the strip flags.
		// </summary>
		bool ShouldStripSector(int sector)
		{
			if (sector == 4 && stripBinaries)
				return true;

			if (sector == 5 && stripSource)
				return true;

			return false;
		}
	}

	/// <summary>
	/// Extracts one slice range from a sector payload, returning empty bytes for an absent range.
	/// </summary>
	/// <param name="archive">
	/// The archive whose sector payload is sliced.
	/// </param>
	/// <param name="sector">
	/// The one-based sector index to read.
	/// </param>
	/// <param name="range">
	/// The byte range within the sector.
	/// </param>
	/// <returns>
	/// The extracted slice bytes, or an empty array when the range length is zero.
	/// </returns>
	private static byte[] Extract(CvlArchive archive, int sector, CvlSectorRange range)
	{
		if (range.Length == 0)
		{
			return [];
		}

		return archive.GetSectorPayload(sector).Slice(checked((int)range.Offset), checked((int)range.Length)).ToArray();
	}
}
