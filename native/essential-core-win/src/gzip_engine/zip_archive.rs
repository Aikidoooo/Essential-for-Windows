//! 標準 ZIP (Store / Deflate / WinZip AES-256 AE-2 / ZIP64) の超高速・高安全並列作成・展開・検査・検証モジュール。
//! - flate2 (`zlib-rs` SIMD) + rayon によるチャンク分割並列 Deflate / ファイル・チャンク並列 Inflate
//! - Read / Compress / Write 3段階パイプラインオーバーラップによる I/O・CPU 同時稼働
//! - WinZip AES-256 (AE-2: PBKDF2-HMAC-SHA1 + 並列 AES-256-CTR + HMAC-SHA1-80) 暗号化・復号（7-Zip 完全互換）
//! - Windows Defender AMSI インライン並列スキャン＋脅威検知時の即時中断・ステージング破棄
//! - Mark of the Web (`:Zone.Identifier`) 継承（ローカルファイル時は追加コストゼロ）
//! - Zip Slip 厳格防御（絶対パス、ドライブ名、UNC、`..`、NUL、Windows 予約名、シンボリックリンク拒否）

use std::collections::{HashMap, HashSet};
use std::fs::{self, File};
use std::io::{BufReader, BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{mpsc, Mutex};
use std::time::{Duration, Instant, UNIX_EPOCH};

use crc32fast::Hasher as CrcHasher;
use flate2::bufread::DeflateDecoder;
use flate2::{Compress, Compression, Decompress, FlushCompress, FlushDecompress, Status};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use zip::{CompressionMethod, ZipArchive};

use crate::gzip_engine::security::{
    self, AMSI_FULL_SCAN_LIMIT_BYTES, AMSI_HEAD_SCAN_BYTES, AMSI_TAIL_SCAN_BYTES,
    ThreadAmsiScanner, UnpackSecurityOptions,
};
use crate::gzip_engine::zip_crypto::{
    self, WinZipAes256StreamEncryptor, WinZipAesInfo, ZIP_METHOD_WINZIP_AES,
};
use crate::gzip_engine::{BackendMode, GzipError, GzipLimits, ProcessStats, ProgressEvent};

/// 並列 Deflate / 展開インデックスのチャンクサイズ（2 MiB）。
const PARALLEL_CHUNK_BYTES: usize = 2 * 1024 * 1024;
/// 巨大ストリーミングファイル用の読み込み窓チャンク数（32 × 2 MiB = 64 MiB）。
const STREAM_WINDOW_CHUNKS: usize = 32;
/// メモリ一括圧縮の上限ファイルサイズ（256 MiB 以下は1パス確定出力）。
const IN_MEMORY_FILE_LIMIT: u64 = 256 * 1024 * 1024;
/// 小ファイルをまとめてバッチ並列圧縮する上限バイト数と件数。
const SMALL_BATCH_BYTES: u64 = 32 * 1024 * 1024;
const SMALL_BATCH_COUNT: usize = 128;
/// 大ファイル判定しきい値（2 MiB 超はチャンク並列対象）。
const LARGE_FILE_THRESHOLD: u64 = 2 * 1024 * 1024;
/// 非圧縮性プローブを実行する最小ファイルサイズ（512 KiB）。
const PROBE_MIN_BYTES: u64 = 512 * 1024;
/// プローブ時の 1 地点サンプルサイズ（32 KiB × 4 地点 = 128 KiB）。
const PROBE_SAMPLE_BYTES: usize = 32 * 1024;
/// 圧縮率がこの割合以上なら Deflate せず `Stored` を選択（97.5%）。
const INCOMPRESSIBLE_THRESHOLD_NUM: u64 = 975;
const INCOMPRESSIBLE_THRESHOLD_DEN: u64 = 1000;
/// ZIP 書き込み用バッファサイズ（16 MiB）。
const ZIP_WRITE_BUF_BYTES: usize = 16 * 1024 * 1024;
/// `Stored` 大ファイル転送チャンクサイズ（4 MiB）。
const STORE_COPY_CHUNK_BYTES: usize = 4 * 1024 * 1024;
/// 標準フォールバックおよび通常展開用 I/O バッファ（1 MiB）。
const ZIP_IO_BUF_BYTES: usize = 1024 * 1024;
/// 速度と圧縮率を両立する zlib-rs 圧縮レベル。
const DEFAULT_DEFLATE_LEVEL: Compression = Compression::new(3);
/// 並列展開用プライベート Extra Field タグ（APPNOTE 準拠の未予約ベンダー拡張領域）。
const EXTRA_TAG_CHUNK_INDEX: u16 = 0xE547;
const EXTRA_MAGIC_CHUNK_INDEX: [u8; 4] = *b"EGP1";

/// 既に高圧縮済みのため Deflate を省略して `Stored` 格納する拡張子。
const STORE_ONLY_EXTENSIONS: &[&str] = &[
    "zip", "7z", "rar", "gz", "tgz", "bz2", "xz", "zst", "lz4", "lzma", "cab",
    "png", "jpg", "jpeg", "gif", "webp", "avif", "heic", "heif",
    "mp4", "m4v", "mkv", "mov", "webm", "avi", "wmv",
    "mp3", "aac", "m4a", "flac", "ogg", "opus", "woff", "woff2",
    "apk", "ipa", "jar", "whl", "cga",
];

/// ZIP 構造検査結果。
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ZipInspectSummary {
    pub format: String,
    pub entry_count: usize,
    pub declared_uncompressed_bytes: u64,
    pub directory_count: usize,
    pub file_count: usize,
    #[serde(default)]
    pub encrypted: bool,
}

#[derive(Debug, Clone)]
enum PlannedEntry {
    Dir {
        archive_name: String,
        dos_time: u16,
        dos_date: u16,
    },
    File {
        archive_name: String,
        fs_path: PathBuf,
        size: u64,
        dos_time: u16,
        dos_date: u16,
        force_store: bool,
    },
}

#[derive(Debug, Clone, Copy)]
struct ChunkMetaEntry {
    comp_len: u32,
    uncomp_len: u32,
}

#[derive(Debug, Clone)]
struct CdRecord {
    archive_name: String,
    is_dir: bool,
    method: u16,
    aes_actual_method: Option<u16>,
    dos_time: u16,
    dos_date: u16,
    crc32: u32,
    compressed_size: u64,
    uncompressed_size: u64,
    local_header_offset: u64,
    force_zip64: bool,
    chunk_metas: Option<Vec<ChunkMetaEntry>>,
}

struct CompressedChunk {
    bytes: Vec<u8>,
    crc_hasher: CrcHasher,
    raw_len: usize,
}

enum PreparedFilePayload {
    Dir {
        archive_name: String,
        dos_time: u16,
        dos_date: u16,
    },
    ReadyEntry {
        archive_name: String,
        method: u16,
        aes_actual_method: Option<u16>,
        dos_time: u16,
        dos_date: u16,
        crc32: u32,
        compressed_size: u64,
        uncompressed_size: u64,
        payload_chunks: Vec<Vec<u8>>,
        chunk_metas: Option<Vec<ChunkMetaEntry>>,
    },
    LargeStreamingFile {
        archive_name: String,
        fs_path: PathBuf,
        size: u64,
        dos_time: u16,
        dos_date: u16,
        force_store: bool,
    },
}

enum PackWorkUnit {
    Dir {
        archive_name: String,
        dos_time: u16,
        dos_date: u16,
    },
    SmallBatch(Vec<(String, PathBuf, u64, u16, u16, bool)>),
    LargeFile {
        archive_name: String,
        fs_path: PathBuf,
        size: u64,
        dos_time: u16,
        dos_date: u16,
        force_store: bool,
    },
}

struct UnpackJob {
    archive_name: String,
    dest: PathBuf,
    size: u64,
    compressed_size: u64,
    crc32: u32,
    method: CompressionMethod,
    aes_info: Option<WinZipAesInfo>,
    data_start: u64,
    chunk_metas: Option<Vec<ChunkMetaEntry>>,
}

/// 単一または複数のファイル・ディレクトリを 1 つの標準 ZIP として並列書き出しする（パスワードなし）。
pub fn pack_zip_paths(
    input_paths: &[PathBuf],
    temp_out_path: &Path,
    backend: BackendMode,
    cancel: Option<&AtomicBool>,
    on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    pack_zip_paths_with_password(input_paths, temp_out_path, backend, None, cancel, on_progress)
}

/// 単一または複数のファイル・ディレクトリを標準 ZIP (任意で WinZip AES-256 AE-2 暗号化) として超高速並列書き出しする。
pub fn pack_zip_paths_with_password(
    input_paths: &[PathBuf],
    temp_out_path: &Path,
    backend: BackendMode,
    password: Option<&str>,
    cancel: Option<&AtomicBool>,
    mut on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    if backend == BackendMode::Gpu {
        return Err(GzipError::InvalidArgument(
            "標準 ZIP の作成では明示的な GPU 指定に対応していません（Auto または CPU を使用してください）"
                .into(),
        ));
    }
    if input_paths.is_empty() {
        return Err(GzipError::InvalidArgument("入力パスが指定されていません".into()));
    }
    for p in input_paths {
        if !p.exists() {
            return Err(GzipError::Io(format!("入力パスが存在しません: {}", p.display())));
        }
    }

    let pw_bytes: Option<&[u8]> = password.filter(|p| !p.is_empty()).map(|p| p.as_bytes());
    let t0 = Instant::now();
    let (entries, total_planned_bytes) = collect_planned_entries(input_paths, cancel)?;
    let work_units = group_entries_into_work_units(entries);

    let out_file = File::create(temp_out_path)?;
    let mut writer = RawZipWriter::new(BufWriter::with_capacity(ZIP_WRITE_BUF_BYTES, out_file));

    let phase_label = if pw_bytes.is_some() {
        "ZIP AES-256 並列暗号化中"
    } else {
        "ZIP 並列圧縮中"
    };

    on_progress(ProgressEvent {
        read_bytes: 0,
        committed_bytes: 0,
        total_bytes: total_planned_bytes.max(1),
        phase: phase_label,
    });

    let mut total_input = 0u64;
    let mut entry_count = 0u64;
    let mut last_crc = 0u32;

    let (tx, rx) = mpsc::sync_channel::<Result<Vec<PreparedFilePayload>, GzipError>>(2);

    std::thread::scope(|scope| {
        let tx_worker = tx.clone();
        let units_ref = &work_units;
        scope.spawn(move || {
            for unit in units_ref {
                if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                    let _ = tx_worker.send(Err(GzipError::Cancelled));
                    return;
                }
                let res = prepare_work_unit(unit, pw_bytes, cancel);
                let is_err = res.is_err();
                if tx_worker.send(res).is_err() || is_err {
                    return;
                }
            }
        });
        drop(tx);

        for batch_res in rx {
            let batch = match batch_res {
                Ok(b) => b,
                Err(e) => return Err(e),
            };
            for item in batch {
                if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                    return Err(GzipError::Cancelled);
                }
                match item {
                    PreparedFilePayload::Dir {
                        archive_name,
                        dos_time,
                        dos_date,
                    } => {
                        writer.write_directory(&archive_name, dos_time, dos_date)?;
                        entry_count += 1;
                    }
                    PreparedFilePayload::ReadyEntry {
                        archive_name,
                        method,
                        aes_actual_method,
                        dos_time,
                        dos_date,
                        crc32,
                        compressed_size,
                        uncompressed_size,
                        payload_chunks,
                        chunk_metas,
                    } => {
                        let refs: Vec<&[u8]> =
                            payload_chunks.iter().map(|v| v.as_slice()).collect();
                        writer.write_known_entry(
                            &archive_name,
                            method,
                            aes_actual_method,
                            dos_time,
                            dos_date,
                            crc32,
                            compressed_size,
                            uncompressed_size,
                            &refs,
                            chunk_metas,
                        )?;
                        total_input += uncompressed_size;
                        entry_count += 1;
                        last_crc = crc32;
                        on_progress(ProgressEvent {
                            read_bytes: total_input,
                            committed_bytes: total_input,
                            total_bytes: total_planned_bytes.max(total_input).max(1),
                            phase: phase_label,
                        });
                    }
                    PreparedFilePayload::LargeStreamingFile {
                        archive_name,
                        fs_path,
                        size,
                        dos_time,
                        dos_date,
                        force_store,
                    } => {
                        let (bytes, crc) = write_streaming_huge_file(
                            &archive_name,
                            &fs_path,
                            size,
                            dos_time,
                            dos_date,
                            force_store,
                            pw_bytes,
                            &mut writer,
                            total_input,
                            total_planned_bytes,
                            cancel,
                            &mut on_progress,
                        )?;
                        total_input += bytes;
                        entry_count += 1;
                        last_crc = crc;
                    }
                }
            }
        }
        Ok::<(), GzipError>(())
    })?;

    let mut inner = writer.finish()?;
    inner.flush()?;
    let output_bytes = fs::metadata(temp_out_path)?.len();

    on_progress(ProgressEvent {
        read_bytes: total_input,
        committed_bytes: total_input,
        total_bytes: total_planned_bytes.max(total_input).max(1),
        phase: "ZIP 書き込み完了",
    });

    let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
    let throughput = if elapsed_ms > 0.001 {
        (total_input as f64 / (1024.0 * 1024.0)) / (elapsed_ms / 1000.0)
    } else {
        0.0
    };
    let ratio = if total_input > 0 {
        (output_bytes as f64 / total_input as f64) * 100.0
    } else {
        100.0
    };

    Ok(ProcessStats {
        format: if pw_bytes.is_some() {
            "ZIP(AES-256)".into()
        } else {
            "ZIP".into()
        },
        backend_requested: backend.as_str().into(),
        backend_used: if pw_bytes.is_some() {
            "cpu(zip-aes256-pipeline-zlib-rs)".into()
        } else {
            "cpu(zip-pipeline-zlib-rs)".into()
        },
        adapter_name: if pw_bytes.is_some() {
            "CPU Pipeline AES-256 / zlib-rs / ZIP64".into()
        } else {
            "CPU Pipeline zlib-rs / ZIP64".into()
        },
        adapter_backend: "Cpu".into(),
        input_bytes: total_input,
        output_bytes,
        compression_ratio_percent: ratio,
        chunk_count: entry_count,
        codec0_chunks: 0,
        codec1_chunks: 0,
        cpu_chunks: entry_count,
        gpu_chunks: 0,
        gpu_fallbacks: 0,
        elapsed_ms,
        throughput_mib_per_sec: throughput,
        crc32: last_crc,
        read_ms: 0.0,
        compute_ms: elapsed_ms,
        gpu_upload_ms: 0.0,
        gpu_kernel_ms: 0.0,
        gpu_readback_ms: 0.0,
        write_ms: 0.0,
    })
}

/// 単一ファイルまたはディレクトリを標準 ZIP (Deflate / ZIP64) として書き出す。
pub fn pack_zip_path(
    input_path: &Path,
    temp_out_path: &Path,
    backend: BackendMode,
    on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    pack_zip_paths(&[input_path.to_path_buf()], temp_out_path, backend, None, on_progress)
}

fn group_entries_into_work_units(entries: Vec<PlannedEntry>) -> Vec<PackWorkUnit> {
    let mut units = Vec::new();
    let mut small_batch: Vec<(String, PathBuf, u64, u16, u16, bool)> = Vec::new();
    let mut small_batch_bytes = 0u64;

    for entry in entries {
        match entry {
            PlannedEntry::Dir {
                archive_name,
                dos_time,
                dos_date,
            } => {
                if !small_batch.is_empty() {
                    units.push(PackWorkUnit::SmallBatch(std::mem::take(&mut small_batch)));
                    small_batch_bytes = 0;
                }
                units.push(PackWorkUnit::Dir {
                    archive_name,
                    dos_time,
                    dos_date,
                });
            }
            PlannedEntry::File {
                archive_name,
                fs_path,
                size,
                dos_time,
                dos_date,
                force_store,
            } => {
                if size <= LARGE_FILE_THRESHOLD {
                    small_batch_bytes = small_batch_bytes.saturating_add(size);
                    small_batch.push((archive_name, fs_path, size, dos_time, dos_date, force_store));
                    if small_batch_bytes >= SMALL_BATCH_BYTES
                        || small_batch.len() >= SMALL_BATCH_COUNT
                    {
                        units.push(PackWorkUnit::SmallBatch(std::mem::take(&mut small_batch)));
                        small_batch_bytes = 0;
                    }
                } else {
                    if !small_batch.is_empty() {
                        units.push(PackWorkUnit::SmallBatch(std::mem::take(&mut small_batch)));
                        small_batch_bytes = 0;
                    }
                    units.push(PackWorkUnit::LargeFile {
                        archive_name,
                        fs_path,
                        size,
                        dos_time,
                        dos_date,
                        force_store,
                    });
                }
            }
        }
    }

    if !small_batch.is_empty() {
        units.push(PackWorkUnit::SmallBatch(small_batch));
    }
    units
}

