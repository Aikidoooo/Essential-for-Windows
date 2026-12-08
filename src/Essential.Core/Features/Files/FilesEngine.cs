using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Essential.Core.Features.Downloader;
using Essential.Core.Native;
using Essential.Core.Storage;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace Essential.Core.Features.Files;

/// <summary>
/// 参照メディア種別。
/// </summary>
public enum ReferencedMediaType { Image, Video, Audio }

/// <summary>
/// 参照されたメディアファイルの解析情報。
/// </summary>
public sealed record ReferencedFile(
    string FilePath,
    string Name,
    string MimeType,
    ReferencedMediaType Type,
    long SizeBytes,
    long DurationMillis = 0,
    float FrameRate = 0f,
    int WidthPixels = 0,
    int HeightPixels = 0,
    string VideoCodec = "",
    bool IsDolbyVision = false);

/// <summary>
/// 変換先の動画コンテナおよび音声フォーマット。
/// </summary>
public enum VideoContainerFormat
{
    Mp4,
    Mkv,
    Mov,
    Webm,
    Avi,
    Mp3,
    Aac,
    Ogg,
    Flac,
    Opus,
    M4a,
    Wav
}

/// <summary>
/// 映像変換時に選択するコーデック。
/// </summary>
public enum OutputVideoCodec
{
    H264,
    H265
}

/// <summary>
/// AI 高画質化の精度・速度モード。
/// </summary>
public enum UpscaleMode
{
    Quality, // 高画質化 (RealESRGAN x2)
    Ultra,   // 超高画質化 (RealESRGAN x4)
    Fast     // 高速 (RealESR-general x4v3)
}

/// <summary>
/// GIF 書き出し品質プリセット。
/// </summary>
public enum GifPreset
{
    Compact,  // 軽量 (8fps / 480px)
    Standard, // 標準 (12fps / 720px)
    Smooth    // 滑らか (20fps / 960px)
}

public sealed record MediaAiModelSpec(string Id, string Url, string Sha256, int Scale = 1);

/// <summary>
/// HuggingFace から SHA-256 検証付きで AI モデル (RealESRGAN / HTDemucs-6s / U²-Netp) を取得する。
/// </summary>
public static class MediaAiModels
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly HttpClient ModelHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 4
    })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    public static MediaAiModelSpec GetUpscaleModel(UpscaleMode mode) => mode switch
    {
        UpscaleMode.Quality => new("realesrgan-x2", "https://huggingface.co/JoPmt/Real_Esrgan_x2_Onnx_Tflite_Tfjs/resolve/6f8b8b64f28bb8a75bb6637e209584a3d39b8a6a/model.onnx", "4b650e0f8cc10057635e24ac411902a54307401fb6c9f265bf6e1eaf9ae7c949", 2),
        UpscaleMode.Ultra => new("realesrgan-x4", "https://huggingface.co/SceneWorks/real-esrgan-onnx/resolve/09f741bac80a246b407da3ee902bf5f3291b602f/real_esrgan_x4.onnx", "5c586662929cbc686c1a5c38d9c060dbdb4ea5863a1f7672b8c0761e6b89c033", 4),
        _ => new("realesr-general-x4v3", "https://huggingface.co/Samo629/real-esrgan-onnx/resolve/4e98d089bf844f4ddeb2e76248e5c94d3938bf7c/realesr-general-x4v3-dynfix.onnx", "a526e5038461585b29231de194a0cc9883181a491360082f3df4c114f4d4c6ec", 4),
    };

    public static MediaAiModelSpec BackgroundRemoval { get; } = new(
        "u2netp",
        "https://huggingface.co/edgetools/u2netp/resolve/25dee37ab19c5b6ad64ba6578eba63f1ae07720c/u2netp.onnx",
        "309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8");

    public static MediaAiModelSpec Stems6s { get; } = new(
        "htdemucs-6s",
        "https://huggingface.co/StemSplitio/htdemucs-6s-onnx/resolve/49df9b6989cf2150840ea65b0bef77a2e471b678/htdemucs_6s_fp16weights.onnx",
        "7ce55792e2231c93fbf92de95f5fd5b3a5e6c89f7db690dfd693e8f1dce56869");

    public static async Task<string> ObtainAsync(MediaAiModelSpec spec, IProgress<float?>? progress = null, string? dataRoot = null, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            string root = dataRoot ?? EssentialPreferenceStore.DefaultDataRoot;
            string dir = Path.Combine(root, "media-ai");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, $"{spec.Id}.onnx");

            if (File.Exists(target) && string.Equals(await ComputeSha256Async(target, ct), spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(1f);
                return target;
            }

            string part = Path.Combine(dir, $"{spec.Id}.part");
            progress?.Report(null);

            using var response = await ModelHttpClient.GetAsync(spec.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"モデルを取得できませんでした（{(int)response.StatusCode}）");
            }

            long total = response.Content.Headers.ContentLength ?? -1;
            long received = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(part))
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);
                    received += read;
                    if (total > 0) progress?.Report(Math.Clamp((float)received / total, 0f, 0.99f));
                }
            }

            string digest = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(digest, spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(part)) File.Delete(part);
                throw new InvalidOperationException("モデルの SHA-256 検証に失敗しました。再度取得してください。");
            }

            File.Move(part, target, overwrite: true);
            progress?.Report(1f);
            return target;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = File.OpenRead(filePath);
        byte[] buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}

/// <summary>
/// ffmpeg.exe / ffprobe.exe を呼び出してコンテナ変換・圧縮・Dolby Vision除去・キー変更・GIF化・フレーム切り出しを行うランナー。
/// </summary>
public static class FfmpegRunner
{
    public static string? FindFfmpeg() => YtDlpDownloadEngine.FindExecutable("ffmpeg.exe");
    public static string? FindFfprobe() => YtDlpDownloadEngine.FindExecutable("ffprobe.exe");

    public static bool IsAudioOnlyFormat(VideoContainerFormat format) =>
        format is VideoContainerFormat.Mp3
            or VideoContainerFormat.Aac
            or VideoContainerFormat.Ogg
            or VideoContainerFormat.Flac
            or VideoContainerFormat.Opus
            or VideoContainerFormat.M4a
            or VideoContainerFormat.Wav;

