using System.Buffers.Binary;

namespace TCCS.Converters
{
	public static class XbxDecompressor
	{
		private const uint MagicDefault = 0x0FF512ED;
		private const uint MagicNative = 0x0FF512EE;

		public static bool IsCompressed(string path)
		{
			using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (fs.Length < 48)
			{
				return false;
			}
			Span<byte> buf = stackalloc byte[4];
			fs.ReadExactly(buf);
			uint magic = BinaryPrimitives.ReadUInt32BigEndian(buf);
			return magic == MagicDefault || magic == MagicNative;
		}

		public static bool TryDecompressFile(string path)
		{
			byte[] src = File.ReadAllBytes(path);
			if (src.Length < 48)
			{
				return false;
			}
			uint magic = BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(0, 4));
			if (magic != MagicDefault && magic != MagicNative)
			{
				return false;
			}

			byte[] decompressed = Decompress(src);
			File.WriteAllBytes(path, decompressed);
			return true;
		}

		public static byte[] Decompress(byte[] src)
		{
			uint magic = BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(0, 4));
			if (magic != MagicDefault && magic != MagicNative)
			{
				throw new InvalidDataException("not an xbox 360 lzx file");
			}

			int windowSize = (int)BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(16, 4));
			long uncompressedSize = (long)BinaryPrimitives.ReadUInt64BigEndian(src.AsSpan(24, 8));
			int windowBits = 15;
			while ((1 << windowBits) < windowSize && windowBits < 21)
			{
				windowBits++;
			}

			byte[] output = new byte[uncompressedSize];
			int outPos = 0;
			int pos = 48;

			LzxDecoder decoder = new(windowBits);
			while (pos + 4 <= src.Length && outPos < uncompressedSize)
			{
				int blockCompSize = (int)BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(pos, 4));
				pos += 4;
				if (blockCompSize <= 0 || pos + blockCompSize > src.Length)
				{
					break;
				}
				int blockEnd = pos + blockCompSize;
				while (pos < blockEnd && outPos < uncompressedSize)
				{
					int frameUncomp;
					int frameComp;
					if (src[pos] == 0xFF)
					{
						if (pos + 5 > blockEnd)
						{
							break;
						}
						frameUncomp = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(pos + 1, 2));
						frameComp = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(pos + 3, 2));
						pos += 5;
					}
					else
					{
						if (pos + 2 > blockEnd)
						{
							break;
						}
						frameUncomp = 0x8000;
						frameComp = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(pos, 2));
						pos += 2;
					}
					if (frameComp == 0 || frameUncomp == 0 || pos + frameComp > blockEnd)
					{
						break;
					}
					int actualOut = (int)Math.Min(frameUncomp, uncompressedSize - outPos);
					decoder.DecompressFrame(src, pos, frameComp, output, outPos, actualOut);
					pos += frameComp;
					outPos += actualOut;
				}
				pos = blockEnd;
			}

			return output;
		}

		private sealed class LzxDecoder
		{
			private const int NumChars = 256;
			private const int NumSecondaryLengths = 249;
			private const int NumPrimaryLengths = 7;
			private const int MinMatch = 2;
			private const int PretreeNumElements = 20;
			private const int AlignedNumElements = 8;

			private static readonly uint[] PositionBase;
			private static readonly byte[] ExtraBits;

			static LzxDecoder()
			{
				ExtraBits = new byte[51];
				for (int i = 0, j = 0; i <= 50; i += 2)
				{
					ExtraBits[i] = ExtraBits[i + 1] = (byte)j;
					if (i != 0 && j < 17)
					{
						j++;
					}
				}
				PositionBase = new uint[51];
				uint b = 0;
				for (int i = 0; i <= 50; i++)
				{
					PositionBase[i] = b;
					b += 1u << ExtraBits[i];
				}
			}

			private readonly byte[] Window;
			private readonly int WindowSize;
			private readonly int MainTreeElements;
			private readonly byte[] MainLens;
			private readonly byte[] LengthLens;
			private readonly byte[] AlignedLens;
			private readonly byte[] PretreeLens;
			private readonly HuffmanTable MainTable = new(12);
			private readonly HuffmanTable LengthTable = new(12);
			private readonly HuffmanTable AlignedTable = new(7);
			private readonly HuffmanTable PretreeTable = new(6);

			private uint R0 = 1, R1 = 1, R2 = 1;
			private int WindowPos;
			private int BlockType;
			private int BlockRemaining;
			private bool HeaderRead;

			public LzxDecoder(int windowBits)
			{
				WindowSize = 1 << windowBits;
				Window = new byte[WindowSize];
				int posSlots = windowBits switch
				{
					20 => 42,
					21 => 50,
					_ => windowBits * 2
				};
				MainTreeElements = NumChars + posSlots * 8;
				MainLens = new byte[MainTreeElements];
				LengthLens = new byte[NumSecondaryLengths];
				AlignedLens = new byte[AlignedNumElements];
				PretreeLens = new byte[PretreeNumElements];
			}

			public void DecompressFrame(byte[] src, int srcOffset, int srcLen, byte[] dst, int dstOffset, int outLen)
			{
				BitReader br = new(src, srcOffset, srcLen);
				if (!HeaderRead)
				{
					uint intelFlag = br.ReadBits(1);
					if (intelFlag != 0)
					{
						br.ReadBits(16);
						br.ReadBits(16);
					}
					HeaderRead = true;
				}

				int toGo = outLen;
				int outIdx = dstOffset;

				while (toGo > 0)
				{
					if (BlockRemaining == 0)
					{
						if (BlockType == 3 && (BlockRemaining & 1) != 0)
						{
							br.ReadByteRaw();
						}
						BlockType = (int)br.ReadBits(3);
						int hi = (int)br.ReadBits(16);
						int lo = (int)br.ReadBits(8);
						BlockRemaining = (hi << 8) | lo;

						switch (BlockType)
						{
							case 2:
								for (int i = 0; i < AlignedNumElements; i++)
								{
									AlignedLens[i] = (byte)br.ReadBits(3);
								}
								AlignedTable.Build(AlignedLens, AlignedNumElements);
								goto case 1;
							case 1:
								ReadLengths(br, MainLens, 0, NumChars);
								ReadLengths(br, MainLens, NumChars, MainTreeElements);
								MainTable.Build(MainLens, MainTreeElements);
								ReadLengths(br, LengthLens, 0, NumSecondaryLengths);
								LengthTable.Build(LengthLens, NumSecondaryLengths);
								break;
							case 3:
								br.Align16();
								R0 = br.ReadUInt32LE();
								R1 = br.ReadUInt32LE();
								R2 = br.ReadUInt32LE();
								break;
							default:
								throw new InvalidDataException($"invalid lzx block type {BlockType}");
						}
					}

					int thisRun = Math.Min(BlockRemaining, toGo);
					BlockRemaining -= thisRun;
					toGo -= thisRun;

					if (BlockType == 3)
					{
						for (int i = 0; i < thisRun; i++)
						{
							byte b = br.ReadByteRaw();
							Window[WindowPos] = b;
							WindowPos = (WindowPos + 1) & (WindowSize - 1);
							dst[outIdx++] = b;
						}
						if (BlockRemaining == 0 && ((thisRun & 1) != 0))
						{
							br.ReadByteRaw();
						}
					}
					else
					{
						int left = thisRun;
						while (left > 0)
						{
							int mainElem = MainTable.Decode(br);
							if (mainElem < NumChars)
							{
								byte b = (byte)mainElem;
								Window[WindowPos] = b;
								WindowPos = (WindowPos + 1) & (WindowSize - 1);
								dst[outIdx++] = b;
								left--;
							}
							else
							{
								mainElem -= NumChars;
								int matchLen = mainElem & NumPrimaryLengths;
								if (matchLen == NumPrimaryLengths)
								{
									matchLen += LengthTable.Decode(br);
								}
								matchLen += MinMatch;

								int matchOff = mainElem >> 3;
								if (matchOff > 2)
								{
									int extra = ExtraBits[matchOff];
									uint formattedOff;
									if (BlockType == 2 && extra >= 3)
									{
										uint verbatim = br.ReadBits(extra - 3) << 3;
										uint aligned = (uint)AlignedTable.Decode(br);
										formattedOff = PositionBase[matchOff] - 2 + verbatim + aligned;
									}
									else
									{
										uint verbatim = extra > 0 ? br.ReadBits(extra) : 0;
										formattedOff = PositionBase[matchOff] - 2 + verbatim;
									}
									R2 = R1;
									R1 = R0;
									R0 = formattedOff;
								}
								else if (matchOff == 1)
								{
									(R0, R1) = (R1, R0);
								}
								else if (matchOff == 2)
								{
									(R0, R2) = (R2, R0);
								}

								uint dist = R0;
								int copySrc = (WindowPos - (int)dist) & (WindowSize - 1);
								for (int k = 0; k < matchLen && left > 0; k++)
								{
									byte b = Window[copySrc];
									copySrc = (copySrc + 1) & (WindowSize - 1);
									Window[WindowPos] = b;
									WindowPos = (WindowPos + 1) & (WindowSize - 1);
									dst[outIdx++] = b;
									left--;
								}
							}
						}
					}
				}
			}

			private void ReadLengths(BitReader br, byte[] lens, int first, int last)
			{
				for (int i = 0; i < PretreeNumElements; i++)
				{
					PretreeLens[i] = (byte)br.ReadBits(4);
				}
				PretreeTable.Build(PretreeLens, PretreeNumElements);

				int idx = first;
				while (idx < last)
				{
					int sym = PretreeTable.Decode(br);
					if (sym == 17)
					{
						int run = (int)br.ReadBits(4) + 4;
						for (int r = 0; r < run && idx < last; r++)
						{
							lens[idx++] = 0;
						}
					}
					else if (sym == 18)
					{
						int run = (int)br.ReadBits(5) + 20;
						for (int r = 0; r < run && idx < last; r++)
						{
							lens[idx++] = 0;
						}
					}
					else if (sym == 19)
					{
						int run = (int)br.ReadBits(1) + 4;
						int sym2 = PretreeTable.Decode(br);
						int val = (lens[idx] - sym2 + 17) % 17;
						for (int r = 0; r < run && idx < last; r++)
						{
							lens[idx++] = (byte)val;
						}
					}
					else
					{
						int val = (lens[idx] - sym + 17) % 17;
						lens[idx++] = (byte)val;
					}
				}
			}

			private sealed class BitReader
			{
				private readonly byte[] Data;
				private int Pos;
				private readonly int End;
				private uint BitBuf;
				private int BitsLeft;

				public BitReader(byte[] data, int offset, int length)
				{
					Data = data;
					Pos = offset;
					End = offset + length;
				}

				public void EnsureBits(int n)
				{
					while (BitsLeft < n)
					{
						int lo = Pos < End ? Data[Pos++] : 0;
						int hi = Pos < End ? Data[Pos++] : 0;
						uint word = (uint)(lo | (hi << 8));
						BitBuf |= word << (16 - BitsLeft);
						BitsLeft += 16;
					}
				}

				public uint PeekBits(int n)
				{
					EnsureBits(n);
					return BitBuf >> (32 - n);
				}

				public void RemoveBits(int n)
				{
					BitBuf <<= n;
					BitsLeft -= n;
				}

				public uint ReadBits(int n)
				{
					if (n == 0)
					{
						return 0;
					}
					uint val = PeekBits(n);
					RemoveBits(n);
					return val;
				}

				public void Align16()
				{
					int extra = BitsLeft & 15;
					if (extra > 0)
					{
						RemoveBits(extra);
					}
					if (BitsLeft >= 16)
					{
						Pos -= BitsLeft / 8;
						BitBuf = 0;
						BitsLeft = 0;
					}
				}

				public byte ReadByteRaw()
				{
					return Pos < End ? Data[Pos++] : (byte)0;
				}

				public uint ReadUInt32LE()
				{
					uint b0 = ReadByteRaw();
					uint b1 = ReadByteRaw();
					uint b2 = ReadByteRaw();
					uint b3 = ReadByteRaw();
					return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
				}
			}

			private sealed class HuffmanTable
			{
				private readonly int TableBits;
				private readonly ushort[] Table;
				private byte[] Lengths = [];

				public HuffmanTable(int tableBits)
				{
					TableBits = tableBits;
					Table = new ushort[(1 << tableBits) + 2048];
				}

				public void Build(byte[] lengths, int numSyms)
				{
					Lengths = lengths;
					int tableMask = 1 << TableBits;
					int bitNum = 1;
					int pos = 0;
					int bitMask = tableMask >> 1;
					int nextSym = tableMask;

					while (bitNum <= TableBits)
					{
						for (int sym = 0; sym < numSyms; sym++)
						{
							if (lengths[sym] == bitNum)
							{
								int leaf = pos;
								pos += bitMask;
								if (pos > tableMask)
								{
									throw new InvalidDataException("lzx huffman table overflow");
								}
								int fill = bitMask;
								while (fill-- > 0)
								{
									Table[leaf++] = (ushort)sym;
								}
							}
						}
						bitMask >>= 1;
						bitNum++;
					}

					if (pos != tableMask)
					{
						for (int sym = pos; sym < tableMask; sym++)
						{
							Table[sym] = 0xFFFF;
						}
						pos <<= 16;
						tableMask <<= 16;
						bitMask = 1 << 15;
						while (bitNum <= 16)
						{
							for (int sym = 0; sym < numSyms; sym++)
							{
								if (lengths[sym] == bitNum)
								{
									int leaf = pos >> 16;
									for (int fill = 0; fill < bitNum - TableBits; fill++)
									{
										if (Table[leaf] == 0xFFFF)
										{
											Table[nextSym << 1] = 0xFFFF;
											Table[(nextSym << 1) + 1] = 0xFFFF;
											Table[leaf] = (ushort)nextSym++;
										}
										leaf = Table[leaf] << 1;
										if (((pos >> (15 - fill)) & 1) != 0)
										{
											leaf++;
										}
									}
									Table[leaf] = (ushort)sym;
									pos += bitMask;
									if (pos > tableMask)
									{
										throw new InvalidDataException("lzx huffman long overflow");
									}
								}
							}
							bitMask >>= 1;
							bitNum++;
						}
					}
				}

				public int Decode(BitReader br)
				{
					int sym = Table[br.PeekBits(TableBits)];
					if (sym >= Lengths.Length)
					{
						uint bits = br.PeekBits(16);
						int mask = 1 << (16 - TableBits - 1);
						while (sym >= Lengths.Length)
						{
							sym = Table[(sym << 1) + ((bits & mask) != 0 ? 1 : 0)];
							mask >>= 1;
						}
					}
					br.RemoveBits(Lengths[sym]);
					return sym;
				}
			}
		}
	}
}
