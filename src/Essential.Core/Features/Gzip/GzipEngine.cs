using System.Text.Json;
using Essential.Core.Native;

namespace Essential.Core.Features.Gzip;

public enum GzipArchiveFormat
{
    Cga = 0,
    Zip = 1
}

public enum GzipBackendMode
{
    Auto = 0,
    Cpu = 1,
    Gpu = 2
}

public sealed record GzipGpuInfo(
    bool Available,
    bool DisabledByEnv,
    string AdapterName,
    string Backend,
    string DeviceType,
    string Driver,
    long MaxStorageBufferBytes);

public sealed record GzipProcessStats(
    string Format,
    string BackendRequested,
    string BackendUsed,
    string AdapterName,
    string AdapterBackend,
    long InputBytes,
    long OutputBytes,
    double CompressionRatioPercent,
    long ChunkCount,
    long Codec0Chunks,
    long Codec1Chunks,
    long CpuChunks,
    long GpuChunks,
    long GpuFallbacks,
    double ElapsedMs,
    double ThroughputMiBPerSec,
    uint Crc32,
    double GpuUploadMs,
    double GpuKernelMs,
    double GpuReadbackMs);

public sealed record GzipInspectInfo(
    string Kind,
    string Format,
    int Version,
    long NominalChunkLen,
    long FrameCount,
    long DeclaredUncompressedBytes,
    long Codec0Count,
    long Codec1Count,
    uint TotalCrc32,
    long EntryCount,
    long DirectoryCount,
    long FileCount,
    bool Encrypted = false);

public sealed record GzipBenchmarkResult(
    long SampleBytes,
    bool Sha256Matched,
    bool GpuAvailable,
    string AdapterName,
    double CpuEncodeMiBSec,
    double CpuDecodeMiBSec,
    double GpuEncodeMiBSec,
    double GpuDecodeMiBSec,
    long CompressedBytes,
    double CompressionRatioPercent);

public sealed record GzipProgressUpdate(
    double Ratio,
    long ProcessedBytes,
    long TotalBytes,
    string PhaseLabel);

/// <summary>
/// Essential オリジナル GPU 協調 Gzip エンジン（CGA1 / 標準 ZIP / wgpu + WGSL）の C# 非同期サービス。
/// </summary>
public sealed class EssentialGzipEngine
{
    /// <summary>
    /// 現在の環境で利用可能な wgpu GPU デバイスを照会する。
    /// </summary>
    public Task<GzipGpuInfo> ProbeGpuAsync() => Task.Run(() =>
    {
        if (!EssentialNativeCore.TryGzipProbeGpu(out var json))
        {
            return new GzipGpuInfo(false, false, "ネイティブ Gzip エンジンが利用できません", "None", "None", "", 0);
        }
        return ParseGpuInfo(json);
    });

    /// <summary>
    /// 単一ファイルまたはフォルダ（ZIP時）を CGA1 / ZIP へ圧縮する。
    /// </summary>
    public Task<GzipProcessStats> PackAsync(
        string inputPath,
        string outputPath,
        GzipArchiveFormat format = GzipArchiveFormat.Cga,
        GzipBackendMode backend = GzipBackendMode.Auto,
        uint nominalChunkBytes = 4 * 1024 * 1024,
        bool gpuEnabledInProfile = true) =>
        PackManyAsync([inputPath], outputPath, format, backend, nominalChunkBytes, gpuEnabledInProfile);