    public static string GetExtension(VideoContainerFormat format) => format switch
    {
        VideoContainerFormat.Mp4 => "mp4",
        VideoContainerFormat.Mkv => "mkv",
        VideoContainerFormat.Mov => "mov",
        VideoContainerFormat.Webm => "webm",
        VideoContainerFormat.Avi => "avi",
        VideoContainerFormat.Mp3 => "mp3",
        VideoContainerFormat.Aac => "aac",
        VideoContainerFormat.Ogg => "ogg",
        VideoContainerFormat.Flac => "flac",
        VideoContainerFormat.Opus => "opus",
        VideoContainerFormat.M4a => "m4a",
        VideoContainerFormat.Wav => "wav",
        _ => "mp4"
    };

    public static async Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct = default)
    {
        string ffmpeg = FindFfmpeg() ?? throw new FileNotFoundException("ffmpeg.exe が見つかりません。PATH または C:\\ffmpeg\\bin\\ を確認してください。");
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg を起動できませんでした。");
        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });

        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.StandardOutput.ReadToEndAsync(ct);
        string err = await errTask;
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"FFmpeg 処理に失敗しました (code={proc.ExitCode}): {err.Split('\n').LastOrDefault(l => !string.IsNullOrWhiteSpace(l))}");
        }
    }

    /// <summary>
    /// ffprobe を用いて動画・音声のメタデータおよび Dolby Vision 有無を補完解析する。
    /// </summary>
    public static (long DurationMillis, float FrameRate, int Width, int Height, string Codec, bool IsDolbyVision, bool HasVideo, bool HasAudio)? ProbeWithFfprobe(string inputPath)
    {
        string? ffprobe = FindFfprobe();
        if (ffprobe is null) return null;

        try
        {
            var psi = new ProcessStartInfo(ffprobe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var arg in new[] { "-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", inputPath })
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            string json = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            long durMs = 0;
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var durSec))
            {
                durMs = (long)(durSec * 1000.0);
            }

            int width = 0, height = 0;
            float fps = 0f;
            string codec = "";
            bool hasVideo = false, hasAudio = false;
            bool isDv = json.Contains("dolby_vision", StringComparison.OrdinalIgnoreCase)
                || json.Contains("DOVI", StringComparison.OrdinalIgnoreCase)
                || json.Contains("dvhe", StringComparison.OrdinalIgnoreCase)
                || json.Contains("dvh1", StringComparison.OrdinalIgnoreCase)
                || json.Contains("dvav", StringComparison.OrdinalIgnoreCase)
                || json.Contains("dva1", StringComparison.OrdinalIgnoreCase);

            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    string ctype = s.TryGetProperty("codec_type", out var ctEl) ? ctEl.GetString() ?? "" : "";
                    if (ctype == "video" && !hasVideo)
                    {
                        hasVideo = true;
                        width = s.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 0;
                        height = s.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 0;
                        codec = s.TryGetProperty("codec_name", out var cnEl) ? cnEl.GetString() ?? "" : "";
                        if (s.TryGetProperty("r_frame_rate", out var rEl))
                        {
                            var parts = (rEl.GetString() ?? "").Split('/');
                            if (parts.Length == 2 &&
                                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
                                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
                                den > 0)
                            {
                                fps = (float)(num / den);
                            }
                        }
                        if (durMs == 0 && s.TryGetProperty("duration", out var sDurEl) &&
                            double.TryParse(sDurEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sDur))
                        {
                            durMs = (long)(sDur * 1000.0);
                        }
                    }
                    else if (ctype == "audio" && !hasAudio)
                    {
                        hasAudio = true;
                        if (string.IsNullOrEmpty(codec))
                            codec = s.TryGetProperty("codec_name", out var cnEl) ? cnEl.GetString() ?? "" : "";
                    }
                }
            }
            return (durMs, fps, width, height, codec, isDv, hasVideo, hasAudio);
        }
        catch
        {
            return null;
        }
    }

    public static List<string> BuildConvertArguments(
        string inputPath,
        string outputPath,
        VideoContainerFormat format,
        OutputVideoCodec videoCodec = OutputVideoCodec.H264,
        bool copyStreams = false)
    {
        var args = new List<string> { "-y", "-i", inputPath };
        if (IsAudioOnlyFormat(format))
        {
            args.Add("-vn");
            switch (format)
            {
                case VideoContainerFormat.Mp3: args.AddRange(["-c:a", "libmp3lame", "-q:a", "2"]); break;
                case VideoContainerFormat.Aac: args.AddRange(["-c:a", "aac", "-b:a", "192k", "-f", "adts"]); break;
                case VideoContainerFormat.Ogg: args.AddRange(["-c:a", "libvorbis", "-q:a", "5"]); break;
                case VideoContainerFormat.Flac: args.AddRange(["-c:a", "flac"]); break;
                case VideoContainerFormat.Opus: args.AddRange(["-c:a", "libopus", "-b:a", "160k"]); break;
                case VideoContainerFormat.M4a: args.AddRange(["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]); break;
                case VideoContainerFormat.Wav: args.AddRange(["-c:a", "pcm_s16le", "-ar", "44100", "-ac", "2"]); break;
            }
            args.Add(outputPath);
            return args;
        }

        args.AddRange(["-map", "0:v:0", "-map", "0:a?"]);
        if (copyStreams)
        {
            args.AddRange(["-c", "copy"]);
        }
        else if (format == VideoContainerFormat.Webm)
        {
            args.AddRange(["-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "6", "-pix_fmt", "yuv420p", "-c:a", "libopus", "-b:a", "128k"]);
        }
        else
        {
            string vEncoder = videoCodec == OutputVideoCodec.H265 ? "libx265" : "libx264";
            string crf = videoCodec == OutputVideoCodec.H265 ? "24" : "20";
            args.AddRange(["-c:v", vEncoder, "-preset", "medium", "-crf", crf, "-pix_fmt", "yuv420p"]);
            if (videoCodec == OutputVideoCodec.H265 && format is VideoContainerFormat.Mp4 or VideoContainerFormat.Mov)
            {
                args.AddRange(["-tag:v", "hvc1"]);
            }
            args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
            if (format is VideoContainerFormat.Mp4 or VideoContainerFormat.Mov)
            {
                args.AddRange(["-movflags", "+faststart"]);
            }
        }
        args.Add(outputPath);
        return args;
    }

    public static List<string> BuildDolbyVisionRemovalArguments(
        string inputPath,
        string outputPath,
        VideoContainerFormat format,
        OutputVideoCodec videoCodec = OutputVideoCodec.H264,
        string? videoFilter = null)
    {
        var effectiveFormat = IsAudioOnlyFormat(format) ? VideoContainerFormat.Mp4 : format;
        var args = new List<string> { "-y", "-i", inputPath, "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "-1" };
        if (!string.IsNullOrWhiteSpace(videoFilter))
        {
            args.AddRange(["-vf", videoFilter]);
        }

        if (effectiveFormat == VideoContainerFormat.Webm)
        {
            args.AddRange([
                "-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "6",
                "-pix_fmt", "yuv420p", "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv",
                "-c:a", "libopus", "-b:a", "128k"
            ]);
        }
        else
        {
            string vEncoder = videoCodec == OutputVideoCodec.H265 ? "libx265" : "libx264";
            string crf = videoCodec == OutputVideoCodec.H265 ? "22" : "19";
            args.AddRange([
                "-c:v", vEncoder, "-preset", "medium", "-crf", crf,
                "-pix_fmt", "yuv420p", "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv",
                "-c:a", "aac", "-b:a", "192k"
            ]);
            if (videoCodec == OutputVideoCodec.H265 && effectiveFormat is VideoContainerFormat.Mp4 or VideoContainerFormat.Mov)
            {
                args.AddRange(["-tag:v", "hvc1"]);
            }
            if (effectiveFormat is VideoContainerFormat.Mp4 or VideoContainerFormat.Mov)
            {
                args.AddRange(["-movflags", "+faststart"]);
            }
        }
        args.Add(outputPath);
        return args;
    }

    public static string BuildAudioKeyFilter(int semitones)
    {
        if (semitones < -10 || semitones > 10)
            throw new ArgumentOutOfRangeException(nameof(semitones), "キーは -10〜+10 の範囲で指定してください。");
        double ratio = Math.Pow(2.0, semitones / 12.0);
        return string.Create(CultureInfo.InvariantCulture, $"aresample=48000,asetrate={48000.0 * ratio:F8},aresample=48000,atempo={1.0 / ratio:F8}");
    }
}

/// <summary>
/// メディアファイル解析・圧縮・変換・Dolby Vision除去・GIF化・フレーム切り出し・キー変更・音声切り取り・AI超解像・背景透過エンジン。
/// </summary>
public static class MediaFileEngine
{
    public static ReferencedFile InspectFile(string filePath)
    {
        var info = new FileInfo(filePath);
        string ext = info.Extension.ToLowerInvariant();
        ReferencedMediaType type = ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff" => ReferencedMediaType.Image,
            ".mp3" or ".wav" or ".m4a" or ".flac" or ".ogg" or ".aac" or ".opus" or ".wma" => ReferencedMediaType.Audio,
            _ => ReferencedMediaType.Video
        };

        int w = 0, h = 0;
        long dur = 0;
        float fps = 0;
        string codec = "";
        bool dv = false;

        if (type == ReferencedMediaType.Image)
        {
            using var stream = File.OpenRead(filePath);
            using var codecImg = SKCodec.Create(stream);
            if (codecImg is not null)
            {
                w = codecImg.Info.Width;
                h = codecImg.Info.Height;
                codec = codecImg.EncodedFormat.ToString();
            }
        }
        else
        {
            var probe = EssentialNativeCore.InspectContainer(filePath);
            if (probe is not null)
            {
                w = probe.Width;
                h = probe.Height;
                dur = probe.DurationMillis;
                fps = probe.FrameRate;
                codec = probe.Codec;
                dv = probe.IsDolbyVision;
            }
            if (dur == 0 || (type == ReferencedMediaType.Video && (w == 0 || h == 0 || fps == 0f || !dv)))
            {
                var fp = FfmpegRunner.ProbeWithFfprobe(filePath);
                if (fp is { } p)
                {
                    if (dur == 0) dur = p.DurationMillis;
                    if (w == 0) w = p.Width;
                    if (h == 0) h = p.Height;
                    if (fps == 0f) fps = p.FrameRate;
                    if (string.IsNullOrWhiteSpace(codec)) codec = p.Codec;
                    if (p.IsDolbyVision) dv = true;
                    if (!p.HasVideo && p.HasAudio) type = ReferencedMediaType.Audio;
                }
            }
        }

        string mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            ".avi" => "video/x-msvideo",
            ".mp3" => "audio/mpeg",
            ".aac" => "audio/aac",
            ".ogg" => "audio/ogg",
            ".flac" => "audio/flac",
            ".opus" => "audio/opus",
            ".wav" => "audio/wav",
            ".m4a" => "audio/mp4",
            _ => "application/octet-stream"
        };

        return new ReferencedFile(filePath, info.Name, mime, type, info.Exists ? info.Length : 0, dur, fps, w, h, codec, dv);
    }

    public static async Task ExtractFramePngAsync(string videoPath, long timeMillis, string outputPngPath, CancellationToken ct = default)
    {
        string sec = (Math.Max(0L, timeMillis) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        await FfmpegRunner.RunAsync(["-y", "-ss", sec, "-i", videoPath, "-frames:v", "1", "-q:v", "1", outputPngPath], ct);
    }

    /// <summary>
    /// 動画からロスレス PNG で最高画質のプレビューフレームバイト列を取得する。
    /// maxWidth が 0 以下の場合は動画の元解像度のまま切り出す。
    /// </summary>
    public static async Task<byte[]> ExtractPreviewFrameBytesAsync(string videoPath, long timeMillis, int maxWidth = 0, CancellationToken ct = default)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"essential_prev_{Guid.NewGuid():N}.png");
        try
        {
            string sec = (Math.Max(0L, timeMillis) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            var args = new List<string> { "-y", "-ss", sec, "-i", videoPath, "-frames:v", "1" };
            if (maxWidth > 0)
            {
                args.Add("-vf");
                args.Add($"scale='min({maxWidth},iw)':-2:flags=lanczos");
            }
            args.Add("-compression_level");
            args.Add("1");
            args.Add(tmp);
            await FfmpegRunner.RunAsync(args, ct);
            return await File.ReadAllBytesAsync(tmp, ct);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static async Task ConvertAsync(
        string inputPath,
        string outputPath,
        VideoContainerFormat format,
        OutputVideoCodec videoCodec = OutputVideoCodec.H264,
        bool copyStreams = false,
        CancellationToken ct = default)
    {
        var args = FfmpegRunner.BuildConvertArguments(inputPath, outputPath, format, videoCodec, copyStreams);
        await FfmpegRunner.RunAsync(args, ct);
    }

    public static async Task ConvertDolbyVisionToStandardAsync(
        string inputPath,
        string outputPath,
        VideoContainerFormat format = VideoContainerFormat.Mp4,
        OutputVideoCodec videoCodec = OutputVideoCodec.H264,
        CancellationToken ct = default)
    {
        string[] filters =
        [
            "zscale=t=linear:npl=100,format=gbrpf32le,tonemap=hable:desat=0,zscale=p=bt709:t=bt709:m=bt709:r=tv,format=yuv420p",
            "colorspace=all=bt709:fast=1,format=yuv420p",
            "format=yuv420p"
        ];
        Exception? lastErr = null;
        foreach (string filter in filters)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(outputPath)) File.Delete(outputPath);
            try
            {
                var args = FfmpegRunner.BuildDolbyVisionRemovalArguments(inputPath, outputPath, format, videoCodec, filter);
                await FfmpegRunner.RunAsync(args, ct);
                if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastErr = ex;
            }
        }
        throw lastErr ?? new InvalidOperationException("Dolby Vision 未使用の動画へ変換できませんでした。");
    }

    public static async Task MakeGifAsync(string inputPath, string outputGifPath, GifPreset preset, CancellationToken ct = default)
    {
        var (fps, width) = preset switch
        {
            GifPreset.Compact => (8, 480),
            GifPreset.Smooth => (20, 960),
            _ => (12, 720)
        };
        string filter = $"fps={fps},scale={width}:-1:flags=lanczos,split[s0][s1];[s0]palettegen=max_colors=256[p];[s1][p]paletteuse=dither=sierra2_4a";
        await FfmpegRunner.RunAsync(["-y", "-i", inputPath, "-filter_complex", filter, "-loop", "0", outputGifPath], ct);
    }

    public static async Task ChangeAudioKeyAsync(string inputPath, string outputPath, int semitones, CancellationToken ct = default)
    {
        string filter = FfmpegRunner.BuildAudioKeyFilter(semitones);
        string ext = Path.GetExtension(outputPath).ToLowerInvariant();
        var args = new List<string> { "-y", "-i", inputPath, "-vn", "-af", filter };
        switch (ext)
        {
            case ".mp3": args.AddRange(["-c:a", "libmp3lame", "-q:a", "2"]); break;
            case ".aac": args.AddRange(["-c:a", "aac", "-b:a", "192k", "-f", "adts"]); break;
            case ".ogg": args.AddRange(["-c:a", "libvorbis", "-q:a", "5"]); break;
            case ".flac": args.AddRange(["-c:a", "flac"]); break;
            case ".opus": args.AddRange(["-c:a", "libopus", "-b:a", "160k"]); break;
            default: args.AddRange(["-c:a", "pcm_s16le", "-ar", "44100", "-ac", "2"]); break;
        }
        args.Add(outputPath);
        await FfmpegRunner.RunAsync(args, ct);
    }

    public static async Task TrimAudioAsync(string inputPath, string outputPath, long startMillis, long endMillis, CancellationToken ct = default)
    {
        if (endMillis <= startMillis) throw new ArgumentException("終了地点は開始地点より後に設定してください。");

        if (Path.GetExtension(inputPath).Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(outputPath).Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            EssentialNativeCore.TrimWav(inputPath, outputPath, startMillis, endMillis))
        {
            return;
        }

        string ss = (Math.Max(0L, startMillis) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        string dur = ((endMillis - Math.Max(0L, startMillis)) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        string ext = Path.GetExtension(outputPath).ToLowerInvariant();
        var args = new List<string> { "-y", "-ss", ss, "-i", inputPath, "-t", dur, "-vn" };
        switch (ext)
        {
            case ".mp3": args.AddRange(["-c:a", "libmp3lame", "-q:a", "2"]); break;
            case ".aac": args.AddRange(["-c:a", "aac", "-b:a", "192k", "-f", "adts"]); break;
            case ".ogg": args.AddRange(["-c:a", "libvorbis", "-q:a", "5"]); break;
            case ".flac": args.AddRange(["-c:a", "flac"]); break;
            case ".opus": args.AddRange(["-c:a", "libopus", "-b:a", "160k"]); break;
            default: args.AddRange(["-c:a", "pcm_s16le", "-ar", "44100", "-ac", "2"]); break;
        }
        args.Add(outputPath);
        await FfmpegRunner.RunAsync(args, ct);
    }

    public static async Task<float[]> ExtractWaveformPeaksAsync(string inputPath, int buckets = 160, CancellationToken ct = default)
    {
        var peaks = new float[buckets];
        if (Path.GetExtension(inputPath).Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            EssentialNativeCore.WaveformFromFile(inputPath, 2, peaks))
        {
            return peaks;
        }

        string pcm = Path.Combine(Path.GetTempPath(), $"essential_wave_{Guid.NewGuid():N}.pcm");
        try
        {
            await FfmpegRunner.RunAsync(["-y", "-i", inputPath, "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", pcm], ct);
            if (EssentialNativeCore.WaveformFromFile(pcm, 1, peaks)) return peaks;

            byte[] bytes = await File.ReadAllBytesAsync(pcm, ct);
            int totalSamples = bytes.Length / 2;
            if (totalSamples == 0) return peaks;
            for (int i = 0; i < totalSamples; i++)
            {
                short sample = BitConverter.ToInt16(bytes, i * 2);
                int b = Math.Clamp((int)((long)i * buckets / totalSamples), 0, buckets - 1);
                float val = Math.Abs(sample / 32768f);
                if (val > peaks[b]) peaks[b] = val;
            }
            return peaks;
        }
        finally
        {
            if (File.Exists(pcm)) File.Delete(pcm);
        }
    }

    /// <summary>
    /// 指定された目標サイズ (MB) 以下に収まるよう画像・動画・音声を圧縮する。
    /// </summary>
    public static async Task CompressToTargetSizeAsync(
        ReferencedFile file,
        string outputPath,
        int targetMegabytes,
        OutputVideoCodec videoCodec = OutputVideoCodec.H264,
        CancellationToken ct = default)
    {
        if (targetMegabytes < 1 || targetMegabytes > 2000)
            throw new ArgumentOutOfRangeException(nameof(targetMegabytes), "目標サイズは 1〜2000 MB で指定してください。");

        long targetBytes = targetMegabytes * 1024L * 1024L;
        if (file.SizeBytes > 0 && file.SizeBytes <= targetBytes &&
            string.Equals(Path.GetExtension(file.FilePath), Path.GetExtension(outputPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(file.FilePath, outputPath, overwrite: true);
            return;
        }

        switch (file.Type)
        {
            case ReferencedMediaType.Image:
                await CompressImageToTargetBytesAsync(file.FilePath, outputPath, targetBytes, ct);
                break;

            case ReferencedMediaType.Video:
            {
                double durationSec = Math.Max(1.0, file.DurationMillis / 1000.0);
                long totalBps = (long)(targetBytes * 8.0 * 0.84 / durationSec);
                long audioBps = Math.Clamp((long)(totalBps * 0.16), 48_000L, 128_000L);
                long videoBps = Math.Max(120_000L, totalBps - audioBps);
                bool isWebm = Path.GetExtension(outputPath).Equals(".webm", StringComparison.OrdinalIgnoreCase);
                if (isWebm)
                {
                    await FfmpegRunner.RunAsync([
                        "-y", "-i", file.FilePath,
                        "-map", "0:v:0", "-map", "0:a?",
                        "-c:v", "libvpx-vp9", "-b:v", videoBps.ToString(CultureInfo.InvariantCulture),
                        "-deadline", "realtime", "-cpu-used", "6",
                        "-pix_fmt", "yuv420p",
                        "-c:a", "libopus", "-b:a", audioBps.ToString(CultureInfo.InvariantCulture),
                        outputPath
                    ], ct);
                }
                else
                {
                    string vEncoder = videoCodec == OutputVideoCodec.H265 ? "libx265" : "libx264";
                    var args = new List<string>
                    {
                        "-y", "-i", file.FilePath,
                        "-map", "0:v:0", "-map", "0:a?",
                        "-c:v", vEncoder, "-b:v", videoBps.ToString(CultureInfo.InvariantCulture),
                        "-maxrate", videoBps.ToString(CultureInfo.InvariantCulture),
                        "-bufsize", (videoBps * 2).ToString(CultureInfo.InvariantCulture),
                        "-pix_fmt", "yuv420p"
                    };
                    if (videoCodec == OutputVideoCodec.H265 &&
                        Path.GetExtension(outputPath).ToLowerInvariant() is ".mp4" or ".mov")
                    {
                        args.AddRange(["-tag:v", "hvc1"]);
                    }
                    args.AddRange(["-c:a", "aac", "-b:a", audioBps.ToString(CultureInfo.InvariantCulture), "-movflags", "+faststart", outputPath]);
                    await FfmpegRunner.RunAsync(args, ct);
                }
                break;
            }

            case ReferencedMediaType.Audio:
            {
                double durationSec = Math.Max(1.0, file.DurationMillis / 1000.0);
                long bitRate = Math.Clamp((long)(targetBytes * 8.0 * 0.92 / durationSec), 32_000L, 320_000L);
                string ext = Path.GetExtension(outputPath).ToLowerInvariant();
                var args = new List<string> { "-y", "-i", file.FilePath, "-vn" };
                switch (ext)
                {
                    case ".mp3": args.AddRange(["-c:a", "libmp3lame", "-b:a", bitRate.ToString(CultureInfo.InvariantCulture)]); break;
                    case ".ogg": args.AddRange(["-c:a", "libvorbis", "-b:a", bitRate.ToString(CultureInfo.InvariantCulture)]); break;
                    case ".opus": args.AddRange(["-c:a", "libopus", "-b:a", bitRate.ToString(CultureInfo.InvariantCulture)]); break;
                    case ".aac": args.AddRange(["-c:a", "aac", "-b:a", bitRate.ToString(CultureInfo.InvariantCulture), "-f", "adts"]); break;
                    default: args.AddRange(["-c:a", "aac", "-b:a", bitRate.ToString(CultureInfo.InvariantCulture), "-movflags", "+faststart"]); break;
                }
                args.Add(outputPath);
                await FfmpegRunner.RunAsync(args, ct);
                break;
            }
        }
    }

    public static async Task CompressImageToTargetBytesAsync(string inputPath, string outputPath, long targetBytes, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            using var src = SKBitmap.Decode(inputPath) ?? throw new InvalidOperationException("画像を読み込めませんでした。");
            var working = src;
            bool isPng = Path.GetExtension(outputPath).Equals(".png", StringComparison.OrdinalIgnoreCase);

            try
            {
                byte[]? best = null;
                for (int step = 0; step < 8; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (isPng)
                    {
                        using var img = SKImage.FromBitmap(working);
                        using var data = img.Encode(SKEncodedImageFormat.Png, 80);
                        byte[] bytes = data.ToArray();
                        best = bytes;
                        if (bytes.Length <= targetBytes) break;
                    }
                    else
                    {
                        using var img = SKImage.FromBitmap(working);
                        using var highData = img.Encode(SKEncodedImageFormat.Jpeg, 92);
                        byte[] highBytes = highData.ToArray();
                        if (highBytes.Length <= targetBytes)
                        {
                            best = highBytes;
                            break;
                        }
                        using var lowData = img.Encode(SKEncodedImageFormat.Jpeg, 35);
                        byte[] lowBytes = lowData.ToArray();
                        if (lowBytes.Length <= targetBytes || working.Width <= 960)
                        {
                            int low = 35, high = 92;
                            best = lowBytes;
                            for (int iter = 0; iter < 5; iter++)
                            {
                                int mid = (low + high) / 2;
                                using var midData = img.Encode(SKEncodedImageFormat.Jpeg, mid);
                                byte[] midBytes = midData.ToArray();
                                if (midBytes.Length <= targetBytes)
                                {
                                    best = midBytes;
                                    low = mid + 1;
                                }
                                else
                                {
                                    high = mid - 1;
                                }
                            }
                            break;
                        }
                    }

                    int nw = Math.Max(1, (int)(working.Width * 0.82f));
                    int nh = Math.Max(1, (int)(working.Height * 0.82f));
                    var next = working.Resize(new SKImageInfo(nw, nh), SKFilterQuality.High);
                    if (!ReferenceEquals(working, src)) working.Dispose();
                    working = next;
                }

                File.WriteAllBytes(outputPath, best ?? []);
            }
            finally
            {
                if (!ReferenceEquals(working, src)) working.Dispose();
            }
        }, ct);
    }

    public static async Task CompressImageAsync(string inputPath, string outputPath, int quality, int maxLongEdge = 0, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            using var src = SKBitmap.Decode(inputPath) ?? throw new InvalidOperationException("画像を読み込めませんでした");
            SKBitmap target = src;
            if (maxLongEdge > 0 && Math.Max(src.Width, src.Height) > maxLongEdge)
            {
                float s = (float)maxLongEdge / Math.Max(src.Width, src.Height);
                target = src.Resize(new SKImageInfo((int)(src.Width * s), (int)(src.Height * s)), SKFilterQuality.High);
            }
            try
            {
                var fmt = Path.GetExtension(outputPath).Equals(".png", StringComparison.OrdinalIgnoreCase)
                    ? SKEncodedImageFormat.Png
                    : SKEncodedImageFormat.Jpeg;
                using var img = SKImage.FromBitmap(target);
                using var data = img.Encode(fmt, Math.Clamp(quality, 10, 100));
                File.WriteAllBytes(outputPath, data.ToArray());
            }
            finally
            {
                if (!ReferenceEquals(target, src)) target.Dispose();
            }
        }, ct);
    }

    private static SessionOptions CreateInferenceSessionOptions()
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = true,
        };
        try
        {
            options.AppendExecutionProvider_DML(0);
        }
        catch
        {
            // DirectML 非対応環境では標準 CPU プロバイダーで継続する
        }
        return options;
    }

    /// <summary>
    /// RealESRGAN ONNX モデルを用いて画像をタイル分割高画質化する。
    /// 高速(x4v3・大タイル) / 高画質化(x2・RRDBNet) / 超高画質化(x4・高重複タイル) で明確な速度・精度差を実現する。
    /// </summary>
    public static async Task UpscaleImageAsync(
        string inputPath,
        string outputPath,
        UpscaleMode mode,
        IProgress<float?>? progress = null,
        string? dataRoot = null,
        CancellationToken ct = default)
    {
        var spec = MediaAiModels.GetUpscaleModel(mode);
        string modelPath = await MediaAiModels.ObtainAsync(spec, progress, dataRoot, ct);

        int maxLongEdge = mode == UpscaleMode.Fast ? 1280 : 2048;
        int tile = mode switch
        {
            UpscaleMode.Fast => 256,
            UpscaleMode.Quality => 160,
            _ => 128,
        };
        int pad = mode switch
        {
            UpscaleMode.Fast => 8,
            UpscaleMode.Quality => 12,
            _ => 16,
        };

        await Task.Run(() =>
        {
            using var rawSrc = SKBitmap.Decode(inputPath) ?? throw new InvalidOperationException("画像を読み込めませんでした");
            using var normalizedSrc = rawSrc.ColorType == SKColorType.Bgra8888 ? null : rawSrc.Copy(SKColorType.Bgra8888);
            var workingSrc = normalizedSrc ?? rawSrc;
            SKBitmap? resizedSrc = null;
            if (Math.Max(workingSrc.Width, workingSrc.Height) > maxLongEdge)
            {
                float ratio = (float)maxLongEdge / Math.Max(workingSrc.Width, workingSrc.Height);
                resizedSrc = workingSrc.Resize(
                    new SKImageInfo(Math.Max(1, (int)(workingSrc.Width * ratio)), Math.Max(1, (int)(workingSrc.Height * ratio)), SKColorType.Bgra8888, SKAlphaType.Unpremul),
                    SKFilterQuality.High);
            }
            var src = resizedSrc ?? workingSrc;

            try
            {
                using var options = CreateInferenceSessionOptions();
                using var session = new InferenceSession(modelPath, options);
                string inputName = session.InputMetadata.Keys.First();

                int scale = spec.Scale;
                int srcW = src.Width;
                int srcH = src.Height;
                int outW = srcW * scale;
                int outH = srcH * scale;
                using var dst = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Unpremul);

                ReadOnlySpan<byte> srcBytes = src.GetPixelSpan();
                unsafe
                {
                    Span<byte> dstBytes = new((void*)dst.GetPixels(), dst.ByteCount);
                    RunUpscaleTiles(session, inputName, srcBytes, dstBytes, srcW, srcH, outW, outH, scale, tile, pad, progress, ct);
                }

                using var outImg = SKImage.FromBitmap(dst);
                using var data = outImg.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(outputPath, data.ToArray());
            }
            finally
            {
                resizedSrc?.Dispose();
            }
        }, ct);
    }

    private static void RunUpscaleTiles(
        InferenceSession session,
        string inputName,
        ReadOnlySpan<byte> srcBytes,
        Span<byte> dstBytes,
        int srcW,
        int srcH,
        int outW,
        int outH,
        int scale,
        int tile,
        int pad,
        IProgress<float?>? progress,
        CancellationToken ct)
    {
        int cols = (int)Math.Ceiling(srcW / (double)tile);
        int rows = (int)Math.Ceiling(srcH / (double)tile);
        int totalTiles = cols * rows;
        int done = 0;

        for (int ty = 0; ty < rows; ty++)
        {
            for (int tx = 0; tx < cols; tx++)
            {
                ct.ThrowIfCancellationRequested();
                int x0 = tx * tile;
                int y0 = ty * tile;
                int x1 = Math.Min(srcW, x0 + tile);
                int y1 = Math.Min(srcH, y0 + tile);

                int px0 = Math.Max(0, x0 - pad);
                int py0 = Math.Max(0, y0 - pad);
                int px1 = Math.Min(srcW, x1 + pad);
                int py1 = Math.Min(srcH, y1 + pad);
                int pw = px1 - px0;
                int ph = py1 - py0;

                var tensor = new DenseTensor<float>([1, 3, ph, pw]);
                var tSpan = tensor.Buffer.Span;
                int plane = ph * pw;

                for (int y = 0; y < ph; y++)
                {
                    int sRow = (py0 + y) * srcW + px0;
                    int dRow = y * pw;
                    for (int x = 0; x < pw; x++)
                    {
                        int pIdx = (sRow + x) * 4;
                        tSpan[dRow + x] = srcBytes[pIdx + 2] / 255f;             // R
                        tSpan[plane + dRow + x] = srcBytes[pIdx + 1] / 255f;     // G
                        tSpan[plane * 2 + dRow + x] = srcBytes[pIdx] / 255f;     // B
                    }
                }

                using var results = session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
                var outTensor = results.First().AsTensor<float>();
                int outPlane = outTensor.Dimensions[2] * outTensor.Dimensions[3];
                int outStride = outTensor.Dimensions[3];

                int cropLeft = (x0 - px0) * scale;
                int cropTop = (y0 - py0) * scale;
                int validW = (x1 - x0) * scale;
                int validH = (y1 - y0) * scale;

                for (int y = 0; y < validH; y++)
                {
                    int srcAlphaY = y0 + y / scale;
                    int dstRow = (y0 * scale + y) * outW + x0 * scale;
                    int tRow = (cropTop + y) * outStride + cropLeft;
                    for (int x = 0; x < validW; x++)
                    {
                        int ti = tRow + x;
                        int srcAlphaIdx = (srcAlphaY * srcW + (x0 + x / scale)) * 4;
                        byte r = (byte)Math.Clamp(outTensor.GetValue(ti) * 255f, 0f, 255f);
                        byte g = (byte)Math.Clamp(outTensor.GetValue(outPlane + ti) * 255f, 0f, 255f);
                        byte b = (byte)Math.Clamp(outTensor.GetValue(outPlane * 2 + ti) * 255f, 0f, 255f);
                        byte a = srcBytes[srcAlphaIdx + 3];

                        int di = (dstRow + x) * 4;
                        dstBytes[di] = b;
                        dstBytes[di + 1] = g;
                        dstBytes[di + 2] = r;
                        dstBytes[di + 3] = a;
                    }
                }

                done++;
                progress?.Report((float)done / totalTiles);
            }
        }
    }

    /// <summary>
    /// U²-Netp ONNX モデルを用いて主要被写体を検出し、背景を透過した PNG を書き出す。
    /// </summary>
    public static async Task RemoveBackgroundAsync(
        string inputPath,
        string outputPngPath,
        IProgress<float?>? progress = null,
        string? dataRoot = null,
        CancellationToken ct = default)
    {
        string modelPath = await MediaAiModels.ObtainAsync(MediaAiModels.BackgroundRemoval, progress, dataRoot, ct);
        progress?.Report(0.35f);

        await Task.Run(() =>
        {
            using var raw = SKBitmap.Decode(inputPath) ?? throw new InvalidOperationException("画像を読み込めませんでした。");
            using var bgra = raw.ColorType == SKColorType.Bgra8888 ? null : raw.Copy(SKColorType.Bgra8888);
            var src = bgra ?? raw;
            const int modelSize = 320;
            using var inputResized = src.Resize(new SKImageInfo(modelSize, modelSize, SKColorType.Bgra8888, SKAlphaType.Unpremul), SKFilterQuality.Medium);

            var tensor = new DenseTensor<float>([1, 3, modelSize, modelSize]);
            var tSpan = tensor.Buffer.Span;
            ReadOnlySpan<byte> inBytes = inputResized.GetPixelSpan();
            int plane = modelSize * modelSize;

            float maxVal = 0f;
            for (int i = 0; i < plane; i++)
            {
                int pi = i * 4;
                maxVal = Math.Max(maxVal, Math.Max(inBytes[pi], Math.Max(inBytes[pi + 1], inBytes[pi + 2])));
            }
            float normScale = maxVal > 0f ? 1f / maxVal : 1f / 255f;

            for (int i = 0; i < plane; i++)
            {
                int pi = i * 4;
                float r = inBytes[pi + 2] * normScale;
                float g = inBytes[pi + 1] * normScale;
                float b = inBytes[pi] * normScale;
                tSpan[i] = (r - 0.485f) / 0.229f;
                tSpan[plane + i] = (g - 0.456f) / 0.224f;
                tSpan[plane * 2 + i] = (b - 0.406f) / 0.225f;
            }

            using var options = CreateInferenceSessionOptions();
            using var session = new InferenceSession(modelPath, options);
            string inputName = session.InputMetadata.Keys.First();

            progress?.Report(0.65f);
            using var results = session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
            var maskTensor = results.First().AsTensor<float>();

            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < plane; i++)
            {
                float v = maskTensor.GetValue(i);
                if (v < min) min = v;
                if (v > max) max = v;
            }
            float range = Math.Max(1e-6f, max - min);

            using var smallMask = new SKBitmap(modelSize, modelSize, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            unsafe
            {
                Span<byte> smBytes = new((void*)smallMask.GetPixels(), smallMask.ByteCount);
                for (int i = 0; i < plane; i++)
                {
                    float norm = Math.Clamp((maskTensor.GetValue(i) - min) / range, 0f, 1f);
                    byte a = (byte)Math.Clamp(norm * 255f, 0f, 255f);
                    int pi = i * 4;
                    smBytes[pi] = a;
                    smBytes[pi + 1] = a;
                    smBytes[pi + 2] = a;
                    smBytes[pi + 3] = 255;
                }
            }

            using var fullMask = smallMask.Resize(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul), SKFilterQuality.High);
            using var dst = new SKBitmap(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);

            ReadOnlySpan<byte> srcBytes = src.GetPixelSpan();
            ReadOnlySpan<byte> maskBytes = fullMask.GetPixelSpan();
            unsafe
            {
                Span<byte> dstBytes = new((void*)dst.GetPixels(), dst.ByteCount);
                int totalPixels = src.Width * src.Height;
                for (int i = 0; i < totalPixels; i++)
                {
                    int pi = i * 4;
                    byte maskAlpha = maskBytes[pi];
                    byte origAlpha = srcBytes[pi + 3];
                    byte finalAlpha = (byte)((maskAlpha * origAlpha) / 255);
                    dstBytes[pi] = srcBytes[pi];
                    dstBytes[pi + 1] = srcBytes[pi + 1];
                    dstBytes[pi + 2] = srcBytes[pi + 2];
                    dstBytes[pi + 3] = finalAlpha;
                }
            }

            using var outImg = SKImage.FromBitmap(dst);
            using var data = outImg.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(outputPngPath, data.ToArray());
            progress?.Report(1f);
        }, ct);
    }
}

