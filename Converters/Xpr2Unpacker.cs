using System.Buffers.Binary;
using System.Text;

namespace TCCS.Converters
{
	public static class Xpr2Unpacker
	{
		private static readonly byte[] Magic = Encoding.ASCII.GetBytes("XPR2");
		private const uint TypeTx2d = 0x54583244;

		public static bool TryUnpackToTga(string xprPath, string tgaOutputPath)
		{
			byte[] data = File.ReadAllBytes(xprPath);
			if (data.Length < 16 || !data.AsSpan(0, 4).SequenceEqual(Magic))
			{
				return false;
			}

			uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
			int dataBase = 12 + (int)headerSize;
			if (dataBase >= data.Length)
			{
				return false;
			}

			uint resCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12, 4));
			for (int i = 0; i < resCount; i++)
			{
				int entryOff = 16 + i * 16;
				if (entryOff + 16 > dataBase)
				{
					break;
				}
				uint resType = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(entryOff, 4));
				uint metaOff = 12 + BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(entryOff + 4, 4));
				if (resType != TypeTx2d || metaOff + 52 > dataBase)
				{
					continue;
				}

				uint dw0 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)metaOff + 32, 4));
				uint dw1 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)metaOff + 36, 4));
				uint dw2 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)metaOff + 40, 4));
				uint dw3 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)metaOff + 44, 4));

				bool tiled = (dw0 & 0x80000000u) != 0;
				uint gpuFmt = dw1 & 0x3Fu;
				int texDataOff = dataBase + (int)((dw1 >> 12) << 12);
				int width = (int)(dw2 & 0x1FFFu) + 1;
				int height = (int)((dw2 >> 13) & 0x1FFFu) + 1;
				uint endian = (dw3 >> 6) & 0x3u;

				if (width <= 0 || height <= 0 || texDataOff >= data.Length)
				{
					continue;
				}

				byte[]? bgra = DecodeTexture(data, texDataOff, width, height, gpuFmt, tiled, endian);
				if (bgra == null)
				{
					continue;
				}

				WriteTga32(tgaOutputPath, width, height, bgra);
				return true;
			}

			return false;
		}

		private static byte[]? DecodeTexture(byte[] src, int offset, int width, int height, uint gpuFmt, bool tiled, uint endian)
		{
			bool isBlock = gpuFmt is 0x52 or 0x53 or 0x54 or 0x12 or 0x13 or 0x14;
			int blockDim = isBlock ? 4 : 1;
			int bpb = gpuFmt switch
			{
				0x52 or 0x12 => 8,
				0x53 or 0x54 or 0x13 or 0x14 => 16,
				0x06 or 0x86 => 4,
				0x02 => 1,
				_ => 0
			};
			if (bpb == 0)
			{
				return null;
			}

			int blocksX = (width + blockDim - 1) / blockDim;
			int blocksY = (height + blockDim - 1) / blockDim;
			int alignX = tiled ? ((blocksX + 31) & ~31) : blocksX;
			int alignY = tiled ? ((blocksY + 31) & ~31) : blocksY;
			int log2Bpb = bpb switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, 16 => 4, _ => 2 };

			byte[] linear = new byte[blocksX * blocksY * bpb];
			for (int y = 0; y < blocksY; y++)
			{
				for (int x = 0; x < blocksX; x++)
				{
					int srcIdx = tiled ? XgAddress2DTiledOffset(x, y, alignX, log2Bpb) : (y * blocksX + x);
					int srcByte = offset + srcIdx * bpb;
					int dstByte = (y * blocksX + x) * bpb;
					if (srcByte + bpb <= src.Length)
					{
						Buffer.BlockCopy(src, srcByte, linear, dstByte, bpb);
					}
				}
			}

			if (endian == 1 || isBlock)
			{
				for (int i = 0; i + 1 < linear.Length; i += 2)
				{
					(linear[i], linear[i + 1]) = (linear[i + 1], linear[i]);
				}
			}
			else if (endian == 2)
			{
				for (int i = 0; i + 3 < linear.Length; i += 4)
				{
					(linear[i], linear[i + 3]) = (linear[i + 3], linear[i]);
					(linear[i + 1], linear[i + 2]) = (linear[i + 2], linear[i + 1]);
				}
			}

			byte[] bgra = new byte[width * height * 4];
			switch (gpuFmt)
			{
				case 0x06:
				case 0x86:
					for (int i = 0; i < width * height; i++)
					{
						int s = i * 4;
						bgra[s + 0] = linear[s + 3];
						bgra[s + 1] = linear[s + 2];
						bgra[s + 2] = linear[s + 1];
						bgra[s + 3] = linear[s + 0];
					}
					break;
				case 0x02:
					for (int i = 0; i < width * height; i++)
					{
						byte v = linear[i];
						int d = i * 4;
						bgra[d + 0] = v;
						bgra[d + 1] = v;
						bgra[d + 2] = v;
						bgra[d + 3] = 255;
					}
					break;
				case 0x52:
				case 0x12:
					DecodeDxt1(linear, width, height, blocksX, blocksY, bgra);
					break;
				case 0x53:
				case 0x13:
					DecodeDxt3(linear, width, height, blocksX, blocksY, bgra);
					break;
				case 0x54:
				case 0x14:
					DecodeDxt5(linear, width, height, blocksX, blocksY, bgra);
					break;
				default:
					return null;
			}
			return bgra;
		}

		private static int XgAddress2DTiledOffset(int x, int y, int width, int log2TexelSize)
		{
			int macro = ((x >> 5) + (y >> 5) * (width >> 5)) << (log2TexelSize + 7);
			int micro = (((x & 7) + ((y & 6) << 2)) << log2TexelSize);
			int offset = macro + ((micro & ~15) << 1) + (micro & 15) + ((y & 8) << (3 + log2TexelSize)) + ((y & 1) << 4);
			return (((offset & ~511) << 3) + ((offset & 448) << 2) + (offset & 63)
				+ ((y & 16) << 7) + (((((y & 8) >> 2) + (x >> 3)) & 3) << 6)) >> log2TexelSize;
		}

		private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
		{
			r = (byte)(((c >> 11) & 31) * 255 / 31);
			g = (byte)(((c >> 5) & 63) * 255 / 63);
			b = (byte)((c & 31) * 255 / 31);
		}

		private static void DecodeDxt1(byte[] src, int w, int h, int bx, int by, byte[] bgra)
		{
			Span<byte> cR = stackalloc byte[4];
			Span<byte> cG = stackalloc byte[4];
			Span<byte> cB = stackalloc byte[4];
			Span<byte> cA = stackalloc byte[4];

			for (int ty = 0; ty < by; ty++)
			{
				for (int tx = 0; tx < bx; tx++)
				{
					int o = (ty * bx + tx) * 8;
					ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(o, 2));
					ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(o + 2, 2));
					uint bits = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(o + 4, 4));

					UnpackRgb565(c0, out cR[0], out cG[0], out cB[0]);
					UnpackRgb565(c1, out cR[1], out cG[1], out cB[1]);
					cA[0] = 255;
					cA[1] = 255;
					if (c0 > c1)
					{
						cR[2] = (byte)((2 * cR[0] + cR[1]) / 3);
						cG[2] = (byte)((2 * cG[0] + cG[1]) / 3);
						cB[2] = (byte)((2 * cB[0] + cB[1]) / 3);
						cA[2] = 255;
						cR[3] = (byte)((cR[0] + 2 * cR[1]) / 3);
						cG[3] = (byte)((cG[0] + 2 * cG[1]) / 3);
						cB[3] = (byte)((cB[0] + 2 * cB[1]) / 3);
						cA[3] = 255;
					}
					else
					{
						cR[2] = (byte)((cR[0] + cR[1]) / 2);
						cG[2] = (byte)((cG[0] + cG[1]) / 2);
						cB[2] = (byte)((cB[0] + cB[1]) / 2);
						cA[2] = 255;
						cR[3] = cG[3] = cB[3] = cA[3] = 0;
					}

					for (int py = 0; py < 4; py++)
					{
						int y = ty * 4 + py;
						if (y >= h) continue;
						for (int px = 0; px < 4; px++)
						{
							int x = tx * 4 + px;
							int code = (int)((bits >> (2 * (py * 4 + px))) & 3);
							if (x >= w) continue;
							int d = (y * w + x) * 4;
							bgra[d + 0] = cB[code];
							bgra[d + 1] = cG[code];
							bgra[d + 2] = cR[code];
							bgra[d + 3] = cA[code];
						}
					}
				}
			}
		}

		private static void DecodeDxt3(byte[] src, int w, int h, int bx, int by, byte[] bgra)
		{
			Span<byte> cR = stackalloc byte[4];
			Span<byte> cG = stackalloc byte[4];
			Span<byte> cB = stackalloc byte[4];

			for (int ty = 0; ty < by; ty++)
			{
				for (int tx = 0; tx < bx; tx++)
				{
					int o = (ty * bx + tx) * 16;
					ulong aBits = BinaryPrimitives.ReadUInt64LittleEndian(src.AsSpan(o, 8));
					ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(o + 8, 2));
					ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(o + 10, 2));
					uint bits = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(o + 12, 4));

					UnpackRgb565(c0, out cR[0], out cG[0], out cB[0]);
					UnpackRgb565(c1, out cR[1], out cG[1], out cB[1]);
					cR[2] = (byte)((2 * cR[0] + cR[1]) / 3);
					cG[2] = (byte)((2 * cG[0] + cG[1]) / 3);
					cB[2] = (byte)((2 * cB[0] + cB[1]) / 3);
					cR[3] = (byte)((cR[0] + 2 * cR[1]) / 3);
					cG[3] = (byte)((cG[0] + 2 * cG[1]) / 3);
					cB[3] = (byte)((cB[0] + 2 * cB[1]) / 3);

					for (int py = 0; py < 4; py++)
					{
						int y = ty * 4 + py;
						if (y >= h) continue;
						for (int px = 0; px < 4; px++)
						{
							int x = tx * 4 + px;
							int idx = py * 4 + px;
							if (x >= w) continue;
							int code = (int)((bits >> (2 * idx)) & 3);
							byte a = (byte)(((aBits >> (4 * idx)) & 0xF) * 17);
							int d = (y * w + x) * 4;
							bgra[d + 0] = cB[code];
							bgra[d + 1] = cG[code];
							bgra[d + 2] = cR[code];
							bgra[d + 3] = a;
						}
					}
				}
			}
		}

		private static void DecodeDxt5(byte[] src, int w, int h, int bx, int by, byte[] bgra)
		{
			Span<byte> cR = stackalloc byte[4];
			Span<byte> cG = stackalloc byte[4];
			Span<byte> cB = stackalloc byte[4];
			Span<byte> aPal = stackalloc byte[8];

			for (int ty = 0; ty < by; ty++)
			{
				for (int tx = 0; tx < bx; tx++)
				{
					int o = (ty * bx + tx) * 16;
					aPal[0] = src[o];
					aPal[1] = src[o + 1];
					if (aPal[0] > aPal[1])
					{
						for (int k = 1; k <= 6; k++)
						{
							aPal[k + 1] = (byte)(((7 - k) * aPal[0] + k * aPal[1]) / 7);
						}
					}
					else
					{
						for (int k = 1; k <= 4; k++)
						{
							aPal[k + 1] = (byte)(((5 - k) * aPal[0] + k * aPal[1]) / 5);
						}
						aPal[6] = 0;
						aPal[7] = 255;
					}

					ulong aIdx = 0;
					for (int k = 0; k < 6; k++)
					{
						aIdx |= (ulong)src[o + 2 + k] << (8 * k);
					}

					ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(o + 8, 2));
					ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(o + 10, 2));
					uint bits = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(o + 12, 4));

					UnpackRgb565(c0, out cR[0], out cG[0], out cB[0]);
					UnpackRgb565(c1, out cR[1], out cG[1], out cB[1]);
					cR[2] = (byte)((2 * cR[0] + cR[1]) / 3);
					cG[2] = (byte)((2 * cG[0] + cG[1]) / 3);
					cB[2] = (byte)((2 * cB[0] + cB[1]) / 3);
					cR[3] = (byte)((cR[0] + 2 * cR[1]) / 3);
					cG[3] = (byte)((cG[0] + 2 * cG[1]) / 3);
					cB[3] = (byte)((cB[0] + 2 * cB[1]) / 3);

					for (int py = 0; py < 4; py++)
					{
						int y = ty * 4 + py;
						if (y >= h) continue;
						for (int px = 0; px < 4; px++)
						{
							int x = tx * 4 + px;
							int idx = py * 4 + px;
							if (x >= w) continue;
							int code = (int)((bits >> (2 * idx)) & 3);
							int ac = (int)((aIdx >> (3 * idx)) & 7);
							int d = (y * w + x) * 4;
							bgra[d + 0] = cB[code];
							bgra[d + 1] = cG[code];
							bgra[d + 2] = cR[code];
							bgra[d + 3] = aPal[ac];
						}
					}
				}
			}
		}

		private static void WriteTga32(string path, int width, int height, byte[] bgra)
		{
			byte[] hdr = new byte[18];
			hdr[2] = 2;
			BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(12, 2), (ushort)width);
			BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(14, 2), (ushort)height);
			hdr[16] = 32;
			hdr[17] = 0x28;

			using FileStream fs = new(path, FileMode.Create, FileAccess.Write);
			fs.Write(hdr, 0, hdr.Length);
			fs.Write(bgra, 0, bgra.Length);
		}
	}
}
