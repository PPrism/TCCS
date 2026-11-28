using System.IO.Compression;
using System.Runtime.InteropServices;
using TCCS.Converters;
using TCCS.EndianUtils;
using TCCS.Extractors;
using TCCS.Handlers;
using static TCCS.Handlers.XWBHandler;

namespace TCCS
{
	class Program
	{
		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

		public struct WBEntry
		{
			public string? Name;
			public byte[]? Dpds;
			public byte[] Header, Data;
			public uint[]? Seek;
			public WaveFormat Format;
			public MetaData Metadata;
		}

		private static readonly HashSet<string> CompressedTypes = new(StringComparer.OrdinalIgnoreCase)
		{
			".xpr", ".txt", ".str", ".ps", ".vs",
			".xma", ".xsb", ".xgs", ".xwb", ".fnt"
		};

		internal static ushort BlockSetting { get; set; } = 128;

		static int Main(string[] args)
		{
			int exitCode = Run(args);
			PauseIfOwnConsole();
			return exitCode;
		}

		private static void PauseIfOwnConsole()
		{
			if (Console.IsInputRedirected)
			{
				return;
			}
			try
			{
				uint[] procs = new uint[2];
				uint count = GetConsoleProcessList(procs, (uint)procs.Length);
				if (count == 1)
				{
					Console.WriteLine("press any key to close");
					Console.ReadKey(true);
				}
			}
			catch
			{
			}
		}

		private static int Run(string[] args)
		{
			try
			{
				string? inputArg = null;
				string? outArg = null;
				string? prereqArg = null;

				for (int i = 0; i < args.Length; i++)
				{
					if (args[i] == "--out" && i + 1 < args.Length)
					{
						outArg = args[++i];
					}
					else if (args[i] == "--prereq" && i + 1 < args.Length)
					{
						prereqArg = args[++i];
					}
					else if (args[i] == "--block" && i + 1 < args.Length && ushort.TryParse(args[++i], out ushort blk))
					{
						BlockSetting = blk;
					}
					else if (!args[i].StartsWith('-'))
					{
						inputArg = args[i];
					}
				}

				string workDir = Directory.GetCurrentDirectory();
				string contentPath = Path.GetFullPath(outArg ?? Path.Combine(workDir, "Content"));
				string? prereqPath = FindPrerequisites(prereqArg, workDir);

				var (kind, sourcePath) = ResolveInput(inputArg, workDir);
				if (kind == InputKind.None || sourcePath == null)
				{
					Console.WriteLine("drop an xbox 360 iso, stfs package, or Content folder here and run again");
					return 1;
				}

				if (kind == InputKind.Iso)
				{
					Console.WriteLine($"found iso: {Path.GetFileName(sourcePath)}");
					int count = XdvdfsReader.ExtractContent(sourcePath, contentPath);
					Console.WriteLine($"extracted {count} files from iso");
				}
				else if (kind == InputKind.Stfs)
				{
					Console.WriteLine($"found stfs package: {Path.GetFileName(sourcePath)}");
					using FileStream fs = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
					int count = StfsReader.ExtractContent(fs, 0, contentPath);
					Console.WriteLine($"extracted {count} files from package");
				}
				else if (kind == InputKind.ContentDir)
				{
					Console.WriteLine($"using Content folder: {sourcePath}");
					if (!Path.GetFullPath(sourcePath).Equals(contentPath, StringComparison.OrdinalIgnoreCase))
					{
						if (Directory.Exists(contentPath))
						{
							Directory.Delete(contentPath, true);
						}
						CopyDirectory(sourcePath, contentPath);
					}
				}

				string[] allFiles = Directory.GetFiles(contentPath, "*", SearchOption.AllDirectories);
				bool is101OrNewer = DetectVersion101(allFiles);
				Console.WriteLine(is101OrNewer ? "detected version 1.01+" : "detected initial version");

				if (is101OrNewer)
				{
					int decompCount = 0;
					int xprCount = 0;
					int xmaCount = 0;

					foreach (string file in allFiles)
					{
						string ext = Path.GetExtension(file);
						if (!CompressedTypes.Contains(ext))
						{
							continue;
						}

						if (XbxDecompressor.TryDecompressFile(file))
						{
							decompCount++;
						}

						if (ext.Equals(".xpr", StringComparison.OrdinalIgnoreCase))
						{
							string tgaPath = Path.ChangeExtension(file, ".tga");
							if (Xpr2Unpacker.TryUnpackToTga(file, tgaPath))
							{
								File.Delete(file);
								xprCount++;
							}
						}
						else if (ext.Equals(".xma", StringComparison.OrdinalIgnoreCase))
						{
							string wavPath = Path.ChangeExtension(file, ".wav");
							var (pcm, sr, ch) = AudioDecoder.DecodeContainerToPcm16(File.ReadAllBytes(file));
							AudioDecoder.WritePcm16Wav(wavPath, pcm, sr, ch);
							File.Delete(file);
							xmaCount++;
						}
					}

					Console.WriteLine($"converted {decompCount} lzx, {xprCount} xpr, {xmaCount} xma");
				}
				else
				{
					string soundsDir = Path.Combine(contentPath, "Sounds");
					int sfxCount = XnbSoundConverter.ConvertSoundsDirectory(soundsDir);
					Console.WriteLine($"converted {sfxCount} xbox sfx to pc xnb");
				}

				ConvertMusic(contentPath);

				if (prereqPath == null)
				{
					prereqPath = DownloadPrerequisites(Path.Combine(AppContext.BaseDirectory, "Prerequisites"));
				}
				if (prereqPath == null)
				{
					Console.WriteLine("missing Prerequisites folder (ogc needs Achievements/Fonts/UI from it)");
					return 1;
				}
				ApplyPrerequisites(prereqPath, contentPath);
				Console.WriteLine("applied prerequisites");

				Console.WriteLine($"done -> {contentPath}");
				return 0;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"failed: {ex.Message}");
				return 1;
			}
		}