    /// <summary>
    /// 複数ファイル・フォルダを 1 つの ZIP (任意 AES-256 暗号化) または CGA1 へ進捗通知付きで圧縮する。
    /// </summary>
    public Task<GzipProcessStats> PackManyAsync(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        GzipArchiveFormat format = GzipArchiveFormat.Zip,
        GzipBackendMode backend = GzipBackendMode.Auto,
        uint nominalChunkBytes = 4 * 1024 * 1024,
        bool gpuEnabledInProfile = true,
        IProgress<GzipProgressUpdate>? progress = null,
        CancellationToken ct = default,
        string? password = null) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        var effectiveBackend = ResolveEffectiveBackend(backend, gpuEnabledInProfile);
        if (!EssentialNativeCore.TryGzipPackPathsSecure(
            inputPaths,
            outputPath,
            (int)format,
            (int)effectiveBackend,
            nominalChunkBytes,
            password,
            ct,
            (read, total, _) =>
            {
                double ratio = total > 0 ? Math.Clamp((double)read / total, 0.0, 1.0) : 0.0;
                progress?.Report(new GzipProgressUpdate(ratio, (long)read, (long)total, "圧縮中"));
            },
            out var payload))
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(payload) ? "圧縮に失敗しました" : payload);
        }
        return ParseProcessStats(payload);
    }, ct);

    /// <summary>
    /// CGA1 / ZIP ファイルを自動判別して展開する。
    /// </summary>
    public Task<GzipProcessStats> UnpackAsync(
        string inputPath,
        string outputPath,
        GzipBackendMode backend = GzipBackendMode.Auto,
        bool gpuEnabledInProfile = true) =>
        UnpackManyAsync([inputPath], outputPath, backend, gpuEnabledInProfile);

    /// <summary>
    /// 単一または複数アーカイブを 1 つの出力先へ展開する（既定で Windows Defender スキャン＋MoTW 継承有効）。
    /// </summary>
    public Task<GzipProcessStats> UnpackManyAsync(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        GzipBackendMode backend = GzipBackendMode.Auto,
        bool gpuEnabledInProfile = true,
        IProgress<GzipProgressUpdate>? progress = null,
        CancellationToken ct = default,
        string? password = null,
        bool scanMalware = true,
        bool inheritMotw = true) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        var effectiveBackend = ResolveEffectiveBackend(backend, gpuEnabledInProfile);
        if (!EssentialNativeCore.TryGzipUnpackPathsSecure(
            inputPaths,
            outputPath,
            (int)effectiveBackend,
            password,
            scanMalware,
            inheritMotw,
            ct,
            (read, total, _) =>
            {
                double ratio = total > 0 ? Math.Clamp((double)read / total, 0.0, 1.0) : 0.0;
                progress?.Report(new GzipProgressUpdate(ratio, (long)read, (long)total, "展開中"));
            },
            out var payload))
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(payload) ? "展開に失敗しました" : payload);
        }
        return ParseProcessStats(payload);
    }, ct);

    /// <summary>
    /// CGA1 / ZIP ファイルの構造メタデータを検査する。
    /// </summary>
    public Task<GzipInspectInfo> InspectAsync(string inputPath) => Task.Run(() =>
    {
        if (!EssentialNativeCore.TryGzipInspectPath(inputPath, out var payload))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(payload) ? "検査に失敗しました" : payload);
        }
        return ParseInspectInfo(payload);
    });

    /// <summary>
    /// CGA1 / ZIP ファイルの実データ・CRC・終端を書き込み無しで完全検証する。
    /// </summary>
    public Task<GzipProcessStats> VerifyAsync(
        string inputPath,
        GzipBackendMode backend = GzipBackendMode.Auto,
        bool gpuEnabledInProfile = true,
        string? password = null) => Task.Run(() =>
    {
        var effectiveBackend = ResolveEffectiveBackend(backend, gpuEnabledInProfile);
        if (!EssentialNativeCore.TryGzipVerifyPathSecure(inputPath, (int)effectiveBackend, password, out var payload))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(payload) ? "検証に失敗しました" : payload);
        }
        return ParseProcessStats(payload);
    });

    /// <summary>
    /// CPU 並列 vs GPU (wgpu) の圧縮・展開速度ベンチマークを実行する。
    /// </summary>
    public Task<GzipBenchmarkResult> RunBenchmarkAsync(int sampleMiB = 8) => Task.Run(() =>
    {
        if (!EssentialNativeCore.TryGzipBenchmark(sampleMiB, out var payload))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(payload) ? "ベンチマーク実行に失敗しました" : payload);
        }
        return ParseBenchmark(payload);
    });

    /// <summary>
    /// プロフィール設定のオリジナル Gzip ON/OFF 状態に応じて実効バックエンドを決定する。
    /// </summary>
    public static GzipBackendMode ResolveEffectiveBackend(GzipBackendMode requested, bool gpuEnabledInProfile)
    {
        if (!gpuEnabledInProfile)
        {
            if (requested == GzipBackendMode.Gpu)
            {
                throw new InvalidOperationException("プロフィール設定で「オリジナル Gzip (GPU超高速化)」が OFF になっています。設定から ON に切り替えてください。");
            }
            return GzipBackendMode.Cpu;
        }
        return requested;
    }

    private static GzipGpuInfo ParseGpuInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new GzipGpuInfo(
            GetBool(r, "available"),
            GetBool(r, "disabled_by_env"),
            GetString(r, "adapter_name"),
            GetString(r, "backend"),
            GetString(r, "device_type"),
            GetString(r, "driver"),
            GetInt64(r, "max_storage_buffer_bytes"));
    }

    private static GzipProcessStats ParseProcessStats(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new GzipProcessStats(
            GetString(r, "format"),
            GetString(r, "backend_requested"),
            GetString(r, "backend_used"),
            GetString(r, "adapter_name"),
            GetString(r, "adapter_backend"),
            GetInt64(r, "input_bytes"),
            GetInt64(r, "output_bytes"),
            GetDouble(r, "compression_ratio_percent"),
            GetInt64(r, "chunk_count"),
            GetInt64(r, "codec0_chunks"),
            GetInt64(r, "codec1_chunks"),
            GetInt64(r, "cpu_chunks"),
            GetInt64(r, "gpu_chunks"),
            GetInt64(r, "gpu_fallbacks"),
            GetDouble(r, "elapsed_ms"),
            GetDouble(r, "throughput_mib_per_sec"),
            (uint)GetInt64(r, "crc32"),
            GetDouble(r, "gpu_upload_ms"),
            GetDouble(r, "gpu_kernel_ms"),
            GetDouble(r, "gpu_readback_ms"));
    }

    private static GzipInspectInfo ParseInspectInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string kind = GetString(r, "kind");
        return new GzipInspectInfo(
            kind,
            GetString(r, "format"),
            (int)GetInt64(r, "version"),
            GetInt64(r, "nominal_chunk_len"),
            GetInt64(r, "frame_count"),
            GetInt64(r, "declared_uncompressed_bytes"),
            GetInt64(r, "codec0_count"),
            GetInt64(r, "codec1_count"),
            (uint)GetInt64(r, "total_crc32"),
            GetInt64(r, "entry_count"),
            GetInt64(r, "directory_count"),
            GetInt64(r, "file_count"),
            GetBool(r, "encrypted"));
    }

    private static GzipBenchmarkResult ParseBenchmark(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new GzipBenchmarkResult(
            GetInt64(r, "sample_bytes"),
            GetBool(r, "sha256_matched"),
            GetBool(r, "gpu_available"),
            GetString(r, "adapter_name"),
            GetDouble(r, "cpu_encode_mib_s"),
            GetDouble(r, "cpu_decode_mib_s"),
            GetDouble(r, "gpu_encode_mib_s"),
            GetDouble(r, "gpu_decode_mib_s"),
            GetInt64(r, "compressed_bytes"),
            GetDouble(r, "compression_ratio_percent"));
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) && v.GetBoolean();

    private static long GetInt64(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt64(out var n) ? n : 0;

    private static double GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetDouble(out var d) ? d : 0.0;
}