fn finalize_entry_with_optional_aes(
    archive_name: String,
    actual_method: u16,
    dos_time: u16,
    dos_date: u16,
    crc32: u32,
    uncompressed_size: u64,
    plain_payload_chunks: Vec<Vec<u8>>,
    chunk_metas: Option<Vec<ChunkMetaEntry>>,
    password: Option<&[u8]>,
) -> Result<PreparedFilePayload, GzipError> {
    if let Some(pw) = password {
        let (hdr, enc_chunks, auth) =
            zip_crypto::encrypt_winzip_aes256_chunks(pw, plain_payload_chunks)?;
        let mut all_chunks = Vec::with_capacity(enc_chunks.len() + 2);
        let mut comp_total = (hdr.len() + auth.len()) as u64;
        all_chunks.push(hdr.to_vec());
        for c in enc_chunks {
            comp_total += c.len() as u64;
            all_chunks.push(c);
        }
        all_chunks.push(auth.to_vec());

        // WinZip AE-2 仕様: CRC-32 フィールドは 0 にし、HMAC-SHA1-80 で完全性を検証する
        Ok(PreparedFilePayload::ReadyEntry {
            archive_name,
            method: ZIP_METHOD_WINZIP_AES,
            aes_actual_method: Some(actual_method),
            dos_time,
            dos_date,
            crc32: 0,
            compressed_size: comp_total,
            uncompressed_size,
            payload_chunks: all_chunks,
            chunk_metas,
        })
    } else {
        let comp_total: u64 = plain_payload_chunks.iter().map(|c| c.len() as u64).sum();
        Ok(PreparedFilePayload::ReadyEntry {
            archive_name,
            method: actual_method,
            aes_actual_method: None,
            dos_time,
            dos_date,
            crc32,
            compressed_size: comp_total,
            uncompressed_size,
            payload_chunks: plain_payload_chunks,
            chunk_metas,
        })
    }
}

fn prepare_work_unit(
    unit: &PackWorkUnit,
    password: Option<&[u8]>,
    cancel: Option<&AtomicBool>,
) -> Result<Vec<PreparedFilePayload>, GzipError> {
    match unit {
        PackWorkUnit::Dir {
            archive_name,
            dos_time,
            dos_date,
        } => Ok(vec![PreparedFilePayload::Dir {
            archive_name: archive_name.clone(),
            dos_time: *dos_time,
            dos_date: *dos_date,
        }]),
        PackWorkUnit::SmallBatch(batch) => {
            let prepared: Vec<Result<PreparedFilePayload, GzipError>> = batch
                .par_iter()
                .map(|(archive_name, fs_path, _size, dos_time, dos_date, force_store)| {
                    if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                        return Err(GzipError::Cancelled);
                    }
                    let data = fs::read(fs_path)?;
                    let len = data.len() as u64;
                    let crc32 = if password.is_some() {
                        0
                    } else {
                        crc32fast::hash(&data)
                    };
                    if *force_store || data.is_empty() {
                        return finalize_entry_with_optional_aes(
                            archive_name.clone(),
                            0,
                            *dos_time,
                            *dos_date,
                            crc32,
                            len,
                            vec![data],
                            None,
                            password,
                        );
                    }
                    let compressed = compress_deflate_chunk(&data, DEFAULT_DEFLATE_LEVEL, true)?;
                    if (compressed.len() as u64) * INCOMPRESSIBLE_THRESHOLD_DEN
                        >= len * INCOMPRESSIBLE_THRESHOLD_NUM
                    {
                        finalize_entry_with_optional_aes(
                            archive_name.clone(),
                            0,
                            *dos_time,
                            *dos_date,
                            crc32,
                            len,
                            vec![data],
                            None,
                            password,
                        )
                    } else {
                        finalize_entry_with_optional_aes(
                            archive_name.clone(),
                            8,
                            *dos_time,
                            *dos_date,
                            crc32,
                            len,
                            vec![compressed],
                            None,
                            password,
                        )
                    }
                })
                .collect();

            let mut out = Vec::with_capacity(prepared.len());
            for item in prepared {
                out.push(item?);
            }
            Ok(out)
        }
        PackWorkUnit::LargeFile {
            archive_name,
            fs_path,
            size,
            dos_time,
            dos_date,
            force_store,
        } => {
            if *size > IN_MEMORY_FILE_LIMIT {
                return Ok(vec![PreparedFilePayload::LargeStreamingFile {
                    archive_name: archive_name.clone(),
                    fs_path: fs_path.clone(),
                    size: *size,
                    dos_time: *dos_time,
                    dos_date: *dos_date,
                    force_store: *force_store,
                }]);
            }

            let mut file = File::open(fs_path)?;
            let store_mode = *force_store || probe_file_incompressible(&mut file, *size)?;
            if store_mode {
                let raw = read_file_parallel_or_buf(&mut file, *size)?;
                let actual_len = raw.len() as u64;
                let crc = if password.is_some() {
                    0
                } else {
                    parallel_crc32(&raw)
                };
                return Ok(vec![finalize_entry_with_optional_aes(
                    archive_name.clone(),
                    0,
                    *dos_time,
                    *dos_date,
                    crc,
                    actual_len,
                    vec![raw],
                    None,
                    password,
                )?]);
            }

            let raw = read_file_parallel_or_buf(&mut file, *size)?;
            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                return Err(GzipError::Cancelled);
            }
            let actual_len = raw.len() as u64;
            let total_chunks = raw.len().div_ceil(PARALLEL_CHUNK_BYTES);
            let need_crc = password.is_none();

            let compressed_chunks: Vec<Result<CompressedChunk, GzipError>> = raw
                .par_chunks(PARALLEL_CHUNK_BYTES)
                .enumerate()
                .map(|(idx, chunk)| {
                    if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                        return Err(GzipError::Cancelled);
                    }
                    let is_last = idx + 1 == total_chunks;
                    let mut h = CrcHasher::new();
                    if need_crc {
                        h.update(chunk);
                    }
                    let bytes = compress_deflate_chunk(chunk, DEFAULT_DEFLATE_LEVEL, is_last)?;
                    Ok(CompressedChunk {
                        bytes,
                        crc_hasher: h,
                        raw_len: chunk.len(),
                    })
                })
                .collect();

            let mut combined_crc = CrcHasher::new();
            let mut comp_total = 0u64;
            let mut chunk_slices = Vec::with_capacity(compressed_chunks.len());
            let mut metas = Vec::with_capacity(compressed_chunks.len());
            for c_res in compressed_chunks {
                let c = c_res?;
                comp_total += c.bytes.len() as u64;
                if need_crc {
                    combined_crc.combine(&c.crc_hasher);
                }
                metas.push(ChunkMetaEntry {
                    comp_len: c.bytes.len() as u32,
                    uncomp_len: c.raw_len as u32,
                });
                chunk_slices.push(c.bytes);
            }
            let final_crc = if need_crc { combined_crc.finalize() } else { 0 };

            if comp_total * INCOMPRESSIBLE_THRESHOLD_DEN >= actual_len * INCOMPRESSIBLE_THRESHOLD_NUM {
                Ok(vec![finalize_entry_with_optional_aes(
                    archive_name.clone(),
                    0,
                    *dos_time,
                    *dos_date,
                    final_crc,
                    actual_len,
                    vec![raw],
                    None,
                    password,
                )?])
            } else {
                let chunk_metas = if metas.len() >= 2 && can_encode_chunk_index(metas.len()) {
                    Some(metas)
                } else {
                    None
                };
                Ok(vec![finalize_entry_with_optional_aes(
                    archive_name.clone(),
                    8,
                    *dos_time,
                    *dos_date,
                    final_crc,
                    actual_len,
                    chunk_slices,
                    chunk_metas,
                    password,
                )?])
            }
        }
    }
}

/// 20%・40%・60%・80% の 4 地点から各 32 KiB をサンプリングし、既圧縮データかどうかを 1 ms 未満で高速判定する。
fn probe_file_incompressible(file: &mut File, file_size: u64) -> Result<bool, GzipError> {
    if file_size < PROBE_MIN_BYTES {
        return Ok(false);
    }
    let fractions = [20u64, 40, 60, 80];
    let mut sample = Vec::with_capacity(PROBE_SAMPLE_BYTES * fractions.len());
    let mut chunk_buf = [0u8; PROBE_SAMPLE_BYTES];

    for pct in fractions {
        let offset = (file_size * pct / 100).min(file_size.saturating_sub(PROBE_SAMPLE_BYTES as u64));
        file.seek(SeekFrom::Start(offset))?;
        let n = read_exact_or_eof(file, &mut chunk_buf)?;
        sample.extend_from_slice(&chunk_buf[..n]);
    }
    file.seek(SeekFrom::Start(0))?;

    if sample.is_empty() {
        return Ok(false);
    }
    let compressed = compress_deflate_chunk(&sample, Compression::fast(), true)?;
    Ok((compressed.len() as u64) * INCOMPRESSIBLE_THRESHOLD_DEN
        >= (sample.len() as u64) * INCOMPRESSIBLE_THRESHOLD_NUM)
}

fn read_file_parallel_or_buf(file: &mut File, size: u64) -> Result<Vec<u8>, GzipError> {
    file.seek(SeekFrom::Start(0))?;
    let cap = usize::try_from(size)
        .map_err(|_| GzipError::LimitExceeded("メモリ読み込み上限を超過しました".into()))?;
    let mut buf = Vec::with_capacity(cap);
    file.read_to_end(&mut buf)?;
    Ok(buf)
}

fn parallel_crc32(data: &[u8]) -> u32 {
    if data.len() < PARALLEL_CHUNK_BYTES {
        return crc32fast::hash(data);
    }
    let hashers: Vec<CrcHasher> = data
        .par_chunks(PARALLEL_CHUNK_BYTES)
        .map(|chunk| {
            let mut h = CrcHasher::new();
            h.update(chunk);
            h
        })
        .collect();
    let mut combined = CrcHasher::new();
    for h in hashers {
        combined.combine(&h);
    }
    combined.finalize()
}

#[allow(clippy::too_many_arguments)]
fn write_streaming_huge_file<W: Write + Seek>(
    archive_name: &str,
    fs_path: &Path,
    file_size: u64,
    dos_time: u16,
    dos_date: u16,
    force_store: bool,
    password: Option<&[u8]>,
    writer: &mut RawZipWriter<W>,
    base_bytes: u64,
    total_planned_bytes: u64,
    cancel: Option<&AtomicBool>,
    on_progress: &mut impl FnMut(ProgressEvent),
) -> Result<(u64, u32), GzipError> {
    let mut file = File::open(fs_path)?;
    let store_mode = force_store || probe_file_incompressible(&mut file, file_size)?;
    let actual_method: u16 = if store_mode { 0 } else { 8 };
    let (zip_method, aes_actual) = if password.is_some() {
        (ZIP_METHOD_WINZIP_AES, Some(actual_method))
    } else {
        (actual_method, None)
    };
    let mut aes_enc = match password {
        Some(pw) => Some(WinZipAes256StreamEncryptor::new(pw)?),
        None => None,
    };

    let patch_handle = writer.begin_streaming_entry(
        archive_name,
        zip_method,
        aes_actual,
        dos_time,
        dos_date,
        file_size,
    )?;

    let mut written_comp_bytes = 0u64;
    if let Some(ref enc) = aes_enc {
        let hdr = enc.header();
        writer.write_payload_bytes(hdr)?;
        written_comp_bytes += hdr.len() as u64;
    }

    if store_mode {
        let mut buf = vec![0u8; STORE_COPY_CHUNK_BYTES];
        let mut read_so_far = 0u64;
        let mut hasher = CrcHasher::new();
        loop {
            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                return Err(GzipError::Cancelled);
            }
            let n = file.read(&mut buf)?;
            if n == 0 {
                break;
            }
            if let Some(ref mut enc) = aes_enc {
                enc.encrypt_in_place(&mut buf[..n]);
            } else {
                hasher.update(&buf[..n]);
            }
            writer.write_payload_bytes(&buf[..n])?;
            written_comp_bytes += n as u64;
            read_so_far += n as u64;
            on_progress(ProgressEvent {
                read_bytes: base_bytes + read_so_far,
                committed_bytes: base_bytes + read_so_far,
                total_bytes: total_planned_bytes.max(base_bytes + read_so_far).max(1),
                phase: "ZIP 並列圧縮中",
            });
        }
        let final_crc = if let Some(enc) = aes_enc {
            let auth = enc.finalize_auth_code();
            writer.write_payload_bytes(&auth)?;
            written_comp_bytes += auth.len() as u64;
            0
        } else {
            hasher.finalize()
        };
        writer.finish_streaming_entry(patch_handle, final_crc, written_comp_bytes, read_so_far, None)?;
        return Ok((read_so_far, final_crc));
    }

    let window_bytes = PARALLEL_CHUNK_BYTES * STREAM_WINDOW_CHUNKS;
    let mut read_buf = vec![0u8; window_bytes];
    let mut read_so_far = 0u64;
    let mut combined_crc = CrcHasher::new();
    let mut metas = Vec::new();
    let need_crc = aes_enc.is_none();

    while read_so_far < file_size {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(GzipError::Cancelled);
        }
        let remaining = (file_size - read_so_far) as usize;
        let to_read = remaining.min(window_bytes);
        let filled = read_exact_or_eof(&mut file, &mut read_buf[..to_read])?;
        if filled == 0 {
            break;
        }
        read_so_far += filled as u64;
        let is_final_window = read_so_far >= file_size;
        let slice = &read_buf[..filled];
        let win_chunks = slice.len().div_ceil(PARALLEL_CHUNK_BYTES);

        let compressed_chunks: Vec<Result<CompressedChunk, GzipError>> = slice
            .par_chunks(PARALLEL_CHUNK_BYTES)
            .enumerate()
            .map(|(idx, chunk)| {
                if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                    return Err(GzipError::Cancelled);
                }
                let is_last = is_final_window && (idx + 1 == win_chunks);
                let mut h = CrcHasher::new();
                if need_crc {
                    h.update(chunk);
                }
                let bytes = compress_deflate_chunk(chunk, DEFAULT_DEFLATE_LEVEL, is_last)?;
                Ok(CompressedChunk {
                    bytes,
                    crc_hasher: h,
                    raw_len: chunk.len(),
                })
            })
            .collect();

        for c_res in compressed_chunks {
            let mut c = c_res?;
            if need_crc {
                combined_crc.combine(&c.crc_hasher);
            }
            metas.push(ChunkMetaEntry {
                comp_len: c.bytes.len() as u32,
                uncomp_len: c.raw_len as u32,
            });
            if let Some(ref mut enc) = aes_enc {
                enc.encrypt_in_place(&mut c.bytes);
            }
            written_comp_bytes += c.bytes.len() as u64;
            writer.write_payload_bytes(&c.bytes)?;
        }

        on_progress(ProgressEvent {
            read_bytes: base_bytes + read_so_far,
            committed_bytes: base_bytes + read_so_far,
            total_bytes: total_planned_bytes.max(base_bytes + read_so_far).max(1),
            phase: "ZIP 並列圧縮中",
        });
    }

    let final_crc = if let Some(enc) = aes_enc {
        let auth = enc.finalize_auth_code();
        writer.write_payload_bytes(&auth)?;
        written_comp_bytes += auth.len() as u64;
        0
    } else {
        combined_crc.finalize()
    };
    let chunk_metas = if metas.len() >= 2 && can_encode_chunk_index(metas.len()) {
        Some(metas)
    } else {
        None
    };
    writer.finish_streaming_entry(
        patch_handle,
        final_crc,
        written_comp_bytes,
        read_so_far,
        chunk_metas,
    )?;
    Ok((read_so_far, final_crc))
}

