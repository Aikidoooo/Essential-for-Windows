//! Essential Windows版向けネイティブ処理ライブラリ（C-ABI エクスポート）。
//! Android版の `core-rust` から音声DSP・画像DSP・コンテナ解析ロジックをそのまま継承し、
//! C# (WinUI 3) から P/Invoke で直接呼び出せるネイティブDLL (`essential_core.dll`) を提供する。

mod audio_dsp;
pub mod gzip_engine;
mod media_inspect;
mod photo_dsp;

use std::fs::File;

const CORE_VERSION: i32 = 4;
const MAX_BOX_BLUR_RADIUS: usize = 512;

/// パニックが FFI 境界を越えないよう捕捉して既定値を返す。
fn ffi_guard<T>(default: T, body: impl FnOnce() -> T) -> T {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(body)).unwrap_or(default)
}

/// UTF-8 バイト列ポインタから Rust の文字列スライスを安全に読み取る。
unsafe fn read_utf8<'a>(ptr: *const u8, len: i32) -> Option<&'a str> {
    if ptr.is_null() || len <= 0 {
        return None;
    }
    let slice = unsafe { core::slice::from_raw_parts(ptr, len as usize) };
    core::str::from_utf8(slice).ok()
}

/// オプションの ARGB 補助プレーンをスライスとして取得する。
unsafe fn read_optional_u32_plane<'a>(
    ptr: *const u32,
    w: i32,
    h: i32,
) -> Option<(&'a [u32], usize, usize)> {
    if ptr.is_null() || w <= 0 || h <= 0 {
        return None;
    }
    let wu = w as usize;
    let hu = h as usize;
    let total = wu.checked_mul(hu)?;
    Some((unsafe { core::slice::from_raw_parts(ptr, total) }, wu, hu))
}

/// ネイティブコアのバージョン番号を返す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_core_version() -> i32 {
    CORE_VERSION
}

/// ファイルパスから ISO BMFF / Matroska コンテナメタデータを検査し、UTF-8 タブ区切り文字列で出力する。
/// 成功時は書き込んだバイト数、失敗時は -1 を返す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_inspect_container_path(
    path_utf8: *const u8,
    path_len: i32,
    out_buf: *mut u8,
    out_cap: i32,
) -> i32 {
    ffi_guard(-1, || {
        if out_buf.is_null() || out_cap <= 0 {
            return -1;
        }
        let Some(path) = (unsafe { read_utf8(path_utf8, path_len) }) else {
            return -1;
        };
        let Ok(mut file) = File::open(path) else {
            return -1;
        };
        let Some(info) = media_inspect::inspect_seekable(&mut file) else {
            return -1;
        };
        let wire = info.to_wire_string();
        let bytes = wire.as_bytes();
        let write_len = bytes.len().min(out_cap as usize);
        unsafe {
            core::ptr::copy_nonoverlapping(bytes.as_ptr(), out_buf, write_len);
        }
        write_len as i32
    })
}

/// WAV または生 PCM16 ファイルから波形ピーク配列を算出する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_waveform_from_file(
    path_utf8: *const u8,
    path_len: i32,
    channels_hint: i32,
    out_peaks: *mut f32,
    peak_count: i32,
) -> u8 {
    ffi_guard(0, || {
        if out_peaks.is_null() || peak_count <= 0 {
            return 0;
        }
        let Some(path) = (unsafe { read_utf8(path_utf8, path_len) }) else {
            return 0;
        };
        let peaks = unsafe { core::slice::from_raw_parts_mut(out_peaks, peak_count as usize) };
        if audio_dsp::compute_waveform_from_file(path, channels_hint.max(1) as usize, peaks).is_ok() {
            1
        } else {
            0
        }
    })
}

/// PCM16 WAV ファイルの指定ミリ秒区間を高速トリミングする。
#[unsafe(no_mangle)]
pub extern "C" fn essential_trim_wav(
    src_utf8: *const u8,
    src_len: i32,
    dst_utf8: *const u8,
    dst_len: i32,
    start_ms: i64,
    end_ms: i64,
) -> u8 {
    ffi_guard(0, || {
        if start_ms < 0 || end_ms <= start_ms {
            return 0;
        }
        let Some(src) = (unsafe { read_utf8(src_utf8, src_len) }) else {
            return 0;
        };
        let Some(dst) = (unsafe { read_utf8(dst_utf8, dst_len) }) else {
            return 0;
        };
        if audio_dsp::trim_wav_file(src, dst, start_ms as u64, end_ms as u64).is_ok() {
            1
        } else {
            0
        }
    })
}

