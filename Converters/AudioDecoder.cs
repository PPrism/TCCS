using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Utils;

namespace TCCS.Converters
{
	public static unsafe class AudioDecoder
	{
		static AudioDecoder()
		{
			ffmpeg.av_log_set_level(-8);
		}

		public static (byte[] Pcm16, int SampleRate, int Channels) DecodeContainerToPcm16(
			byte[] containerBytes,
			int? targetSampleRate = null,
			int? targetChannels = null)
		{
			using MemoryStream ms = new(containerBytes, writable: false);
			using IOContext io = IOContext.ReadStream(ms);
			using FormatContext fc = FormatContext.OpenInputIO(io);
			fc.LoadStreamInfo();

			MediaStream audioStream = fc.GetAudioStream();
			if (audioStream.Codecpar == null)
			{
				throw new InvalidDataException("missing audio codec parameters");
			}
			AVCodecParameters* codecPar = audioStream.Codecpar;

			Codec codec = Codec.FindDecoderById(codecPar->codec_id);
			using CodecContext ctx = new(codec);
			ctx.FillParameters(audioStream.Codecpar!);
			ctx.Open(codec);

			int outRate = targetSampleRate ?? ctx.SampleRate;
			int outChannels = targetChannels ?? ctx.ChLayout.nb_channels;
			if (outChannels <= 0)
			{
				outChannels = 2;
			}

			AVChannelLayout outLayout = default;
			ffmpeg.av_channel_layout_default(&outLayout, outChannels);

			AVChannelLayout inLayout = ctx.ChLayout;
			if (inLayout.nb_channels <= 0)
			{
				ffmpeg.av_channel_layout_default(&inLayout, 2);
			}

			SwrContext* swr = null;
			int swrRet = ffmpeg.swr_alloc_set_opts2(
				&swr,
				&outLayout,
				AVSampleFormat.S16,
				outRate,
				&inLayout,
				ctx.SampleFormat,
				ctx.SampleRate,
				0,
				null);

			if (swrRet < 0 || swr == null)
			{
				throw new InvalidOperationException($"swr alloc failed: {swrRet}");
			}

			try
			{
				int initRet = ffmpeg.swr_init(swr);
				if (initRet < 0)
				{
					throw new InvalidOperationException($"swr init failed: {initRet}");
				}

				using MemoryStream pcmOut = new();
				using Packet pkt = new();
				using Frame frame = new();

				while (true)
				{
					CodecResult rr = fc.ReadFrame(pkt);
					if (rr == CodecResult.EOF)
					{
						break;
					}
					if (pkt.StreamIndex == audioStream.Index)
					{
						ctx.SendPacket(pkt);
						DrainFrames(ctx, frame, swr, outRate, outChannels, pcmOut);
					}
					pkt.Unref();
				}

				ctx.SendPacket(null);
				DrainFrames(ctx, frame, swr, outRate, outChannels, pcmOut);

				long delayed = ffmpeg.swr_get_delay(swr, outRate);
				if (delayed > 0)
				{
					int maxOut = (int)delayed + 256;
					byte[] flushBuf = new byte[maxOut * outChannels * 2];
					fixed (byte* pOut = flushBuf)
					{
						byte* outPtr = pOut;
						int got = ffmpeg.swr_convert(swr, &outPtr, maxOut, null, 0);
						if (got > 0)
						{
							pcmOut.Write(flushBuf, 0, got * outChannels * 2);
						}
					}
				}

				return (pcmOut.ToArray(), outRate, outChannels);
			}
			finally
			{
				ffmpeg.swr_free(&swr);
			}
		}

		private static void DrainFrames(CodecContext ctx, Frame frame, SwrContext* swr, int outRate, int outChannels, MemoryStream pcmOut)
		{
			while (true)
			{
				CodecResult r = ctx.ReceiveFrame(frame);
				if (r == CodecResult.Again || r == CodecResult.EOF)
				{
					break;
				}
				ResampleAndWrite(swr, frame, outRate, outChannels, pcmOut);
			}
		}

