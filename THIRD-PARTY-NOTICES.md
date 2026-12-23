# Third-party software in SimplePhotoCatalog

SimplePhotoCatalog's own code is licensed under the GNU GPL version 3 ([LICENSE](LICENSE)). It uses the software below, which stays under
its own license.

> **Face recognition model: check before any commercial use.** The ONNX Model Zoo publishes the ArcFace model under
> Apache 2.0. It was trained on InsightFace's data, and InsightFace says models trained on that data are for
> non-commercial research purposes only. The model isn't in this repository: the build downloads it from NuGet, and
> it's part of the ready-to-run download. You can switch face recognition off in Settings.

## Included in this repository

| Software | License | Notes |
|---|---|---|
| [ExifTool](https://exiftool.org) by Phil Harvey | Same terms as Perl (Artistic License or GPL) | `tools/exiftool`, unmodified. Includes parts of Strawberry Perl; licenses in `tools/exiftool/exiftool_files`. |
| [FFmpeg](https://ffmpeg.org), [BtbN build](https://github.com/BtbN/FFmpeg-Builds) | LGPL v3 | `tools/ffmpeg`, unmodified, run as a separate program. Licenses and source links in that folder. |
| [YuNet](https://github.com/ShiqiYu/libfacedetection.train) face detection model | BSD 3-Clause | `models`. Input size made flexible, weights unchanged. License in `models/YuNet-LICENSE.txt`. |

## Downloaded from NuGet by the build

| Package | License |
|---|---|
| [Anthropic](https://www.nuget.org/packages/Anthropic) | Apache 2.0 |
| [FaceAiSharp](https://github.com/georg-jung/FaceAiSharp) (code) | MIT |
| FaceAiSharp.Models.ArcFace.LResNet100E-IR-int8 (ArcFace model, ONNX Model Zoo) | Published as Apache 2.0, see above |
| [SixLabors.ImageSharp](https://github.com/SixLabors/ImageSharp) and ImageSharp.Drawing | Six Labors Split License 1.0; used here under Apache 2.0 |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | MIT |
| [Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite), System.Security.Cryptography.ProtectedData, .NET | MIT |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) | Apache 2.0 |
| [SQLite](https://sqlite.org) | Public domain |
| MathNet.Numerics, SimpleSIMD, CommunityToolkit.Diagnostics | MIT |

[Ollama](https://ollama.com) is a separate program that you install yourself. The AI models it downloads have their own terms.