/// 2本の PCM16 WAV ステムを1パスでゲイン適用し、個別2ファイル＋合成1ファイルへ書き出す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_mix_two_wav_stems(
    vocals_utf8: *const u8,
    vocals_len: i32,
    acc_utf8: *const u8,
    acc_len: i32,
    out_v_utf8: *const u8,
    out_v_len: i32,
    out_a_utf8: *const u8,
    out_a_len: i32,
    out_mix_utf8: *const u8,
    out_mix_len: i32,
    v_gain: f32,
    a_gain: f32,
) -> u8 {
    ffi_guard(0, || {
        let Some(v) = (unsafe { read_utf8(vocals_utf8, vocals_len) }) else { return 0; };
        let Some(a) = (unsafe { read_utf8(acc_utf8, acc_len) }) else { return 0; };
        let Some(ov) = (unsafe { read_utf8(out_v_utf8, out_v_len) }) else { return 0; };
        let Some(oa) = (unsafe { read_utf8(out_a_utf8, out_a_len) }) else { return 0; };
        let Some(om) = (unsafe { read_utf8(out_mix_utf8, out_mix_len) }) else { return 0; };
        if audio_dsp::mix_two_stems_wav(v, a, ov, oa, om, v_gain, a_gain).is_ok() {
            1
        } else {
            0
        }
    })
}

/// 複数の PCM16 WAV ステム（改行区切りパス）を1パスで音量調整・ソフトリミッター合成する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_mix_multi_wav_stems(
    paths_joined_utf8: *const u8,
    joined_len: i32,
    gains_ptr: *const f32,
    count: i32,
    limit: f32,
    out_utf8: *const u8,
    out_len: i32,
) -> u8 {
    ffi_guard(0, || {
        if gains_ptr.is_null() || count <= 0 {
            return 0;
        }
        let Some(joined) = (unsafe { read_utf8(paths_joined_utf8, joined_len) }) else {
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_utf8, out_len) }) else {
            return 0;
        };
        let paths: Vec<String> = joined.split('\n').map(|s| s.to_string()).collect();
        let gains = unsafe { core::slice::from_raw_parts(gains_ptr, count as usize) };
        if paths.len() != gains.len() {
            return 0;
        }
        if audio_dsp::mix_multi_stems_wav(&paths, gains, limit, out_path).is_ok() {
            1
        } else {
            0
        }
    })
}

/// デコード済み PCM（s16le / f32le）をタイムライン波形ピークバケットへ加算集計する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_update_timed_pcm_peaks(
    bytes_ptr: *const u8,
    byte_count: i32,
    is_float: u8,
    pts_us: i64,
    duration_us: i64,
    rate_channels: i64,
    out_peaks: *mut f32,
    peak_count: i32,
) -> u8 {
    ffi_guard(0, || {
        if bytes_ptr.is_null() || byte_count <= 0 || out_peaks.is_null() || peak_count <= 0 {
            return 0;
        }
        let bytes = unsafe { core::slice::from_raw_parts(bytes_ptr, byte_count as usize) };
        let peaks = unsafe { core::slice::from_raw_parts_mut(out_peaks, peak_count as usize) };
        audio_dsp::update_peaks_timed_pcm_bytes(
            bytes,
            0,
            bytes.len(),
            is_float != 0,
            pts_us,
            duration_us,
            rate_channels,
            peaks,
        );
        1
    })
}

/// 写真の高速ディテール補正（シャープ・輝度NR・カラーNR）。
#[unsafe(no_mangle)]
pub extern "C" fn essential_apply_photo_details(
    pixels_ptr: *mut u32,
    width: i32,
    height: i32,
    mask_ptr: *const u32,
    mw: i32,
    mh: i32,
    selection_ptr: *const f32,
    sel_len: i32,
    params_ptr: *const f32,
    params_len: i32,
) -> u8 {
    ffi_guard(0, || {
        if pixels_ptr.is_null() || params_ptr.is_null() || width <= 0 || height <= 0 || params_len <= 0 {
            return 0;
        }
        let w = width as usize;
        let h = height as usize;
        let Some(total) = w.checked_mul(h) else {
            return 0;
        };
        let pixels = unsafe { core::slice::from_raw_parts_mut(pixels_ptr, total) };
        let params = unsafe { core::slice::from_raw_parts(params_ptr, params_len as usize) };
        let mask_opt = unsafe { read_optional_u32_plane(mask_ptr, mw, mh) };
        let sel_opt = if !selection_ptr.is_null() && sel_len >= 4 {
            let s = unsafe { core::slice::from_raw_parts(selection_ptr, 4) };
            Some([s[0], s[1], s[2], s[3]])
        } else {
            None
        };
        if photo_dsp::apply_details_argb(pixels, w, h, mask_opt, sel_opt, params) {
            1
        } else {
            0
        }
    })
}