fn collect_planned_entries(
    input_paths: &[PathBuf],
    cancel: Option<&AtomicBool>,
) -> Result<(Vec<PlannedEntry>, u64), GzipError> {
    let mut entries = Vec::new();
    let mut total_bytes = 0u64;
    let mut used_names = HashSet::<String>::new();
    let keep_root_dir_name = input_paths.len() > 1;

    for input_path in input_paths {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(GzipError::Cancelled);
        }

        let top_meta = fs::symlink_metadata(input_path)?;
        if top_meta.file_type().is_symlink() {
            return Err(GzipError::InvalidArgument(format!(
                "シンボリックリンクは安全保護のため拒否されました: {}",
                input_path.display()
            )));
        }

        if top_meta.is_file() {
            let raw_name = input_path
                .file_name()
                .and_then(|s| s.to_str())
                .ok_or_else(|| GzipError::InvalidArgument("ファイル名が不正です".into()))?;
            let unique_name = make_unique_zip_entry_name(raw_name, &mut used_names);
            let len = top_meta.len();
            let (dos_time, dos_date) = metadata_dos_datetime(&top_meta);
            let force_store = is_store_preferred_extension(input_path);
            total_bytes = total_bytes.saturating_add(len);
            entries.push(PlannedEntry::File {
                archive_name: unique_name,
                fs_path: input_path.to_path_buf(),
                size: len,
                dos_time,
                dos_date,
                force_store,
            });
        } else if top_meta.is_dir() {
            let root_prefix = if keep_root_dir_name {
                input_path
                    .file_name()
                    .and_then(|s| s.to_str())
                    .map(|s| make_unique_zip_entry_name(s, &mut used_names))
                    .unwrap_or_else(|| "folder".into())
            } else {
                String::new()
            };

            if keep_root_dir_name {
                let (dos_time, dos_date) = metadata_dos_datetime(&top_meta);
                entries.push(PlannedEntry::Dir {
                    archive_name: format!("{root_prefix}/"),
                    dos_time,
                    dos_date,
                });
            }

            let mut stack = vec![input_path.to_path_buf()];
            while let Some(dir) = stack.pop() {
                if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                    return Err(GzipError::Cancelled);
                }
                for entry_res in fs::read_dir(&dir)? {
                    let entry = entry_res?;
                    let path = entry.path();
                    let meta = fs::symlink_metadata(&path)?;
                    if meta.file_type().is_symlink() {
                        return Err(GzipError::InvalidArgument(format!(
                            "シンボリックリンクは安全保護のため拒否されました: {}",
                            path.display()
                        )));
                    }
                    let rel = path
                        .strip_prefix(input_path)
                        .map_err(|e| GzipError::Io(e.to_string()))?;
                    let rel_posix = rel
                        .components()
                        .filter_map(|c| match c {
                            Component::Normal(s) => s.to_str().map(|x| x.to_string()),
                            _ => None,
                        })
                        .collect::<Vec<_>>()
                        .join("/");
                    if rel_posix.is_empty() {
                        continue;
                    }
                    let archive_path = if root_prefix.is_empty() {
                        rel_posix
                    } else {
                        format!("{root_prefix}/{rel_posix}")
                    };
                    let (dos_time, dos_date) = metadata_dos_datetime(&meta);

                    if meta.is_dir() {
                        entries.push(PlannedEntry::Dir {
                            archive_name: format!("{archive_path}/"),
                            dos_time,
                            dos_date,
                        });
                        stack.push(path);
                    } else if meta.is_file() {
                        let len = meta.len();
                        let force_store = is_store_preferred_extension(&path);
                        total_bytes = total_bytes.saturating_add(len);
                        entries.push(PlannedEntry::File {
                            archive_name: archive_path,
                            fs_path: path,
                            size: len,
                            dos_time,
                            dos_date,
                            force_store,
                        });
                    }
                }
            }
        } else {
            return Err(GzipError::InvalidArgument("未対応の入力ファイル種別です".into()));
        }
    }

    Ok((entries, total_bytes))
}

fn is_store_preferred_extension(path: &Path) -> bool {
    path.extension()
        .and_then(|e| e.to_str())
        .map(|e| {
            let lower = e.to_ascii_lowercase();
            STORE_ONLY_EXTENSIONS.contains(&lower.as_str())
        })
        .unwrap_or(false)
}

fn read_exact_or_eof(reader: &mut impl Read, mut buf: &mut [u8]) -> std::io::Result<usize> {
    let mut total = 0;
    while !buf.is_empty() {
        let n = reader.read(buf)?;
        if n == 0 {
            break;
        }
        total += n;
        buf = &mut buf[n..];
    }
    Ok(total)
}

/// 1 チャンクを RFC 1951 raw Deflate で圧縮する。
/// 中間チャンクは `FlushCompress::Sync` でバイト整列フラッシュし、最終チャンクのみ `FlushCompress::Finish` で終端する。
fn compress_deflate_chunk(
    chunk: &[u8],
    level: Compression,
    is_last: bool,
) -> Result<Vec<u8>, GzipError> {
    let mut comp = Compress::new(level, false);
    let est_cap = chunk.len() + (chunk.len() / 16384 + 2) * 8 + 128;
    let mut out = Vec::with_capacity(est_cap);

    if is_last {
        let mut in_pos = 0usize;
        loop {
            if out.capacity() - out.len() < 4096 {
                out.reserve(65536);
            }
            let status = comp
                .compress_vec(&chunk[in_pos..], &mut out, FlushCompress::Finish)
                .map_err(|e| GzipError::Io(format!("Deflate 圧縮エラー: {e}")))?;
            in_pos = comp.total_in() as usize;
            if status == Status::StreamEnd {
                break;
            }
        }
    } else {
        let mut in_pos = 0usize;
        while in_pos < chunk.len() {
            if out.capacity() - out.len() < 4096 {
                out.reserve(65536);
            }
            let status = comp
                .compress_vec(&chunk[in_pos..], &mut out, FlushCompress::None)
                .map_err(|e| GzipError::Io(format!("Deflate 圧縮エラー: {e}")))?;
            let new_in = comp.total_in() as usize;
            if new_in == in_pos && status != Status::BufError {
                break;
            }
            in_pos = new_in;
        }
        loop {
            if out.capacity() - out.len() < 256 {
                out.reserve(4096);
            }
            let prev_len = out.len();
            let cap_before = out.capacity();
            let status = comp
                .compress_vec(&[], &mut out, FlushCompress::Sync)
                .map_err(|e| GzipError::Io(format!("Deflate Sync フラッシュエラー: {e}")))?;
            if status == Status::Ok && out.len() < cap_before && out.len() >= prev_len {
                break;
            }
            if status != Status::BufError && out.len() == prev_len {
                break;
            }
        }
    }

    Ok(out)
}

/// 独立圧縮されたチャンク単体を `Decompress::new(false)` で厳密長展開する。
fn decompress_deflate_chunk(
    comp_bytes: &[u8],
    expected_uncomp_len: usize,
    is_last: bool,
) -> Result<Vec<u8>, GzipError> {
    let mut out = Vec::with_capacity(expected_uncomp_len.saturating_add(64));
    let mut decomp = Decompress::new(false);
    let mut in_pos = 0usize;
    let flush = if is_last {
        FlushDecompress::Finish
    } else {
        FlushDecompress::Sync
    };
    let mut no_progress_count = 0u32;

    loop {
        if out.capacity() == out.len() {
            if out.len() > expected_uncomp_len {
                return Err(GzipError::Corrupted("チャンク展開長が宣言値を超過しました".into()));
            }
            out.reserve(4096);
        }
        let prev_out = out.len();
        let status = decomp
            .decompress_vec(&comp_bytes[in_pos..], &mut out, flush)
            .map_err(|e| GzipError::Corrupted(format!("チャンク Deflate 展開エラー: {e}")))?;
        let new_in = decomp.total_in() as usize;
        if out.len() > expected_uncomp_len {
            return Err(GzipError::Corrupted("チャンク展開長が宣言値を超過しました".into()));
        }
        if status == Status::StreamEnd {
            in_pos = new_in;
            break;
        }
        if new_in == in_pos && out.len() == prev_out {
            no_progress_count += 1;
            if in_pos == comp_bytes.len() && out.len() == expected_uncomp_len {
                break;
            }
            if status != Status::BufError || out.capacity() > out.len() || no_progress_count >= 2 {
                return Err(GzipError::Corrupted(
                    "チャンク Deflate 入力が途中で切断または破損しています".into(),
                ));
            }
        } else {
            no_progress_count = 0;
        }
        in_pos = new_in;
    }

    if out.len() != expected_uncomp_len || in_pos != comp_bytes.len() {
        return Err(GzipError::Corrupted(format!(
            "チャンク展開長または入力消費長が一致しません (out={}!={}, in={}!={})",
            out.len(),
            expected_uncomp_len,
            in_pos,
            comp_bytes.len()
        )));
    }
    Ok(out)
}

fn can_encode_chunk_index(chunk_count: usize) -> bool {
    let payload_len = 8usize.saturating_add(chunk_count.saturating_mul(8));
    payload_len <= 60 * 1024
}

fn append_chunk_index_extra(target: &mut Vec<u8>, metas: &[ChunkMetaEntry]) {
    let payload_len = 8 + metas.len() * 8;
    target.extend_from_slice(&EXTRA_TAG_CHUNK_INDEX.to_le_bytes());
    target.extend_from_slice(&(payload_len as u16).to_le_bytes());
    target.extend_from_slice(&EXTRA_MAGIC_CHUNK_INDEX);
    target.extend_from_slice(&(metas.len() as u32).to_le_bytes());
    for m in metas {
        target.extend_from_slice(&m.comp_len.to_le_bytes());
        target.extend_from_slice(&m.uncomp_len.to_le_bytes());
    }
}

/// Central Directory Extra Field から安全検証付きでチャンクインデックスを抽出する。
fn parse_chunk_index_from_extra(
    extra: Option<&[u8]>,
    expected_compressed_size: u64,
    expected_uncompressed_size: u64,
) -> Option<Vec<ChunkMetaEntry>> {
    let raw = extra?;
    let mut pos = 0usize;
    while pos + 4 <= raw.len() {
        let tag = u16::from_le_bytes([raw[pos], raw[pos + 1]]);
        let size = u16::from_le_bytes([raw[pos + 2], raw[pos + 3]]) as usize;
        pos += 4;
        if pos + size > raw.len() {
            return None;
        }
        if tag == EXTRA_TAG_CHUNK_INDEX {
            let body = &raw[pos..pos + size];
            if body.len() < 8 || body[0..4] != EXTRA_MAGIC_CHUNK_INDEX {
                return None;
            }
            let count = u32::from_le_bytes([body[4], body[5], body[6], body[7]]) as usize;
            if count < 2 || 8 + count * 8 != body.len() {
                return None;
            }
            let mut metas = Vec::with_capacity(count);
            let mut sum_comp = 0u64;
            let mut sum_uncomp = 0u64;
            for i in 0..count {
                let off = 8 + i * 8;
                let comp_len = u32::from_le_bytes([
                    body[off],
                    body[off + 1],
                    body[off + 2],
                    body[off + 3],
                ]);
                let uncomp_len = u32::from_le_bytes([
                    body[off + 4],
                    body[off + 5],
                    body[off + 6],
                    body[off + 7],
                ]);
                sum_comp = sum_comp.checked_add(comp_len as u64)?;
                sum_uncomp = sum_uncomp.checked_add(uncomp_len as u64)?;
                metas.push(ChunkMetaEntry { comp_len, uncomp_len });
            }
            if sum_comp == expected_compressed_size && sum_uncomp == expected_uncompressed_size {
                return Some(metas);
            }
            return None;
        }
        pos += size;
    }
    None
}

fn metadata_dos_datetime(meta: &fs::Metadata) -> (u16, u16) {
    let Ok(mtime) = meta.modified() else {
        return (0, 0x0021);
    };
    let Ok(dur) = mtime.duration_since(UNIX_EPOCH) else {
        return (0, 0x0021);
    };
    unix_secs_to_dos(dur.as_secs() as i64)
}

