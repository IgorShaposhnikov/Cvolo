using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cvolo.Core.Packages;
using NSec.Cryptography;

namespace Cvolo.Packaging;

public static class ThinPipeline
{
	public static void Write(CvlArchive archive, string triple, string outputPath, Key key, bool stripSource = false, bool stripBinaries = false)
	{
		var slice = archive.Manifest.Slices.SingleOrDefault(s => s.Triple == triple)
			?? throw new PackageException(CvlFormatDiagnosticIds.MissingTargetSlice, $"No slice for host triple '{triple}'.");
		WriteCore(archive, triple, outputPath, key, slice, stripSource, stripBinaries);
	}

	public static void WriteSourceFallback(CvlArchive archive, string triple, string outputPath, Key key, bool stripBinaries = false)
	{
		if (string.IsNullOrEmpty(archive.ReadSourceBuffer()))
			throw new PackageException(CvlFormatDiagnosticIds.MissingTargetSlice, $"No source fallback is available for host triple '{triple}'.");
		WriteCore(archive, triple, outputPath, key, null, stripSource: false, stripBinaries);
	}

	private static void WriteCore(CvlArchive archive, string triple, string outputPath, Key key, CvlSliceEntry? slice, bool stripSource, bool stripBinaries)
	{
		var payload = archive.GetSectorPayload(1);
		var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(payload));
		var manifest = JsonNode.Parse(payload.Slice(4, length))!.AsObject();
		manifest["Slices"] = JsonSerializer.SerializeToNode(new[]
		{
			new CvlSliceEntry(triple, new(0, slice?.Sector2.Length ?? 0), new(0, slice?.Sector3.Length ?? 0))
		});
		var json = JsonSerializer.SerializeToUtf8Bytes(manifest);
		var metadataObject = JsonNode.Parse(payload[(4 + length)..])?.AsObject();
		if (metadataObject?["TargetLayouts"] is JsonArray targetLayouts)
		{
			metadataObject["TargetLayouts"] = JsonSerializer.SerializeToNode(
				targetLayouts
					.Where(entry => string.Equals(entry?["Target"]?.GetValue<string>(), triple, StringComparison.Ordinal))
					.ToArray());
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
			writer.SetSector(sector, (sector == 4 && stripBinaries) || (sector == 5 && stripSource)
				? Array.Empty<byte>() : archive.GetSectorPayload(sector).ToArray());
		writer.Write(outputPath, key);
	}

	private static byte[] Extract(CvlArchive archive, int sector, CvlSectorRange range)
	{
		if (range.Length == 0)
		{
			return [];
		}
		else
		{
			return archive.GetSectorPayload(sector).Slice(checked((int)range.Offset), checked((int)range.Length)).ToArray();
		}
	}
}
