using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using Blake3;
using NSec.Cryptography;

namespace Cvolo.Core.Packages;

/// <summary>
/// Validates and mounts a .cvlib archive.
/// Enforces all 13 structural checks of §1.7 BEFORE any memory mapping or allocation of views,
/// then verifies the Ed25519 signature (strictly over the Merkle root) and, by default,
/// the full BLAKE3 Merkle tree.
/// </summary>
public sealed class CvlArchiveReader
{
	/// <summary>
	/// Maximum accepted physical container size (2 GiB).
	/// </summary>
	private const ulong MaxContainerSize = 2UL * 1024 * 1024 * 1024;

	/// <summary>
	/// Maximum number of physical sectors allowed by the container format.
	/// </summary>
	private const ulong MaxSectors = 64;

	/// <summary>
	/// Alignment unit for headers, index tables, signatures, and sector payloads.
	/// </summary>
	private const uint PageSize = 4096;

	/// <summary>
	/// Prevents instantiation; all archive access goes through <see cref="Read"/>.
	/// </summary>
	private CvlArchiveReader()
	{
	}

	/// <summary>
	/// Opens, structurally validates, and cryptographically verifies a .cvlib archive.
	/// By default the full Merkle tree is re-verified (install/build time). Pass
	/// <paramref name="skipMerkleHashVerification"/> to skip the recomputation (plugin/LSP hot paths)
	/// and <paramref name="verifySignature"/> to skip the Ed25519 check. When signature
	/// verification is enabled, <paramref name="allowUnsigned"/> permits an all-zero signature
	/// block while still enforcing structural and Merkle verification.
	/// </summary>
	/// <param name="path">
	/// Path to the .cvlib archive to open.
	/// </param>
	/// <param name="skipMerkleHashVerification">
	/// When <see langword="true"/>, skips recomputing the full BLAKE3 Merkle tree.
	/// </param>
	/// <param name="verifySignature">
	/// When <see langword="false"/>, skips Ed25519 signature verification entirely.
	/// </param>
	/// <param name="allowUnsigned">
	/// When <see langword="true"/>, an all-zero signature block is accepted instead of rejected.
	/// </param>
	/// <returns>
	/// A validated, memory-mapped archive that owns the underlying mapping until disposed.
	/// </returns>
	/// <exception cref="CvlFormatException">
	/// The container violates a structural or integrity rule of the CVLF format.
	/// </exception>
	public static unsafe CvlArchive Read(string path, bool skipMerkleHashVerification = false, bool verifySignature = true, bool allowUnsigned = false)
	{
		var fileInfo = new FileInfo(path);

		// 1. physical size >= a single 4096-byte page.
		if (fileInfo.Length < PageSize)
		{
			var message = "File size is smaller than a single 4096-byte page.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.HeaderMalformed, 0, message);
		}

		using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

		var headerBytes = new byte[80];
		fs.ReadExactly(headerBytes);
		var header = CvlArchiveHeader.ReadFrom(headerBytes);

		// 4. Magic bytes match.
		if (!headerBytes.AsSpan(0, 6).SequenceEqual(CvlArchiveHeader.ExpectedMagic))
		{
			var message = "Invalid magic bytes. Not a .cvlib archive.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.HeaderMalformed, 0, message);
		}

		// 5. Reserved header bytes must be strictly zero.
		for (var i = 0; i < 6; i++)
		{
			if (header.Reserved[i] != 0)
			{
				var message = "Reserved header bytes must be zero.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.HeaderMalformed, 10 + i, message);
			}
		}

		// 2. Header FileSize must equal the physical file length.
		if (header.FileSize != (ulong)fileInfo.Length)
		{
			var message = $"Header FileSize ({header.FileSize}) mismatches physical file size ({fileInfo.Length}).";

			throw new CvlFormatException(CvlFormatDiagnosticIds.FileSizeMismatch, 72, message);
		}

		// 3. Container size limit.
		if (header.FileSize > MaxContainerSize)
		{
			var message = "File size exceeds the 2 GiB maximum container limit.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.FileSizeMismatch, 72, message);
		}

		// 6. MerkleIndexTableOffset page-aligned and >= 4096.
		if (header.MerkleIndexTableOffset < PageSize || header.MerkleIndexTableOffset % PageSize != 0)
		{
			var message = "MerkleIndexTableOffset must be page-aligned and >= 4096.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 16, message);
		}

		// 7. SignatureOffset page-aligned and >= 4096.
		if (header.SignatureOffset < PageSize || header.SignatureOffset % PageSize != 0)
		{
			var message = "SignatureOffset must be page-aligned and >= 4096.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 24, message);
		}

		// Signatures must not be able to wrap the offset arithmetic.
		if (header.SignatureOffset > header.FileSize)
		{
			var message = "SignatureOffset lies beyond the end of the file.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 24, message);
		}

		// 8. Signature block (96 bytes) must fit inside the file.
		if (header.SignatureOffset + 96 > header.FileSize)
		{
			var message = "Signature block extends beyond the end of the file.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 24, message);
		}

		// 9. SectorCount limit.
		if (header.SectorCount > MaxSectors)
		{
			var message = $"SectorCount ({header.SectorCount}) exceeds the maximum allowed ({MaxSectors}).";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 64, message);
		}