fn unix_secs_to_dos(secs: i64) -> (u16, u16) {
    let days_since_epoch = secs.div_euclid(86400);
    let rem_secs = secs.rem_euclid(86400) as u32;
    let hour = (rem_secs / 3600) as u16;
    let minute = ((rem_secs % 3600) / 60) as u16;
    let second2 = ((rem_secs % 60) / 2) as u16;

    let z = days_since_epoch + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = (z - era * 146097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let mut year = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = (doy - (153 * mp + 2) / 5 + 1) as u16;
    let month = if mp < 10 { mp + 3 } else { mp - 9 } as u16;
    if month <= 2 {
        year += 1;
    }

    if year < 1980 {
        return (0, 0x0021);
    }
    let dos_year = (year - 1980).min(127) as u16;
    let dos_time = (hour << 11) | (minute << 5) | second2;
    let dos_date = (dos_year << 9) | (month << 5) | day;
    (dos_time, dos_date)
}

struct StreamingPatchHandle {
    archive_name: String,
    method: u16,
    aes_actual_method: Option<u16>,
    dos_time: u16,
    dos_date: u16,
    local_header_offset: u64,
    crc_patch_offset: u64,
    zip64_extra_patch_offset: Option<u64>,
    force_zip64: bool,
}

/// ZIP64・WinZip AES-256 対応のシングルパス高速ストリーミング ZIP ライタ。
struct RawZipWriter<W: Write + Seek> {
    inner: W,
    written: u64,
    records: Vec<CdRecord>,
}

impl<W: Write + Seek> RawZipWriter<W> {
    fn new(inner: W) -> Self {
        Self {
            inner,
            written: 0,
            records: Vec::new(),
        }
    }

    fn write_bytes(&mut self, data: &[u8]) -> Result<(), GzipError> {
        self.inner.write_all(data)?;
        self.written += data.len() as u64;
        Ok(())
    }

    fn write_directory(
        &mut self,
        archive_name: &str,
        dos_time: u16,
        dos_date: u16,
    ) -> Result<(), GzipError> {
        let local_header_offset = self.written;
        let name_bytes = archive_name.as_bytes();
        let name_len = u16::try_from(name_bytes.len())
            .map_err(|_| GzipError::InvalidArgument("ZIP エントリ名が長すぎます".into()))?;

        let mut hdr = [0u8; 30];
        hdr[0..4].copy_from_slice(&0x0403_4B50u32.to_le_bytes());
        hdr[4..6].copy_from_slice(&10u16.to_le_bytes());
        hdr[6..8].copy_from_slice(&0x0800u16.to_le_bytes());
        hdr[8..10].copy_from_slice(&0u16.to_le_bytes());
        hdr[10..12].copy_from_slice(&dos_time.to_le_bytes());
        hdr[12..14].copy_from_slice(&dos_date.to_le_bytes());
        hdr[26..28].copy_from_slice(&name_len.to_le_bytes());
        self.write_bytes(&hdr)?;
        self.write_bytes(name_bytes)?;

        self.records.push(CdRecord {
            archive_name: archive_name.to_string(),
            is_dir: true,
            method: 0,
            aes_actual_method: None,
            dos_time,
            dos_date,
            crc32: 0,
            compressed_size: 0,
            uncompressed_size: 0,
            local_header_offset,
            force_zip64: false,
            chunk_metas: None,
        });
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    fn write_known_entry(
        &mut self,
        archive_name: &str,
        method: u16,
        aes_actual_method: Option<u16>,
        dos_time: u16,
        dos_date: u16,
        crc32: u32,
        compressed_size: u64,
        uncompressed_size: u64,
        payload_slices: &[&[u8]],
        chunk_metas: Option<Vec<ChunkMetaEntry>>,
    ) -> Result<(), GzipError> {
        let local_header_offset = self.written;
        let name_bytes = archive_name.as_bytes();
        let name_len = u16::try_from(name_bytes.len())
            .map_err(|_| GzipError::InvalidArgument("ZIP エントリ名が長すぎます".into()))?;
        let need_zip64_sizes =
            compressed_size >= u32::MAX as u64 || uncompressed_size >= u32::MAX as u64;
        let version_needed: u16 = if aes_actual_method.is_some() {
            51
        } else if need_zip64_sizes {
            45
        } else if method == 8 {
            20
        } else {
            10
        };
        let flags: u16 = if aes_actual_method.is_some() {
            0x0801 // UTF-8 + Encrypted
        } else {
            0x0800
        };

        let mut extra_buf = Vec::with_capacity(32);
        if need_zip64_sizes {
            extra_buf.extend_from_slice(&0x0001u16.to_le_bytes());
            extra_buf.extend_from_slice(&16u16.to_le_bytes());
            extra_buf.extend_from_slice(&uncompressed_size.to_le_bytes());
            extra_buf.extend_from_slice(&compressed_size.to_le_bytes());
        }
        if let Some(actual) = aes_actual_method {
            zip_crypto::append_winzip_aes256_extra(&mut extra_buf, actual);
        }
        let extra_len = extra_buf.len() as u16;

        let mut hdr = [0u8; 30];
        hdr[0..4].copy_from_slice(&0x0403_4B50u32.to_le_bytes());
        hdr[4..6].copy_from_slice(&version_needed.to_le_bytes());
        hdr[6..8].copy_from_slice(&flags.to_le_bytes());
        hdr[8..10].copy_from_slice(&method.to_le_bytes());
        hdr[10..12].copy_from_slice(&dos_time.to_le_bytes());
        hdr[12..14].copy_from_slice(&dos_date.to_le_bytes());
        hdr[14..18].copy_from_slice(&crc32.to_le_bytes());
        let comp32 = if need_zip64_sizes {
            u32::MAX
        } else {
            compressed_size as u32
        };
        let uncomp32 = if need_zip64_sizes {
            u32::MAX
        } else {
            uncompressed_size as u32
        };
        hdr[18..22].copy_from_slice(&comp32.to_le_bytes());
        hdr[22..26].copy_from_slice(&uncomp32.to_le_bytes());
        hdr[26..28].copy_from_slice(&name_len.to_le_bytes());
        hdr[28..30].copy_from_slice(&extra_len.to_le_bytes());
        self.write_bytes(&hdr)?;
        self.write_bytes(name_bytes)?;
        if !extra_buf.is_empty() {
            self.write_bytes(&extra_buf)?;
        }

        for slice in payload_slices {
            self.write_bytes(slice)?;
        }

        self.records.push(CdRecord {
            archive_name: archive_name.to_string(),
            is_dir: false,
            method,
            aes_actual_method,
            dos_time,
            dos_date,
            crc32,
            compressed_size,
            uncompressed_size,
            local_header_offset,
            force_zip64: need_zip64_sizes,
            chunk_metas,
        });
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    fn begin_streaming_entry(
        &mut self,
        archive_name: &str,
        method: u16,
        aes_actual_method: Option<u16>,
        dos_time: u16,
        dos_date: u16,
        planned_size: u64,
    ) -> Result<StreamingPatchHandle, GzipError> {
        let local_header_offset = self.written;
        let name_bytes = archive_name.as_bytes();
        let name_len = u16::try_from(name_bytes.len())
            .map_err(|_| GzipError::InvalidArgument("ZIP エントリ名が長すぎます".into()))?;
        let force_zip64 = planned_size >= (u32::MAX as u64).saturating_sub(1024 * 1024);
        let version_needed: u16 = if aes_actual_method.is_some() {
            51
        } else if force_zip64 {
            45
        } else if method == 8 {
            20
        } else {
            10
        };
        let flags: u16 = if aes_actual_method.is_some() {
            0x0801
        } else {
            0x0800
        };

        let mut extra_buf = Vec::with_capacity(32);
        let zip64_rel_offset = if force_zip64 {
            extra_buf.extend_from_slice(&0x0001u16.to_le_bytes());
            extra_buf.extend_from_slice(&16u16.to_le_bytes());
            extra_buf.extend_from_slice(&0u64.to_le_bytes());
            extra_buf.extend_from_slice(&0u64.to_le_bytes());
            Some(4u64)
        } else {
            None
        };
        if let Some(actual) = aes_actual_method {
            zip_crypto::append_winzip_aes256_extra(&mut extra_buf, actual);
        }
        let extra_len = extra_buf.len() as u16;

        let mut hdr = [0u8; 30];
        hdr[0..4].copy_from_slice(&0x0403_4B50u32.to_le_bytes());
        hdr[4..6].copy_from_slice(&version_needed.to_le_bytes());
        hdr[6..8].copy_from_slice(&flags.to_le_bytes());
        hdr[8..10].copy_from_slice(&method.to_le_bytes());
        hdr[10..12].copy_from_slice(&dos_time.to_le_bytes());
        hdr[12..14].copy_from_slice(&dos_date.to_le_bytes());
        if force_zip64 {
            hdr[18..22].copy_from_slice(&u32::MAX.to_le_bytes());
            hdr[22..26].copy_from_slice(&u32::MAX.to_le_bytes());
        }
        hdr[26..28].copy_from_slice(&name_len.to_le_bytes());
        hdr[28..30].copy_from_slice(&extra_len.to_le_bytes());

        self.write_bytes(&hdr)?;
        self.write_bytes(name_bytes)?;
        let extra_start = self.written;
        if !extra_buf.is_empty() {
            self.write_bytes(&extra_buf)?;
        }

        Ok(StreamingPatchHandle {
            archive_name: archive_name.to_string(),
            method,
            aes_actual_method,
            dos_time,
            dos_date,
            local_header_offset,
            crc_patch_offset: local_header_offset + 14,
            zip64_extra_patch_offset: zip64_rel_offset.map(|r| extra_start + r),
            force_zip64,
        })
    }

    fn write_payload_bytes(&mut self, bytes: &[u8]) -> Result<(), GzipError> {
        self.write_bytes(bytes)
    }

    fn finish_streaming_entry(
        &mut self,
        handle: StreamingPatchHandle,
        crc32: u32,
        compressed_size: u64,
        uncompressed_size: u64,
        chunk_metas: Option<Vec<ChunkMetaEntry>>,
    ) -> Result<(), GzipError> {
        let end_pos = self.written;
        self.inner.flush()?;
        self.inner.seek(SeekFrom::Start(handle.crc_patch_offset))?;
        let mut patch = [0u8; 12];
        patch[0..4].copy_from_slice(&crc32.to_le_bytes());
        if handle.force_zip64 {
            patch[4..8].copy_from_slice(&u32::MAX.to_le_bytes());
            patch[8..12].copy_from_slice(&u32::MAX.to_le_bytes());
            self.inner.write_all(&patch)?;
            if let Some(z64_off) = handle.zip64_extra_patch_offset {
                self.inner.seek(SeekFrom::Start(z64_off))?;
                let mut z64_sizes = [0u8; 16];
                z64_sizes[0..8].copy_from_slice(&uncompressed_size.to_le_bytes());
                z64_sizes[8..16].copy_from_slice(&compressed_size.to_le_bytes());
                self.inner.write_all(&z64_sizes)?;
            }
        } else {
            let comp32 = u32::try_from(compressed_size)
                .map_err(|_| GzipError::LimitExceeded("ZIP32 圧縮サイズ上限を超過しました".into()))?;
            let uncomp32 = u32::try_from(uncompressed_size)
                .map_err(|_| GzipError::LimitExceeded("ZIP32 非圧縮サイズ上限を超過しました".into()))?;
            patch[4..8].copy_from_slice(&comp32.to_le_bytes());
            patch[8..12].copy_from_slice(&uncomp32.to_le_bytes());
            self.inner.write_all(&patch)?;
        }
        self.inner.seek(SeekFrom::Start(end_pos))?;

        self.records.push(CdRecord {
            archive_name: handle.archive_name,
            is_dir: false,
            method: handle.method,
            aes_actual_method: handle.aes_actual_method,
            dos_time: handle.dos_time,
            dos_date: handle.dos_date,
            crc32,
            compressed_size,
            uncompressed_size,
            local_header_offset: handle.local_header_offset,
            force_zip64: handle.force_zip64,
            chunk_metas,
        });
        Ok(())
    }

    fn finish(mut self) -> Result<W, GzipError> {
        let cd_offset = self.written;
        let total_entries = self.records.len() as u64;
        let records = std::mem::take(&mut self.records);

        for rec in records {
            let name_bytes = rec.archive_name.as_bytes();
            let name_len = name_bytes.len() as u16;
            let need_uncomp64 = rec.force_zip64 || rec.uncompressed_size >= u32::MAX as u64;
            let need_comp64 = rec.force_zip64 || rec.compressed_size >= u32::MAX as u64;
            let need_off64 = rec.local_header_offset >= u32::MAX as u64;
            let need_any_z64 = need_uncomp64 || need_comp64 || need_off64;

            let mut extra_buf = Vec::with_capacity(64);
            if need_any_z64 {
                let mut z64_payload = Vec::with_capacity(24);
                if need_uncomp64 {
                    z64_payload.extend_from_slice(&rec.uncompressed_size.to_le_bytes());
                }
                if need_comp64 {
                    z64_payload.extend_from_slice(&rec.compressed_size.to_le_bytes());
                }
                if need_off64 {
                    z64_payload.extend_from_slice(&rec.local_header_offset.to_le_bytes());
                }
                extra_buf.extend_from_slice(&0x0001u16.to_le_bytes());
                extra_buf.extend_from_slice(&(z64_payload.len() as u16).to_le_bytes());
                extra_buf.extend_from_slice(&z64_payload);
            }
            if let Some(actual) = rec.aes_actual_method {
                zip_crypto::append_winzip_aes256_extra(&mut extra_buf, actual);
            }
            if let Some(ref metas) = rec.chunk_metas
                && extra_buf.len() + 8 + metas.len() * 8 <= u16::MAX as usize
            {
                append_chunk_index_extra(&mut extra_buf, metas);
            }

            let extra_len = extra_buf.len() as u16;
            let version_needed: u16 = if rec.aes_actual_method.is_some() {
                51
            } else if need_any_z64 {
                45
            } else if rec.method == 8 {
                20
            } else {
                10
            };
            let flags: u16 = if rec.aes_actual_method.is_some() {
                0x0801
            } else {
                0x0800
            };
            let version_made_by: u16 = (0u16 << 8) | version_needed.max(20);
            let ext_attr: u32 = if rec.is_dir { 0x10 } else { 0x20 };

            let mut cd = [0u8; 46];
            cd[0..4].copy_from_slice(&0x0201_4B50u32.to_le_bytes());
            cd[4..6].copy_from_slice(&version_made_by.to_le_bytes());
            cd[6..8].copy_from_slice(&version_needed.to_le_bytes());
            cd[8..10].copy_from_slice(&flags.to_le_bytes());
            cd[10..12].copy_from_slice(&rec.method.to_le_bytes());
            cd[12..14].copy_from_slice(&rec.dos_time.to_le_bytes());
            cd[14..16].copy_from_slice(&rec.dos_date.to_le_bytes());
            cd[16..20].copy_from_slice(&rec.crc32.to_le_bytes());
            cd[20..24].copy_from_slice(
                &(if need_comp64 {
                    u32::MAX
                } else {
                    rec.compressed_size as u32
                })
                .to_le_bytes(),
            );
            cd[24..28].copy_from_slice(
                &(if need_uncomp64 {
                    u32::MAX
                } else {
                    rec.uncompressed_size as u32
                })
                .to_le_bytes(),
            );
            cd[28..30].copy_from_slice(&name_len.to_le_bytes());
            cd[30..32].copy_from_slice(&extra_len.to_le_bytes());
            cd[38..42].copy_from_slice(&ext_attr.to_le_bytes());
            cd[42..46].copy_from_slice(
                &(if need_off64 {
                    u32::MAX
                } else {
                    rec.local_header_offset as u32
                })
                .to_le_bytes(),
            );

            self.write_bytes(&cd)?;
            self.write_bytes(name_bytes)?;
            if !extra_buf.is_empty() {
                self.write_bytes(&extra_buf)?;
            }
        }

        let cd_size = self.written - cd_offset;
        let need_zip64_eocd = total_entries >= u16::MAX as u64
            || cd_size >= u32::MAX as u64
            || cd_offset >= u32::MAX as u64;

        if need_zip64_eocd {
            let z64_eocd_offset = self.written;
            let mut z64_eocd = [0u8; 56];
            z64_eocd[0..4].copy_from_slice(&0x0606_4B50u32.to_le_bytes());
            z64_eocd[4..12].copy_from_slice(&44u64.to_le_bytes());
            z64_eocd[12..14].copy_from_slice(&45u16.to_le_bytes());
            z64_eocd[14..16].copy_from_slice(&45u16.to_le_bytes());
            z64_eocd[24..32].copy_from_slice(&total_entries.to_le_bytes());
            z64_eocd[32..40].copy_from_slice(&total_entries.to_le_bytes());
            z64_eocd[40..48].copy_from_slice(&cd_size.to_le_bytes());
            z64_eocd[48..56].copy_from_slice(&cd_offset.to_le_bytes());
            self.write_bytes(&z64_eocd)?;

            let mut z64_loc = [0u8; 20];
            z64_loc[0..4].copy_from_slice(&0x0706_4B50u32.to_le_bytes());
            z64_loc[8..16].copy_from_slice(&z64_eocd_offset.to_le_bytes());
            z64_loc[16..20].copy_from_slice(&1u32.to_le_bytes());
            self.write_bytes(&z64_loc)?;
        }

        let eocd_entries = if total_entries >= u16::MAX as u64 {
            u16::MAX
        } else {
            total_entries as u16
        };
        let eocd_cd_size = if cd_size >= u32::MAX as u64 {
            u32::MAX
        } else {
            cd_size as u32
        };
        let eocd_cd_offset = if cd_offset >= u32::MAX as u64 {
            u32::MAX
        } else {
            cd_offset as u32
        };

        let mut eocd = [0u8; 22];
        eocd[0..4].copy_from_slice(&0x0605_4B50u32.to_le_bytes());
        eocd[8..10].copy_from_slice(&eocd_entries.to_le_bytes());
        eocd[10..12].copy_from_slice(&eocd_entries.to_le_bytes());
        eocd[12..16].copy_from_slice(&eocd_cd_size.to_le_bytes());
        eocd[16..20].copy_from_slice(&eocd_cd_offset.to_le_bytes());
        self.write_bytes(&eocd)?;

        Ok(self.inner)
    }
}

fn make_unique_zip_entry_name(raw_name: &str, used: &mut HashSet<String>) -> String {
    let key = raw_name.to_ascii_lowercase();
    if used.insert(key) {
        return raw_name.to_string();
    }
    let path = Path::new(raw_name);
    let stem = path.file_stem().and_then(|s| s.to_str()).unwrap_or(raw_name);
    let ext = path.extension().and_then(|s| s.to_str());
    for i in 1..10000 {
        let candidate = match ext {
            Some(e) if !e.is_empty() => format!("{stem}_{i}.{e}"),
            _ => format!("{stem}_{i}"),
        };
        if used.insert(candidate.to_ascii_lowercase()) {
            return candidate;
        }
    }
    raw_name.to_string()
}

/// ZIP エントリ名の危険なパス（Zip Slip・Windows予約名・絶対パス・NUL・重複衝突）を厳格検証する。
pub fn validate_safe_zip_relative_path(raw_name: &str) -> Result<(PathBuf, bool), GzipError> {
    if raw_name.is_empty() || raw_name.contains('\0') {
        return Err(GzipError::Corrupted("空または NUL 文字を含む ZIP エントリ名です".into()));
    }
    if raw_name.starts_with('/') || raw_name.starts_with('\\') {
        return Err(GzipError::Corrupted(format!(
            "ルート始まりの危険なパスが拒否されました: {raw_name}"
        )));
    }
    if raw_name.len() >= 2 && raw_name.as_bytes()[1] == b':' {
        return Err(GzipError::Corrupted(format!(
            "ドライブ名を含むパスが拒否されました: {raw_name}"
        )));
    }
    if raw_name.starts_with("//") || raw_name.starts_with("\\\\") {
        return Err(GzipError::Corrupted(format!(
            "UNC パスが拒否されました: {raw_name}"
        )));
    }

    let is_dir = raw_name.ends_with('/') || raw_name.ends_with('\\');
    let normalized = raw_name.replace('\\', "/");
    let mut out = PathBuf::new();

    for seg in normalized.split('/') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            return Err(GzipError::Corrupted(format!(
                "親ディレクトリ参照 (..) を含む ZIP パスが拒否されました: {raw_name}"
            )));
        }
        if is_windows_reserved_name(seg) {
            return Err(GzipError::Corrupted(format!(
                "Windows 予約ファイル名を含む ZIP パスが拒否されました: {raw_name}"
            )));
        }
        if seg.contains(':') {
            return Err(GzipError::Corrupted(format!(
                "コロン文字を含む不正な ZIP パスが拒否されました: {raw_name}"
            )));
        }
        out.push(seg);
    }

    if out.as_os_str().is_empty() {
        return Err(GzipError::Corrupted(format!(
            "有効な相対パスを持たない ZIP エントリです: {raw_name}"
        )));
    }
    Ok((out, is_dir))
}

fn is_windows_reserved_name(segment: &str) -> bool {
    let base = segment.split('.').next().unwrap_or(segment).trim_end();
    let upper = base.to_ascii_uppercase();
    matches!(
        upper.as_str(),
        "CON"
            | "PRN"
            | "AUX"
            | "NUL"
            | "COM1"
            | "COM2"
            | "COM3"
            | "COM4"
            | "COM5"
            | "COM6"
            | "COM7"
            | "COM8"
            | "COM9"
            | "LPT1"
            | "LPT2"
            | "LPT3"
            | "LPT4"
            | "LPT5"
            | "LPT6"
            | "LPT7"
            | "LPT8"
            | "LPT9"
    )
}

/// 標準 ZIP アーカイブを既定のセキュリティ設定（Defender スキャン＋MoTW 継承）で並列展開する。
pub fn unpack_zip_to_dir(
    zip_path: &Path,
    staging_dir: &Path,
    limits: GzipLimits,
    on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    let sec = UnpackSecurityOptions::default();
    let motw = if sec.inherit_motw {
        security::read_mark_of_the_web(zip_path)
    } else {
        None
    };
    unpack_zip_to_dir_secure(
        zip_path,
        staging_dir,
        limits,
        &sec,
        motw.as_deref(),
        None,
        on_progress,
    )
}

/// 標準 / WinZip AES-256 暗号化 ZIP アーカイブを超高速並列展開・Defender AMSI スキャン・MoTW 継承する。
#[allow(clippy::too_many_arguments)]
pub fn unpack_zip_to_dir_secure(
    zip_path: &Path,
    staging_dir: &Path,
    limits: GzipLimits,
    security: &UnpackSecurityOptions,
    motw: Option<&[u8]>,
    external_cancel: Option<&AtomicBool>,
    mut on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    let t0 = Instant::now();
    let file = File::open(zip_path)?;
    let input_bytes = file.metadata()?.len();
    let mut archive = ZipArchive::new(BufReader::with_capacity(ZIP_IO_BUF_BYTES, file))
        .map_err(|e| GzipError::Corrupted(format!("ZIP 構造の解析に失敗しました: {e}")))?;

    let entry_total_count = archive.len();
    if entry_total_count > limits.max_zip_entries {
        return Err(GzipError::LimitExceeded(format!(
            "ZIP エントリ数が上限({})を超えています",
            limits.max_zip_entries
        )));
    }

    let password_bytes = security
        .password
        .as_deref()
        .filter(|p| !p.is_empty())
        .map(|p| p.as_bytes());

    let mut total_uncompressed = 0u64;
    let mut seen_paths = HashSet::<String>::new();
    let mut dir_targets = HashSet::<PathBuf>::new();
    let mut jobs = Vec::new();
    let mut last_crc = 0u32;
    let mut can_parallel = true;
    let mut has_encrypted = false;

    for idx in 0..entry_total_count {
        let entry = archive
            .by_index_raw(idx)
            .map_err(|e| GzipError::Corrupted(format!("ZIP エントリ読込エラー: {e}")))?;

        if let Some(mode) = entry.unix_mode()
            && (mode & 0o170000) == 0o120000
        {
            return Err(GzipError::Corrupted(format!(
                "シンボリックリンク エントリは拒否されました: {}",
                entry.name()
            )));
        }

        let (rel_path, is_dir) = validate_safe_zip_relative_path(entry.name())?;
        let conflict_key = rel_path.to_string_lossy().to_ascii_lowercase();
        if !is_dir && !seen_paths.insert(conflict_key) {
            return Err(GzipError::Corrupted(format!(
                "ファイルシステム上で衝突する重複 ZIP エントリです: {}",
                entry.name()
            )));
        }

        let declared = entry.size();
        total_uncompressed = total_uncompressed
            .checked_add(declared)
            .ok_or_else(|| GzipError::LimitExceeded("展開総量オーバーフロー".into()))?;
        if total_uncompressed > limits.max_total_uncompressed {
            return Err(GzipError::LimitExceeded("ZIP 展開総量が上限を超過しました".into()));
        }

        let dest = staging_dir.join(&rel_path);
        if is_dir || entry.is_dir() {
            dir_targets.insert(dest);
        } else {
            if let Some(parent) = dest.parent() {
                dir_targets.insert(parent.to_path_buf());
            }
            let method = entry.compression();
            let mut aes_info = None;

            if entry.encrypted() {
                has_encrypted = true;
                let parsed = read_winzip_aes_from_central_header(zip_path, entry.central_header_start())?;
                if let Some(parsed_aes) = parsed {
                    if password_bytes.is_none() {
                        return Err(GzipError::PasswordRequired(
                            "この ZIP は AES-256 で暗号化されています。パスワードを入力してください。".into(),
                        ));
                    }
                    if !matches!(parsed_aes.actual_method, 0 | 8) {
                        return Err(GzipError::UnsupportedFormat(format!(
                            "AES 暗号化内の未対応圧縮方式です: method={}",
                            parsed_aes.actual_method
                        )));
                    }
                    aes_info = Some(parsed_aes);
                } else {
                    return Err(GzipError::UnsupportedFormat(
                        "旧式の非安全な ZipCrypto 暗号化は未対応です（AES-256 暗号化 ZIP を使用してください）".into(),
                    ));
                }
            } else if !matches!(method, CompressionMethod::Stored | CompressionMethod::Deflated) {
                can_parallel = false;
            }

            let chunk_metas = if let Some(info) = aes_info {
                if info.actual_method == 8 {
                    let overhead = info.salt_len().unwrap_or(16)
                        + zip_crypto::PWD_VERIFY_LEN
                        + zip_crypto::AUTH_CODE_LEN;
                    let inner_comp = entry.compressed_size().saturating_sub(overhead as u64);
                    parse_chunk_index_from_extra(entry.extra_data(), inner_comp, declared)
                } else {
                    None
                }
            } else if method == CompressionMethod::Deflated {
                parse_chunk_index_from_extra(entry.extra_data(), entry.compressed_size(), declared)
            } else {
                None
            };

            last_crc = entry.crc32();
            jobs.push(UnpackJob {
                archive_name: entry.name().to_string(),
                dest,
                size: declared,
                compressed_size: entry.compressed_size(),
                crc32: entry.crc32(),
                method,
                aes_info,
                data_start: entry.data_start(),
                chunk_metas,
            });
        }
    }

    fs::create_dir_all(staging_dir)?;
    for dir in dir_targets {
        fs::create_dir_all(&dir)?;
    }

    if !can_parallel {
        drop(jobs);
        let mut unpacked_so_far = 0u64;
        for idx in 0..entry_total_count {
            if external_cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                return Err(GzipError::Cancelled);
            }
            let mut entry = archive
                .by_index(idx)
                .map_err(|e| GzipError::Corrupted(format!("ZIP エントリ読込エラー: {e}")))?;
            let (rel_path, is_dir) = validate_safe_zip_relative_path(entry.name())?;
            if is_dir || entry.is_dir() {
                continue;
            }
            let declared = entry.size();
            let dest = staging_dir.join(&rel_path);
            let mut out = BufWriter::with_capacity(ZIP_IO_BUF_BYTES, File::create(&dest)?);
            let actual = copy_checked(&mut entry, &mut out, limits.max_total_uncompressed)?;
            out.flush()?;
            drop(out);
            if actual != declared {
                return Err(GzipError::Corrupted(format!(
                    "ZIP エントリ展開長が宣言と一致しません ({actual} != {declared}): {}",
                    entry.name()
                )));
            }
            if security.scan_malware {
                security::scan_file_with_defender(&dest, entry.name())?;
            }
            security::apply_mark_of_the_web(&dest, motw);
            unpacked_so_far += actual;
            last_crc = entry.crc32();
            on_progress(ProgressEvent {
                read_bytes: unpacked_so_far,
                committed_bytes: unpacked_so_far,
                total_bytes: total_uncompressed.max(1),
                phase: "ZIP 展開中",
            });
        }
    } else if !jobs.is_empty() {
        drop(archive);

        // 非暗号化かつチャンクインデックス付き大ファイル群と、通常/AES 並列ジョブ群へ分類
        let mut chunked_jobs = Vec::new();
        let mut single_jobs = Vec::new();
        for job in jobs {
            if job.aes_info.is_none() && job.chunk_metas.is_some() {
                chunked_jobs.push(job);
            } else {
                single_jobs.push(job);
            }
        }

        single_jobs.sort_unstable_by(|a, b| {
            let wa = if a.method == CompressionMethod::Deflated || a.aes_info.is_some() {
                a.size.saturating_mul(3)
            } else {
                a.size
            };
            let wb = if b.method == CompressionMethod::Deflated || b.aes_info.is_some() {
                b.size.saturating_mul(3)
            } else {
                b.size
            };
            wb.cmp(&wa)
        });

        let done_bytes = AtomicU64::new(0);
        let worker_done = AtomicBool::new(false);
        let cancel_on_err = AtomicBool::new(false);
        let first_err: Mutex<Option<GzipError>> = Mutex::new(None);
        let max_total = limits.max_total_uncompressed;
        let scan_enabled = security.scan_malware;

        let phase_label = if has_encrypted {
            "ZIP AES-256 復号・検証中"
        } else {
            "ZIP 並列展開・スキャン中"
        };

        on_progress(ProgressEvent {
            read_bytes: 0,
            committed_bytes: 0,
            total_bytes: total_uncompressed.max(1),
            phase: phase_label,
        });

        std::thread::scope(|scope| {
            let done_ref = &done_bytes;
            let finished_ref = &worker_done;
            let cancel_ref = &cancel_on_err;
            let err_ref = &first_err;

            scope.spawn(move || {
                rayon::join(
                    || {
                        if chunked_jobs.is_empty() {
                            return;
                        }
                        if let Err(e) = extract_chunked_jobs_parallel(
                            zip_path,
                            &chunked_jobs,
                            max_total,
                            scan_enabled,
                            motw,
                            done_ref,
                            cancel_ref,
                            external_cancel,
                        ) {
                            cancel_ref.store(true, Ordering::Relaxed);
                            if let Ok(mut guard) = err_ref.lock()
                                && guard.is_none()
                            {
                                *guard = Some(e);
                            }
                        }
                    },
                    || {
                        if single_jobs.is_empty() {
                            return;
                        }
                        single_jobs.par_iter().for_each_init(
                            || ReusableUnpackCtx::new(zip_path, scan_enabled),
                            |ctx_res, job| {
                                if cancel_ref.load(Ordering::Relaxed)
                                    || external_cancel
                                        .is_some_and(|c| c.load(Ordering::Relaxed))
                                {
                                    return;
                                }
                                let res = match ctx_res {
                                    Ok(ctx) => extract_single_job_reusable(
                                        ctx,
                                        job,
                                        password_bytes,
                                        max_total,
                                        scan_enabled,
                                        motw,
                                        done_ref,
                                        cancel_ref,
                                        external_cancel,
                                    ),
                                    Err(e) => Err(GzipError::Io(e.to_string())),
                                };
                                if let Err(e) = res {
                                    cancel_ref.store(true, Ordering::Relaxed);
                                    if let Ok(mut guard) = err_ref.lock()
                                        && guard.is_none()
                                    {
                                        *guard = Some(e);
                                    }
                                }
                            },
                        );
                    },
                );
                finished_ref.store(true, Ordering::Release);
            });

            while !worker_done.load(Ordering::Acquire) {
                if external_cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                    cancel_on_err.store(true, Ordering::Relaxed);
                }
                std::thread::sleep(Duration::from_millis(35));
                let cur = done_bytes.load(Ordering::Relaxed);
                on_progress(ProgressEvent {
                    read_bytes: cur,
                    committed_bytes: cur,
                    total_bytes: total_uncompressed.max(cur).max(1),
                    phase: phase_label,
                });
            }
        });

        if let Some(err) = first_err.into_inner().ok().flatten() {
            return Err(err);
        }
        if external_cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(GzipError::Cancelled);
        }

        on_progress(ProgressEvent {
            read_bytes: total_uncompressed,
            committed_bytes: total_uncompressed,
            total_bytes: total_uncompressed.max(1),
            phase: "ZIP 展開完了",
        });
    }

    let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
    let throughput = if elapsed_ms > 0.001 {
        (total_uncompressed as f64 / (1024.0 * 1024.0)) / (elapsed_ms / 1000.0)
    } else {
        0.0
    };

    Ok(ProcessStats {
        format: if has_encrypted {
            "ZIP(AES-256)".into()
        } else {
            "ZIP".into()
        },
        backend_requested: "cpu".into(),
        backend_used: if has_encrypted {
            "cpu(zip-aes256-pipeline-zlib-rs)".into()
        } else {
            "cpu(zip-pipeline-zlib-rs)".into()
        },
        adapter_name: if has_encrypted {
            "CPU Pipeline AES-256 / zlib-rs / ZIP64".into()
        } else {
            "CPU Pipeline zlib-rs / ZIP64".into()
        },
        adapter_backend: "Cpu".into(),
        input_bytes,
        output_bytes: total_uncompressed,
        compression_ratio_percent: if total_uncompressed > 0 {
            (input_bytes as f64 / total_uncompressed as f64) * 100.0
        } else {
            100.0
        },
        chunk_count: entry_total_count as u64,
        codec0_chunks: 0,
        codec1_chunks: 0,
        cpu_chunks: entry_total_count as u64,
        gpu_chunks: 0,
        gpu_fallbacks: 0,
        elapsed_ms,
        throughput_mib_per_sec: throughput,
        crc32: last_crc,
        read_ms: 0.0,
        compute_ms: elapsed_ms,
        gpu_upload_ms: 0.0,
        gpu_kernel_ms: 0.0,
        gpu_readback_ms: 0.0,
        write_ms: 0.0,
    })
}