/// 写真のエフェクト補正（Texture / Clarity / Dehaze / Vignette / Glow）。
#[unsafe(no_mangle)]
pub extern "C" fn essential_apply_photo_effects(
    pixels_ptr: *mut u32,
    width: i32,
    height: i32,
    mask_ptr: *const u32,
    mw: i32,
    mh: i32,
    selection_ptr: *const f32,
    sel_len: i32,
    params_ptr: *const f32,
    params_len: i32,
    ga_ptr: *const u32,
    gaw: i32,
    gah: i32,
    gs_ptr: *const u32,
    gsw: i32,
    gsh: i32,
    gb_ptr: *const u32,
    gbw: i32,
    gbh: i32,
) -> u8 {
    ffi_guard(0, || {
        if pixels_ptr.is_null() || params_ptr.is_null() || width <= 0 || height <= 0 || params_len <= 0 {
            return 0;
        }
        let w = width as usize;
        let h = height as usize;
        let Some(total) = w.checked_mul(h) else {
            return 0;
        };
        let pixels = unsafe { core::slice::from_raw_parts_mut(pixels_ptr, total) };
        let params = unsafe { core::slice::from_raw_parts(params_ptr, params_len as usize) };
        let mask_opt = unsafe { read_optional_u32_plane(mask_ptr, mw, mh) };
        let sel_opt = if !selection_ptr.is_null() && sel_len >= 4 {
            let s = unsafe { core::slice::from_raw_parts(selection_ptr, 4) };
            Some([s[0], s[1], s[2], s[3]])
        } else {
            None
        };
        let ga_opt = unsafe { read_optional_u32_plane(ga_ptr, gaw, gah) };
        let gs_opt = unsafe { read_optional_u32_plane(gs_ptr, gsw, gsh) };
        let gb_opt = unsafe { read_optional_u32_plane(gb_ptr, gbw, gbh) };
        if photo_dsp::apply_effects_argb(
            pixels,
            w,
            h,
            mask_opt,
            sel_opt,
            params,
            ga_opt,
            gs_opt,
            gb_opt,
        ) {
            1
        } else {
            0
        }
    })
}

/// ARGB 配列に対する高速セパラブル Box Blur。
#[unsafe(no_mangle)]
pub extern "C" fn essential_box_blur_argb(
    pixels_ptr: *mut u32,
    width: i32,
    height: i32,
    radius: i32,
) -> u8 {
    ffi_guard(0, || {
        if pixels_ptr.is_null() || width <= 0 || height <= 0 || radius <= 0 || (radius as usize) > MAX_BOX_BLUR_RADIUS {
            return 0;
        }
        let w = width as usize;
        let h = height as usize;
        let Some(total) = w.checked_mul(h) else {
            return 0;
        };
        let pixels = unsafe { core::slice::from_raw_parts_mut(pixels_ptr, total) };
        if photo_dsp::box_blur_argb(pixels, w, h, radius as usize) {
            1
        } else {
            0
        }
    })
}

