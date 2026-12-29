using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cvolo.Core.Packages;

/// <summary>
/// A contiguous byte range within a specific physical sector (§1.10).
/// </summary>
/// <param name="Offset">
/// Byte offset relative to the start of the sector's payload.
/// </param>
/// <param name="Length">
/// Logical length of the range in bytes.
/// </param>
public sealed record CvlSectorRange(ulong Offset, ulong Length);

/// <summary>
/// A single target slice: the canonical LLVM triple plus the physical boundaries of its
/// compiled artifacts inside Sector 2 (AOT objects) and Sector 3 (LLVM bitcode).
/// </summary>
/// <param name="Triple">
/// The canonical LLVM target triple identifying this slice.
/// </param>
/// <param name="Sector2">
/// Bounds of the compiled AOT object payload in Sector 2.
/// </param>
/// <param name="Sector3">
/// Bounds of the LLVM bitcode payload in Sector 3.
/// </param>
public sealed record CvlSliceEntry(string Triple, CvlSectorRange Sector2, CvlSectorRange Sector3);

/// <summary>
/// Parses and validates the Universal Slice Manifest (§1.10) stored at the start of Sector 1:
/// <c>[ manifest length : uint32_le ][ manifest JSON ][ layout/FFI metadata ]</c>.
/// </summary>
public sealed class CvlSliceManifest
{
	/// <summary>
	/// Maximum allowed manifest JSON size: 1 MiB.
	/// </summary>
	public const uint MaxManifestSize = 1024u * 1024u;

	/// <summary>
	/// Maximum allowed trailing layout/FFI metadata size: 8 MiB.
	/// </summary>
	public const uint MaxLayoutMetadataSize = 8u * 1024u * 1024u;

	/// <summary>
	/// The canonical manifest format identifier required in the JSON payload.
	/// </summary>
	private const string FormatId = "cvlib.slice-manifest.v1";

	/// <summary>
	/// JSON options shared by manifest parsing; comments and trailing commas are tolerated, property names are case-sensitive.
	/// </summary>
	private static readonly JsonSerializerOptions _jsonOptions = new()
	{
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
		PropertyNameCaseInsensitive = false
	};

	/// <summary>
	/// The parsed, validated list of target slices.
	/// </summary>
	public IReadOnlyList<CvlSliceEntry> Slices { get; }

	/// <summary>
	/// Trailing layout / FFI metadata bytes (Sector 1 remainder, after the JSON manifest).
	/// </summary>
	public ReadOnlyMemory<byte> LayoutMetadata { get; }

	/// <summary>
	/// Stores validated manifest contents; construction is restricted to <see cref="Parse"/>.
	/// </summary>
	/// <param name="slices">
	/// The validated slices in manifest order.
	/// </param>
	/// <param name="layoutMetadata">
	/// The trailing layout/FFI metadata bytes after the manifest JSON.
	/// </param>
	private CvlSliceManifest(IReadOnlyList<CvlSliceEntry> slices, ReadOnlyMemory<byte> layoutMetadata)
	{
		Slices = slices;
		LayoutMetadata = layoutMetadata;
	}

