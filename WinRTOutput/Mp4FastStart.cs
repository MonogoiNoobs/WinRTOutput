// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Shion Yorigami

using System.Buffers.Binary;

namespace WinRTOutput;

/// <summary>
/// Rearranges an MP4 file for "fast start" playback by moving the moov box ahead of the mdat box.
/// </summary>
/// <remarks>
/// MediaTranscoder writes moov at the end, so the output is rewritten once
/// transcoding has finished. Moving moov shifts every chunk in mdat by the same
/// amount, so the chunk offsets in stco/co64 are adjusted by that delta;
/// everything else is copied byte for byte. The rewrite goes to a temporary file
/// in the same directory and only replaces the original once it is complete, so
/// a failure leaves the transcoded file untouched.
/// </remarks>
internal static class Mp4FastStart
{
	/// <summary>
	/// One top-level MP4 box: its type, file offset, and total size including the header.
	/// </summary>
	private readonly record struct Box(string Type, long Offset, long Size);

	/// <summary>
	/// Rewrites the MP4 file at <paramref name="path"/> in place so moov precedes mdat.
	/// </summary>
	/// <remarks>Does nothing when moov already precedes mdat.</remarks>
	/// <param name="path">Path of the MP4 file to rearrange.</param>
	/// <exception cref="InvalidDataException">The file is not a supported MP4 layout (for example, fragmented, or without exactly one moov and one mdat).</exception>
	internal static void MakeFastStart(string path)
	{
		using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		var boxes = ReadTopLevelBoxes(input);

		var moov = FindSingleBox(boxes, "moov");
		var mdat = FindSingleBox(boxes, "mdat");
		if (boxes.Any(box => box.Type == "moof"))
		{
			throw new InvalidDataException("fragmented MP4 (moof) is not supported");
		}

		if (moov.Offset < mdat.Offset)
		{
			return;
		}

		// ftyp stays first, moov moves in front of everything else,
		// and the remaining boxes keep their relative order.
		var ordered = boxes
			.Where(box => box.Type == "ftyp")
			.Concat([moov])
			.Concat(boxes.Where(box => box.Type != "ftyp" && box != moov))
			.ToList();

		var newMdatOffset = 0L;
		foreach (var box in ordered)
		{
			if (box == mdat)
			{
				break;
			}

			newMdatOffset += box.Size;
		}

		var delta = newMdatOffset - mdat.Offset;
		var moovBytes = ReadBoxBytes(input, moov);
		PatchChunkOffsets(moovBytes, 0, moovBytes.Length, delta);

		var directory = Path.GetDirectoryName(path) ?? ".";
		var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
		try
		{
			using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				foreach (var box in ordered)
				{
					if (box == moov)
					{
						output.Write(moovBytes);
					}
					else
					{
						CopyBox(input, output, box);
					}
				}
			}

			input.Dispose();
			File.Move(temporaryPath, path, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
			{
				File.Delete(temporaryPath);
			}
		}
	}