/// フル解像度面・縮小ぼかし面・マスクを1パスで合成し背景ぼかしと露光/彩度を適用する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_upsample_blend_background_blur(
    full_ptr: *mut u32,
    width: i32,
    height: i32,
    blur_ptr: *const u32,
    bw: i32,
    bh: i32,
    mask_ptr: *const u32,
    mw: i32,
    mh: i32,
    amount: f32,
    exposure_gain: f32,
    saturation: f32,
) -> u8 {
    ffi_guard(0, || {
        if full_ptr.is_null() || blur_ptr.is_null() || mask_ptr.is_null() {
            return 0;
        }
        if width <= 0 || height <= 0 || bw <= 0 || bh <= 0 || mw <= 0 || mh <= 0 {
            return 0;
        }
        let w = width as usize;
        let h = height as usize;
        let bwu = bw as usize;
        let bhu = bh as usize;
        let mwu = mw as usize;
        let mhu = mh as usize;
        let Some(total) = w.checked_mul(h) else { return 0; };
        let Some(blur_total) = bwu.checked_mul(bhu) else { return 0; };
        let Some(mask_total) = mwu.checked_mul(mhu) else { return 0; };
        let full = unsafe { core::slice::from_raw_parts_mut(full_ptr, total) };
        let blur = unsafe { core::slice::from_raw_parts(blur_ptr, blur_total) };
        let mask = unsafe { core::slice::from_raw_parts(mask_ptr, mask_total) };
        if photo_dsp::upsample_blend_background_blur(
            full,
            w,
            h,
            blur,
            bwu,
            bhu,
            mask,
            mwu,
            mhu,
            amount,
            exposure_gain,
            saturation,
        ) {
            1
        } else {
            0
        }
    })
}

/// PSD 書き出し用 PackBits RLE エンコード。確保されたバイト列は `essential_free_bytes` で解放する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_psd_encode_packbits_planes(
    pixels_ptr: *const u32,
    width: i32,
    height: i32,
    channels_ptr: *const i32,
    chan_count: i32,
    out_ptr: *mut *mut u8,
    out_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if pixels_ptr.is_null() || channels_ptr.is_null() || out_ptr.is_null() || out_len.is_null() {
            return 0;
        }
        if width <= 0 || height <= 0 || chan_count <= 0 {
            return 0;
        }
        let w = width as usize;
        let h = height as usize;
        let Some(total) = w.checked_mul(h) else {
            return 0;
        };
        let pixels = unsafe { core::slice::from_raw_parts(pixels_ptr, total) };
        let chans = unsafe { core::slice::from_raw_parts(channels_ptr, chan_count as usize) };
        let Some(encoded) = photo_dsp::psd_encode_packbits_planes(pixels, w, h, chans) else {
            return 0;
        };
        let len = encoded.len() as i32;
        let boxed = encoded.into_boxed_slice();
        let raw = Box::into_raw(boxed) as *mut u8;
        unsafe {
            *out_ptr = raw;
            *out_len = len;
        }
        1
    })
}

/// Rust 側で確保したバッファを安全に解放する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_free_bytes(ptr: *mut u8, len: i32) {
    if ptr.is_null() || len <= 0 {
        return;
    }
    unsafe {
        let slice = core::slice::from_raw_parts_mut(ptr, len as usize);
        drop(Box::from_raw(slice as *mut [u8]));
    }
}

/// HDR ブラケットフレーム群の位置合わせ＋ゴースト抑制付き線形合成。
#[unsafe(no_mangle)]
pub extern "C" fn essential_fuse_exposure_bracket(
    flat_pixels_ptr: *const u32,
    exposures_ptr: *const f32,
    frame_count: i32,
    width: i32,
    height: i32,
    max_shift: i32,
    suppress_ghosting: u8,
    max_rotation_deg: f32,
    out_linear_ptr: *mut f32,
) -> u8 {
    ffi_guard(0, || {
        if flat_pixels_ptr.is_null() || exposures_ptr.is_null() || out_linear_ptr.is_null() {
            return 0;
        }
        if width <= 0 || height <= 0 || frame_count <= 0 || max_shift < 0 {
            return 0;
        }
        let w = width as usize;
        let h = height as usize;
        let fc = frame_count as usize;
        let Some(total) = w.checked_mul(h) else { return 0; };
        let Some(flat_needed) = total.checked_mul(fc) else { return 0; };
        let Some(linear_needed) = total.checked_mul(3) else { return 0; };
        let flat = unsafe { core::slice::from_raw_parts(flat_pixels_ptr, flat_needed) };
        let exposures = unsafe { core::slice::from_raw_parts(exposures_ptr, fc) };
        let out_linear = unsafe { core::slice::from_raw_parts_mut(out_linear_ptr, linear_needed) };
        if photo_dsp::fuse_exposure_bracket_and_tonemap(
            flat,
            exposures,
            w,
            h,
            max_shift as usize,
            suppress_ghosting != 0,
            max_rotation_deg,
            out_linear,
        ) {
            1
        } else {
            0
        }
    })
}