	/// <summary>
	/// Parses the Sector 1 payload: reads the uint32_le manifest length, extracts the JSON
	/// manifest, and validates bounds, duplicates, and overlaps per the CVLF specification.
	/// </summary>
	/// <param name="sector1Payload">
	/// The raw Sector 1 payload bytes.
	/// </param>
	/// <param name="sector2Length">
	/// Physical length of Sector 2 (bounds check for slices).
	/// </param>
	/// <param name="sector3Length">
	/// Physical length of Sector 3 (bounds check for slices).
	/// </param>
	/// <param name="baseOffset">
	/// Absolute offset of Sector 1 in the container, for accurate diagnostic offsets.
	/// </param>
	/// <returns>
	/// The parsed and validated manifest together with its trailing layout metadata.
	/// </returns>
	/// <exception cref="CvlFormatException">
	/// The manifest length, JSON shape, slice bounds, duplicates, or range overlaps violate the format contract.
	/// </exception>
	public static CvlSliceManifest Parse(
		ReadOnlySpan<byte> sector1Payload,
		ulong sector2Length,
		ulong sector3Length,
		long baseOffset = 0)
	{
		if (sector1Payload.Length < 4)
		{
			var message = "Sector 1 payload is too small to contain the manifest length prefix.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.ManifestOverflowsSector, baseOffset, message);
		}

		var manifestLength = BinaryPrimitives.ReadUInt32LittleEndian(sector1Payload[..4]);

		if (manifestLength > MaxManifestSize)
		{
			var message = $"Slice manifest length ({manifestLength} bytes) exceeds limit ({MaxManifestSize} bytes).";

			throw new CvlFormatException(CvlFormatDiagnosticIds.ManifestTooLarge, baseOffset + 4, message);
		}

		if (4L + manifestLength > sector1Payload.Length)
		{
			var message = $"Slice manifest length ({manifestLength} bytes) overflows Sector 1 payload ({sector1Payload.Length} bytes).";

			throw new CvlFormatException(CvlFormatDiagnosticIds.ManifestOverflowsSector, baseOffset + 4, message);
		}

		var layoutMetadataLength = sector1Payload.Length - 4L - manifestLength;
		if (layoutMetadataLength > MaxLayoutMetadataSize)
		{
			var message = $"Layout metadata length ({layoutMetadataLength} bytes) exceeds limit ({MaxLayoutMetadataSize} bytes).";

			throw new CvlFormatException(CvlFormatDiagnosticIds.ManifestTooLarge, baseOffset + 4 + manifestLength, message);
		}

		var manifestSpan = sector1Payload.Slice(4, (int)manifestLength);
		var layoutMetadata = sector1Payload.Slice(4 + (int)manifestLength).ToArray();

		ManifestDto? dto;

		try
		{
			dto = JsonSerializer.Deserialize<ManifestDto>(manifestSpan, _jsonOptions);
		}
		catch (JsonException ex)
		{
			var message = "Slice manifest JSON parsing failed.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SliceManifestMalformed, baseOffset + 4, message, ex.Message);
		}

		if (dto is null || dto.Format != FormatId)
		{
			var message = "Slice manifest has an invalid or missing 'Format' identifier.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SliceManifestMalformed, baseOffset + 4, message);
		}

		var slices = new List<CvlSliceEntry>();
		var seenTriples = new HashSet<string>(StringComparer.Ordinal);
		var s2Ranges = new List<CvlSectorRange>();
		var s3Ranges = new List<CvlSectorRange>();

		if (dto.Slices is not null)
		{
			foreach (var slice in dto.Slices)
			{
				if (string.IsNullOrWhiteSpace(slice.Triple))
				{
					var message = "A slice entry in the manifest is missing the required 'Triple' field.";

					throw new CvlFormatException(CvlFormatDiagnosticIds.SliceManifestMalformed, baseOffset + 4, message);
				}

				var isDuplicateTriple = !seenTriples.Add(slice.Triple);
				if (isDuplicateTriple)
				{
					var message = $"Duplicate slice triple '{slice.Triple}' in manifest.";

					throw new CvlFormatException(CvlFormatDiagnosticIds.DuplicateSliceTriple, baseOffset + 4, message);
				}

				var s2 = new CvlSectorRange(slice.Sector2?.Offset ?? 0, slice.Sector2?.Length ?? 0);
				var s3 = new CvlSectorRange(slice.Sector3?.Offset ?? 0, slice.Sector3?.Length ?? 0);

				if (s2.Length > 0)
				{
					ValidateRangeBounds(s2, sector2Length, 2, slice.Triple, baseOffset);
				}

				if (s3.Length > 0)
				{
					ValidateRangeBounds(s3, sector3Length, 3, slice.Triple, baseOffset);
				}

				slices.Add(new CvlSliceEntry(slice.Triple, s2, s3));

				if (s2.Length > 0)
				{
					s2Ranges.Add(s2);
				}

				if (s3.Length > 0)
				{
					s3Ranges.Add(s3);
				}
			}
		}

		ValidateNoOverlaps(s2Ranges, 2, baseOffset);
		ValidateNoOverlaps(s3Ranges, 3, baseOffset);

		return new CvlSliceManifest(slices, layoutMetadata);
	}