/// <summary>
/// htdemucs-6s ONNX による 6 ステム分離 (Drums / Bass / Other / Vocals / Guitar / Piano) と Rust ミックス。
/// </summary>
public static class AudioStemSeparationEngine
{
    public static readonly string[] StemNames = ["drums", "bass", "other", "vocals", "guitar", "piano"];

    public static string GetJapaneseLabel(string stem) => stem switch
    {
        "vocals" => "ボーカル",
        "piano" => "ピアノ",
        "guitar" => "ギター",
        "bass" => "ベース",
        "drums" => "ドラム",
        _ => "その他"
    };

    /// <summary>
    /// 音声または動画ファイルを 44.1kHz ステレオ PCM16 WAV へ正規化し、htdemucs-6s で 6 ステム WAV ファイルを出力する。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> Separate6StemsAsync(
        string inputAudioPath,
        string outputDirectory,
        IProgress<(float? Progress, string Message)>? progress = null,
        string? dataRoot = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        string modelPath = await MediaAiModels.ObtainAsync(
            MediaAiModels.Stems6s,
            new Progress<float?>(p => progress?.Report((p, "HTDemucs-6s モデルを準備中..."))),
            dataRoot,
            ct);

        string normWav = Path.Combine(outputDirectory, "_normalized_44100.wav");
        progress?.Report((null, "音声を 44.1kHz ステレオ WAV へ正規化中..."));
        await FfmpegRunner.RunAsync(["-y", "-i", inputAudioPath, "-vn", "-ar", "44100", "-ac", "2", "-c:a", "pcm_s16le", normWav], ct);