/// 線形 HDR RGB 配列に対する拡張 Reinhard トーンマッピング＋sRGB ARGB 変換。
#[unsafe(no_mangle)]
pub extern "C" fn essential_tonemap_hdr_pixels(
    linear_rgb_ptr: *const f32,
    pixel_count: i32,
    out_pixels_ptr: *mut u32,
) -> u8 {
    ffi_guard(0, || {
        if linear_rgb_ptr.is_null() || out_pixels_ptr.is_null() || pixel_count <= 0 {
            return 0;
        }
        let count = pixel_count as usize;
        let Some(linear_len) = count.checked_mul(3) else { return 0; };
        let linear = unsafe { core::slice::from_raw_parts(linear_rgb_ptr, linear_len) };
        let out_pixels = unsafe { core::slice::from_raw_parts_mut(out_pixels_ptr, count) };
        if photo_dsp::tonemap_hdr_pixels(linear, out_pixels) {
            1
        } else {
            0
        }
    })
}

fn write_boxed_utf8(text: String, out_ptr: *mut *mut u8, out_len: *mut i32) {
    if out_ptr.is_null() || out_len.is_null() {
        return;
    }
    let bytes = text.into_bytes();
    let len = bytes.len() as i32;
    let boxed = bytes.into_boxed_slice();
    let raw = Box::into_raw(boxed) as *mut u8;
    unsafe {
        *out_ptr = raw;
        *out_len = len;
    }
}

fn parse_backend_id(id: i32) -> gzip_engine::BackendMode {
    match id {
        1 => gzip_engine::BackendMode::Cpu,
        2 => gzip_engine::BackendMode::Gpu,
        _ => gzip_engine::BackendMode::Auto,
    }
}

/// GPU コンピュートアダプター情報を JSON 文字列で返す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_probe_gpu(out_ptr: *mut *mut u8, out_len: *mut i32) -> u8 {
    ffi_guard(0, || {
        if out_ptr.is_null() || out_len.is_null() {
            return 0;
        }
        let info = gzip_engine::probe_gpu_info();
        let Ok(json) = serde_json::to_string(&info) else {
            return 0;
        };
        write_boxed_utf8(json, out_ptr, out_len);
        1
    })
}