	/// <summary>
	/// Ensures a slice range lies inside its physical sector bounds.
	/// </summary>
	/// <param name="range">
	/// The slice range to validate.
	/// </param>
	/// <param name="sectorLength">
	/// Total physical payload length of the sector containing the range.
	/// </param>
	/// <param name="sectorId">
	/// The 1-indexed sector identifier used in diagnostics.
	/// </param>
	/// <param name="triple">
	/// The slice triple used in diagnostics.
	/// </param>
	/// <param name="baseOffset">
	/// Absolute offset of Sector 1 in the container, for accurate diagnostic offsets.
	/// </param>
	/// <exception cref="CvlFormatException">
	/// The range extends past the sector payload length.
	/// </exception>
	private static void ValidateRangeBounds(CvlSectorRange range, ulong sectorLength, int sectorId, string triple, long baseOffset)
	{
		if (range.Offset > sectorLength || range.Length > sectorLength - range.Offset)
		{
			var message = $"Slice '{triple}' range out of bounds in Sector {sectorId}. Offset {range.Offset} + Length {range.Length} exceeds Sector Length {sectorLength}.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SliceOverlap, baseOffset + 4, message);
		}
	}

	/// <summary>
	/// Ensures no two ranges inside the same sector overlap after sorting them by offset.
	/// </summary>
	/// <param name="ranges">
	/// The non-empty ranges to check; the list is sorted in place by offset.
	/// </param>
	/// <param name="sectorId">
	/// The 1-indexed sector identifier used in diagnostics.
	/// </param>
	/// <param name="baseOffset">
	/// Absolute offset of Sector 1 in the container, for accurate diagnostic offsets.
	/// </param>
	/// <exception cref="CvlFormatException">
	/// Two ranges in the sector overlap.
	/// </exception>
	private static void ValidateNoOverlaps(List<CvlSectorRange> ranges, int sectorId, long baseOffset)
	{
		if (ranges.Count <= 1)
			return;

		ranges.Sort((left, right) => left.Offset.CompareTo(right.Offset));

		for (var i = 1; i < ranges.Count; i++)
		{
			var previous = ranges[i - 1];
			var current = ranges[i];
			if (current.Offset < previous.Offset + previous.Length)
			{
				var message = $"Overlapping slice ranges in Sector {sectorId}. Range at {current.Offset} overlaps range ending at {previous.Offset + previous.Length}.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.SliceOverlap, baseOffset + 4, message);
			}
		}
	}

	/// <summary>
	/// JSON projection of the top-level manifest object.
	/// </summary>
	private sealed class ManifestDto
	{
		/// <summary>
		/// The required manifest format identifier.
		/// </summary>
		[JsonPropertyName("Format")]
		public string? Format { get; set; }

		/// <summary>
		/// The optional list of target slices; a missing list is treated as no slices.
		/// </summary>
		[JsonPropertyName("Slices")]
		public List<SliceDto>? Slices { get; set; }
	}

	/// <summary>
	/// JSON projection of a single slice entry.
	/// </summary>
	private sealed class SliceDto
	{
		/// <summary>
		/// The target triple identifying the slice.
		/// </summary>
		[JsonPropertyName("Triple")]
		public string? Triple { get; set; }

		/// <summary>
		/// The optional Sector 2 range for the slice.
		/// </summary>
		[JsonPropertyName("Sector2")]
		public RangeDto? Sector2 { get; set; }

		/// <summary>
		/// The optional Sector 3 range for the slice.
		/// </summary>
		[JsonPropertyName("Sector3")]
		public RangeDto? Sector3 { get; set; }
	}

	/// <summary>
	/// JSON projection of a sector range with offset and length fields.
	/// </summary>
	private sealed class RangeDto
	{
		/// <summary>
		/// The byte offset of the range relative to the sector payload.
		/// </summary>
		[JsonPropertyName("Offset")]
		public ulong Offset { get; set; }

		/// <summary>
		/// The length of the range in bytes.
		/// </summary>
		[JsonPropertyName("Length")]
		public ulong Length { get; set; }
	}
}