		private static bool DetectVersion101(string[] files)
		{
			foreach (string file in files)
			{
				string ext = Path.GetExtension(file);
				if (ext.Equals(".xpr", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xma", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
				if (CompressedTypes.Contains(ext) && XbxDecompressor.IsCompressed(file))
				{
					return true;
				}
			}
			return false;
		}

		private static void ConvertMusic(string contentPath)
		{
			string[] xsbFiles = Directory.GetFiles(contentPath, "*.xsb", SearchOption.AllDirectories);
			string[] xwbFiles = Directory.GetFiles(contentPath, "*.xwb", SearchOption.AllDirectories);

			if (xsbFiles.Length == 0 || xwbFiles.Length == 0)
			{
				Console.WriteLine("no xsb/xwb music bank found, skipping music");
				return;
			}

			string[] songNames;
			using (var xsbStream = new FileStream(xsbFiles[0], FileMode.Open, FileAccess.Read))
			using (var xsbReader = new XSBHandler(xsbStream))
			{
				songNames = [.. xsbReader.Names];
			}

			WBEntry[] entries;
			using (var xwbStream = new FileStream(xwbFiles[0], FileMode.Open, FileAccess.Read))
			using (var xwbReader = new XWBHandler(xwbStream))
			{
				entries = new WBEntry[xwbReader.Count];
				for (uint songId = 0; songId < xwbReader.Count; songId++)
				{
					WaveFormat fmt = xwbReader.GetWaveFormat(songId);
					MemoryStream hdrStream = new();
					EndianWriter hdrWriter = new(hdrStream, EndianWriter.Endianness.Little);
					hdrWriter.Write((ushort)fmt.Encoding);
					hdrWriter.Write((ushort)fmt.Channels);
					hdrWriter.Write(fmt.SampleRate);
					hdrWriter.Write(fmt.AvgBytesPerSecond);
					hdrWriter.Write((ushort)fmt.BlockAlignment);
					hdrWriter.Write((ushort)fmt.BitDepth);
					hdrWriter.Write((ushort)fmt.ExtraSize.Length);

					byte[] baseHdr = hdrStream.ToArray();
					byte[] fullHdr = new byte[baseHdr.Length + fmt.ExtraSize.Length];
					Buffer.BlockCopy(baseHdr, 0, fullHdr, 0, baseHdr.Length);
					Buffer.BlockCopy(fmt.ExtraSize, 0, fullHdr, baseHdr.Length, fmt.ExtraSize.Length);

					entries[songId].Header = fullHdr;
					entries[songId].Format = fmt;
					entries[songId].Name = xwbReader.GetName(songId);
					entries[songId].Metadata = xwbReader.GetMetadata(songId);
					entries[songId].Dpds = xwbReader.GetDpds(songId);
					entries[songId].Seek = (fmt.Encoding >= EncodingType.WMAudio2 && fmt.Encoding <= EncodingType.XMA2)
						? xwbReader.GetSeekTable(songId)
						: [];
					entries[songId].Data = xwbReader.GetWaveData(songId);
				}
			}

			string extMusicDir = Path.Combine(contentPath, "ExtMusic");
			if (Directory.Exists(extMusicDir))
			{
				Directory.Delete(extMusicDir, true);
			}
			Directory.CreateDirectory(extMusicDir);

			for (int i = 0; i < entries.Length; i++)
			{
				string songName = i < songNames.Length && !string.IsNullOrWhiteSpace(songNames[i])
					? songNames[i]
					: $"Music_{i}";
				WaveWriter writer = new(
					entries[i].Format,
					entries[i].Name,
					entries[i].Header,
					entries[i].Metadata,
					entries[i].Data,
					entries[i].Dpds,
					entries[i].Seek,
					EndianReader.Endianness.Little);
				writer.Write(songName, extMusicDir);
			}

			Console.WriteLine($"converted {entries.Length} music tracks");
		}

		private static void ApplyPrerequisites(string prereqPath, string contentPath)
		{
			string prereqContent = Path.Combine(prereqPath, "Content");
			string fontsDir = Path.Combine(contentPath, "Fonts");
			string fontsOldDir = Path.Combine(contentPath, "FontsOld");

			if (Directory.Exists(fontsDir))
			{
				if (Directory.Exists(fontsOldDir))
				{
					Directory.Delete(fontsOldDir, true);
				}
				Directory.Move(fontsDir, fontsOldDir);
			}

			foreach (string sub in new[] { "Fonts", "Achievements", "Images", "UI" })
			{
				string srcSub = Path.Combine(prereqContent, sub);
				if (Directory.Exists(srcSub))
				{
					CopyDirectory(srcSub, Path.Combine(contentPath, sub));
				}
			}

			foreach (string file in new[] { "ACB.tga", "PEGI.xnb", "USK.xnb" })
			{
				string srcFile = Path.Combine(prereqContent, file);
				if (File.Exists(srcFile))
				{
					File.Copy(srcFile, Path.Combine(contentPath, file), true);
				}
			}
		}

		private static void CopyDirectory(string sourcePath, string destPath)
		{
			DirectoryInfo srcInfo = new(sourcePath);
			Directory.CreateDirectory(destPath);

			foreach (FileInfo file in srcInfo.GetFiles())
			{
				file.CopyTo(Path.Combine(destPath, file.Name), true);
			}

			foreach (DirectoryInfo sub in srcInfo.GetDirectories())
			{
				CopyDirectory(sub.FullName, Path.Combine(destPath, sub.Name));
			}
		}

		private static string? FindPrerequisites(string? explicitPath, string workDir)
		{
			List<string> candidates = [];
			if (!string.IsNullOrEmpty(explicitPath))
			{
				candidates.Add(explicitPath);
			}

			foreach (string start in new[] { workDir, AppContext.BaseDirectory })
			{
				string? cur = start;
				for (int up = 0; up < 6 && !string.IsNullOrEmpty(cur); up++)
				{
					candidates.Add(Path.Combine(cur, "Prerequisites"));
					candidates.Add(Path.Combine(cur, "Prerequisites", "Prerequisites"));
					cur = Directory.GetParent(cur)?.FullName;
				}
			}

			foreach (string dir in candidates)
			{
				if (Directory.Exists(Path.Combine(dir, "Content")))
				{
					return Path.GetFullPath(dir);
				}
			}
			return null;
		}

		private static string? DownloadPrerequisites(string targetPrereqDir)
		{
			const string url = "https://github.com/PPrism/TCCS/releases/download/1.01/Prerequisites.zip";
			try
			{
				Console.WriteLine("downloading Prerequisites");
				string tempZip = Path.Combine(Path.GetTempPath(), $"tccs_prereq_{Guid.NewGuid():N}.zip");
				string tempDir = Path.Combine(Path.GetTempPath(), $"tccs_prereq_{Guid.NewGuid():N}");
				try
				{
					using HttpClient client = new();
					client.DefaultRequestHeaders.UserAgent.ParseAdd("TCCS/1.0");
					byte[] data = client.GetByteArrayAsync(url).GetAwaiter().GetResult();
					File.WriteAllBytes(tempZip, data);
					ZipFile.ExtractToDirectory(tempZip, tempDir, true);

					string? srcContent = Directory.GetDirectories(tempDir, "Content", SearchOption.AllDirectories).FirstOrDefault();
					if (srcContent == null)
					{
						return null;
					}

					string destContent = Path.Combine(targetPrereqDir, "Content");
					CopyDirectory(srcContent, destContent);
					return Path.GetFullPath(targetPrereqDir);
				}
				finally
				{
					if (File.Exists(tempZip)) File.Delete(tempZip);
					if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
				}
			}
			catch
			{
				return null;
			}
		}

		private static (InputKind Kind, string? Path) ResolveInput(string? inputArg, string workDir)
		{
			if (!string.IsNullOrEmpty(inputArg))
			{
				string full = Path.GetFullPath(inputArg);
				if (File.Exists(full))
				{
					return ClassifyFile(full);
				}
				if (Directory.Exists(full))
				{
					string nestedContent = Path.Combine(full, "Content");
					if (Directory.Exists(nestedContent))
					{
						return (InputKind.ContentDir, nestedContent);
					}
					return (InputKind.ContentDir, full);
				}
				return (InputKind.None, null);
			}

			List<string> filesToCheck = [];
			CollectCandidateFiles(workDir, 0, 2, filesToCheck);

			foreach (string file in filesToCheck)
			{
				if (file.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
				{
					var res = ClassifyFile(file);
					if (res.Kind == InputKind.Iso)
					{
						return res;
					}
				}
			}

			foreach (string file in filesToCheck)
			{
				var fi = new FileInfo(file);
				if (fi.Length >= 1024 * 1024 && !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
				{
					var res = ClassifyFile(file);
					if (res.Kind == InputKind.Stfs)
					{
						return res;
					}
				}
			}

			string localContent = Path.Combine(workDir, "Content");
			if (Directory.Exists(localContent))
			{
				return (InputKind.ContentDir, localContent);
			}

			return (InputKind.None, null);
		}

		private static void CollectCandidateFiles(string dir, int depth, int maxDepth, List<string> results)
		{
			string name = Path.GetFileName(dir);
			if (depth > 0 && (name.Equals("Prerequisites", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("TCCS-main", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("Content", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("bin", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("obj", StringComparison.OrdinalIgnoreCase)))
			{
				return;
			}

			try
			{
				results.AddRange(Directory.GetFiles(dir));
				if (depth < maxDepth)
				{
					foreach (string sub in Directory.GetDirectories(dir))
					{
						CollectCandidateFiles(sub, depth + 1, maxDepth, results);
					}
				}
			}
			catch
			{
			}
		}

		private static (InputKind Kind, string? Path) ClassifyFile(string path)
		{
			using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (XdvdfsReader.TryFindPartition(fs, out _))
			{
				return (InputKind.Iso, path);
			}
			if (StfsReader.IsStfs(fs, 0))
			{
				return (InputKind.Stfs, path);
			}
			return (InputKind.None, null);
		}

		private enum InputKind
		{
			None,
			Iso,
			Stfs,
			ContentDir
		}
	}
}
