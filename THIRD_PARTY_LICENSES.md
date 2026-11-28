# Third-Party Licenses

TCCS source code is licensed under the MIT License (see `LICENSE`).
Compiled distributions of TCCS include the following open-source third-party components:

## FFmpeg (`Sdcb.FFmpeg` / `Sdcb.FFmpeg.runtime.windows-x64`)
* **Project:** https://ffmpeg.org/ and https://github.com/sdcb/FFmpeg.AutoGen
* **License:** `Sdcb.FFmpeg` bindings are MIT; `Sdcb.FFmpeg.runtime.windows-x64` (7.1.0) native FFmpeg binaries (`avcodec-61.dll`, `avformat-61.dll`, `avutil-59.dll`, `swresample-5.dll`, etc.) are distributed under the **GNU General Public License v3.0 (GPL-3.0-only)** — https://www.gnu.org/licenses/gpl-3.0.html.
* Because the compiled binary distribution links against GPL-3.0 FFmpeg builds, the combined binary distribution is subject to the terms of the GPL-3.0 license. Corresponding FFmpeg source code is available at https://ffmpeg.org/download.html and https://github.com/sdcb/FFmpeg.AutoGen.

## NAudio
* **Project:** https://github.com/naudio/NAudio
* **License:** MIT License