/// オリジナル Gzip (CGA1 / ZIP) の圧縮を実行し、統計またはエラー UTF-8 を返す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_pack_path(
    in_utf8: *const u8,
    in_len: i32,
    out_path_utf8: *const u8,
    out_path_len: i32,
    format_id: i32,
    backend_id: i32,
    chunk_len: u32,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(in_path) = (unsafe { read_utf8(in_utf8, in_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_path_utf8, out_path_len) }) else {
            write_boxed_utf8("出力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let format = if format_id == 1 {
            gzip_engine::ArchiveFormat::Zip
        } else {
            gzip_engine::ArchiveFormat::Cga
        };
        let opts = gzip_engine::EncodeOptions {
            backend: parse_backend_id(backend_id),
            nominal_chunk_len: if chunk_len == 0 {
                gzip_engine::DEFAULT_NOMINAL_CHUNK_LEN
            } else {
                chunk_len
            },
            ..Default::default()
        };
        match gzip_engine::pack_path(
            std::path::Path::new(in_path),
            std::path::Path::new(out_path),
            format,
            &opts,
            None,
            |_| {},
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// オリジナル Gzip (CGA1 / ZIP) の展開を実行し、統計またはエラー UTF-8 を返す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_unpack_path(
    in_utf8: *const u8,
    in_len: i32,
    out_path_utf8: *const u8,
    out_path_len: i32,
    backend_id: i32,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(in_path) = (unsafe { read_utf8(in_utf8, in_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_path_utf8, out_path_len) }) else {
            write_boxed_utf8("出力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        match gzip_engine::unpack_path(
            std::path::Path::new(in_path),
            std::path::Path::new(out_path),
            parse_backend_id(backend_id),
            gzip_engine::GzipLimits::default(),
            None,
            |_| {},
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// CGA1 / ZIP アーカイブ構造を検査し、JSON を返す。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_inspect_path(
    in_utf8: *const u8,
    in_len: i32,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(in_path) = (unsafe { read_utf8(in_utf8, in_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        match gzip_engine::inspect_path(std::path::Path::new(in_path), gzip_engine::GzipLimits::default()) {
            Ok(report) => {
                let json = serde_json::to_string(&report).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// CGA1 / ZIP アーカイブの完全性（実データ復号・CRC・終端）を検証する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_verify_path(
    in_utf8: *const u8,
    in_len: i32,
    backend_id: i32,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(in_path) = (unsafe { read_utf8(in_utf8, in_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        match gzip_engine::verify_path(
            std::path::Path::new(in_path),
            parse_backend_id(backend_id),
            gzip_engine::GzipLimits::default(),
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// GPU vs GPU / CPU ベンチマーク比較...（既存の末尾の後に新 C-ABI 追加）
/// 複数パス(改行区切り)・リアルタイム進捗コールバック・キャンセルフラグ対応の圧縮 API。
pub type GzipProgressCallback =
    extern "C" fn(read_bytes: u64, total_bytes: u64, phase_code: i32, user_data: usize);

fn split_newline_paths(joined: &str) -> Vec<std::path::PathBuf> {
    joined
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(std::path::PathBuf::from)
        .collect()
}

/// 複数入力パス対応・進捗コールバック付き圧縮を実行する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_pack_paths_progress(
    paths_joined_utf8: *const u8,
    paths_len: i32,
    out_path_utf8: *const u8,
    out_path_len: i32,
    format_id: i32,
    backend_id: i32,
    chunk_len: u32,
    cancel_flag_ptr: *const std::sync::atomic::AtomicBool,
    progress_cb: Option<GzipProgressCallback>,
    user_data: usize,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(joined) = (unsafe { read_utf8(paths_joined_utf8, paths_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_path_utf8, out_path_len) }) else {
            write_boxed_utf8("出力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let inputs = split_newline_paths(joined);
        let format = if format_id == 1 {
            gzip_engine::ArchiveFormat::Zip
        } else {
            gzip_engine::ArchiveFormat::Cga
        };
        let opts = gzip_engine::EncodeOptions {
            backend: parse_backend_id(backend_id),
            nominal_chunk_len: if chunk_len == 0 {
                gzip_engine::DEFAULT_NOMINAL_CHUNK_LEN
            } else {
                chunk_len
            },
            ..Default::default()
        };
        let cancel_ref = if cancel_flag_ptr.is_null() {
            None
        } else {
            Some(unsafe { &*cancel_flag_ptr })
        };
        match gzip_engine::pack_paths(
            &inputs,
            std::path::Path::new(out_path),
            format,
            &opts,
            cancel_ref,
            |ev| {
                if let Some(cb) = progress_cb {
                    cb(ev.read_bytes, ev.total_bytes, 1, user_data);
                }
            },
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// 複数アーカイブ対応・二重ネスト防止・進捗コールバック付き展開を実行する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_unpack_paths_progress(
    paths_joined_utf8: *const u8,
    paths_len: i32,
    out_path_utf8: *const u8,
    out_path_len: i32,
    backend_id: i32,
    cancel_flag_ptr: *const std::sync::atomic::AtomicBool,
    progress_cb: Option<GzipProgressCallback>,
    user_data: usize,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(joined) = (unsafe { read_utf8(paths_joined_utf8, paths_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_path_utf8, out_path_len) }) else {
            write_boxed_utf8("出力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let inputs = split_newline_paths(joined);
        let cancel_ref = if cancel_flag_ptr.is_null() {
            None
        } else {
            Some(unsafe { &*cancel_flag_ptr })
        };
        match gzip_engine::unpack_paths(
            &inputs,
            std::path::Path::new(out_path),
            parse_backend_id(backend_id),
            gzip_engine::GzipLimits::default(),
            cancel_ref,
            |ev| {
                if let Some(cb) = progress_cb {
                    cb(ev.read_bytes, ev.total_bytes, 2, user_data);
                }
            },
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}
/// パスワード指定可能な複数入力パス対応・進捗コールバック付き圧縮（ZIP時は AES-256 暗号化）。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_pack_paths_secure(
    paths_joined_utf8: *const u8,
    paths_len: i32,
    out_path_utf8: *const u8,
    out_path_len: i32,
    format_id: i32,
    backend_id: i32,
    chunk_len: u32,
    password_utf8: *const u8,
    password_len: i32,
    cancel_flag_ptr: *const std::sync::atomic::AtomicBool,
    progress_cb: Option<GzipProgressCallback>,
    user_data: usize,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(joined) = (unsafe { read_utf8(paths_joined_utf8, paths_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_path_utf8, out_path_len) }) else {
            write_boxed_utf8("出力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let password = if password_utf8.is_null() || password_len <= 0 {
            None
        } else {
            unsafe { read_utf8(password_utf8, password_len) }
                .filter(|s| !s.is_empty())
                .map(|s| s.to_string())
        };
        let inputs = split_newline_paths(joined);
        let format = if format_id == 1 || password.is_some() {
            gzip_engine::ArchiveFormat::Zip
        } else {
            gzip_engine::ArchiveFormat::Cga
        };
        let opts = gzip_engine::EncodeOptions {
            backend: parse_backend_id(backend_id),
            nominal_chunk_len: if chunk_len == 0 {
                gzip_engine::DEFAULT_NOMINAL_CHUNK_LEN
            } else {
                chunk_len
            },
            password,
            ..Default::default()
        };
        let cancel_ref = if cancel_flag_ptr.is_null() {
            None
        } else {
            Some(unsafe { &*cancel_flag_ptr })
        };
        match gzip_engine::pack_paths(
            &inputs,
            std::path::Path::new(out_path),
            format,
            &opts,
            cancel_ref,
            |ev| {
                if let Some(cb) = progress_cb {
                    cb(ev.read_bytes, ev.total_bytes, 1, user_data);
                }
            },
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// パスワード・Windows Defender AMSI スキャン・Mark of the Web 継承指定付き展開を実行する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_unpack_paths_secure(
    paths_joined_utf8: *const u8,
    paths_len: i32,
    out_path_utf8: *const u8,
    out_path_len: i32,
    backend_id: i32,
    password_utf8: *const u8,
    password_len: i32,
    scan_malware: u8,
    inherit_motw: u8,
    cancel_flag_ptr: *const std::sync::atomic::AtomicBool,
    progress_cb: Option<GzipProgressCallback>,
    user_data: usize,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(joined) = (unsafe { read_utf8(paths_joined_utf8, paths_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let Some(out_path) = (unsafe { read_utf8(out_path_utf8, out_path_len) }) else {
            write_boxed_utf8("出力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let password = if password_utf8.is_null() || password_len <= 0 {
            None
        } else {
            unsafe { read_utf8(password_utf8, password_len) }
                .filter(|s| !s.is_empty())
                .map(|s| s.to_string())
        };
        let security = gzip_engine::UnpackSecurityOptions {
            password,
            scan_malware: scan_malware != 0,
            inherit_motw: inherit_motw != 0,
        };
        let inputs = split_newline_paths(joined);
        let cancel_ref = if cancel_flag_ptr.is_null() {
            None
        } else {
            Some(unsafe { &*cancel_flag_ptr })
        };
        match gzip_engine::unpack_paths_with_options(
            &inputs,
            std::path::Path::new(out_path),
            parse_backend_id(backend_id),
            gzip_engine::GzipLimits::default(),
            &security,
            cancel_ref,
            |ev| {
                if let Some(cb) = progress_cb {
                    cb(ev.read_bytes, ev.total_bytes, 2, user_data);
                }
            },
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

/// パスワード指定可能な完全性検証を実行する。
#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_verify_path_secure(
    in_utf8: *const u8,
    in_len: i32,
    backend_id: i32,
    password_utf8: *const u8,
    password_len: i32,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        let Some(in_path) = (unsafe { read_utf8(in_utf8, in_len) }) else {
            write_boxed_utf8("入力パスが不正です".into(), out_json_ptr, out_json_len);
            return 0;
        };
        let password = if password_utf8.is_null() || password_len <= 0 {
            None
        } else {
            unsafe { read_utf8(password_utf8, password_len) }.filter(|s| !s.is_empty())
        };
        match gzip_engine::verify_path_with_password(
            std::path::Path::new(in_path),
            parse_backend_id(backend_id),
            gzip_engine::GzipLimits::default(),
            password,
        ) {
            Ok(stats) => {
                let json = serde_json::to_string(&stats).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn essential_gzip_benchmark(
    sample_mib: i32,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut i32,
) -> u8 {
    ffi_guard(0, || {
        if out_json_ptr.is_null() || out_json_len.is_null() {
            return 0;
        }
        match gzip_engine::benchmark_sample(sample_mib.max(1) as usize) {
            Ok(bench) => {
                let json = serde_json::to_string(&bench).unwrap_or_default();
                write_boxed_utf8(json, out_json_ptr, out_json_len);
                1
            }
            Err(err) => {
                write_boxed_utf8(err.to_string(), out_json_ptr, out_json_len);
                0
            }
        }
    })
}
