using System.Buffers.Binary;
using System.Text;

namespace TCCS.Converters
{
	public static class XnbSoundConverter
	{
		private const string SoundReaderName = "Microsoft.Xna.Framework.Content.SoundEffectReader";

		public static int ConvertSoundsDirectory(string soundsDir)
		{
			if (!Directory.Exists(soundsDir))
			{
				return 0;
			}

			int converted = 0;
			foreach (string file in Directory.GetFiles(soundsDir, "*.xnb", SearchOption.AllDirectories))
			{
				if (TryConvertXnbSoundFile(file))
				{
					converted++;
				}
			}
			return converted;
		}

		public static bool TryConvertXnbSoundFile(string path)
		{
			byte[] raw = File.ReadAllBytes(path);
			if (raw.Length < 32)
			{
				return false;
			}
			if (raw[0] != (byte)'X' || raw[1] != (byte)'N' || raw[2] != (byte)'B' || raw[3] != (byte)'x')
			{
				return false;
			}
			if ((raw[5] & 0x80) != 0)
			{
				return false;
			}

			int pos = 10;
			int readerCount = Read7BitInt(raw, ref pos);
			if (readerCount != 1)
			{
				return false;
			}

			int strLen = Read7BitInt(raw, ref pos);
			if (pos + strLen > raw.Length)
			{
				return false;
			}
			string readerName = Encoding.UTF8.GetString(raw, pos, strLen);
			pos += strLen;
			if (!readerName.StartsWith(SoundReaderName, StringComparison.Ordinal))
			{
				return false;
			}

			pos += 4;
			int sharedCount = Read7BitInt(raw, ref pos);
			if (sharedCount != 0)
			{
				return false;
			}
			int typeIdx = Read7BitInt(raw, ref pos);
			if (typeIdx != 1)
			{
				return false;
			}

			int fmtSize = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(pos, 4));
			pos += 4;
			if (fmtSize < 52 || pos + fmtSize + 4 > raw.Length)
			{
				return false;
			}
			byte[] fmtBytes = raw.AsSpan(pos, fmtSize).ToArray();
			pos += fmtSize;

			ushort fmtTagBe = BinaryPrimitives.ReadUInt16BigEndian(fmtBytes.AsSpan(0, 2));
			if (fmtTagBe != 0x0166)
			{
				return false;
			}

			int dataSize = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(pos, 4));
			pos += 4;
			if (pos + dataSize + 12 > raw.Length)
			{
				return false;
			}
			byte[] xma2Data = raw.AsSpan(pos, dataSize).ToArray();

			var (pcm16, sampleRate, channels) = AudioDecoder.DecodeXma2WaveFormatEx(fmtBytes, xma2Data, 44100, 2);

			int totalSamples = pcm16.Length / (channels * 2);
			int durationMs = (int)((long)totalSamples * 1000 / sampleRate);

			byte[] outXnb = BuildPcmSoundXnb(pcm16, sampleRate, channels, 0, totalSamples, durationMs);
			File.WriteAllBytes(path, outXnb);
			return true;
		}

		private static byte[] BuildPcmSoundXnb(byte[] pcm16, int sampleRate, int channels, int loopStart, int loopLength, int durationMs)
		{
			using MemoryStream body = new();
			using BinaryWriter bw = new(body, Encoding.UTF8, leaveOpen: true);

			Write7BitInt(bw, 1);
			byte[] nameBytes = Encoding.UTF8.GetBytes(SoundReaderName);
			Write7BitInt(bw, nameBytes.Length);
			bw.Write(nameBytes);
			bw.Write(0);
			Write7BitInt(bw, 0);
			Write7BitInt(bw, 1);

			ushort blockAlign = (ushort)(channels * 2);
			uint avgBytesPerSec = (uint)(sampleRate * blockAlign);
			bw.Write(18);
			bw.Write((ushort)1);
			bw.Write((ushort)channels);
			bw.Write((uint)sampleRate);
			bw.Write(avgBytesPerSec);
			bw.Write(blockAlign);
			bw.Write((ushort)16);
			bw.Write((ushort)0);

			bw.Write(pcm16.Length);
			bw.Write(pcm16);
			bw.Write(loopStart);
			bw.Write(loopLength);
			bw.Write(durationMs);
			bw.Flush();

			byte[] bodyBytes = body.ToArray();
			byte[] result = new byte[10 + bodyBytes.Length];
			result[0] = (byte)'X';
			result[1] = (byte)'N';
			result[2] = (byte)'B';
			result[3] = (byte)'w';
			result[4] = 5;
			result[5] = 0;
			BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(6, 4), (uint)result.Length);
			Buffer.BlockCopy(bodyBytes, 0, result, 10, bodyBytes.Length);
			return result;
		}

		private static int Read7BitInt(byte[] data, ref int pos)
		{
			int val = 0;
			int shift = 0;
			while (true)
			{
				byte b = data[pos++];
				val |= (b & 0x7F) << shift;
				if ((b & 0x80) == 0)
				{
					return val;
				}
				shift += 7;
			}
		}

		private static void Write7BitInt(BinaryWriter bw, int value)
		{
			uint v = (uint)value;
			while (v >= 0x80)
			{
				bw.Write((byte)(v | 0x80));
				v >>= 7;
			}
			bw.Write((byte)v);
		}
	}
}
