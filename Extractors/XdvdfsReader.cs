using System.Buffers.Binary;
using System.Text;

namespace TCCS.Extractors
{
	public static class XdvdfsReader
	{
		private static readonly byte[] Magic = Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA");
		private static readonly long[] PartitionOffsets =
		[
			0x0FD90000L,
			0x02080000L,
			0x00000000L,
			0x18300000L,
			0x0FB20000L
		];

		public static bool TryFindPartition(Stream stream, out long partitionBase)
		{
			Span<byte> buf = stackalloc byte[20];
			foreach (long candidate in PartitionOffsets)
			{
				long headerPos = candidate + 32L * 2048L;
				if (headerPos + 28 > stream.Length)
				{
					continue;
				}
				stream.Seek(headerPos, SeekOrigin.Begin);
				if (stream.Read(buf) == 20 && buf.SequenceEqual(Magic))
				{
					partitionBase = candidate;
					return true;
				}
			}
			partitionBase = 0;
			return false;
		}

		public static int ExtractContent(string isoPath, string outputContentDir)
		{
			using FileStream fs = new(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (!TryFindPartition(fs, out long partBase))
			{
				throw new InvalidDataException("not a valid xbox 360 iso");
			}

			Span<byte> rootInfo = stackalloc byte[8];
			fs.Seek(partBase + 32L * 2048L + 20, SeekOrigin.Begin);
			fs.ReadExactly(rootInfo);
			uint rootSector = BinaryPrimitives.ReadUInt32LittleEndian(rootInfo[..4]);
			uint rootSize = BinaryPrimitives.ReadUInt32LittleEndian(rootInfo[4..8]);

			List<IsoEntry> allFiles = [];
			WalkDirectory(fs, partBase, rootSector, rootSize, "", allFiles);

			IsoEntry? stfsPkg = null;
			foreach (var file in allFiles)
			{
				if (file.Size < 0x10000)
				{
					continue;
				}
				if (StfsReader.IsStfs(fs, file.Offset))
				{
					if (stfsPkg == null || file.Size > stfsPkg.Value.Size)
					{
						stfsPkg = file;
					}
				}
			}

			if (stfsPkg != null)
			{
				return StfsReader.ExtractContent(fs, stfsPkg.Value.Offset, outputContentDir);
			}

			var directContent = allFiles
				.Where(f => f.RelativePath.StartsWith("Content/", StringComparison.OrdinalIgnoreCase))
				.ToList();

			if (directContent.Count == 0)
			{
				throw new InvalidDataException("no Content folder or STFS package found in iso");
			}

			if (Directory.Exists(outputContentDir))
			{
				Directory.Delete(outputContentDir, true);
			}
			Directory.CreateDirectory(outputContentDir);

			byte[] buffer = new byte[65536];
			foreach (var file in directContent)
			{
				string subPath = file.RelativePath["Content/".Length..];
				string dest = Path.Combine(outputContentDir, subPath.Replace('/', Path.DirectorySeparatorChar));
				string? parent = Path.GetDirectoryName(dest);
				if (!string.IsNullOrEmpty(parent))
				{
					Directory.CreateDirectory(parent);
				}

				fs.Seek(file.Offset, SeekOrigin.Begin);
				using FileStream outFile = new(dest, FileMode.Create, FileAccess.Write);
				long rem = file.Size;
				while (rem > 0)
				{
					int chunk = (int)Math.Min(rem, buffer.Length);
					int read = fs.Read(buffer, 0, chunk);
					if (read == 0)
					{
						break;
					}
					outFile.Write(buffer, 0, read);
					rem -= read;
				}
			}

			return directContent.Count;
		}

		private static void WalkDirectory(Stream stream, long partBase, uint sector, uint size, string prefix, List<IsoEntry> results)
		{
			if (size == 0)
			{
				return;
			}
			byte[] dirBuf = new byte[size];
			stream.Seek(partBase + (long)sector * 2048L, SeekOrigin.Begin);
			stream.ReadExactly(dirBuf);

			void Traverse(int off)
			{
				if (off + 14 > dirBuf.Length)
				{
					return;
				}
				ushort left = BinaryPrimitives.ReadUInt16LittleEndian(dirBuf.AsSpan(off, 2));
				ushort right = BinaryPrimitives.ReadUInt16LittleEndian(dirBuf.AsSpan(off + 2, 2));
				uint entrySector = BinaryPrimitives.ReadUInt32LittleEndian(dirBuf.AsSpan(off + 4, 4));
				uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(dirBuf.AsSpan(off + 8, 4));
				byte attr = dirBuf[off + 12];
				byte nameLen = dirBuf[off + 13];
				if (off + 14 + nameLen > dirBuf.Length)
				{
					return;
				}
				string name = Encoding.Latin1.GetString(dirBuf, off + 14, nameLen);

				if (left != 0)
				{
					Traverse(left * 4);
				}

				string rel = string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
				if ((attr & 0x10) != 0)
				{
					if (!name.Equals("$SystemUpdate", StringComparison.OrdinalIgnoreCase))
					{
						WalkDirectory(stream, partBase, entrySector, entrySize, rel, results);
					}
				}
				else
				{
					results.Add(new IsoEntry(rel, partBase + (long)entrySector * 2048L, entrySize));
				}

				if (right != 0)
				{
					Traverse(right * 4);
				}
			}

			Traverse(0);
		}

		private readonly record struct IsoEntry(string RelativePath, long Offset, uint Size);
	}
}
