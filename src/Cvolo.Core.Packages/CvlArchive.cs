using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;
using K4os.Compression.LZ4.Streams;

namespace Cvolo.Core.Packages;

/// <summary>
/// A memory-mapped handle to a validated .cvlib archive.
/// Retains ownership of the underlying mapped views and must be disposed.
/// </summary>
public sealed unsafe class CvlArchive : IDisposable
{
	/// <summary>
	/// The memory-mapped file backing every span exposed by the archive.
	/// </summary>
	private readonly MemoryMappedFile _mmf;

	/// <summary>
	/// The read-only mapped view accessor whose pointer is released on disposal.
	/// </summary>
	private readonly MemoryMappedViewAccessor _accessor;

	/// <summary>
	/// The base address of the mapped view used to build zero-allocation spans.
	/// </summary>
	private readonly byte* _basePointer;

	/// <summary>
	/// The validated 80-byte root header of the archive.
	/// </summary>
	public CvlArchiveHeader Header { get; }

	/// <summary>
	/// The validated sector index entries in physical sector order (1-indexed sector IDs).
	/// </summary>
	public IReadOnlyList<CvlSectorIndexEntry> Sectors { get; }

	/// <summary>
	/// The parsed and validated slice manifest from Sector 1.
	/// </summary>
	public CvlSliceManifest Manifest { get; }

	/// <summary>
	/// Indicates whether the archive carries an all-zero signature block.
	/// </summary>
	public bool IsUnsigned { get; }

	/// <summary>
	/// Zero-allocation view over the 32-byte Ed25519 public key stored at the start of the signature block.
	/// Unsigned archives expose 32 zero bytes.
	/// </summary>
	public ReadOnlySpan<byte> SigningPublicKey
	{
		get => GetRawSlice(Header.SignatureOffset, 32);
	}

	/// <summary>
	/// Zero-allocation view over the 32-byte Merkle root hash stored in the container header (offset 0x20..0x3F).
	/// </summary>
	public ReadOnlySpan<byte> MerkleRootHash
	{
		get => new(_basePointer + 32, 32);
	}

	/// <summary>
	/// Returns a zero-allocation span over an arbitrary validated byte range in the archive.
	/// The range is bounded by the header-declared file size and is useful for container
	/// metadata that does not belong to a logical sector (for example the signature block).
	/// </summary>
	/// <param name="offset">
	/// Absolute byte offset from the start of the container.
	/// </param>
	/// <param name="length">
	/// Number of bytes to expose; must not extend past <see cref="CvlArchiveHeader.FileSize"/>.
	/// </param>
	/// <returns>
	/// A span over the requested bytes in the mapped archive.
	/// </returns>
	/// <exception cref="ArgumentOutOfRangeException">
	/// <paramref name="length"/> is negative, or the range falls outside the container file size.
	/// </exception>
	public ReadOnlySpan<byte> GetRawSlice(ulong offset, int length)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(length);

		if (offset > Header.FileSize || (ulong)length > Header.FileSize - offset)
		{
			var message = $"Raw archive range [{offset}, {offset + (ulong)length}) exceeds file size {Header.FileSize}.";

			throw new ArgumentOutOfRangeException(nameof(offset), message);
		}