		private static void ResampleAndWrite(SwrContext* swr, Frame frame, int outRate, int outChannels, MemoryStream pcmOut)
		{
			AVFrame* rawFrame = frame;
			long delay = ffmpeg.swr_get_delay(swr, rawFrame->sample_rate);
			int maxSamples = (int)ffmpeg.av_rescale_rnd(
				delay + rawFrame->nb_samples,
				outRate,
				rawFrame->sample_rate,
				AVRounding.Up);

			if (maxSamples <= 0)
			{
				return;
			}

			byte[] buf = new byte[maxSamples * outChannels * 2];
			fixed (byte* pOut = buf)
			{
				byte* outPtr = pOut;
				int converted = ffmpeg.swr_convert(
					swr,
					&outPtr,
					maxSamples,
					(byte**)&rawFrame->extended_data[0],
					rawFrame->nb_samples);

				if (converted > 0)
				{
					pcmOut.Write(buf, 0, converted * outChannels * 2);
				}
			}
		}

		public static (byte[] Pcm16, int SampleRate, int Channels) DecodeXma2WaveFormatEx(
			byte[] bigEndianFmt,
			byte[] rawXma2Data,
			int? targetSampleRate = null,
			int? targetChannels = null)
		{
			if (bigEndianFmt.Length < 52)
			{
				throw new InvalidDataException("xma2 format header too short");
			}

			byte[] leFmt = new byte[52];
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(0, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(0, 2)));
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(2, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(2, 2)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(4, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(4, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(8, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(8, 4)));
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(12, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(12, 2)));
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(14, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(14, 2)));
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(16, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(16, 2)));
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(18, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(18, 2)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(20, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(20, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(24, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(24, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(28, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(28, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(32, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(32, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(36, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(36, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(40, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(40, 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(leFmt.AsSpan(44, 4), BinaryPrimitives.ReadUInt32BigEndian(bigEndianFmt.AsSpan(44, 4)));
			leFmt[48] = bigEndianFmt[48];
			leFmt[49] = bigEndianFmt[49];
			BinaryPrimitives.WriteUInt16LittleEndian(leFmt.AsSpan(50, 2), BinaryPrimitives.ReadUInt16BigEndian(bigEndianFmt.AsSpan(50, 2)));

			using MemoryStream wav = new();
			using BinaryWriter bw = new(wav, Encoding.ASCII, leaveOpen: true);
			bw.Write(Encoding.ASCII.GetBytes("RIFF"));
			bw.Write((uint)(4 + 8 + leFmt.Length + 8 + rawXma2Data.Length));
			bw.Write(Encoding.ASCII.GetBytes("WAVE"));
			bw.Write(Encoding.ASCII.GetBytes("fmt "));
			bw.Write((uint)leFmt.Length);
			bw.Write(leFmt);
			bw.Write(Encoding.ASCII.GetBytes("data"));
			bw.Write((uint)rawXma2Data.Length);
			bw.Write(rawXma2Data);
			bw.Flush();

			return DecodeContainerToPcm16(wav.ToArray(), targetSampleRate, targetChannels);
		}

		public static void WritePcm16Wav(string path, byte[] pcm16, int sampleRate, int channels)
		{
			using FileStream fs = new(path, FileMode.Create, FileAccess.Write);
			using BinaryWriter bw = new(fs, Encoding.ASCII);
			ushort blockAlign = (ushort)(channels * 2);
			uint byteRate = (uint)(sampleRate * blockAlign);
			bw.Write(Encoding.ASCII.GetBytes("RIFF"));
			bw.Write((uint)(36 + pcm16.Length));
			bw.Write(Encoding.ASCII.GetBytes("WAVE"));
			bw.Write(Encoding.ASCII.GetBytes("fmt "));
			bw.Write((uint)16);
			bw.Write((ushort)1);
			bw.Write((ushort)channels);
			bw.Write((uint)sampleRate);
			bw.Write(byteRate);
			bw.Write(blockAlign);
			bw.Write((ushort)16);
			bw.Write(Encoding.ASCII.GetBytes("data"));
			bw.Write((uint)pcm16.Length);
			bw.Write(pcm16);
		}
	}
}
