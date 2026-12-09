using System.Runtime.InteropServices;
using System.Text;

namespace Essential.Core.Native;

/// <summary>
/// Rust 製ネイティブコア (`essential_core.dll`) との P/Invoke 連携および C# フォールバックを管理する。
/// </summary>
public static partial class EssentialNativeCore
{
    private const string LibraryName = "essential_core";

    /// <summary>
    /// コンテナ検査結果。
    /// </summary>
    public sealed record ContainerProbeResult(
        string MediaType,
        string Codec,
        bool IsDolbyVision,
        int Width,
        int Height,
        long DurationMillis,
        float FrameRate
    );

    [LibraryImport(LibraryName, EntryPoint = "essential_core_version")]
    private static partial int NativeCoreVersion();

    [LibraryImport(LibraryName, EntryPoint = "essential_inspect_container_path")]
    private static unsafe partial int NativeInspectContainerPath(byte* pathUtf8, int pathLen, byte* outBuf, int outCap);

    [LibraryImport(LibraryName, EntryPoint = "essential_waveform_from_file")]
    private static unsafe partial byte NativeWaveformFromFile(byte* pathUtf8, int pathLen, int channelsHint, float* outPeaks, int peakCount);

    [LibraryImport(LibraryName, EntryPoint = "essential_trim_wav")]
    private static unsafe partial byte NativeTrimWav(byte* srcUtf8, int srcLen, byte* dstUtf8, int dstLen, long startMs, long endMs);

    [LibraryImport(LibraryName, EntryPoint = "essential_mix_two_wav_stems")]
    private static unsafe partial byte NativeMixTwoWavStems(
        byte* vocalsUtf8, int vocalsLen,
        byte* accUtf8, int accLen,
        byte* outVUtf8, int outVLen,
        byte* outAUtf8, int outALen,
        byte* outMixUtf8, int outMixLen,
        float vGain, float aGain);