		return new ReadOnlySpan<byte>(_basePointer + offset, length);
	}

	/// <summary>
	/// Wraps an already mapped and validated archive; ownership of the mapping transfers to this instance.
	/// </summary>
	internal CvlArchive(
		MemoryMappedFile mmf,
		MemoryMappedViewAccessor accessor,
		byte* basePointer,
		CvlArchiveHeader header,
		IReadOnlyList<CvlSectorIndexEntry> sectors,
		CvlSliceManifest manifest,
		bool isUnsigned)
	{
		_mmf = mmf;
		_accessor = accessor;
		_basePointer = basePointer;
		Header = header;
		Sectors = sectors;
		Manifest = manifest;
		IsUnsigned = isUnsigned;
	}

	/// <summary>
	/// Returns a zero-allocation span over the requested sector's payload bytes.
	/// Sector IDs are 1-indexed (e.g., 1 = Metadata, 2 = Native Objects, etc.).
	/// Returns an empty span if the sector is missing or empty.
	/// </summary>
	/// <param name="sectorId">
	/// The 1-indexed physical sector identifier within the validated sector table.
	/// </param>
	/// <returns>
	/// A span over the sector payload, or an empty span when the sector length is zero.
	/// </returns>
	/// <exception cref="ArgumentOutOfRangeException">
	/// <paramref name="sectorId"/> is outside the range of sectors present in the archive.
	/// </exception>
	public ReadOnlySpan<byte> GetSectorPayload(int sectorId)
	{
		if (sectorId < 1 || sectorId > Sectors.Count)
		{
			var message = $"Sector {sectorId} does not exist in this archive.";

			throw new ArgumentOutOfRangeException(nameof(sectorId), message);
		}

		var entry = Sectors[sectorId - 1];
		if (entry.Length == 0)
			return ReadOnlySpan<byte>.Empty;

		return new ReadOnlySpan<byte>(_basePointer + entry.Offset, (int)entry.Length);
	}

	/// <summary>
	/// Decompresses Sector 5 (EMBEDDED_SOURCE_BUFFER) into the original UTF-8 `.cvl` source (§1.9).
	/// Returns an empty string when the sector is absent. Throws <see cref="CvlFormatException"/>
	/// (CVLF1913) on wrong LZ4 magic, truncated streams, advertised size over the 1 GiB limit,
	/// or invalid UTF-8 after decompression.
	/// </summary>
	/// <returns>
	/// The decompressed source text, or an empty string when Sector 5 is missing or empty.
	/// </returns>
	/// <exception cref="CvlFormatException">
	/// The Sector 5 payload is not a valid LZ4 frame or does not decode to valid UTF-8 within the size limit.
	/// </exception>
	public string ReadSourceBuffer()
	{
		if (Sectors.Count < 5 || Sectors[4].Length == 0)
			return string.Empty;

		var entry = Sectors[4];
		var payload = GetSectorPayload(5);
		var entryOffset = (long)entry.Offset;

		// §1.9: length > 0 => payload MUST begin with the LZ4 frame magic 04 22 4D 18.
		if (!HasLz4FrameMagic(payload))
		{
			var message = "Sector 5 payload does not start with the LZ4 frame magic.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
		}

		// Parse the LZ4 frame descriptor to read the advertised content size so we can reject
		// oversized frames before allocating (§1.9). Layout: Magic(4) FLG(1) BD(1)
		// [ContentSize(8) if FLG.0x08] [DictID(4) if FLG.0x01] HC(1).
		var flg = payload[4];
		long advertisedContentSize = 0;

		if ((flg & 0x08) != 0)
		{
			if (payload.Length < 14)
			{
				var message = "Truncated LZ4 frame descriptor.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
			}

			advertisedContentSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(6, 8));
		}

		const long MaxSourceSize = 1024L * 1024 * 1024; // CVL_MAX_SOURCE_SIZE = 1 GiB

		if (advertisedContentSize > MaxSourceSize)
		{
			var message = $"Advertised LZ4 content size ({advertisedContentSize} bytes) exceeds the 1 GiB maximum.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
		}

		byte[] decompressed;

		try
		{
			using var input = new MemoryStream(payload.ToArray());
			using var decoder = LZ4Stream.Decode(input);
			using var output = new MemoryStream();
			var buffer = new byte[81920];
			int read;
			long total = 0;

			while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
			{
				total += read;

				if (total > MaxSourceSize)
				{
					var message = "Decompressed source exceeds the 1 GiB maximum.";

					throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
				}

				output.Write(buffer, 0, read);
			}

			if (advertisedContentSize != 0 && total != advertisedContentSize)
			{
				var message = $"Truncated LZ4 stream: advertised {advertisedContentSize} bytes but decoded {total}.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
			}

			decompressed = output.ToArray();
		}
		catch (CvlFormatException)
		{
			throw;
		}
		catch (Exception)
		{
			// The LZ4 stream APIs surface malformed input as assorted exception types; normalize them to one format error.
			var message = "LZ4 decompression failed.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
		}

		try
		{
			return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(decompressed);
		}
		catch (DecoderFallbackException)
		{
			var message = "Decompressed source is not valid UTF-8.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.DecompressionFailed, entryOffset, message);
		}
	}

	/// <summary>
	/// Releases the mapped view and underlying memory-mapped file owned by the archive.
	/// </summary>
	public void Dispose()
	{
		_accessor.SafeMemoryMappedViewHandle.ReleasePointer();
		_accessor.Dispose();
		_mmf.Dispose();
	}

	/// <summary>
	/// Checks whether the Sector 5 payload starts with the mandatory 4-byte LZ4 frame magic.
	/// </summary>
	/// <param name="payload">
	/// The raw Sector 5 payload; it must contain at least the 7-byte frame descriptor prefix.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the payload is long enough for the descriptor and begins with the LZ4 magic; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasLz4FrameMagic(ReadOnlySpan<byte> payload)
	{
		if (payload.Length < 7)
			return false;

		if (payload[0] != 0x04)
			return false;

		if (payload[1] != 0x22)
			return false;

		if (payload[2] != 0x4D)
			return false;

		return payload[3] == 0x18;
	}
}