	/// <summary>
	/// Reads the headers of all top-level boxes, validating that each fits in the file.
	/// </summary>
	/// <param name="input">The open MP4 file.</param>
	/// <returns>The boxes in file order.</returns>
	private static List<Box> ReadTopLevelBoxes(FileStream input)
	{
		var boxes = new List<Box>();
		var header = new byte[16];
		var offset = 0L;
		while (offset < input.Length)
		{
			if (input.Length - offset < 8)
			{
				throw new InvalidDataException($"truncated box header at offset {offset}");
			}

			input.Position = offset;
			input.ReadExactly(header, 0, 8);
			var size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
			var type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
			long size;
			if (size32 == 1)
			{
				input.ReadExactly(header, 8, 8);
				size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8)));
				if (size < 16)
				{
					throw new InvalidDataException($"invalid {type} box size {size}");
				}
			}
			else if (size32 == 0)
			{
				// The box extends to the end of the file.
				size = input.Length - offset;
			}
			else
			{
				size = size32;
				if (size < 8)
				{
					throw new InvalidDataException($"invalid {type} box size {size}");
				}
			}

			if (offset + size > input.Length)
			{
				throw new InvalidDataException($"{type} box at offset {offset} extends past the end of the file");
			}

			boxes.Add(new Box(type, offset, size));
			offset += size;
		}

		return boxes;
	}

	/// <summary>
	/// Returns the only box of the given type, or throws if there is not exactly one.
	/// </summary>
	/// <param name="boxes">The top-level boxes.</param>
	/// <param name="type">The four-character box type to find.</param>
	/// <returns>The matching box.</returns>
	private static Box FindSingleBox(List<Box> boxes, string type)
	{
		var found = boxes.Where(box => box.Type == type).ToList();
		return found.Count == 1
			? found[0]
			: throw new InvalidDataException($"expected exactly one {type} box, found {found.Count}");
	}

	/// <summary>
	/// Reads a whole box into memory; used for moov, whose offsets are patched in place.
	/// </summary>
	/// <param name="input">The open MP4 file.</param>
	/// <param name="box">The box to read.</param>
	/// <returns>The box contents, header included.</returns>
	private static byte[] ReadBoxBytes(FileStream input, Box box)
	{
		if (box.Size > int.MaxValue)
		{
			throw new InvalidDataException($"{box.Type} box is too large ({box.Size} bytes)");
		}

		var bytes = new byte[(int)box.Size];
		input.Position = box.Offset;
		input.ReadExactly(bytes);
		return bytes;
	}

	/// <summary>
	/// Copies one box from the input to the output without loading it into memory.
	/// </summary>
	/// <param name="input">The open source file.</param>
	/// <param name="output">The file being written.</param>
	/// <param name="box">The box to copy.</param>
	private static void CopyBox(FileStream input, FileStream output, Box box)
	{
		input.Position = box.Offset;
		var remaining = box.Size;
		var buffer = new byte[81920];
		while (remaining > 0)
		{
			var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
			if (read == 0)
			{
				throw new EndOfStreamException($"unexpected end of file in {box.Type} box");
			}

			output.Write(buffer, 0, read);
			remaining -= read;
		}
	}

	/// <summary>
	/// Walks the container boxes inside moov and shifts every chunk offset by <paramref name="delta"/>.
	/// </summary>
	/// <remarks>
	/// Only stco/co64 hold absolute file offsets; sample sizes and timings are
	/// relative and stay as they are.
	/// </remarks>
	/// <param name="moov">The moov box bytes, patched in place.</param>
	/// <param name="start">Offset of the first child box within <paramref name="moov"/>.</param>
	/// <param name="length">Length of the region to walk.</param>
	/// <param name="delta">The amount mdat moved, added to every chunk offset.</param>
	private static void PatchChunkOffsets(byte[] moov, int start, int length, long delta)
	{
		var offset = start;
		var end = start + length;
		while (offset < end)
		{
			if (end - offset < 8)
			{
				throw new InvalidDataException("truncated box header inside moov");
			}

			var size32 = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(offset));
			var type = System.Text.Encoding.ASCII.GetString(moov, offset + 4, 4);
			long size;
			int headerSize;
			if (size32 == 1)
			{
				if (end - offset < 16)
				{
					throw new InvalidDataException("truncated box header inside moov");
				}

				size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(offset + 8)));
				headerSize = 16;
			}
			else if (size32 == 0)
			{
				size = end - offset;
				headerSize = 8;
			}
			else
			{
				size = size32;
				headerSize = 8;
			}

			if (size < headerSize || offset + size > end)
			{
				throw new InvalidDataException($"invalid {type} box inside moov");
			}

			var boxLength = (int)size;
			switch (type)
			{
				case "moov":
				case "trak":
				case "mdia":
				case "minf":
				case "stbl":
				case "edts":
				case "dinf":
				case "mvex":
					PatchChunkOffsets(moov, offset + headerSize, boxLength - headerSize, delta);
					break;
				case "stco":
					PatchOffsetEntries(moov, offset + headerSize, boxLength - headerSize, delta, entrySize: 4);
					break;
				case "co64":
					PatchOffsetEntries(moov, offset + headerSize, boxLength - headerSize, delta, entrySize: 8);
					break;
				default:
					break;
			}

			offset += boxLength;
		}
	}

	/// <summary>
	/// Shifts every entry of one stco or co64 box by <paramref name="delta"/>.
	/// </summary>
	/// <param name="moov">The moov box bytes, patched in place.</param>
	/// <param name="start">Offset of the box payload within <paramref name="moov"/>.</param>
	/// <param name="length">Length of the box payload.</param>
	/// <param name="delta">The amount mdat moved, added to every entry.</param>
	/// <param name="entrySize">Entry size in bytes: 4 for stco, 8 for co64.</param>
	private static void PatchOffsetEntries(byte[] moov, int start, int length, long delta, int entrySize)
	{
		// FullBox header (version/flags) plus entry_count.
		if (length < 8)
		{
			throw new InvalidDataException("truncated chunk offset box");
		}

		var entryCount = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(start + 4));
		if (8 + (long)entryCount * entrySize > length)
		{
			throw new InvalidDataException("chunk offset entries extend past their box");
		}

		for (var i = 0; i < entryCount; i++)
		{
			var entryOffset = start + 8 + i * entrySize;
			if (entrySize == 4)
			{
				var value = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(entryOffset)) + delta;
				if (value is < 0 or > uint.MaxValue)
				{
					throw new InvalidDataException($"chunk offset {value} does not fit in stco");
				}

				BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(entryOffset), (uint)value);
			}
			else
			{
				var value = checked((long)BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(entryOffset)) + delta);
				if (value < 0)
				{
					throw new InvalidDataException($"chunk offset {value} does not fit in co64");
				}

				BinaryPrimitives.WriteUInt64BigEndian(moov.AsSpan(entryOffset), (ulong)value);
			}
		}
	}
}