    [LibraryImport(LibraryName, EntryPoint = "essential_mix_multi_wav_stems")]
    private static unsafe partial byte NativeMixMultiWavStems(
        byte* pathsJoinedUtf8, int joinedLen,
        float* gainsPtr, int count, float limit,
        byte* outUtf8, int outLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_update_timed_pcm_peaks")]
    private static unsafe partial byte NativeUpdateTimedPcmPeaks(
        byte* bytesPtr, int byteCount, byte isFloat,
        long ptsUs, long durationUs, long rateChannels,
        float* outPeaks, int peakCount);

    [LibraryImport(LibraryName, EntryPoint = "essential_apply_photo_details")]
    private static unsafe partial byte NativeApplyPhotoDetails(
        uint* pixelsPtr, int width, int height,
        uint* maskPtr, int mw, int mh,
        float* selectionPtr, int selLen,
        float* paramsPtr, int paramsLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_apply_photo_effects")]
    private static unsafe partial byte NativeApplyPhotoEffects(
        uint* pixelsPtr, int width, int height,
        uint* maskPtr, int mw, int mh,
        float* selectionPtr, int selLen,
        float* paramsPtr, int paramsLen,
        uint* gaPtr, int gaw, int gah,
        uint* gsPtr, int gsw, int gsh,
        uint* gbPtr, int gbw, int gbh);

    [LibraryImport(LibraryName, EntryPoint = "essential_box_blur_argb")]
    private static unsafe partial byte NativeBoxBlurArgb(uint* pixelsPtr, int width, int height, int radius);

    [LibraryImport(LibraryName, EntryPoint = "essential_upsample_blend_background_blur")]
    private static unsafe partial byte NativeUpsampleBlendBackgroundBlur(
        uint* fullPtr, int width, int height,
        uint* blurPtr, int bw, int bh,
        uint* maskPtr, int mw, int mh,
        float amount, float exposureGain, float saturation);

    [LibraryImport(LibraryName, EntryPoint = "essential_psd_encode_packbits_planes")]
    private static unsafe partial byte NativePsdEncodePackBitsPlanes(
        uint* pixelsPtr, int width, int height,
        int* channelsPtr, int chanCount,
        out IntPtr outPtr, out int outLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_free_bytes")]
    private static partial void NativeFreeBytes(IntPtr ptr, int len);

    [LibraryImport(LibraryName, EntryPoint = "essential_fuse_exposure_bracket")]
    private static unsafe partial byte NativeFuseExposureBracket(
        uint* flatPixelsPtr, float* exposuresPtr, int frameCount,
        int width, int height, int maxShift, byte suppressGhosting, float maxRotationDeg,
        float* outLinearPtr);

    [LibraryImport(LibraryName, EntryPoint = "essential_tonemap_hdr_pixels")]
    private static unsafe partial byte NativeTonemapHdrPixels(float* linearRgbPtr, int pixelCount, uint* outPixelsPtr);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_probe_gpu")]
    private static partial byte NativeGzipProbeGpu(out IntPtr outPtr, out int outLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_pack_path")]
    private static unsafe partial byte NativeGzipPackPath(
        byte* inUtf8, int inLen,
        byte* outUtf8, int outLen,
        int formatId, int backendId, uint chunkLen,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_unpack_path")]
    private static unsafe partial byte NativeGzipUnpackPath(
        byte* inUtf8, int inLen,
        byte* outUtf8, int outLen,
        int backendId,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_inspect_path")]
    private static unsafe partial byte NativeGzipInspectPath(
        byte* inUtf8, int inLen,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_verify_path")]
    private static unsafe partial byte NativeGzipVerifyPath(
        byte* inUtf8, int inLen,
        int backendId,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_benchmark")]
    private static partial byte NativeGzipBenchmark(
        int sampleMib,
        out IntPtr outJsonPtr, out int outJsonLen);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void GzipNativeProgressCallback(ulong readBytes, ulong totalBytes, int phaseCode, IntPtr userData);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_pack_paths_progress")]
    private static unsafe partial byte NativeGzipPackPathsProgress(
        byte* pathsJoinedUtf8, int pathsLen,
        byte* outPathUtf8, int outPathLen,
        int formatId, int backendId, uint chunkLen,
        IntPtr cancelFlagPtr,
        IntPtr progressCbPtr,
        IntPtr userData,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_unpack_paths_progress")]
    private static unsafe partial byte NativeGzipUnpackPathsProgress(
        byte* pathsJoinedUtf8, int pathsLen,
        byte* outPathUtf8, int outPathLen,
        int backendId,
        IntPtr cancelFlagPtr,
        IntPtr progressCbPtr,
        IntPtr userData,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_pack_paths_secure")]
    private static unsafe partial byte NativeGzipPackPathsSecure(
        byte* pathsJoinedUtf8, int pathsLen,
        byte* outPathUtf8, int outPathLen,
        int formatId, int backendId, uint chunkLen,
        byte* passwordUtf8, int passwordLen,
        IntPtr cancelFlagPtr,
        IntPtr progressCbPtr,
        IntPtr userData,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_unpack_paths_secure")]
    private static unsafe partial byte NativeGzipUnpackPathsSecure(
        byte* pathsJoinedUtf8, int pathsLen,
        byte* outPathUtf8, int outPathLen,
        int backendId,
        byte* passwordUtf8, int passwordLen,
        byte scanMalware, byte inheritMotw,
        IntPtr cancelFlagPtr,
        IntPtr progressCbPtr,
        IntPtr userData,
        out IntPtr outJsonPtr, out int outJsonLen);

    [LibraryImport(LibraryName, EntryPoint = "essential_gzip_verify_path_secure")]
    private static unsafe partial byte NativeGzipVerifyPathSecure(
        byte* inUtf8, int inLen,
        int backendId,
        byte* passwordUtf8, int passwordLen,
        out IntPtr outJsonPtr, out int outJsonLen);

    /// <summary>
    /// ネイティブ DLL が利用可能かどうかを返す。
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                return NativeCoreVersion() > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// ネイティブコアのバージョン番号を取得する。利用不可の場合は 0 を返す。
    /// </summary>
    public static int GetVersion()
    {
        try
        {
            return NativeCoreVersion();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// ファイルパスから ISO BMFF / Matroska コンテナのメタデータを検査する。
    /// </summary>
    public static unsafe ContainerProbeResult? InspectContainer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }
        try
        {
            var pathBytes = Encoding.UTF8.GetBytes(filePath);
            Span<byte> outBuf = stackalloc byte[512];
            int written;
            fixed (byte* pPath = pathBytes)
            fixed (byte* pOut = outBuf)
            {
                written = NativeInspectContainerPath(pPath, pathBytes.Length, pOut, outBuf.Length);
            }
            if (written <= 0) return null;
            var wire = Encoding.UTF8.GetString(outBuf[..written]);
            return ParseContainerProbeWire(wire);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// タブ区切りの検査結果文字列を構造化データへ変換する。
    /// </summary>
    public static ContainerProbeResult? ParseContainerProbeWire(string wire)
    {
        if (string.IsNullOrWhiteSpace(wire)) return null;
        string mediaType = "";
        string codec = "";
        bool dolby = false;
        int width = 0;
        int height = 0;
        long duration = 0;
        float fps = 0f;

        foreach (var token in wire.Split('\t'))
        {
            var sep = token.IndexOf('=');
            if (sep <= 0) continue;
            var key = token[..sep];
            var value = token[(sep + 1)..];
            switch (key)
            {
                case "type": mediaType = value; break;
                case "codec": codec = value; break;
                case "dv": dolby = value == "1"; break;
                case "w": int.TryParse(value, out width); width = Math.Max(0, width); break;
                case "h": int.TryParse(value, out height); height = Math.Max(0, height); break;
                case "dur": long.TryParse(value, out duration); duration = Math.Max(0, duration); break;
                case "fps":
                    if (float.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsedFps)
                        && float.IsFinite(parsedFps) && parsedFps > 0f)
                    {
                        fps = parsedFps;
                    }
                    break;
            }
        }
        if (mediaType != "video" && mediaType != "audio") return null;
        return new ContainerProbeResult(mediaType, codec, dolby, width, height, duration, fps);
    }

    /// <summary>
    /// WAV または生 PCM16 ファイルから波形ピーク配列を抽出する。
    /// </summary>
    public static unsafe bool WaveformFromFile(string path, int channelsHint, float[] outPeaks)
    {
        if (string.IsNullOrWhiteSpace(path) || outPeaks.Length == 0) return false;
        try
        {
            var pathBytes = Encoding.UTF8.GetBytes(path);
            fixed (byte* pPath = pathBytes)
            fixed (float* pOut = outPeaks)
            {
                return NativeWaveformFromFile(pPath, pathBytes.Length, Math.Max(1, channelsHint), pOut, outPeaks.Length) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// PCM16 WAV ファイルの指定区間を高速にトリミングする。
    /// </summary>
    public static unsafe bool TrimWav(string srcPath, string dstPath, long startMillis, long endMillis)
    {
        if (startMillis < 0 || endMillis <= startMillis) return false;
        try
        {
            var srcBytes = Encoding.UTF8.GetBytes(srcPath);
            var dstBytes = Encoding.UTF8.GetBytes(dstPath);
            fixed (byte* pSrc = srcBytes)
            fixed (byte* pDst = dstBytes)
            {
                return NativeTrimWav(pSrc, srcBytes.Length, pDst, dstBytes.Length, startMillis, endMillis) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 2本の PCM16 WAV ステムをゲイン適用しつつ1パスでミックス出力する。
    /// </summary>
    public static unsafe bool MixTwoWavStems(
        string vocalsPath, string accPath,
        string outVocalsPath, string outAccPath, string outMixPath,
        float vocalGain, float accGain)
    {
        try
        {
            var v = Encoding.UTF8.GetBytes(vocalsPath);
            var a = Encoding.UTF8.GetBytes(accPath);
            var ov = Encoding.UTF8.GetBytes(outVocalsPath);
            var oa = Encoding.UTF8.GetBytes(outAccPath);
            var om = Encoding.UTF8.GetBytes(outMixPath);
            fixed (byte* pv = v, pa = a, pov = ov, poa = oa, pom = om)
            {
                return NativeMixTwoWavStems(pv, v.Length, pa, a.Length, pov, ov.Length, poa, oa.Length, pom, om.Length, vocalGain, accGain) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 複数本の PCM16 WAV ステムを音量調整・ソフトリミッター付きで1パス合成する。
    /// </summary>
    public static unsafe bool MixMultiWavStems(IReadOnlyList<string> paths, float[] gains, float limit, string outPath)
    {
        if (paths.Count == 0 || paths.Count != gains.Length) return false;
        try
        {
            var joined = Encoding.UTF8.GetBytes(string.Join('\n', paths));
            var outBytes = Encoding.UTF8.GetBytes(outPath);
            fixed (byte* pJoined = joined, pOut = outBytes)
            fixed (float* pGains = gains)
            {
                return NativeMixMultiWavStems(pJoined, joined.Length, pGains, gains.Length, limit, pOut, outBytes.Length) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// デコード済み PCM バイト列からタイムライン波形ピークバケットを更新する。
    /// </summary>
    public static unsafe bool UpdateTimedPcmPeaks(
        ReadOnlySpan<byte> bytes, bool isFloat, long ptsUs, long durationUs, long rateChannels, float[] outPeaks)
    {
        if (bytes.IsEmpty || outPeaks.Length == 0) return false;
        try
        {
            fixed (byte* pBytes = bytes)
            fixed (float* pOut = outPeaks)
            {
                return NativeUpdateTimedPcmPeaks(pBytes, bytes.Length, (byte)(isFloat ? 1 : 0), ptsUs, durationUs, rateChannels, pOut, outPeaks.Length) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// YCbCr 近傍処理による写真ディテール補正（シャープ・ノイズ除去）を実行する。
    /// </summary>
    public static unsafe bool ApplyPhotoDetails(
        uint[] pixels, int width, int height,
        uint[]? maskPixels, int mw, int mh,
        float[]? selection, float[] parameters)
    {
        if (pixels.Length < width * height || parameters.Length == 0) return false;
        try
        {
            fixed (uint* pPix = pixels, pMask = maskPixels)
            fixed (float* pSel = selection, pPar = parameters)
            {
                return NativeApplyPhotoDetails(
                    pPix, width, height,
                    maskPixels is null ? null : pMask, mw, mh,
                    selection is null ? null : pSel, selection?.Length ?? 0,
                    pPar, parameters.Length) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Texture / Clarity / Dehaze / Vignette / Glow のエフェクト処理を一括適用する。
    /// </summary>
    public static unsafe bool ApplyPhotoEffects(
        uint[] pixels, int width, int height,
        uint[]? maskPixels, int mw, int mh,
        float[]? selection, float[] parameters,
        uint[]? glowAll = null, int gaw = 0, int gah = 0,
        uint[]? glowSubject = null, int gsw = 0, int gsh = 0,
        uint[]? glowBg = null, int gbw = 0, int gbh = 0)
    {
        if (pixels.Length < width * height || parameters.Length == 0) return false;
        try
        {
            fixed (uint* pPix = pixels, pMask = maskPixels, pGa = glowAll, pGs = glowSubject, pGb = glowBg)
            fixed (float* pSel = selection, pPar = parameters)
            {
                return NativeApplyPhotoEffects(
                    pPix, width, height,
                    maskPixels is null ? null : pMask, mw, mh,
                    selection is null ? null : pSel, selection?.Length ?? 0,
                    pPar, parameters.Length,
                    glowAll is null ? null : pGa, gaw, gah,
                    glowSubject is null ? null : pGs, gsw, gsh,
                    glowBg is null ? null : pGb, gbw, gbh) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// ARGB 画像配列に高速 Box Blur を適用する。
    /// </summary>
    public static unsafe bool BoxBlurArgb(uint[] pixels, int width, int height, int radius)
    {
        if (pixels.Length < width * height || radius <= 0) return false;
        try
        {
            fixed (uint* pPix = pixels)
            {
                return NativeBoxBlurArgb(pPix, width, height, radius) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 縮小ぼかし面と被写体マスクを用いて背景ぼかしを1パスで合成する。
    /// </summary>
    public static unsafe bool UpsampleBlendBackgroundBlur(
        uint[] fullPixels, int width, int height,
        uint[] blurredPixels, int bw, int bh,
        uint[] maskPixels, int mw, int mh,
        float amount, float exposureGain, float saturation)
    {
        try
        {
            fixed (uint* pFull = fullPixels, pBlur = blurredPixels, pMask = maskPixels)
            {
                return NativeUpsampleBlendBackgroundBlur(
                    pFull, width, height, pBlur, bw, bh, pMask, mw, mh,
                    amount, exposureGain, saturation) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// PSD 書き出し用に ARGB 配列をチャンネル分離し PackBits RLE 圧縮する。
    /// </summary>
    public static unsafe byte[]? PsdEncodePackBitsPlanes(uint[] pixels, int width, int height, int[] channels)
    {
        if (pixels.Length < width * height || channels.Length == 0) return null;
        try
        {
            fixed (uint* pPix = pixels)
            fixed (int* pChan = channels)
            {
                if (NativePsdEncodePackBitsPlanes(pPix, width, height, pChan, channels.Length, out var ptr, out var len) != 1)
                {
                    return null;
                }
                try
                {
                    if (ptr == IntPtr.Zero || len <= 0) return null;
                    var result = new byte[len];
                    Marshal.Copy(ptr, result, 0, len);
                    return result;
                }
                finally
                {
                    NativeFreeBytes(ptr, len);
                }
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 複数露出ブラケットフレームの位置合わせ・ゴースト抑制 HDR 線形合成を実行する。
    /// </summary>
    public static unsafe bool FuseExposureBracket(
        uint[] flatPixels, float[] exposures, int width, int height,
        int maxShift, bool suppressGhosting, float maxRotationDeg, float[] outLinear)
    {
        if (exposures.Length == 0 || outLinear.Length < width * height * 3) return false;
        try
        {
            fixed (uint* pFlat = flatPixels)
            fixed (float* pExp = exposures, pOut = outLinear)
            {
                return NativeFuseExposureBracket(
                    pFlat, pExp, exposures.Length, width, height,
                    maxShift, (byte)(suppressGhosting ? 1 : 0), maxRotationDeg, pOut) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 線形 HDR RGB 配列を拡張 Reinhard トーンマップで sRGB ARGB 変換する。
    /// </summary>
    public static unsafe bool ToneMapHdrPixels(float[] linearRgb, uint[] outPixels)
    {
        if (linearRgb.Length < outPixels.Length * 3 || outPixels.Length == 0) return false;
        try
        {
            fixed (float* pLin = linearRgb)
            fixed (uint* pOut = outPixels)
            {
                return NativeTonemapHdrPixels(pLin, outPixels.Length, pOut) == 1;
            }
        }
        catch
        {
            return false;
        }
    }

    private static string ConsumeNativeUtf8(IntPtr ptr, int len)
    {
        if (ptr == IntPtr.Zero || len <= 0) return string.Empty;
        try
        {
            var buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }
        finally
        {
            NativeFreeBytes(ptr, len);
        }
    }

    /// <summary>
    /// オリジナル Gzip 用 wgpu GPU コンテキスト情報を JSON で照会する。
    /// </summary>
    public static bool TryGzipProbeGpu(out string json)
    {
        json = string.Empty;
        try
        {
            byte ok = NativeGzipProbeGpu(out var ptr, out var len);
            json = ConsumeNativeUtf8(ptr, len);
            return ok == 1 && !string.IsNullOrEmpty(json);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// オリジナル Gzip (CGA1 / ZIP) パス圧縮をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipPackPath(
        string inputPath,
        string outputPath,
        int formatId,
        int backendId,
        uint chunkLen,
        out string payloadOrError)
    {
        payloadOrError = string.Empty;
        try
        {
            byte[] inBytes = Encoding.UTF8.GetBytes(inputPath);
            byte[] outBytes = Encoding.UTF8.GetBytes(outputPath);
            fixed (byte* pIn = inBytes)
            fixed (byte* pOut = outBytes)
            {
                byte ok = NativeGzipPackPath(pIn, inBytes.Length, pOut, outBytes.Length, formatId, backendId, chunkLen, out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// オリジナル Gzip (CGA1 / ZIP) パス展開をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipUnpackPath(
        string inputPath,
        string outputPath,
        int backendId,
        out string payloadOrError)
    {
        payloadOrError = string.Empty;
        try
        {
            byte[] inBytes = Encoding.UTF8.GetBytes(inputPath);
            byte[] outBytes = Encoding.UTF8.GetBytes(outputPath);
            fixed (byte* pIn = inBytes)
            fixed (byte* pOut = outBytes)
            {
                byte ok = NativeGzipUnpackPath(pIn, inBytes.Length, pOut, outBytes.Length, backendId, out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// CGA1 / ZIP 構造検査をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipInspectPath(string inputPath, out string payloadOrError)
    {
        payloadOrError = string.Empty;
        try
        {
            byte[] inBytes = Encoding.UTF8.GetBytes(inputPath);
            fixed (byte* pIn = inBytes)
            {
                byte ok = NativeGzipInspectPath(pIn, inBytes.Length, out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// CGA1 / ZIP 完全性検証（展開サイズ・CRC・終端検査）をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipVerifyPath(string inputPath, int backendId, out string payloadOrError)
    {
        payloadOrError = string.Empty;
        try
        {
            byte[] inBytes = Encoding.UTF8.GetBytes(inputPath);
            fixed (byte* pIn = inBytes)
            {
                byte ok = NativeGzipVerifyPath(pIn, inBytes.Length, backendId, out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// CPU vs GPU (wgpu) スループット比較ベンチマークをネイティブコアで実行する。
    /// </summary>
    public static bool TryGzipBenchmark(int sampleMib, out string payloadOrError)
    {
        payloadOrError = string.Empty;
        try
        {
            byte ok = NativeGzipBenchmark(sampleMib, out var ptr, out var len);
            payloadOrError = ConsumeNativeUtf8(ptr, len);
            return ok == 1;
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 複数パス対応・リアルタイム進捗＆キャンセル付き圧縮をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipPackPathsWithProgress(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        int formatId,
        int backendId,
        uint chunkLen,
        CancellationToken ct,
        Action<ulong, ulong, int>? onProgress,
        out string payloadOrError)
    {
        payloadOrError = string.Empty;
        IntPtr cancelPtr = Marshal.AllocHGlobal(1);
        Marshal.WriteByte(cancelPtr, 0);
        GzipNativeProgressCallback? cbDelegate = onProgress is null
            ? null
            : (r, t, ph, _) => onProgress(r, t, ph);
        IntPtr cbPtr = cbDelegate is null ? IntPtr.Zero : Marshal.GetFunctionPointerForDelegate(cbDelegate);

        using var reg = ct.Register(() =>
        {
            try { Marshal.WriteByte(cancelPtr, 1); } catch { }
        });

        try
        {
            byte[] joinedBytes = Encoding.UTF8.GetBytes(string.Join("\n", inputPaths));
            byte[] outBytes = Encoding.UTF8.GetBytes(outputPath);
            fixed (byte* pIn = joinedBytes)
            fixed (byte* pOut = outBytes)
            {
                byte ok = NativeGzipPackPathsProgress(
                    pIn, joinedBytes.Length,
                    pOut, outBytes.Length,
                    formatId, backendId, chunkLen,
                    cancelPtr, cbPtr, IntPtr.Zero,
                    out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
        finally
        {
            GC.KeepAlive(cbDelegate);
            Marshal.FreeHGlobal(cancelPtr);
        }
    }

    /// <summary>
    /// 複数アーカイブ対応・二重ネスト防止・リアルタイム進捗＆キャンセル付き展開をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipUnpackPathsWithProgress(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        int backendId,
        CancellationToken ct,
        Action<ulong, ulong, int>? onProgress,
        out string payloadOrError)
    {
        payloadOrError = string.Empty;
        IntPtr cancelPtr = Marshal.AllocHGlobal(1);
        Marshal.WriteByte(cancelPtr, 0);
        GzipNativeProgressCallback? cbDelegate = onProgress is null
            ? null
            : (r, t, ph, _) => onProgress(r, t, ph);
        IntPtr cbPtr = cbDelegate is null ? IntPtr.Zero : Marshal.GetFunctionPointerForDelegate(cbDelegate);

        using var reg = ct.Register(() =>
        {
            try { Marshal.WriteByte(cancelPtr, 1); } catch { }
        });

        try
        {
            byte[] joinedBytes = Encoding.UTF8.GetBytes(string.Join("\n", inputPaths));
            byte[] outBytes = Encoding.UTF8.GetBytes(outputPath);
            fixed (byte* pIn = joinedBytes)
            fixed (byte* pOut = outBytes)
            {
                byte ok = NativeGzipUnpackPathsProgress(
                    pIn, joinedBytes.Length,
                    pOut, outBytes.Length,
                    backendId,
                    cancelPtr, cbPtr, IntPtr.Zero,
                    out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
        finally
        {
            GC.KeepAlive(cbDelegate);
            Marshal.FreeHGlobal(cancelPtr);
        }
    }

    /// <summary>
    /// 複数パス対応・AES-256 暗号化（パスワード任意）・進捗＆キャンセル付き圧縮を実行する。
    /// </summary>
    public static unsafe bool TryGzipPackPathsSecure(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        int formatId,
        int backendId,
        uint chunkLen,
        string? password,
        CancellationToken ct,
        Action<ulong, ulong, int>? onProgress,
        out string payloadOrError)
    {
        if (string.IsNullOrEmpty(password))
        {
            return TryGzipPackPathsWithProgress(
                inputPaths, outputPath, formatId, backendId, chunkLen, ct, onProgress, out payloadOrError);
        }

        payloadOrError = string.Empty;
        IntPtr cancelPtr = Marshal.AllocHGlobal(1);
        Marshal.WriteByte(cancelPtr, 0);
        GzipNativeProgressCallback? cbDelegate = onProgress is null
            ? null
            : (r, t, ph, _) => onProgress(r, t, ph);
        IntPtr cbPtr = cbDelegate is null ? IntPtr.Zero : Marshal.GetFunctionPointerForDelegate(cbDelegate);

        using var reg = ct.Register(() =>
        {
            try { Marshal.WriteByte(cancelPtr, 1); } catch { }
        });

        byte[] pwBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            byte[] joinedBytes = Encoding.UTF8.GetBytes(string.Join("\n", inputPaths));
            byte[] outBytes = Encoding.UTF8.GetBytes(outputPath);
            fixed (byte* pIn = joinedBytes)
            fixed (byte* pOut = outBytes)
            fixed (byte* pPw = pwBytes)
            {
                byte ok = NativeGzipPackPathsSecure(
                    pIn, joinedBytes.Length,
                    pOut, outBytes.Length,
                    formatId, backendId, chunkLen,
                    pPw, pwBytes.Length,
                    cancelPtr, cbPtr, IntPtr.Zero,
                    out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
        finally
        {
            Array.Clear(pwBytes, 0, pwBytes.Length);
            GC.KeepAlive(cbDelegate);
            Marshal.FreeHGlobal(cancelPtr);
        }
    }

    /// <summary>
    /// パスワード・Windows Defender AMSI スキャン・Mark of the Web 継承指定付き展開を実行する。
    /// </summary>
    public static unsafe bool TryGzipUnpackPathsSecure(
        IReadOnlyList<string> inputPaths,
        string outputPath,
        int backendId,
        string? password,
        bool scanMalware,
        bool inheritMotw,
        CancellationToken ct,
        Action<ulong, ulong, int>? onProgress,
        out string payloadOrError)
    {
        payloadOrError = string.Empty;
        IntPtr cancelPtr = Marshal.AllocHGlobal(1);
        Marshal.WriteByte(cancelPtr, 0);
        GzipNativeProgressCallback? cbDelegate = onProgress is null
            ? null
            : (r, t, ph, _) => onProgress(r, t, ph);
        IntPtr cbPtr = cbDelegate is null ? IntPtr.Zero : Marshal.GetFunctionPointerForDelegate(cbDelegate);

        using var reg = ct.Register(() =>
        {
            try { Marshal.WriteByte(cancelPtr, 1); } catch { }
        });

        byte[] pwBytes = string.IsNullOrEmpty(password) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(password);
        try
        {
            byte[] joinedBytes = Encoding.UTF8.GetBytes(string.Join("\n", inputPaths));
            byte[] outBytes = Encoding.UTF8.GetBytes(outputPath);
            fixed (byte* pIn = joinedBytes)
            fixed (byte* pOut = outBytes)
            fixed (byte* pPw = pwBytes)
            {
                byte ok = NativeGzipUnpackPathsSecure(
                    pIn, joinedBytes.Length,
                    pOut, outBytes.Length,
                    backendId,
                    pwBytes.Length > 0 ? pPw : null, pwBytes.Length,
                    (byte)(scanMalware ? 1 : 0),
                    (byte)(inheritMotw ? 1 : 0),
                    cancelPtr, cbPtr, IntPtr.Zero,
                    out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
        finally
        {
            if (pwBytes.Length > 0) Array.Clear(pwBytes, 0, pwBytes.Length);
            GC.KeepAlive(cbDelegate);
            Marshal.FreeHGlobal(cancelPtr);
        }
    }

    /// <summary>
    /// パスワード指定可能な CGA1 / ZIP 完全性検証をネイティブコアで実行する。
    /// </summary>
    public static unsafe bool TryGzipVerifyPathSecure(
        string inputPath,
        int backendId,
        string? password,
        out string payloadOrError)
    {
        if (string.IsNullOrEmpty(password))
        {
            return TryGzipVerifyPath(inputPath, backendId, out payloadOrError);
        }
        payloadOrError = string.Empty;
        byte[] pwBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            byte[] inBytes = Encoding.UTF8.GetBytes(inputPath);
            fixed (byte* pIn = inBytes)
            fixed (byte* pPw = pwBytes)
            {
                byte ok = NativeGzipVerifyPathSecure(
                    pIn, inBytes.Length, backendId, pPw, pwBytes.Length, out var ptr, out var len);
                payloadOrError = ConsumeNativeUtf8(ptr, len);
                return ok == 1;
            }
        }
        catch (Exception ex)
        {
            payloadOrError = ex.Message;
            return false;
        }
        finally
        {
            Array.Clear(pwBytes, 0, pwBytes.Length);
        }
    }
}