		// The index table must not overlap the signature block.
		if (header.SignatureOffset < header.MerkleIndexTableOffset)
		{
			var message = "SignatureOffset cannot precede MerkleIndexTableOffset.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 24, message);
		}

		var indexTableSize = header.SectorCount * 32;

		// 10. Index table must fit in the reserved region before the signature block.
		var availableIndexSpace = (header.SignatureOffset - header.MerkleIndexTableOffset + (PageSize - 1)) & ~(PageSize - 1);
		if (indexTableSize > availableIndexSpace)
		{
			var message = "Index table size overflows the reserved space before the signature block.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 16, message);
		}

		// Read the index table.
		fs.Position = (long)header.MerkleIndexTableOffset;
		var indexBytes = new byte[(int)indexTableSize];
		fs.ReadExactly(indexBytes);

		var sectors = new CvlSectorIndexEntry[(int)header.SectorCount];
		ulong previousOffset = 0;
		ulong previousNonEmptyEnd = header.SignatureOffset + 96;

		for (var i = 0; i < sectors.Length; i++)
		{
			var entry = CvlSectorIndexEntry.ReadFrom(indexBytes.AsSpan(i * 32, 32));
			sectors[i] = entry;
			var entryBase = (long)header.MerkleIndexTableOffset + (i * 32);

			// 11. Index-entry reserved bytes must be strictly zero (§1.8).
			if (entry.Reserved != 0)
			{
				var message = $"Sector {i + 1} reserved bytes must be zero.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, entryBase, message);
			}

			// 11. Every entry offset is page-aligned.
			if (entry.Offset % PageSize != 0)
			{
				var message = $"Sector {i + 1} offset is not page-aligned.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, entryBase, message);
			}

			// 11. Every entry offset must start after the signature block.
			if (entry.Offset < header.SignatureOffset + 96)
			{
				var message = $"Sector {i + 1} offset overlaps the header/signature blocks.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, entryBase, message);
			}

			// 12. Offsets must be monotonically non-decreasing.
			if (entry.Offset < previousOffset)
			{
				var message = $"Sector {i + 1} offset is out-of-order (decreases relative to the preceding sector).";

				throw new CvlFormatException(CvlFormatDiagnosticIds.SectorOverlap, entryBase, message);
			}

			previousOffset = entry.Offset;

			// Rule 11 applies to empty sectors too: their zero-length range must still begin
			// at or before FileSize. Keeping this outside the Length > 0 branch avoids
			// accepting an empty marker whose offset points beyond the physical container.
			if (entry.Offset > header.FileSize)
			{
				var message = $"Sector {i + 1} offset lies beyond FileSize.";

				throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, entryBase, message);
			}

			if (entry.Length > 0)
			{
				// Check the logical payload before alignment so hostile ulong lengths cannot
				// overflow either addition below. FileSize is capped at 2 GiB.
				if (entry.Length > header.FileSize - entry.Offset)
				{
					var message = $"Sector {i + 1} payload extends beyond FileSize.";

					throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, entryBase, message);
				}

				var alignedLength = (entry.Length + (PageSize - 1)) & ~(PageSize - 1);