        try
        {
            var (left, right) = ReadStereoPcm16Wav(normWav);
            int totalSamples = left.Length;
            var stemOut = new float[6][];
            for (int s = 0; s < 6; s++) stemOut[s] = new float[totalSamples * 2];

            await Task.Run(() =>
            {
                using var session = new InferenceSession(modelPath);
                string inputName = session.InputMetadata.Keys.First();
                var meta = session.InputMetadata[inputName];
                int segmentLen = meta.Dimensions.Length == 3 && meta.Dimensions[2] > 0 ? meta.Dimensions[2] : 343980;
                int hop = Math.Max(segmentLen / 2, segmentLen - 44100);
                int chunks = Math.Max(1, (int)Math.Ceiling(totalSamples / (double)hop));

                var weightSum = new float[totalSamples];

                for (int c = 0; c < chunks; c++)
                {
                    ct.ThrowIfCancellationRequested();
                    int start = c * hop;
                    var tensor = new DenseTensor<float>([1, 2, segmentLen]);
                    for (int i = 0; i < segmentLen; i++)
                    {
                        int idx = start + i;
                        if (idx < totalSamples)
                        {
                            tensor[0, 0, i] = left[idx];
                            tensor[0, 1, i] = right[idx];
                        }
                    }

                    using var results = session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
                    var waveOut = results.FirstOrDefault(r => r.AsTensor<float>().Dimensions.Length == 4)?.AsTensor<float>()
                                  ?? results.Last().AsTensor<float>();

                    for (int i = 0; i < segmentLen; i++)
                    {
                        int idx = start + i;
                        if (idx >= totalSamples) break;
                        float w = 1f - Math.Abs((i - segmentLen * 0.5f) / (segmentLen * 0.5f));
                        w = Math.Max(0.05f, w);
                        weightSum[idx] += w;
                        for (int s = 0; s < 6; s++)
                        {
                            stemOut[s][idx * 2] += waveOut[0, s, 0, i] * w;
                            stemOut[s][idx * 2 + 1] += waveOut[0, s, 1, i] * w;
                        }
                    }

                    progress?.Report(((float)(c + 1) / chunks, $"楽器分離推論を実行中 ({c + 1}/{chunks})..."));
                }

                for (int i = 0; i < totalSamples; i++)
                {
                    float inv = weightSum[i] > 0f ? 1f / weightSum[i] : 1f;
                    for (int s = 0; s < 6; s++)
                    {
                        stemOut[s][i * 2] *= inv;
                        stemOut[s][i * 2 + 1] *= inv;
                    }
                }
            }, ct);

            var outputs = new Dictionary<string, string>();
            for (int s = 0; s < 6; s++)
            {
                string path = Path.Combine(outputDirectory, $"{StemNames[s]}.wav");
                WriteStereoPcm16Wav(path, stemOut[s], 44100);
                outputs[StemNames[s]] = path;
            }
            progress?.Report((1f, "6 ステム分離が完了しました"));
            return outputs;
        }
        finally
        {
            if (File.Exists(normWav)) File.Delete(normWav);
        }
    }

    public static bool MixStemsWithNative(IReadOnlyList<string> stemWavPaths, float[] gains, string outputWavPath, float limiter = 0.96f) =>
        EssentialNativeCore.MixMultiWavStems(stemWavPaths, gains, limiter, outputWavPath);

    private static (float[] Left, float[] Right) ReadStereoPcm16Wav(string path)
    {
        using var reader = new NAudio.Wave.WaveFileReader(path);
        var provider = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader);
        int totalFrames = (int)(reader.Length / Math.Max(1, reader.WaveFormat.BitsPerSample / 8) / Math.Max(1, reader.WaveFormat.Channels));
        var left = new float[totalFrames];
        var right = new float[totalFrames];
        var buf = new float[4096 * 2];
        int framePos = 0;
        int read;
        while ((read = provider.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i + 1 < read && framePos < totalFrames; i += 2)
            {
                left[framePos] = buf[i];
                right[framePos] = buf[i + 1];
                framePos++;
            }
        }
        return (left, right);
    }

    private static void WriteStereoPcm16Wav(string path, float[] interleaved, int sampleRate)
    {
        using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(sampleRate, 16, 2));
        var samples = new short[interleaved.Length];
        for (int i = 0; i < interleaved.Length; i++)
        {
            samples[i] = (short)Math.Clamp(interleaved[i] * 32767f, -32768f, 32767f);
        }
        writer.WriteSamples(samples, 0, samples.Length);
    }
}
