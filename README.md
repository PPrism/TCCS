# Terraria Content Conversion Suite (TCCS)

Standalone tool that takes an Xbox 360 copy of Terraria (.iso ROM) and converts it into a `Content` folder for [TerrariaOGC](https://github.com/PPrism/TerrariaOGC).

## Features
* **Drop-in ROM extraction:** Reads Xbox 360 ISOs directly, versus having to extract folders manually.
* **Auto version detection:** Automatically detects Initial Release (1.00) vs 1.01+ assets.
* **Built-in SFX conversion:** Decodes Xbox 360 `XNBx` sound effects into PC `XNBw` files in-process.
* **Built-in music conversion:** Unpacks audio banks and converts encoded tracks to stereo `.wav` files in `Content/ExtMusic`.
* **Built-in 1.01+ asset converters (experimental):** Xbox 360 LZX decompressor and XPR2 texture unpacker.
* **Bundled prerequisites:** Automatically applies `Prerequisites/Content`

## Supported Versions
* **Initial Release (1.00):** Tested & supported, boots on TerrariaOGC.
* **Version 1.01+:** Experimental, untested.

## Usage

1. Place your Xbox 360 `.iso`, STFS package, or `Content` folder in the same folder as `TCCS.exe` and run the program, ordrag and drop the `.iso`/package/folder directly onto `TCCS.exe`.
2. Move the generated `Content` folder next to `TerrariaOGC.exe`.

## CLI Options (Optional)
```text
TCCS.exe [input-path] [--out <output-dir>] [--prereq <prerequisites-dir>] [--block 32|64|128|256|512|1024]
```
* `input-path`: Path to an `.iso`, STFS file, or `Content` folder. If omitted, TCCS auto-scans the working directory.
* `--out`: Output `Content` directory (defaults to `.\Content`).
* `--prereq`: Custom path to the `Prerequisites` folder (auto-detected by default).
* `--block`: MS-ADPCM block alignment (defaults to `128`).

## Building from Source (Optional)
Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet build TCCS.csproj -c Release
```

To publish a standalone Windows x64 release folder:
```bash
dotnet publish TCCS.csproj -c Release -r win-x64 --self-contained false -o publish
```

## Legal & Licenses
* TCCS does **not** include any Terraria game assets or Microsoft XDK binaries. You must supply your own legally obtained copy of Console Terraria.
* TCCS source code is licensed under the [MIT License](LICENSE).
* Compiled releases bundle native FFmpeg libraries via `Sdcb.FFmpeg.runtime.windows-x64` (**GPL-3.0-only**). See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for details.