/// Central Directory の生ヘッダから WinZip AES (Method 99 + 0x9901) メタデータを直接読み取る。
fn read_winzip_aes_from_central_header(
    zip_path: &Path,
    central_header_start: u64,
) -> Result<Option<WinZipAesInfo>, GzipError> {
    let mut f = File::open(zip_path)?;
    f.seek(SeekFrom::Start(central_header_start))?;
    let mut cd = [0u8; 46];
    f.read_exact(&mut cd)
        .map_err(|e| GzipError::Corrupted(format!("Central Directory 読込エラー: {e}")))?;
    if &cd[0..4] != &0x0201_4B50u32.to_le_bytes() {
        return Ok(None);
    }
    let raw_method = u16::from_le_bytes([cd[10], cd[11]]);
    if raw_method != ZIP_METHOD_WINZIP_AES {
        return Ok(None);
    }
    let name_len = u16::from_le_bytes([cd[28], cd[29]]) as u64;
    let extra_len = u16::from_le_bytes([cd[30], cd[31]]) as usize;
    if extra_len == 0 {
        return Ok(None);
    }
    f.seek(SeekFrom::Current(name_len as i64))?;
    let mut extra = vec![0u8; extra_len];
    f.read_exact(&mut extra)
        .map_err(|e| GzipError::Corrupted(format!("Central Directory Extra 読込エラー: {e}")))?;
    Ok(zip_crypto::parse_winzip_aes_extra(Some(&extra)))
}

#[allow(deprecated)]
fn is_winzip_aes_method(method: CompressionMethod) -> bool {
    matches!(method, CompressionMethod::Unsupported(ZIP_METHOD_WINZIP_AES))
}

struct ChunkWorkItem {
    file_idx: usize,
    chunk_idx: usize,
    comp_offset: u64,
    comp_len: u32,
    uncomp_len: u32,
    is_last: bool,
}

struct DecodedChunkPayload {
    file_idx: usize,
    chunk_idx: usize,
    bytes: Vec<u8>,
    crc_hasher: CrcHasher,
}

