using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TCCS.Extractors
{
	public static class StfsReader
	{
		private static readonly byte[][] Magics =
		[
			Encoding.ASCII.GetBytes("PIRS"),
			Encoding.ASCII.GetBytes("LIVE"),
			Encoding.ASCII.GetBytes("CON ")
		];

		public static bool IsStfs(Stream stream, long offset = 0)
		{
			if (stream.Length - offset < 0x400)
			{
				return false;
			}
			Span<byte> magic = stackalloc byte[4];
			stream.Seek(offset, SeekOrigin.Begin);
			if (stream.Read(magic) != 4)
			{
				return false;
			}
			foreach (byte[] m in Magics)
			{
				if (magic.SequenceEqual(m))
				{
					return true;
				}
			}
			return false;
		}

		public static int ExtractContent(Stream stream, long baseOffset, string outputContentDir)
		{
			Span<byte> hdrBuf = stackalloc byte[4];
			stream.Seek(baseOffset + 0x340, SeekOrigin.Begin);
			stream.ReadExactly(hdrBuf);
			uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(hdrBuf);
			long dataBase = baseOffset + (((long)headerSize + 0xFFF) & ~0xFFFL);

			byte[] vd = new byte[0x24];
			stream.Seek(baseOffset + 0x379, SeekOrigin.Begin);
			stream.ReadExactly(vd);

			byte blockSep = vd[2];
			int tableStep = (blockSep & 1) != 0 ? 1 : 2;
			int ftBlocks = BinaryPrimitives.ReadUInt16LittleEndian(vd.AsSpan(3, 2));
			int ftStart = vd[5] | (vd[6] << 8) | (vd[7] << 16);
			uint totalAllocated = BinaryPrimitives.ReadUInt32BigEndian(vd.AsSpan(28, 4));

			long L0TableOffset(int blockNum, int altTable)
			{
				int idx = blockNum / 170;
				long bb = (long)idx * (170 + tableStep);
				if (idx > 0 && totalAllocated > 170)
				{
					bb += ((idx / 170) + 1) * tableStep;
				}
				if (idx >= 170 && totalAllocated > 28900)
				{
					bb += tableStep;
				}
				return dataBase + (bb + altTable) * 0x1000L;
			}

			long DataBlockOffset(int blockNum)
			{
				long bb = blockNum + ((blockNum / 170) + 1) * (long)tableStep;
				if (totalAllocated > 170 && blockNum >= 170)
				{
					bb += ((blockNum / 28900) + 1) * (long)tableStep;
				}
				if (totalAllocated > 28900 && blockNum >= 28900)
				{
					bb += tableStep;
				}
				return dataBase + bb * 0x1000L;
			}

			Dictionary<(int idx, int alt), byte[]> htCache = [];

			byte[] GetL0(int blockNum, int alt)
			{
				int idx = blockNum / 170;
				var key = (idx, alt);
				if (!htCache.TryGetValue(key, out byte[]? table))
				{
					table = new byte[0x1000];
					stream.Seek(L0TableOffset(blockNum, alt), SeekOrigin.Begin);
					stream.ReadExactly(table);
					htCache[key] = table;
				}
				return table;
			}

			(byte[] data, int nextBlock) ReadBlock(int blockNum)
			{
				byte[] data = new byte[0x1000];
				stream.Seek(DataBlockOffset(blockNum), SeekOrigin.Begin);
				stream.ReadExactly(data);
				byte[] actualHash = SHA1.HashData(data);

				int eoff = (blockNum % 170) * 24;
				for (int alt = 0; alt < tableStep; alt++)
				{
					byte[] ht = GetL0(blockNum, alt);
					if (actualHash.AsSpan().SequenceEqual(ht.AsSpan(eoff, 20)))
					{
						int nxt = (ht[eoff + 21] << 16) | (ht[eoff + 22] << 8) | ht[eoff + 23];
						return (data, nxt);
					}
				}

				byte[] fallbackHt = GetL0(blockNum, 0);
				int fallbackNext = (fallbackHt[eoff + 21] << 16) | (fallbackHt[eoff + 22] << 8) | fallbackHt[eoff + 23];
				if (tableStep == 1)
				{
					throw new InvalidDataException($"stfs hash mismatch at block {blockNum}");
				}
				return (data, fallbackNext);
			}

			List<byte> ftRaw = new(ftBlocks * 0x1000);
			int curFt = ftStart;
			for (int i = 0; i < ftBlocks; i++)
			{
				var (blk, nxt) = ReadBlock(curFt);
				ftRaw.AddRange(blk);
				curFt = nxt;
			}

			byte[] ftBytes = ftRaw.ToArray();
			List<StfsEntry> entries = [];
			for (int i = 0; i + 64 <= ftBytes.Length; i += 64)
			{
				byte flags = ftBytes[i + 40];
				int nameLen = flags & 0x3F;
				if (nameLen == 0)
				{
					break;
				}
				string name = Encoding.Latin1.GetString(ftBytes, i, nameLen);
				bool isDir = (flags & 0x80) != 0;
				bool contiguous = (flags & 0x40) != 0;
				int validBlocks = ftBytes[i + 41] | (ftBytes[i + 42] << 8) | (ftBytes[i + 43] << 16);
				int startBlock = ftBytes[i + 47] | (ftBytes[i + 48] << 8) | (ftBytes[i + 49] << 16);
				short pathIndex = BinaryPrimitives.ReadInt16BigEndian(ftBytes.AsSpan(i + 50, 2));
				uint fileSize = BinaryPrimitives.ReadUInt32BigEndian(ftBytes.AsSpan(i + 52, 4));
				entries.Add(new StfsEntry(name, isDir, contiguous, validBlocks, startBlock, pathIndex, fileSize));
			}

			List<string> BuildParts(int idx)
			{
				List<string> parts = [];
				int c = idx;
				while (c >= 0 && c < entries.Count)
				{
					parts.Add(entries[c].Name);
					c = entries[c].PathIndex;
				}
				parts.Reverse();
				return parts;
			}

			if (Directory.Exists(outputContentDir))
			{
				Directory.Delete(outputContentDir, true);
			}
			Directory.CreateDirectory(outputContentDir);

			int extracted = 0;
			for (int i = 0; i < entries.Count; i++)
			{
				var entry = entries[i];
				var parts = BuildParts(i);
				if (parts.Count == 0 || !parts[0].Equals("Content", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				if (parts.Count == 1)
				{
					continue;
				}

				string dest = Path.Combine([outputContentDir, .. parts.Skip(1)]);
				if (entry.IsDir)
				{
					Directory.CreateDirectory(dest);
					continue;
				}

				string? parent = Path.GetDirectoryName(dest);
				if (!string.IsNullOrEmpty(parent))
				{
					Directory.CreateDirectory(parent);
				}

				using FileStream outFile = new(dest, FileMode.Create, FileAccess.Write);
				int cur = entry.StartBlock;
				long remaining = entry.FileSize;
				for (int b = 0; b < entry.ValidBlocks && remaining > 0; b++)
				{
					var (blk, nxt) = ReadBlock(cur);
					int toWrite = (int)Math.Min(remaining, 0x1000);
					outFile.Write(blk, 0, toWrite);
					remaining -= toWrite;
					cur = entry.Contiguous ? (cur + 1) : nxt;
				}
				extracted++;
			}

			return extracted;
		}

		private readonly record struct StfsEntry(
			string Name,
			bool IsDir,
			bool Contiguous,
			int ValidBlocks,
			int StartBlock,
			short PathIndex,
			uint FileSize);
	}
}