				// 11. The padded payload must fit inside the file.
				if (alignedLength > header.FileSize - entry.Offset)
				{
					var message = $"Sector {i + 1} padded payload extends beyond FileSize.";

					throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, entryBase, message);
				}

				// 12. Non-empty sectors must not overlap.
				if (entry.Offset < previousNonEmptyEnd)
				{
					var message = $"Sector {i + 1} overlaps the previous non-empty sector.";

					throw new CvlFormatException(CvlFormatDiagnosticIds.SectorOverlap, entryBase, message);
				}

				previousNonEmptyEnd = entry.Offset + alignedLength;
			}
		}

		// 13. Parse and validate the slice manifest before any mmap/view is created (§1.7).
		if (sectors.Length == 0)
		{
			var message = "A .cvlib must contain Sector 1 metadata.";

			throw new CvlFormatException(CvlFormatDiagnosticIds.SectorBoundsInvalid, 64, message);
		}

		var s1Entry = sectors[0];
		var maxSector1Length = 4UL + CvlSliceManifest.MaxManifestSize + CvlSliceManifest.MaxLayoutMetadataSize;
		if (s1Entry.Length > maxSector1Length)
		{
			var message = $"Sector 1 payload ({s1Entry.Length} bytes) exceeds the maximum manifest + layout metadata size ({maxSector1Length} bytes).";

			throw new CvlFormatException(CvlFormatDiagnosticIds.ManifestTooLarge, (long)s1Entry.Offset, message);
		}

		var sector1Bytes = new byte[checked((int)s1Entry.Length)];
		fs.Position = (long)s1Entry.Offset;
		fs.ReadExactly(sector1Bytes);
		var s2Length = sectors.Length > 1 ? sectors[1].Length : 0;
		var s3Length = sectors.Length > 2 ? sectors[2].Length : 0;
		var manifest = CvlSliceManifest.Parse(sector1Bytes, s2Length, s3Length, (long)s1Entry.Offset);

		// Structural checks passed. Mount the file for cryptographic verification and payload access.
		var mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, false);
		var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

		byte* basePtr = null;
		accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);

		try
		{
			var signatureBlock = new ReadOnlySpan<byte>(basePtr + header.SignatureOffset, 96);
			var isUnsigned = signatureBlock.IndexOfAnyExcept((byte)0) < 0;

			if (verifySignature)
			{
				if (isUnsigned && !allowUnsigned)
				{
					var diagnosticId = ResolveIntegrityDiagnosticId(sectors);
					var message = "Archive is unsigned.";

					throw new CvlFormatException(diagnosticId, (long)header.SignatureOffset, message);
				}

				if (!isUnsigned)
				{
					VerifySignature(basePtr, header, sectors);
				}
			}

			if (!skipMerkleHashVerification)
			{
				VerifyMerkleTree(basePtr, header, sectors);
			}

			return new CvlArchive(mmf, accessor, basePtr, header, sectors, manifest, isUnsigned);
		}
		catch
		{
			accessor.SafeMemoryMappedViewHandle.ReleasePointer();
			accessor.Dispose();
			mmf.Dispose();

			throw;
		}
	}

	/// <summary>
	/// Verifies the Ed25519 signature over the 32-byte Merkle root and raises a format diagnostic on failure.
	/// </summary>
	/// <param name="basePtr">
	/// Pointer to the mapped archive bytes.
	/// </param>
	/// <param name="header">
	/// The validated container header carrying the signature offset and Merkle root.
	/// </param>
	/// <param name="sectors">
	/// The validated sector table, used to choose the strip-source diagnostic when applicable.
	/// </param>
	/// <exception cref="CvlFormatException">
	/// The signature block does not contain a valid Ed25519 signature over the Merkle root.
	/// </exception>
	private static unsafe void VerifySignature(byte* basePtr, CvlArchiveHeader header, CvlSectorIndexEntry[] sectors)
	{
		var sigBlock = new ReadOnlySpan<byte>(basePtr + header.SignatureOffset, 96);
		var publicKeyBytes = sigBlock.Slice(0, 32);
		var signatureBytes = sigBlock.Slice(32, 64);
		var rootHashSpan = new ReadOnlySpan<byte>(header.MerkleRootHash, 32);

		bool isValid;

		try
		{
			var algorithm = SignatureAlgorithm.Ed25519;
			var publicKey = PublicKey.Import(algorithm, publicKeyBytes, KeyBlobFormat.RawPublicKey);
			isValid = algorithm.Verify(publicKey, rootHashSpan, signatureBytes);
		}
		catch
		{
			// Key import and signature verification can fail on malformed key material; treat that as an invalid signature.
			isValid = false;
		}

		if (!isValid)
		{
			var diagnosticId = ResolveIntegrityDiagnosticId(sectors);
			var message = "Ed25519 signature verification failed.";

			throw new CvlFormatException(diagnosticId, (long)header.SignatureOffset, message);
		}
	}

	/// <summary>
	/// Recomputes the BLAKE3 Merkle tree over the header and every sector page and compares it to the header root.
	/// </summary>
	/// <param name="basePtr">
	/// Pointer to the mapped archive bytes.
	/// </param>
	/// <param name="header">
	/// The validated container header carrying the expected Merkle root.
	/// </param>
	/// <param name="sectors">
	/// The validated sector table whose payload pages are hashed.
	/// </param>
	/// <exception cref="CvlFormatException">
	/// The recomputed Merkle root does not match the root stored in the header.
	/// </exception>
	private static unsafe void VerifyMerkleTree(byte* basePtr, CvlArchiveHeader header, CvlSectorIndexEntry[] sectors)
	{
		var leaves = new List<byte[]>();

		// 1. leaf_0 = BLAKE3(header_bytes[0..80]) without padding, with bytes 32..63 zeroed (§1.4).
		var headerBytes = new byte[80];
		new ReadOnlySpan<byte>(basePtr, 80).CopyTo(headerBytes);
		Array.Clear(headerBytes, 32, 32);
		leaves.Add(HashBytes(headerBytes));

		// 2. One leaf per 4096-byte page of each sector; empty sectors emit a domain-separated marker leaf.
		for (var i = 0; i < sectors.Length; i++)
		{
			var sector = sectors[i];
			var sectorId = (uint)(i + 1);

			if (sector.Length == 0)
			{
				leaves.Add(HashEmptyLeaf(sectorId));

				continue;
			}

			var pages = (sector.Length + (PageSize - 1)) / PageSize;
			var sectorStart = basePtr + sector.Offset;

			for (ulong p = 0; p < pages; p++)
			{
				var remaining = sector.Length - (p * PageSize);
				var chunkSize = (int)Math.Min(remaining, PageSize);
				var pageSpan = new ReadOnlySpan<byte>(sectorStart + (p * PageSize), chunkSize);

				if (chunkSize < PageSize)
				{
					var paddedPage = new byte[PageSize];
					pageSpan.CopyTo(paddedPage);
					leaves.Add(HashBytes(paddedPage));
				}
				else
				{
					leaves.Add(HashBytes(pageSpan));
				}
			}
		}

		// 3. Pairwise tree reduction; the odd trailing node is promoted unchanged.
		var computedRoot = ComputeRoot(leaves);
		var expectedRoot = new ReadOnlySpan<byte>(header.MerkleRootHash, 32);

		if (!computedRoot.AsSpan().SequenceEqual(expectedRoot))
		{
			var diagnosticId = ResolveIntegrityDiagnosticId(sectors);
			var message = "BLAKE3 Merkle root verification failed. The payload has been tampered with.";

			throw new CvlFormatException(diagnosticId, 32, message);
		}
	}

	/// <summary>
	/// Computes a BLAKE3-256 hash of a byte span as a standalone array for Merkle leaf storage.
	/// </summary>
	/// <param name="data">
	/// The bytes to hash; the input span is not retained.
	/// </param>
	/// <returns>
	/// A new 32-byte array containing the hash.
	/// </returns>
	private static byte[] HashBytes(ReadOnlySpan<byte> data)
	{
		return Hasher.Hash(data).AsSpan().ToArray();
	}

	/// <summary>
	/// Computes the domain-separated marker leaf for an empty sector.
	/// </summary>
	/// <param name="sectorId">
	/// The 1-indexed physical sector identifier encoded in the marker.
	/// </param>
	/// <returns>
	/// A new 32-byte array containing the hash of the 8-byte marker.
	/// </returns>
	private static byte[] HashEmptyLeaf(uint sectorId)
	{
		var marker = new byte[8];
		BinaryPrimitives.WriteUInt32LittleEndian(marker.AsSpan(4, 4), sectorId);

		return HashBytes(marker);
	}

	/// <summary>
	/// Reduces the flat leaf vector into a balanced binary Merkle root, promoting an odd trailing node unchanged.
	/// </summary>
	/// <param name="leaves">
	/// The leaf hashes in tree order; must contain at least the header leaf.
	/// </param>
	/// <returns>
	/// The 32-byte Merkle root.
	/// </returns>
	private static byte[] ComputeRoot(List<byte[]> leaves)
	{
		while (leaves.Count > 1)
		{
			var nextLevel = new List<byte[]>((leaves.Count + 1) / 2);

			for (var i = 0; i < leaves.Count; i += 2)
			{
				if (i + 1 < leaves.Count)
				{
					var concat = new byte[64];
					leaves[i].CopyTo(concat, 0);
					leaves[i + 1].CopyTo(concat, 32);
					nextLevel.Add(HashBytes(concat));
				}
				else
				{
					nextLevel.Add(leaves[i]);
				}
			}

			leaves = nextLevel;
		}

		return leaves[0];
	}

	/// <summary>
	/// Selects the diagnostic identifier for an unsigned or tampered archive.
	/// </summary>
	/// <param name="sectors">
	/// The validated sector table, inspected to detect a stripped source sector.
	/// </param>
	/// <returns>
	/// The strip-source diagnostic when Sector 5 is empty; otherwise the bitcode-tampered diagnostic.
	/// </returns>
	private static string ResolveIntegrityDiagnosticId(CvlSectorIndexEntry[] sectors)
	{
		if (HasStrippedSource(sectors))
			return CvlFormatDiagnosticIds.FatalStripSource;

		return CvlFormatDiagnosticIds.BitcodeTampered;
	}

	/// <summary>
	/// Checks whether the archive has a present Sector 5 whose length is zero, indicating stripped source.
	/// </summary>
	/// <param name="sectors">
	/// The validated sector table.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when at least five sectors exist and Sector 5 is empty; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasStrippedSource(CvlSectorIndexEntry[] sectors)
	{
		if (sectors.Length < 5)
			return false;

		return sectors[4].Length == 0;
	}
}