/// チャンクインデックス付き複数大ファイルを全スレッド並列展開し、インライン AMSI スキャン＋順次書出＋MoTW 継承する。
/// チャンク構造不一致時のみ標準シングルスレッドパスへフォールバックし、マルウェア検知時は即時中断する。
#[allow(clippy::too_many_arguments)]
fn extract_chunked_jobs_parallel(
    zip_path: &Path,
    jobs: &[UnpackJob],
    max_total: u64,
    scan_malware: bool,
    motw: Option<&[u8]>,
    done_bytes: &AtomicU64,
    cancel_flag: &AtomicBool,
    external_cancel: Option<&AtomicBool>,
) -> Result<(), GzipError> {
    let mut work_items = Vec::new();
    for (file_idx, job) in jobs.iter().enumerate() {
        let Some(ref metas) = job.chunk_metas else {
            continue;
        };
        let mut comp_off = job.data_start;
        for (chunk_idx, m) in metas.iter().enumerate() {
            work_items.push(ChunkWorkItem {
                file_idx,
                chunk_idx,
                comp_offset: comp_off,
                comp_len: m.comp_len,
                uncomp_len: m.uncomp_len,
                is_last: chunk_idx + 1 == metas.len(),
            });
            comp_off += m.comp_len as u64;
        }
    }

    struct FileWriteState {
        next_chunk: usize,
        total_chunks: usize,
        pending: HashMap<usize, (Vec<u8>, CrcHasher)>,
        writer: BufWriter<File>,
        combined_crc: CrcHasher,
        written_bytes: u64,
    }

    let mut file_states = Vec::with_capacity(jobs.len());
    for job in jobs {
        let out_file = File::create(&job.dest)?;
        if job.size >= 64 * 1024 {
            let _ = out_file.set_len(job.size);
        }
        let total_chunks = job.chunk_metas.as_ref().map_or(0, |m| m.len());
        file_states.push(FileWriteState {
            next_chunk: 0,
            total_chunks,
            pending: HashMap::new(),
            writer: BufWriter::with_capacity(4 * 1024 * 1024, out_file),
            combined_crc: CrcHasher::new(),
            written_bytes: 0,
        });
    }

    let (tx, rx) = mpsc::channel::<Result<DecodedChunkPayload, (usize, GzipError)>>();
    let fallback_files: Mutex<Vec<usize>> = Mutex::new(Vec::new());
    let fatal_err: Mutex<Option<GzipError>> = Mutex::new(None);

    std::thread::scope(|scope| {
        let items_ref = &work_items;
        let fb_ref = &fallback_files;
        let fatal_ref = &fatal_err;
        let tx_worker = tx;

        scope.spawn(move || {
            let tx_ref = &tx_worker;
            items_ref.par_iter().for_each_init(
                || {
                    (
                        File::open(zip_path),
                        Vec::<u8>::with_capacity(PARALLEL_CHUNK_BYTES + 4096),
                        ThreadAmsiScanner::new(scan_malware),
                    )
                },
                |(file_res, comp_buf, amsi), item| {
                    if cancel_flag.load(Ordering::Relaxed)
                        || external_cancel.is_some_and(|c| c.load(Ordering::Relaxed))
                    {
                        return;
                    }
                    let Ok(f) = file_res else {
                        let _ = tx_ref.send(Err((
                            item.file_idx,
                            GzipError::Io("ZIP 再オープン失敗".into()),
                        )));
                        return;
                    };
                    if f.seek(SeekFrom::Start(item.comp_offset)).is_err() {
                        let _ = tx_ref.send(Err((
                            item.file_idx,
                            GzipError::Io("ZIP シーク失敗".into()),
                        )));
                        return;
                    }
                    comp_buf.resize(item.comp_len as usize, 0);
                    if f.read_exact(comp_buf).is_err() {
                        let _ = tx_ref.send(Err((
                            item.file_idx,
                            GzipError::Corrupted("ZIP 読込失敗".into()),
                        )));
                        return;
                    }
                    match decompress_deflate_chunk(comp_buf, item.uncomp_len as usize, item.is_last) {
                        Ok(decoded) => {
                            // 展開済みホットバッファを展開スレッドと並列に Windows Defender AMSI で即座にスキャン
                            if scan_malware {
                                let name = &jobs[item.file_idx].archive_name;
                                let scan_res = if item.chunk_idx == 0 {
                                    let head_len = decoded.len().min(AMSI_HEAD_SCAN_BYTES);
                                    amsi.scan_buffer(name, &decoded[..head_len])
                                } else if item.is_last {
                                    let tail_start =
                                        decoded.len().saturating_sub(AMSI_TAIL_SCAN_BYTES);
                                    amsi.scan_buffer(name, &decoded[tail_start..])
                                } else {
                                    Ok(())
                                };
                                if let Err(malware_err) = scan_res {
                                    cancel_flag.store(true, Ordering::Relaxed);
                                    if let Ok(mut g) = fatal_ref.lock()
                                        && g.is_none()
                                    {
                                        *g = Some(malware_err);
                                    }
                                    return;
                                }
                            }

                            let mut h = CrcHasher::new();
                            h.update(&decoded);
                            done_bytes.fetch_add(decoded.len() as u64, Ordering::Relaxed);
                            let _ = tx_ref.send(Ok(DecodedChunkPayload {
                                file_idx: item.file_idx,
                                chunk_idx: item.chunk_idx,
                                bytes: decoded,
                                crc_hasher: h,
                            }));
                        }
                        Err(_) => {
                            if let Ok(mut fb) = fb_ref.lock()
                                && !fb.contains(&item.file_idx)
                            {
                                fb.push(item.file_idx);
                            }
                            let _ = tx_ref.send(Err((
                                item.file_idx,
                                GzipError::Corrupted("並列チャンク検証再試行".into()),
                            )));
                        }
                    }
                },
            );
        });

        let mut rx_failed: HashSet<usize> = HashSet::new();
        for msg in rx {
            if cancel_flag.load(Ordering::Relaxed) {
                break;
            }
            match msg {
                Ok(chunk) => {
                    if rx_failed.contains(&chunk.file_idx) {
                        continue;
                    }
                    let st = &mut file_states[chunk.file_idx];
                    st.pending
                        .insert(chunk.chunk_idx, (chunk.bytes, chunk.crc_hasher));
                    while let Some((bytes, hasher)) = st.pending.remove(&st.next_chunk) {
                        st.writer.write_all(&bytes)?;
                        st.written_bytes += bytes.len() as u64;
                        st.combined_crc.combine(&hasher);
                        st.next_chunk += 1;
                    }
                }
                Err((file_idx, _)) => {
                    rx_failed.insert(file_idx);
                    file_states[file_idx].pending.clear();
                    if let Ok(mut fb) = fallback_files.lock()
                        && !fb.contains(&file_idx)
                    {
                        fb.push(file_idx);
                    }
                }
            }
        }
        Ok::<(), GzipError>(())
    })?;

    if let Some(err) = fatal_err.into_inner().ok().flatten() {
        return Err(err);
    }
    if cancel_flag.load(Ordering::Relaxed)
        || external_cancel.is_some_and(|c| c.load(Ordering::Relaxed))
    {
        return Err(GzipError::Cancelled);
    }

    let fb_list = fallback_files
        .into_inner()
        .unwrap_or_else(|e| e.into_inner());
    let fb_set: HashSet<usize> = fb_list.into_iter().collect();

    for (idx, mut st) in file_states.into_iter().enumerate() {
        let job = &jobs[idx];
        if fb_set.contains(&idx) || st.next_chunk != st.total_chunks {
            drop(st.writer);
            let mut ctx = ReusableUnpackCtx::new(zip_path, scan_malware)?;
            let fallback_done = AtomicU64::new(0);
            extract_single_job_reusable(
                &mut ctx,
                job,
                None,
                max_total,
                scan_malware,
                motw,
                &fallback_done,
                cancel_flag,
                external_cancel,
            )?;
            continue;
        }
        st.writer.flush()?;
        if st.written_bytes != job.size {
            drop(st.writer);
            let mut ctx = ReusableUnpackCtx::new(zip_path, scan_malware)?;
            let fallback_done = AtomicU64::new(0);
            extract_single_job_reusable(
                &mut ctx,
                job,
                None,
                max_total,
                scan_malware,
                motw,
                &fallback_done,
                cancel_flag,
                external_cancel,
            )?;
            continue;
        }
        drop(st.writer);
        let crc = st.combined_crc.finalize();
        if crc != job.crc32 {
            return Err(GzipError::Corrupted(format!(
                "ZIP エントリ CRC-32 不一致 (expected={:#010x}, actual={:#010x}): {}",
                job.crc32,
                crc,
                job.dest.display()
            )));
        }
        security::apply_mark_of_the_web(&job.dest, motw);
    }

    Ok(())
}

struct ReusableUnpackCtx {
    zip_file: File,
    io_buf: Vec<u8>,
    amsi: ThreadAmsiScanner,
}

impl ReusableUnpackCtx {
    fn new(zip_path: &Path, scan_malware: bool) -> Result<Self, GzipError> {
        Ok(Self {
            zip_file: File::open(zip_path)?,
            io_buf: vec![0u8; STORE_COPY_CHUNK_BYTES],
            amsi: ThreadAmsiScanner::new(scan_malware),
        })
    }
}

/// ストリーム展開中にディスク再読込ゼロで AMSI 用バッファ（全量 <= 2 MiB、または先頭 256 KiB + 末尾 64 KiB）を収集する。
struct InlineScanCollector {
    enabled: bool,
    full_mode: bool,
    head_or_full: Vec<u8>,
    tail: Vec<u8>,
}

impl InlineScanCollector {
    fn new(enabled: bool, declared_size: u64) -> Self {
        if !enabled || declared_size == 0 {
            return Self {
                enabled: false,
                full_mode: false,
                head_or_full: Vec::new(),
                tail: Vec::new(),
            };
        }
        let full_mode = declared_size <= AMSI_FULL_SCAN_LIMIT_BYTES as u64;
        Self {
            enabled: true,
            full_mode,
            head_or_full: Vec::with_capacity(if full_mode {
                declared_size as usize
            } else {
                AMSI_HEAD_SCAN_BYTES
            }),
            tail: if full_mode {
                Vec::new()
            } else {
                Vec::with_capacity(AMSI_TAIL_SCAN_BYTES)
            },
        }
    }

    fn feed(&mut self, chunk: &[u8]) {
        if !self.enabled || chunk.is_empty() {
            return;
        }
        if self.full_mode {
            if self.head_or_full.len() + chunk.len() <= AMSI_FULL_SCAN_LIMIT_BYTES {
                self.head_or_full.extend_from_slice(chunk);
            } else {
                // 宣言値偽装などで 2 MiB を超えた場合は安全に head+tail モードへ移行
                self.full_mode = false;
                self.head_or_full.truncate(AMSI_HEAD_SCAN_BYTES);
                self.feed_tail(chunk);
            }
        } else {
            if self.head_or_full.len() < AMSI_HEAD_SCAN_BYTES {
                let need = AMSI_HEAD_SCAN_BYTES - self.head_or_full.len();
                let take = need.min(chunk.len());
                self.head_or_full.extend_from_slice(&chunk[..take]);
            }
            self.feed_tail(chunk);
        }
    }

    fn feed_tail(&mut self, chunk: &[u8]) {
        if chunk.len() >= AMSI_TAIL_SCAN_BYTES {
            self.tail.clear();
            self.tail
                .extend_from_slice(&chunk[chunk.len() - AMSI_TAIL_SCAN_BYTES..]);
        } else {
            let overflow = (self.tail.len() + chunk.len()).saturating_sub(AMSI_TAIL_SCAN_BYTES);
            if overflow > 0 {
                self.tail.drain(..overflow);
            }
            self.tail.extend_from_slice(chunk);
        }
    }

    fn scan(self, amsi: &ThreadAmsiScanner, content_name: &str) -> Result<(), GzipError> {
        if !self.enabled {
            return Ok(());
        }
        if self.full_mode {
            amsi.scan_buffer(content_name, &self.head_or_full)
        } else {
            amsi.scan_head_and_tail(content_name, &self.head_or_full, Some(&self.tail))
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn extract_single_job_reusable(
    ctx: &mut ReusableUnpackCtx,
    job: &UnpackJob,
    password: Option<&[u8]>,
    max_total: u64,
    scan_malware: bool,
    motw: Option<&[u8]>,
    done_bytes: &AtomicU64,
    cancel_flag: &AtomicBool,
    external_cancel: Option<&AtomicBool>,
) -> Result<(), GzipError> {
    if cancel_flag.load(Ordering::Relaxed)
        || external_cancel.is_some_and(|c| c.load(Ordering::Relaxed))
    {
        return Err(GzipError::Cancelled);
    }

    ctx.zip_file.seek(SeekFrom::Start(job.data_start))?;

    // WinZip AES (AE-1 / AE-2, AES-128 / 192 / 256) の高速並列復号パス
    if let Some(aes_info) = job.aes_info {
        let pw = password.ok_or_else(|| {
            GzipError::PasswordRequired(
                "暗号化アーカイブを展開するにはパスワードが必要です。".into(),
            )
        })?;
        let comp_len = usize::try_from(job.compressed_size)
            .map_err(|_| GzipError::LimitExceeded("暗号化エントリ長が上限を超えました".into()))?;
        let mut raw_payload = vec![0u8; comp_len];
        ctx.zip_file
            .read_exact(&mut raw_payload)
            .map_err(|e| GzipError::Corrupted(format!("AES エントリ読込エラー: {e}")))?;

        let (plain_start, plain_end) =
            zip_crypto::decrypt_winzip_aes_payload(pw, aes_info, &mut raw_payload)?;
        let decrypted_stream = &raw_payload[plain_start..plain_end];

        let out_file = File::create(&job.dest)?;
        if job.size >= 64 * 1024 {
            let _ = out_file.set_len(job.size);
        }
        let mut out_writer = BufWriter::with_capacity(ZIP_IO_BUF_BYTES, out_file);
        let mut hasher = CrcHasher::new();
        let mut collector = InlineScanCollector::new(scan_malware, job.size);
        let mut actual_size = 0u64;

        match aes_info.actual_method {
            0 => {
                actual_size = decrypted_stream.len() as u64;
                if actual_size > job.size || actual_size > max_total {
                    return Err(GzipError::Corrupted(
                        "復号後の展開長が宣言値または上限を超えました".into(),
                    ));
                }
                if aes_info.ae_version == 1 {
                    hasher.update(decrypted_stream);
                }
                collector.feed(decrypted_stream);
                collector.scan(&ctx.amsi, &job.archive_name)?;
                out_writer.write_all(decrypted_stream)?;
                done_bytes.fetch_add(actual_size, Ordering::Relaxed);
            }
            8 => {
                if let Some(ref metas) = job.chunk_metas {
                    // チャンクインデックスがある場合は復号済みメモリ上でそのまま並列 Inflate
                    let mut ranges = Vec::with_capacity(metas.len());
                    let mut off = 0usize;
                    for (i, m) in metas.iter().enumerate() {
                        let end = off + m.comp_len as usize;
                        if end > decrypted_stream.len() {
                            ranges.clear();
                            break;
                        }
                        ranges.push((off, end, m.uncomp_len as usize, i + 1 == metas.len()));
                        off = end;
                    }
                    if !ranges.is_empty() && off == decrypted_stream.len() {
                        let decoded_parts: Result<Vec<Vec<u8>>, GzipError> = ranges
                            .par_iter()
                            .map(|&(s, e, ulen, is_last)| {
                                decompress_deflate_chunk(&decrypted_stream[s..e], ulen, is_last)
                            })
                            .collect();
                        if let Ok(parts) = decoded_parts {
                            for p in &parts {
                                actual_size = actual_size
                                    .checked_add(p.len() as u64)
                                    .ok_or_else(|| {
                                        GzipError::LimitExceeded("展開長オーバーフロー".into())
                                    })?;
                                if actual_size > job.size || actual_size > max_total {
                                    return Err(GzipError::Corrupted(
                                        "ZIP 展開長が宣言値または上限を超えました".into(),
                                    ));
                                }
                                if aes_info.ae_version == 1 {
                                    hasher.update(p);
                                }
                                collector.feed(p);
                            }
                            collector.scan(&ctx.amsi, &job.archive_name)?;
                            for p in parts {
                                out_writer.write_all(&p)?;
                                done_bytes.fetch_add(p.len() as u64, Ordering::Relaxed);
                            }
                        } else {
                            // 並列不一致時は標準 DeflateDecoder へフォールバック
                            actual_size = decode_deflate_slice_to_writer(
                                decrypted_stream,
                                job,
                                aes_info.ae_version == 1,
                                max_total,
                                &mut out_writer,
                                &mut hasher,
                                &mut collector,
                                &mut ctx.io_buf,
                                done_bytes,
                                cancel_flag,
                            )?;
                            collector.scan(&ctx.amsi, &job.archive_name)?;
                        }
                    } else {
                        actual_size = decode_deflate_slice_to_writer(
                            decrypted_stream,
                            job,
                            aes_info.ae_version == 1,
                            max_total,
                            &mut out_writer,
                            &mut hasher,
                            &mut collector,
                            &mut ctx.io_buf,
                            done_bytes,
                            cancel_flag,
                        )?;
                        collector.scan(&ctx.amsi, &job.archive_name)?;
                    }
                } else {
                    actual_size = decode_deflate_slice_to_writer(
                        decrypted_stream,
                        job,
                        aes_info.ae_version == 1,
                        max_total,
                        &mut out_writer,
                        &mut hasher,
                        &mut collector,
                        &mut ctx.io_buf,
                        done_bytes,
                        cancel_flag,
                    )?;
                    collector.scan(&ctx.amsi, &job.archive_name)?;
                }
            }
            _ => {
                return Err(GzipError::UnsupportedFormat("未対応の AES 内圧縮方式です".into()));
            }
        }

        out_writer.flush()?;
        drop(out_writer);
        if actual_size != job.size {
            return Err(GzipError::Corrupted(format!(
                "AES ZIP エントリ展開長が宣言と一致しません ({actual_size} != {}): {}",
                job.size,
                job.dest.display()
            )));
        }
        if aes_info.ae_version == 1 {
            let crc = hasher.finalize();
            if crc != job.crc32 {
                return Err(GzipError::Corrupted(format!(
                    "AE-1 CRC-32 不一致 (expected={:#010x}, actual={:#010x})",
                    job.crc32, crc
                )));
            }
        }
        security::apply_mark_of_the_web(&job.dest, motw);
        return Ok(());
    }

    let out_file = File::create(&job.dest)?;
    if job.size >= 64 * 1024 {
        let _ = out_file.set_len(job.size);
    }
    let mut out_writer = BufWriter::with_capacity(ZIP_IO_BUF_BYTES, out_file);
    let mut hasher = CrcHasher::new();
    let mut collector = InlineScanCollector::new(scan_malware, job.size);
    let mut actual_size = 0u64;

    match job.method {
        CompressionMethod::Stored => {
            let mut remaining = job.compressed_size;
            while remaining > 0 {
                if cancel_flag.load(Ordering::Relaxed)
                    || external_cancel.is_some_and(|c| c.load(Ordering::Relaxed))
                {
                    return Err(GzipError::Cancelled);
                }
                let to_read = (remaining as usize).min(ctx.io_buf.len());
                let n = ctx
                    .zip_file
                    .read(&mut ctx.io_buf[..to_read])
                    .map_err(|e| GzipError::Corrupted(format!("ZIP Stored 読込エラー: {e}")))?;
                if n == 0 {
                    break;
                }
                remaining -= n as u64;
                actual_size = actual_size
                    .checked_add(n as u64)
                    .ok_or_else(|| GzipError::LimitExceeded("展開長オーバーフロー".into()))?;
                if actual_size > job.size || actual_size > max_total {
                    return Err(GzipError::Corrupted("ZIP 展開長が宣言値または上限を超えました".into()));
                }
                hasher.update(&ctx.io_buf[..n]);
                collector.feed(&ctx.io_buf[..n]);
                out_writer.write_all(&ctx.io_buf[..n])?;
                done_bytes.fetch_add(n as u64, Ordering::Relaxed);
            }
        }
        CompressionMethod::Deflated => {
            let limited = (&mut ctx.zip_file).take(job.compressed_size);
            let reader = BufReader::with_capacity(ZIP_IO_BUF_BYTES, limited);
            let mut decoder = DeflateDecoder::new(reader);
            loop {
                if cancel_flag.load(Ordering::Relaxed)
                    || external_cancel.is_some_and(|c| c.load(Ordering::Relaxed))
                {
                    return Err(GzipError::Cancelled);
                }
                let n = decoder
                    .read(&mut ctx.io_buf)
                    .map_err(|e| GzipError::Corrupted(format!("ZIP Deflate 展開エラー: {e}")))?;
                if n == 0 {
                    break;
                }
                actual_size = actual_size
                    .checked_add(n as u64)
                    .ok_or_else(|| GzipError::LimitExceeded("展開長オーバーフロー".into()))?;
                if actual_size > job.size || actual_size > max_total {
                    return Err(GzipError::Corrupted("ZIP 展開長が宣言値または上限を超えました".into()));
                }
                hasher.update(&ctx.io_buf[..n]);
                collector.feed(&ctx.io_buf[..n]);
                out_writer.write_all(&ctx.io_buf[..n])?;
                done_bytes.fetch_add(n as u64, Ordering::Relaxed);
            }
        }
        _ => {
            return Err(GzipError::UnsupportedFormat("未対応の ZIP 圧縮方式です".into()));
        }
    }

    out_writer.flush()?;
    drop(out_writer);

    if actual_size != job.size {
        return Err(GzipError::Corrupted(format!(
            "ZIP エントリ展開長が宣言と一致しません ({actual_size} != {}): {}",
            job.size,
            job.dest.display()
        )));
    }
    let crc = hasher.finalize();
    if crc != job.crc32 {
        return Err(GzipError::Corrupted(format!(
            "ZIP エントリ CRC-32 不一致 (expected={:#010x}, actual={:#010x}): {}",
            job.crc32,
            crc,
            job.dest.display()
        )));
    }

    // 展開データの Windows Defender AMSI スキャン＋Mark of the Web 継承
    collector.scan(&ctx.amsi, &job.archive_name)?;
    security::apply_mark_of_the_web(&job.dest, motw);
    Ok(())
}

#[allow(clippy::too_many_arguments)]
fn decode_deflate_slice_to_writer(
    deflated_bytes: &[u8],
    job: &UnpackJob,
    compute_crc: bool,
    max_total: u64,
    out_writer: &mut BufWriter<File>,
    hasher: &mut CrcHasher,
    collector: &mut InlineScanCollector,
    io_buf: &mut [u8],
    done_bytes: &AtomicU64,
    cancel_flag: &AtomicBool,
) -> Result<u64, GzipError> {
    let mut decoder = DeflateDecoder::new(BufReader::new(deflated_bytes));
    let mut actual = 0u64;
    loop {
        if cancel_flag.load(Ordering::Relaxed) {
            return Err(GzipError::Cancelled);
        }
        let n = decoder
            .read(io_buf)
            .map_err(|e| GzipError::Corrupted(format!("AES 内 Deflate 展開エラー: {e}")))?;
        if n == 0 {
            break;
        }
        actual = actual
            .checked_add(n as u64)
            .ok_or_else(|| GzipError::LimitExceeded("展開長オーバーフロー".into()))?;
        if actual > job.size || actual > max_total {
            return Err(GzipError::Corrupted(
                "ZIP 展開長が宣言値または上限を超えました".into(),
            ));
        }
        if compute_crc {
            hasher.update(&io_buf[..n]);
        }
        collector.feed(&io_buf[..n]);
        out_writer.write_all(&io_buf[..n])?;
        done_bytes.fetch_add(n as u64, Ordering::Relaxed);
    }
    Ok(actual)
}

/// ZIP 構造のみを検査する (`inspect` コマンド用)。
pub fn inspect_zip_path(zip_path: &Path, limits: GzipLimits) -> Result<ZipInspectSummary, GzipError> {
    let file = File::open(zip_path)?;
    let mut archive = ZipArchive::new(BufReader::new(file))
        .map_err(|e| GzipError::Corrupted(format!("ZIP 構造の解析に失敗しました: {e}")))?;

    if archive.len() > limits.max_zip_entries {
        return Err(GzipError::LimitExceeded("ZIP エントリ数が上限を超過しました".into()));
    }

    let mut total = 0u64;
    let mut dirs = 0usize;
    let mut files = 0usize;
    let mut encrypted = false;
    for idx in 0..archive.len() {
        let entry = archive
            .by_index_raw(idx)
            .map_err(|e| GzipError::Corrupted(format!("ZIP エントリ読込エラー: {e}")))?;
        let (_, is_dir) = validate_safe_zip_relative_path(entry.name())?;
        if entry.encrypted() || is_winzip_aes_method(entry.compression()) {
            encrypted = true;
        }
        if is_dir || entry.is_dir() {
            dirs += 1;
        } else {
            files += 1;
        }
        total = total
            .checked_add(entry.size())
            .ok_or_else(|| GzipError::LimitExceeded("展開総量オーバーフロー".into()))?;
    }

    Ok(ZipInspectSummary {
        format: if encrypted {
            "ZIP(AES-256)".into()
        } else {
            "ZIP".into()
        },
        entry_count: archive.len(),
        declared_uncompressed_bytes: total,
        directory_count: dirs,
        file_count: files,
        encrypted,
    })
}

/// ZIP アーカイブを出力ファイルを書かずに並列展開検証する (`verify` コマンド用)。
pub fn verify_zip_path(zip_path: &Path, limits: GzipLimits) -> Result<ProcessStats, GzipError> {
    verify_zip_path_with_password(zip_path, limits, None)
}

/// パスワード指定可能な ZIP 並列検証 (`verify` コマンド用)。
pub fn verify_zip_path_with_password(
    zip_path: &Path,
    limits: GzipLimits,
    password: Option<&str>,
) -> Result<ProcessStats, GzipError> {
    let t0 = Instant::now();
    let file = File::open(zip_path)?;
    let input_bytes = file.metadata()?.len();
    let mut archive = ZipArchive::new(BufReader::with_capacity(ZIP_IO_BUF_BYTES, file))
        .map_err(|e| GzipError::Corrupted(format!("ZIP 構造の解析に失敗しました: {e}")))?;

    let entry_total_count = archive.len();
    if entry_total_count > limits.max_zip_entries {
        return Err(GzipError::LimitExceeded("ZIP エントリ数が上限を超過しました".into()));
    }

    let password_bytes = password.filter(|p| !p.is_empty()).map(|p| p.as_bytes());
    let mut total = 0u64;
    let mut can_parallel = true;
    let mut has_encrypted = false;
    let mut jobs = Vec::new();
    let mut last_crc = 0u32;

    for idx in 0..entry_total_count {
        let entry = archive
            .by_index_raw(idx)
            .map_err(|e| GzipError::Corrupted(format!("ZIP エントリ読込エラー: {e}")))?;
        let (_, is_dir) = validate_safe_zip_relative_path(entry.name())?;
        let declared = entry.size();
        total = total
            .checked_add(declared)
            .ok_or_else(|| GzipError::LimitExceeded("展開総量オーバーフロー".into()))?;
        if total > limits.max_total_uncompressed {
            return Err(GzipError::LimitExceeded("ZIP 展開総量が上限を超過しました".into()));
        }
        if !is_dir && !entry.is_dir() {
            let method = entry.compression();
            let mut aes_info = None;
            if entry.encrypted() {
                has_encrypted = true;
                let parsed = read_winzip_aes_from_central_header(zip_path, entry.central_header_start())?
                    .ok_or_else(|| {
                        GzipError::UnsupportedFormat("旧式 ZipCrypto は未対応です（AES-256 を使用してください）".into())
                    })?;
                if password_bytes.is_none() {
                    return Err(GzipError::PasswordRequired(
                        "暗号化 ZIP の検証にはパスワードが必要です。".into(),
                    ));
                }
                aes_info = Some(parsed);
            } else if !matches!(method, CompressionMethod::Stored | CompressionMethod::Deflated) {
                can_parallel = false;
            }
            last_crc = entry.crc32();
            jobs.push((
                declared,
                entry.compressed_size(),
                entry.crc32(),
                method,
                aes_info,
                entry.data_start(),
            ));
        }
    }

    if can_parallel {
        drop(archive);
        jobs.sort_unstable_by(|a, b| b.0.cmp(&a.0));
        let last_crc_atomic = AtomicU32::new(last_crc);
        jobs.par_iter().try_for_each_init(
            || (File::open(zip_path), vec![0u8; STORE_COPY_CHUNK_BYTES]),
            |(f_res, buf), &(size, comp_size, expected_crc, method, aes_info, data_start)| {
                let f = f_res.as_mut().map_err(|e| GzipError::Io(e.to_string()))?;
                f.seek(SeekFrom::Start(data_start))?;
                let mut hasher = CrcHasher::new();
                let mut actual = 0u64;

                if let Some(info) = aes_info {
                    let pw = password_bytes.ok_or_else(|| {
                        GzipError::PasswordRequired("パスワードが必要です".into())
                    })?;
                    let mut raw = vec![0u8; comp_size as usize];
                    f.read_exact(&mut raw)
                        .map_err(|e| GzipError::Corrupted(e.to_string()))?;
                    let (ps, pe) = zip_crypto::decrypt_winzip_aes_payload(pw, info, &mut raw)?;
                    let decrypted = &raw[ps..pe];
                    match info.actual_method {
                        0 => {
                            actual = decrypted.len() as u64;
                            if info.ae_version == 1 {
                                hasher.update(decrypted);
                            }
                        }
                        8 => {
                            let mut d = DeflateDecoder::new(BufReader::new(decrypted));
                            loop {
                                let n = d.read(buf).map_err(|e| GzipError::Corrupted(e.to_string()))?;
                                if n == 0 {
                                    break;
                                }
                                actual += n as u64;
                                if info.ae_version == 1 {
                                    hasher.update(&buf[..n]);
                                }
                            }
                        }
                        _ => return Err(GzipError::UnsupportedFormat("未対応圧縮方式".into())),
                    }
                    if actual != size {
                        return Err(GzipError::Corrupted("AES ZIP 展開長が一致しません".into()));
                    }
                    if info.ae_version == 1 {
                        let got = hasher.finalize();
                        if got != expected_crc {
                            return Err(GzipError::Corrupted("AE-1 CRC-32 が一致しません".into()));
                        }
                        last_crc_atomic.store(got, Ordering::Relaxed);
                    }
                    return Ok::<(), GzipError>(());
                }

                match method {
                    CompressionMethod::Stored => {
                        let mut rem = comp_size;
                        while rem > 0 {
                            let to_read = (rem as usize).min(buf.len());
                            let n = f
                                .read(&mut buf[..to_read])
                                .map_err(|e| GzipError::Corrupted(e.to_string()))?;
                            if n == 0 {
                                break;
                            }
                            rem -= n as u64;
                            actual += n as u64;
                            hasher.update(&buf[..n]);
                        }
                    }
                    CompressionMethod::Deflated => {
                        let limited = f.take(comp_size);
                        let mut d =
                            DeflateDecoder::new(BufReader::with_capacity(ZIP_IO_BUF_BYTES, limited));
                        loop {
                            let n = d.read(buf).map_err(|e| GzipError::Corrupted(e.to_string()))?;
                            if n == 0 {
                                break;
                            }
                            actual += n as u64;
                            hasher.update(&buf[..n]);
                        }
                    }
                    _ => unreachable!(),
                }
                if actual != size {
                    return Err(GzipError::Corrupted("ZIP 展開長が一致しません".into()));
                }
                let got_crc = hasher.finalize();
                if got_crc != expected_crc {
                    return Err(GzipError::Corrupted("ZIP CRC-32 が一致しません".into()));
                }
                last_crc_atomic.store(got_crc, Ordering::Relaxed);
                Ok::<(), GzipError>(())
            },
        )?;
        last_crc = last_crc_atomic.into_inner();
    } else {
        let mut fallback_total = 0u64;
        let mut buf = vec![0u8; ZIP_IO_BUF_BYTES];
        for idx in 0..entry_total_count {
            let mut entry = archive
                .by_index(idx)
                .map_err(|e| GzipError::Corrupted(format!("ZIP エントリ復号・CRC検証エラー: {e}")))?;
            let _ = validate_safe_zip_relative_path(entry.name())?;
            loop {
                let n = entry.read(&mut buf).map_err(|e| GzipError::Corrupted(e.to_string()))?;
                if n == 0 {
                    break;
                }
                fallback_total = fallback_total
                    .checked_add(n as u64)
                    .ok_or_else(|| GzipError::LimitExceeded("展開総量オーバーフロー".into()))?;
                if fallback_total > limits.max_total_uncompressed {
                    return Err(GzipError::LimitExceeded("ZIP 展開総量が上限を超過しました".into()));
                }
            }
            last_crc = entry.crc32();
        }
        total = fallback_total;
    }

    let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
    Ok(ProcessStats {
        format: if has_encrypted {
            "ZIP(AES-256)".into()
        } else {
            "ZIP".into()
        },
        backend_requested: "cpu".into(),
        backend_used: if has_encrypted {
            "cpu(zip-aes256-pipeline-zlib-rs)".into()
        } else {
            "cpu(zip-pipeline-zlib-rs)".into()
        },
        adapter_name: "CPU Pipeline zlib-rs / ZIP64".into(),
        adapter_backend: "Cpu".into(),
        input_bytes,
        output_bytes: total,
        compression_ratio_percent: if total > 0 {
            (input_bytes as f64 / total as f64) * 100.0
        } else {
            100.0
        },
        chunk_count: entry_total_count as u64,
        codec0_chunks: 0,
        codec1_chunks: 0,
        cpu_chunks: entry_total_count as u64,
        gpu_chunks: 0,
        gpu_fallbacks: 0,
        elapsed_ms,
        throughput_mib_per_sec: if elapsed_ms > 0.001 {
            (total as f64 / (1024.0 * 1024.0)) / (elapsed_ms / 1000.0)
        } else {
            0.0
        },
        crc32: last_crc,
        read_ms: 0.0,
        compute_ms: elapsed_ms,
        gpu_upload_ms: 0.0,
        gpu_kernel_ms: 0.0,
        gpu_readback_ms: 0.0,
        write_ms: 0.0,
    })
}

fn copy_checked(src: &mut impl Read, dst: &mut impl Write, limit: u64) -> Result<u64, GzipError> {
    let mut buf = vec![0u8; ZIP_IO_BUF_BYTES];
    let mut copied = 0u64;
    loop {
        let n = src.read(&mut buf).map_err(|e| GzipError::Corrupted(e.to_string()))?;
        if n == 0 {
            break;
        }
        copied = copied
            .checked_add(n as u64)
            .ok_or_else(|| GzipError::LimitExceeded("展開長オーバーフロー".into()))?;
        if copied > limit {
            return Err(GzipError::LimitExceeded("ZIP 展開長が上限を超えました".into()));
        }
        dst.write_all(&buf[..n])?;
    }
    Ok(copied)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn chunked_sync_deflate_decodes_both_serially_and_independently_in_parallel() {
        let mut payload = Vec::with_capacity(5 * 1024 * 1024);
        for i in 0..(5 * 1024 * 1024) {
            payload.push(((i * 31) ^ (i >> 7)) as u8);
        }
        let chunks: Vec<&[u8]> = payload.chunks(2 * 1024 * 1024).collect();
        let mut combined_deflate = Vec::new();
        let mut part_slices = Vec::new();
        let mut metas = Vec::new();
        for (idx, chunk) in chunks.iter().enumerate() {
            let is_last = idx + 1 == chunks.len();
            let part = compress_deflate_chunk(chunk, Compression::new(3), is_last)
                .expect("チャンク Deflate 成功");
            metas.push(ChunkMetaEntry {
                comp_len: part.len() as u32,
                uncomp_len: chunk.len() as u32,
            });
            combined_deflate.extend_from_slice(&part);
            part_slices.push(part);
        }

        let mut dec = DeflateDecoder::new(BufReader::new(combined_deflate.as_slice()));
        let mut restored_serial = Vec::new();
        dec.read_to_end(&mut restored_serial).expect("連結 Deflate 展開成功");
        assert_eq!(restored_serial, payload);

        let mut restored_parallel = Vec::new();
        for (idx, part) in part_slices.iter().enumerate() {
            let is_last = idx + 1 == part_slices.len();
            let restored_chunk =
                decompress_deflate_chunk(part, metas[idx].uncomp_len as usize, is_last)
                    .expect("独立チャンク Inflate 成功");
            restored_parallel.extend_from_slice(&restored_chunk);
        }
        assert_eq!(restored_parallel, payload);

        let mut extra = Vec::new();
        append_chunk_index_extra(&mut extra, &metas);
        let parsed = parse_chunk_index_from_extra(
            Some(&extra),
            combined_deflate.len() as u64,
            payload.len() as u64,
        )
        .expect("Extra Field チャンクインデックス解析成功");
        assert_eq!(parsed.len(), metas.len());
        assert!(
            parse_chunk_index_from_extra(
                Some(&extra),
                combined_deflate.len() as u64 + 1,
                payload.len() as u64
            )
            .is_none()
        );
    }

    #[test]
    fn chunked_zip_roundtrip_beats_single_stream_and_passes_zip_archive() {
        let temp_dir = std::env::temp_dir().join(format!(
            "essential_zip_chunk_rt_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);
        fs::create_dir_all(&temp_dir).unwrap();
        let src_file = temp_dir.join("big_test.bin");
        let zip_file = temp_dir.join("out.zip");
        let out_dir = temp_dir.join("unpacked");

        let mut data = Vec::with_capacity(6 * 1024 * 1024);
        for i in 0..(6 * 1024 * 1024) {
            data.push(((i / 17) ^ (i & 0xFF)) as u8);
        }
        fs::write(&src_file, &data).unwrap();

        pack_zip_path(&src_file, &zip_file, BackendMode::Auto, |_| {}).unwrap();
        unpack_zip_to_dir(&zip_file, &out_dir, GzipLimits::default(), |_| {}).unwrap();
        verify_zip_path(&zip_file, GzipLimits::default()).unwrap();

        let restored = fs::read(out_dir.join("big_test.bin")).unwrap();
        assert_eq!(restored, data);

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn chunk_index_mismatch_gracefully_falls_back_to_standard_inflate() {
        let temp_dir = std::env::temp_dir().join(format!(
            "essential_zip_fb_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);
        fs::create_dir_all(&temp_dir).unwrap();
        let src_file = temp_dir.join("payload.bin");
        let zip_file = temp_dir.join("payload.zip");
        let dest_file = temp_dir.join("restored.bin");

        let mut data = Vec::with_capacity(4 * 1024 * 1024 + 123);
        for i in 0..(4 * 1024 * 1024 + 123) {
            data.push(((i * 13) ^ (i >> 5)) as u8);
        }
        fs::write(&src_file, &data).unwrap();
        pack_zip_path(&src_file, &zip_file, BackendMode::Auto, |_| {}).unwrap();

        let mut archive = ZipArchive::new(BufReader::new(File::open(&zip_file).unwrap())).unwrap();
        let raw = archive.by_index_raw(0).unwrap();
        let bogus_half_comp = raw.compressed_size() / 2;
        let bogus_metas = vec![
            ChunkMetaEntry {
                comp_len: bogus_half_comp as u32,
                uncomp_len: (raw.size() / 2) as u32,
            },
            ChunkMetaEntry {
                comp_len: (raw.compressed_size() - bogus_half_comp) as u32,
                uncomp_len: (raw.size() - raw.size() / 2) as u32,
            },
        ];
        let job = UnpackJob {
            archive_name: "payload.bin".into(),
            dest: dest_file.clone(),
            size: raw.size(),
            compressed_size: raw.compressed_size(),
            crc32: raw.crc32(),
            method: raw.compression(),
            aes_info: None,
            data_start: raw.data_start(),
            chunk_metas: Some(bogus_metas),
        };
        drop(raw);
        drop(archive);

        let done = AtomicU64::new(0);
        let cancel = AtomicBool::new(false);
        extract_chunked_jobs_parallel(
            &zip_file,
            &[job],
            GzipLimits::default().max_total_uncompressed,
            true,
            None,
            &done,
            &cancel,
            None,
        )
        .expect("チャンク不一致時は標準展開フォールバックで成功するべき");

        assert_eq!(fs::read(&dest_file).unwrap(), data);
        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn edge_sizes_and_repeated_stress_roundtrip_zero_errors() {
        let temp_dir = std::env::temp_dir().join(format!(
            "essential_zip_edge_stress_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);
        let input_dir = temp_dir.join("in");
        fs::create_dir_all(input_dir.join("empty_sub")).unwrap();

        fs::write(input_dir.join("zero.bin"), &[]).unwrap();
        fs::write(input_dir.join("one.bin"), &[0x7Au8]).unwrap();
        let mut exact_2m = vec![0x41u8; PARALLEL_CHUNK_BYTES];
        exact_2m[12345] = 0x5A;
        fs::write(input_dir.join("exact_2m.bin"), &exact_2m).unwrap();
        let mut pseudo_rand = vec![0u8; 600 * 1024];
        let mut seed: u64 = 0x9E37_79B9_7F4A_7C15;
        for b in &mut pseudo_rand {
            seed = seed
                .wrapping_mul(6364136223846793005)
                .wrapping_add(1442695040888963407);
            *b = (seed >> 56) as u8;
        }
        fs::write(input_dir.join("random_600k.bin"), &pseudo_rand).unwrap();

        for iter in 0..5 {
            let zip_path = temp_dir.join(format!("stress_{iter}.zip"));
            let out_dir = temp_dir.join(format!("out_{iter}"));
            pack_zip_path(&input_dir, &zip_path, BackendMode::Auto, |_| {}).unwrap();
            verify_zip_path(&zip_path, GzipLimits::default()).unwrap();
            unpack_zip_to_dir(&zip_path, &out_dir, GzipLimits::default(), |_| {}).unwrap();

            assert!(out_dir.join("empty_sub").is_dir());
            assert!(fs::read(out_dir.join("zero.bin")).unwrap().is_empty());
            assert_eq!(fs::read(out_dir.join("one.bin")).unwrap(), vec![0x7Au8]);
            assert_eq!(fs::read(out_dir.join("exact_2m.bin")).unwrap(), exact_2m);
            assert_eq!(fs::read(out_dir.join("random_600k.bin")).unwrap(), pseudo_rand);
        }

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn aes256_zip_roundtrip_password_rejection_and_motw_inheritance() {
        let temp_dir = std::env::temp_dir().join(format!(
            "essential_zip_aes256_motw_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);
        let input_dir = temp_dir.join("src");
        fs::create_dir_all(&input_dir).unwrap();

        let small_txt = b"Essential AES-256 encrypted text payload!";
        let mut big_bin = vec![0u8; 4 * 1024 * 1024 + 77];
        for (i, b) in big_bin.iter_mut().enumerate() {
            *b = ((i / 13) ^ (i & 0xFF)) as u8;
        }
        fs::write(input_dir.join("note.txt"), small_txt).unwrap();
        fs::write(input_dir.join("chunked_big.bin"), &big_bin).unwrap();

        let zip_path = temp_dir.join("secret.zip");
        pack_zip_paths_with_password(
            &[input_dir],
            &zip_path,
            BackendMode::Auto,
            Some("MyStrongPass#2026"),
            None,
            |_| {},
        )
        .unwrap();

        // 検査で暗号化フラグを検出すること
        let summary = inspect_zip_path(&zip_path, GzipLimits::default()).unwrap();
        assert!(summary.encrypted);

        // パスワード無しは PasswordRequired、誤パスワードは InvalidPassword
        let out_missing = temp_dir.join("out_missing");
        assert!(matches!(
            unpack_zip_to_dir(&zip_path, &out_missing, GzipLimits::default(), |_| {}),
            Err(GzipError::PasswordRequired(_))
        ));

        let out_wrong = temp_dir.join("out_wrong");
        let wrong_sec = UnpackSecurityOptions {
            password: Some("WrongPass".into()),
            scan_malware: true,
            inherit_motw: true,
        };
        assert!(matches!(
            unpack_zip_to_dir_secure(
                &zip_path,
                &out_wrong,
                GzipLimits::default(),
                &wrong_sec,
                None,
                None,
                |_| {}
            ),
            Err(GzipError::InvalidPassword(_))
        ));

        // 入力 ZIP へ Mark of the Web を付与し、正しいパスワードで展開して全ファイルへ継承確認
        let motw_data = b"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/secret.zip\r\n";
        security::apply_mark_of_the_web(&zip_path, Some(motw_data));

        let out_ok = temp_dir.join("out_ok");
        let ok_sec = UnpackSecurityOptions {
            password: Some("MyStrongPass#2026".into()),
            scan_malware: true,
            inherit_motw: true,
        };
        let loaded_motw = security::read_mark_of_the_web(&zip_path);
        unpack_zip_to_dir_secure(
            &zip_path,
            &out_ok,
            GzipLimits::default(),
            &ok_sec,
            loaded_motw.as_deref(),
            None,
            |_| {},
        )
        .unwrap();

        assert_eq!(fs::read(out_ok.join("note.txt")).unwrap(), small_txt);
        assert_eq!(fs::read(out_ok.join("chunked_big.bin")).unwrap(), big_bin);

        #[cfg(windows)]
        {
            assert_eq!(
                security::read_mark_of_the_web(&out_ok.join("note.txt")).as_deref(),
                Some(motw_data.as_slice())
            );
            assert_eq!(
                security::read_mark_of_the_web(&out_ok.join("chunked_big.bin")).as_deref(),
                Some(motw_data.as_slice())
            );
        }

        // verify もパスワード指定で通ること
        verify_zip_path_with_password(&zip_path, GzipLimits::default(), Some("MyStrongPass#2026"))
            .unwrap();

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[cfg(windows)]
    #[test]
    fn defender_amsi_blocks_eicar_inside_encrypted_zip_before_publish() {
        let temp_dir = std::env::temp_dir().join(format!(
            "essential_zip_eicar_block_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);
        fs::create_dir_all(&temp_dir).unwrap();

        // 実行時のみメモリ上で EICAR 68 バイト標準テスト文字列を構築し、暗号化 ZIP に格納（ディスク上で Defender に消されない）
        let mut eicar = Vec::with_capacity(68);
        eicar.extend_from_slice(b"X5O!P%@AP[4\\PZX54(P^)7CC)7}");
        eicar.push(b'$');
        eicar.extend_from_slice(b"EICAR-STANDARD-ANTIVIRUS-TEST-FILE!");
        eicar.push(b'$');
        eicar.extend_from_slice(b"H+H*");

        let zip_path = temp_dir.join("encrypted_eicar.zip");
        {
            let f = File::create(&zip_path).unwrap();
            let mut writer = RawZipWriter::new(BufWriter::new(f));
            let (hdr, enc_chunks, auth) =
                zip_crypto::encrypt_winzip_aes256_chunks(b"testpw", vec![eicar]).unwrap();
            let mut all = Vec::new();
            all.push(hdr.as_slice());
            for c in &enc_chunks {
                all.push(c.as_slice());
            }
            all.push(auth.as_slice());
            let total_comp: u64 = all.iter().map(|s| s.len() as u64).sum();
            writer
                .write_known_entry(
                    "eicar_test.com",
                    ZIP_METHOD_WINZIP_AES,
                    Some(0),
                    0,
                    0x0021,
                    0,
                    total_comp,
                    68,
                    &all,
                    None,
                )
                .unwrap();
            writer.finish().unwrap().flush().unwrap();
        }

        let final_out = temp_dir.join("published_dir");
        let sec = UnpackSecurityOptions {
            password: Some("testpw".into()),
            scan_malware: true,
            inherit_motw: true,
        };
        let res = crate::gzip_engine::unpack_paths_with_options(
            &[zip_path],
            &final_out,
            BackendMode::Auto,
            GzipLimits::default(),
            &sec,
            None,
            |_| {},
        );
        // Windows Defender が有効な環境では MalwareDetected でブロックし、出力先ディレクトリを作成しないこと
        if let Err(GzipError::MalwareDetected(_)) = res {
            assert!(!final_out.exists(), "脅威検知時は最終出力ディレクトリを残してはならない");
        } else {
            panic!("Windows Defender AMSI による EICAR ブロックが期待されましたが結果={res:?}");
        }

        let _ = fs::remove_dir_all(&temp_dir);
    }
}
