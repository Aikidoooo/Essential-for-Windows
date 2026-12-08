//! CPU と GPU が協調して CGA1 ストリームを圧縮・展開・検証するスケジューラ。
//! - 仕様書 5.4/5.5/5.6 準拠:
//!   - 論理コア数上限の CPU 並列処理 (`rayon`) と GPU バッチ (上限4件) の協調
//!   - 初期 GPU 閾値 1 MiB、メモリ予算 256 MiB / 先読みウィンドウ 8 チャンク制御
//!   - Auto 時のシームレス CPU フォールバック、順序保持書き込み、段階別計測

use std::io::{Read, Write};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;

use rayon::prelude::*;

use crate::gzip_engine::cga1::{
    self, CgaError, CgaLimits, CODEC_RAW, DEFAULT_NOMINAL_CHUNK_LEN, FrameHeaderRaw,
    ParsedCodec1Frame,
};
use crate::gzip_engine::gpu;
use crate::gzip_engine::{BackendMode, EncodeOptions, GzipError, ProcessStats, ProgressEvent};

const MAX_INFLIGHT_CHUNKS: usize = 8;
const GPU_BATCH_LIMIT: usize = 4;
const DEFAULT_GPU_THRESHOLD: usize = 4 * 1024 * 1024; // 4 MiB（小〜中入力はマルチコア CPU 優先）
const INITIAL_MEMORY_BUDGET_BYTES: usize = 256 * 1024 * 1024; // 256 MiB

/// 読み取りストリームを CGA1 形式で圧縮し出力ストリームへ書き込む。
pub fn encode_cga_stream(
    mut input: impl Read,
    mut output: impl Write,
    options: &EncodeOptions,
    cancel: Option<&AtomicBool>,
    mut on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    let t_total = Instant::now();
    let nominal = cga1::validate_nominal_chunk_len(options.nominal_chunk_len.max(DEFAULT_NOMINAL_CHUNK_LEN.min(options.nominal_chunk_len)))
        .map_err(GzipError::from)?;
    let nominal_usize = nominal as usize;

    cga1::write_header(&mut output, nominal)?;

    // Auto 時は 1 MiB 以上のチャンクを GPU 対象とし、Gpu 明示時はサイズに関わらず GPU 初期化を必須とする
    let gpu_threshold = if options.backend == BackendMode::Gpu {
        1
    } else {
        options.gpu_chunk_threshold.unwrap_or(DEFAULT_GPU_THRESHOLD)
    };

    let mut gpu_disabled_for_run = options.backend == BackendMode::Cpu;
    let mut gpu_ctx = if !gpu_disabled_for_run {
        match gpu::acquire_gpu_context() {
            Ok(ctx) => Some(ctx),
            Err(reason) => {
                if options.backend == BackendMode::Gpu {
                    return Err(GzipError::GpuUnavailable(reason));
                }
                gpu_disabled_for_run = true;
                None
            }
        }
    } else {
        None
    };

    let mut total_crc_hasher = crc32fast::Hasher::new();
    let mut frame_count = 0u64;
    let mut total_input = 0u64;
    let mut total_output = 16u64; // ヘッダ 16B
    let mut codec0_chunks = 0u64;
    let mut codec1_chunks = 0u64;
    let mut cpu_chunks = 0u64;
    let mut gpu_chunks = 0u64;
    let mut gpu_fallbacks = 0u64;

    let mut read_ms = 0.0;
    let mut compute_ms = 0.0;
    let mut gpu_upload_ms = 0.0;
    let mut gpu_kernel_ms = 0.0;
    let mut gpu_readback_ms = 0.0;
    let mut write_ms = 0.0;

    let mut generation: u64 = 1;
    let mut eof = false;

    while !eof {
        check_cancelled(cancel)?;

        // 先読み 8 チャンク・メモリ予算 256 MiB 以内で読み込む
        let t_r = Instant::now();
        let mut window_chunks: Vec<Vec<u8>> = Vec::with_capacity(MAX_INFLIGHT_CHUNKS);
        let mut window_bytes = 0usize;
        while window_chunks.len() < MAX_INFLIGHT_CHUNKS
            && window_bytes + nominal_usize <= INITIAL_MEMORY_BUDGET_BYTES
        {
            let chunk = read_chunk(&mut input, nominal_usize)?;
            if chunk.is_empty() {
                eof = true;
                break;
            }
            let len = chunk.len();
            total_input = total_input
                .checked_add(len as u64)
                .ok_or_else(|| GzipError::LimitExceeded("入力サイズが上限を超えました".into()))?;
            window_bytes += len;
            window_chunks.push(chunk);
            if len < nominal_usize {
                eof = true;
                break;
            }
        }
        read_ms += t_r.elapsed().as_secs_f64() * 1000.0;

        if window_chunks.is_empty() {
            break;
        }

        on_progress(ProgressEvent {
            read_bytes: total_input,
            committed_bytes: total_input - window_bytes as u64,
            total_bytes: options.total_bytes_hint.unwrap_or(total_input),
            phase: "圧縮計算中",
        });

        // 各チャンクを順序を保ってエンコード（GPU バッチは最大4件、不足や小チャンクは CPU 並列）
        let mut encoded_window: Vec<Option<(u64, u8, Vec<u8>, u32, bool)>> = vec![None; window_chunks.len()];
        let mut idx = 0usize;

        while idx < window_chunks.len() {
            check_cancelled(cancel)?;
            let remaining = window_chunks.len() - idx;
            let batch_end = idx + remaining.min(GPU_BATCH_LIMIT);

            let batch_slice = &window_chunks[idx..batch_end];
            let can_try_gpu = !gpu_disabled_for_run
                && gpu_ctx.is_some()
                && (options.backend == BackendMode::Gpu || batch_slice.len() >= 2)
                && batch_slice
                    .iter()
                    .any(|c| c.len() >= gpu_threshold && cga1::FIXED_DICT_ELEM_LEN <= c.len());

            if can_try_gpu {
                let ctx = gpu_ctx.as_ref().unwrap();
                let cur_gen = generation;
                let refs: Vec<&[u8]> = window_chunks[idx..batch_end].iter().map(|v| v.as_slice()).collect();
                let t_c = Instant::now();
                match ctx.encode_batch(&refs, nominal_usize) {
                    Ok(batch_out) => {
                        compute_ms += t_c.elapsed().as_secs_f64() * 1000.0;
                        gpu_upload_ms += batch_out.timing.upload_ms;
                        gpu_kernel_ms += batch_out.timing.kernel_ms;
                        gpu_readback_ms += batch_out.timing.readback_ms;

                        if !batch_out.overflow_indices.is_empty() {
                            if options.backend == BackendMode::Gpu {
                                return Err(GzipError::GpuUnavailable(
                                    "GPU 圧縮の出力領域が不足しました".into(),
                                ));
                            }
                            // オーバーフローしたチャンクだけ CPU で再処理する
                            gpu_fallbacks += batch_out.overflow_indices.len() as u64;
                        }

                        let overflow_set: std::collections::HashSet<usize> =
                            batch_out.overflow_indices.into_iter().collect();

                        for (offset, (codec, payload)) in batch_out.frames.into_iter().enumerate() {
                            let target = idx + offset;
                            let chunk = &window_chunks[target];
                            let crc = cga1::crc32_iso_hdlc(chunk);
                            if overflow_set.contains(&offset) {
                                let (c_codec, c_payload) = cga1::encode_chunk_cpu(chunk, nominal_usize);
                                encoded_window[target] = Some((cur_gen, c_codec, c_payload, crc, false));
                            } else {
                                encoded_window[target] = Some((cur_gen, codec, payload, crc, true));
                            }
                        }
                    }
                    Err(err_msg) => {
                        if options.backend == BackendMode::Gpu {
                            gpu::invalidate_gpu_cache();
                            return Err(GzipError::GpuUnavailable(err_msg));
                        }
                        // Auto 時: 世代を進めて新規 GPU 投入を停止し、未確定バッチを CPU 並列へ切り替える
                        generation += 1;
                        gpu_disabled_for_run = true;
                        gpu_ctx = None;
                        gpu::invalidate_gpu_cache();
                        gpu_fallbacks += 1;

                        let t_cpu = Instant::now();
                        let cpu_res: Vec<(u8, Vec<u8>, u32)> = window_chunks[idx..batch_end]
                            .par_iter()
                            .map(|chunk| {
                                let (codec, payload) = cga1::encode_chunk_cpu(chunk, nominal_usize);
                                let crc = cga1::crc32_iso_hdlc(chunk);
                                (codec, payload, crc)
                            })
                            .collect();
                        compute_ms += t_cpu.elapsed().as_secs_f64() * 1000.0;

                        let new_gen = generation;
                        for (offset, (codec, payload, crc)) in cpu_res.into_iter().enumerate() {
                            encoded_window[idx + offset] = Some((new_gen, codec, payload, crc, false));
                        }
                    }
                }
            } else {
                let t_cpu = Instant::now();
                let cpu_res: Vec<(u8, Vec<u8>, u32)> = window_chunks[idx..batch_end]
                    .par_iter()
                    .map(|chunk| {
                        let (codec, payload) = cga1::encode_chunk_cpu(chunk, nominal_usize);
                        let crc = cga1::crc32_iso_hdlc(chunk);
                        (codec, payload, crc)
                    })
                    .collect();
                compute_ms += t_cpu.elapsed().as_secs_f64() * 1000.0;

                let cur_gen = generation;
                for (offset, (codec, payload, crc)) in cpu_res.into_iter().enumerate() {
                    encoded_window[idx + offset] = Some((cur_gen, codec, payload, crc, false));
                }
            }

            idx = batch_end;
        }

        // 順序通りに全チャンク CRC 更新およびフレーム書き出し
        let t_w = Instant::now();
        for (i, item_opt) in encoded_window.into_iter().enumerate() {
            let chunk = &window_chunks[i];
            total_crc_hasher.update(chunk);

            let (_gen, codec, payload, chunk_crc, used_gpu) =
                item_opt.expect("全チャンク結果が揃っている必要があります");
            cga1::write_data_frame(&mut output, codec, chunk.len() as u32, chunk_crc, &payload)?;

            frame_count += 1;
            total_output += 20 + payload.len() as u64;
            if codec == CODEC_RAW {
                codec0_chunks += 1;
            } else {
                codec1_chunks += 1;
            }
            if used_gpu {
                gpu_chunks += 1;
            } else {
                cpu_chunks += 1;
            }
        }
        write_ms += t_w.elapsed().as_secs_f64() * 1000.0;

        on_progress(ProgressEvent {
            read_bytes: total_input,
            committed_bytes: total_input,
            total_bytes: options.total_bytes_hint.unwrap_or(total_input),
            phase: "書き込み完了",
        });
    }

    let final_crc = if frame_count == 0 {
        0
    } else {
        total_crc_hasher.finalize()
    };
    cga1::write_footer(&mut output, frame_count, total_input, final_crc)?;
    total_output += 24;
    output.flush()?;

    let elapsed_ms = t_total.elapsed().as_secs_f64() * 1000.0;
    let throughput = if elapsed_ms > 0.001 {
        (total_input as f64 / (1024.0 * 1024.0)) / (elapsed_ms / 1000.0)
    } else {
        0.0
    };
    let ratio = if total_input > 0 {
        (total_output as f64 / total_input as f64) * 100.0
    } else {
        100.0
    };

    let (adapter_name, adapter_backend) = if let Some(ctx) = &gpu_ctx {
        (ctx.probe.adapter_name.clone(), ctx.probe.backend.clone())
    } else {
        let p = gpu::probe_gpu_info();
        (p.adapter_name, p.backend)
    };

    let backend_used = match (gpu_chunks > 0, cpu_chunks > 0) {
        (true, true) => "hybrid(cpu+gpu)",
        (true, false) => "gpu",
        (false, _) => "cpu",
    };

    Ok(ProcessStats {
        format: "CGA1".into(),
        backend_requested: options.backend.as_str().into(),
        backend_used: backend_used.into(),
        adapter_name,
        adapter_backend,
        input_bytes: total_input,
        output_bytes: total_output,
        compression_ratio_percent: ratio,
        chunk_count: frame_count,
        codec0_chunks,
        codec1_chunks,
        cpu_chunks,
        gpu_chunks,
        gpu_fallbacks,
        elapsed_ms,
        throughput_mib_per_sec: throughput,
        crc32: final_crc,
        read_ms,
        compute_ms,
        gpu_upload_ms,
        gpu_kernel_ms,
        gpu_readback_ms,
        write_ms,
    })
}

/// CGA1 ストリームを展開（または verify_only 時は出力先へ書かずに全検査）する。
pub fn decode_cga_stream(
    mut input: impl Read,
    mut output: Option<&mut dyn Write>,
    backend: BackendMode,
    limits: CgaLimits,
    total_input_hint: Option<u64>,
    cancel: Option<&AtomicBool>,
    mut on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    let t_total = Instant::now();
    let nominal_chunk_len = cga1::read_and_verify_header(&mut input)?;

    let mut gpu_disabled_for_run = backend == BackendMode::Cpu;
    let mut gpu_ctx = if !gpu_disabled_for_run {
        match gpu::acquire_gpu_context() {
            Ok(ctx) => Some(ctx),
            Err(reason) => {
                if backend == BackendMode::Gpu {
                    return Err(GzipError::GpuUnavailable(reason));
                }
                gpu_disabled_for_run = true;
                None
            }
        }
    } else {
        None
    };

    let mut total_crc_hasher = crc32fast::Hasher::new();
    let mut frame_count = 0u64;
    let mut total_uncompressed = 0u64;
    let mut total_encoded_bytes = 16u64;
    let mut codec0_chunks = 0u64;
    let mut codec1_chunks = 0u64;
    let mut cpu_chunks = 0u64;
    let mut gpu_chunks = 0u64;
    let mut gpu_fallbacks = 0u64;
    let mut saw_short_frame = false;

    let mut read_ms = 0.0;
    let mut compute_ms = 0.0;
    let mut gpu_upload_ms = 0.0;
    let mut gpu_kernel_ms = 0.0;
    let mut gpu_readback_ms = 0.0;
    let mut write_ms = 0.0;

    enum QueuedFrame {
        Raw {
            payload: Vec<u8>,
            expected_crc: u32,
        },
        Pdef {
            parsed: ParsedCodec1Frame,
            expected_crc: u32,
        },
    }

    loop {
        check_cancelled(cancel)?;
        let t_r = Instant::now();
        let mut queue: Vec<QueuedFrame> = Vec::with_capacity(MAX_INFLIGHT_CHUNKS);
        let mut queue_uncomp_bytes = 0usize;
        let mut reached_end = None;

        while queue.len() < MAX_INFLIGHT_CHUNKS
            && queue_uncomp_bytes + nominal_chunk_len as usize <= INITIAL_MEMORY_BUDGET_BYTES
        {
            match cga1::read_frame_header(&mut input)? {
                FrameHeaderRaw::Data {
                    codec,
                    uncompressed_len,
                    payload_len,
                    chunk_crc32,
                } => {
                    if saw_short_frame {
                        return Err(GzipError::Corrupted(
                            "公称チャンク長未満のフレームの後にデータフレームが続いています".into(),
                        ));
                    }
                    if uncompressed_len == 0 || uncompressed_len > nominal_chunk_len {
                        return Err(GzipError::Corrupted(format!(
                            "フレーム展開長が範囲外(1..={nominal_chunk_len})です: {uncompressed_len}"
                        )));
                    }
                    if uncompressed_len < nominal_chunk_len {
                        saw_short_frame = true;
                    }

                    frame_count = frame_count
                        .checked_add(1)
                        .ok_or_else(|| GzipError::LimitExceeded("フレーム数オーバーフロー".into()))?;
                    if frame_count > limits.max_frames {
                        return Err(GzipError::LimitExceeded("フレーム数が上限を超過しました".into()));
                    }
                    total_uncompressed = total_uncompressed
                        .checked_add(uncompressed_len as u64)
                        .ok_or_else(|| GzipError::LimitExceeded("総展開量オーバーフロー".into()))?;
                    if total_uncompressed > limits.max_total_uncompressed {
                        return Err(GzipError::LimitExceeded("展開総量が上限を超過しました".into()));
                    }

                    let payload = cga1::read_payload_exact(&mut input, payload_len as usize)?;
                    total_encoded_bytes += 20 + payload_len as u64;
                    queue_uncomp_bytes += uncompressed_len as usize;

                    if codec == CODEC_RAW {
                        if payload_len != uncompressed_len {
                            return Err(GzipError::Corrupted(
                                "Codec 0 の本文長が展開長と一致しません".into(),
                            ));
                        }
                        codec0_chunks += 1;
                        queue.push(QueuedFrame::Raw {
                            payload,
                            expected_crc: chunk_crc32,
                        });
                    } else {
                        let parsed = cga1::parse_codec1_payload(&payload, uncompressed_len)?;
                        codec1_chunks += 1;
                        queue.push(QueuedFrame::Pdef {
                            parsed,
                            expected_crc: chunk_crc32,
                        });
                    }
                }
                FrameHeaderRaw::End {
                    frame_count: decl_frames,
                    total_uncompressed: decl_total,
                    total_crc32: decl_crc,
                } => {
                    cga1::ensure_eof(&mut input)?;
                    total_encoded_bytes += 24;
                    reached_end = Some((decl_frames, decl_total, decl_crc));
                    break;
                }
            }
        }
        read_ms += t_r.elapsed().as_secs_f64() * 1000.0;

        if !queue.is_empty() {
            // Codec 1 フレームのうち GPU バッチで処理できるものを抽出（最大 4 件ずつ）
            let mut decoded_results: Vec<Option<(Vec<u8>, u32, bool)>> = vec![None; queue.len()];

            // Raw フレームはそのまま検証可能
            let mut pdef_indices = Vec::new();
            for (i, item) in queue.iter().enumerate() {
                if let QueuedFrame::Pdef { parsed, .. } = item {
                    let threshold = if backend == BackendMode::Gpu {
                        1
                    } else {
                        DEFAULT_GPU_THRESHOLD
                    };
                    if !gpu_disabled_for_run
                        && gpu_ctx.is_some()
                        && (parsed.uncompressed_len as usize) >= threshold
                    {
                        pdef_indices.push(i);
                    }
                }
            }

            // GPU バッチ復号
            for batch in pdef_indices.chunks(GPU_BATCH_LIMIT) {
                check_cancelled(cancel)?;
                if gpu_disabled_for_run || gpu_ctx.is_none() {
                    break;
                }
                let ctx = gpu_ctx.as_ref().unwrap();
                let frame_refs: Vec<&ParsedCodec1Frame> = batch
                    .iter()
                    .map(|&i| match &queue[i] {
                        QueuedFrame::Pdef { parsed, .. } => parsed,
                        _ => unreachable!(),
                    })
                    .collect();

                let t_c = Instant::now();
                match ctx.decode_batch(&frame_refs) {
                    Ok(gpu_out) => {
                        compute_ms += t_c.elapsed().as_secs_f64() * 1000.0;
                        gpu_upload_ms += gpu_out.timing.upload_ms;
                        gpu_kernel_ms += gpu_out.timing.kernel_ms;
                        gpu_readback_ms += gpu_out.timing.readback_ms;

                        for (b_i, res) in gpu_out.decoded_chunks.into_iter().enumerate() {
                            let q_i = batch[b_i];
                            let expected_crc = match &queue[q_i] {
                                QueuedFrame::Pdef { expected_crc, .. } => *expected_crc,
                                _ => unreachable!(),
                            };
                            match res {
                                Ok(bytes) => {
                                    let actual_crc = cga1::crc32_iso_hdlc(&bytes);
                                    if actual_crc != expected_crc {
                                        if backend == BackendMode::Gpu {
                                            return Err(GzipError::Corrupted(format!(
                                                "GPU 展開チャンクの CRC が一致しません (期待 0x{expected_crc:08X}, 実際 0x{actual_crc:08X})"
                                            )));
                                        }
                                        // 仕様書 5.5: Auto では GPU 失敗チャンクを CPU で再検証する
                                        gpu_fallbacks += 1;
                                        if let QueuedFrame::Pdef { parsed, .. } = &queue[q_i] {
                                            let cpu_bytes = cga1::decode_codec1_cpu(parsed)?;
                                            let cpu_crc = cga1::crc32_iso_hdlc(&cpu_bytes);
                                            if cpu_crc != expected_crc {
                                                return Err(GzipError::Corrupted(format!(
                                                    "チャンク CRC 不一致（破損入力）: 期待 0x{expected_crc:08X}, 実際 0x{cpu_crc:08X}"
                                                )));
                                            }
                                            decoded_results[q_i] = Some((cpu_bytes, expected_crc, false));
                                        }
                                    } else {
                                        decoded_results[q_i] = Some((bytes, expected_crc, true));
                                    }
                                }
                                Err(err) => {
                                    if backend == BackendMode::Gpu {
                                        return Err(GzipError::Corrupted(err.to_string()));
                                    }
                                    // CPU で再検証し、CPU も失敗すれば破損入力として中止
                                    gpu_fallbacks += 1;
                                    if let QueuedFrame::Pdef { parsed, .. } = &queue[q_i] {
                                        let cpu_bytes = cga1::decode_codec1_cpu(parsed)?;
                                        let cpu_crc = cga1::crc32_iso_hdlc(&cpu_bytes);
                                        if cpu_crc != expected_crc {
                                            return Err(GzipError::Corrupted(format!(
                                                "チャンク CRC 不一致: 期待 0x{expected_crc:08X}, 実際 0x{cpu_crc:08X}"
                                            )));
                                        }
                                        decoded_results[q_i] = Some((cpu_bytes, expected_crc, false));
                                    }
                                }
                            }
                        }
                    }
                    Err(reason) => {
                        if backend == BackendMode::Gpu {
                            gpu::invalidate_gpu_cache();
                            return Err(GzipError::GpuUnavailable(reason));
                        }
                        gpu_disabled_for_run = true;
                        gpu_ctx = None;
                        gpu::invalidate_gpu_cache();
                        gpu_fallbacks += 1;
                    }
                }
            }

            // 未確定項目（Raw または CPU 分・フォールバック分）を CPU 並列で処理
            let cpu_needed: Vec<usize> = (0..queue.len())
                .filter(|&i| decoded_results[i].is_none())
                .collect();

            if !cpu_needed.is_empty() {
                let t_cpu = Instant::now();
                let cpu_out: Result<Vec<(usize, Vec<u8>, u32)>, CgaError> = cpu_needed
                    .par_iter()
                    .map(|&i| match &queue[i] {
                        QueuedFrame::Raw { payload, expected_crc } => {
                            let crc = cga1::crc32_iso_hdlc(payload);
                            if crc != *expected_crc {
                                return Err(CgaError::Corrupted(format!(
                                    "Codec 0 チャンク CRC 不一致: 期待 0x{expected_crc:08X}, 実際 0x{crc:08X}"
                                )));
                            }
                            Ok((i, payload.clone(), *expected_crc))
                        }
                        QueuedFrame::Pdef { parsed, expected_crc } => {
                            let bytes = cga1::decode_codec1_cpu(parsed)?;
                            let crc = cga1::crc32_iso_hdlc(&bytes);
                            if crc != *expected_crc {
                                return Err(CgaError::Corrupted(format!(
                                    "Codec 1 チャンク CRC 不一致: 期待 0x{expected_crc:08X}, 実際 0x{crc:08X}"
                                )));
                            }
                            Ok((i, bytes, *expected_crc))
                        }
                    })
                    .collect();
                compute_ms += t_cpu.elapsed().as_secs_f64() * 1000.0;

                for (i, bytes, crc) in cpu_out? {
                    decoded_results[i] = Some((bytes, crc, false));
                }
            }

            // 順序通りに書き込み・全体 CRC 更新
            let t_w = Instant::now();
            for item_opt in decoded_results {
                let (bytes, _crc, used_gpu) = item_opt.expect("全復号結果が存在する必要があります");
                total_crc_hasher.update(&bytes);
                if let Some(writer) = output.as_deref_mut() {
                    writer.write_all(&bytes)?;
                }
                if used_gpu {
                    gpu_chunks += 1;
                } else {
                    cpu_chunks += 1;
                }
            }
            write_ms += t_w.elapsed().as_secs_f64() * 1000.0;

            on_progress(ProgressEvent {
                read_bytes: total_encoded_bytes,
                committed_bytes: total_uncompressed,
                total_bytes: total_input_hint.unwrap_or(total_encoded_bytes),
                phase: "展開・検証中",
            });
        }

        if let Some((decl_frames, decl_total, decl_crc)) = reached_end {
            if decl_frames != frame_count {
                return Err(GzipError::Corrupted(format!(
                    "終端フレーム数({decl_frames})と実フレーム数({frame_count})が一致しません"
                )));
            }
            if decl_total != total_uncompressed {
                return Err(GzipError::Corrupted(format!(
                    "終端展開総量({decl_total})と実展開総量({total_uncompressed})が一致しません"
                )));
            }
            let actual_crc = if frame_count == 0 {
                0
            } else {
                total_crc_hasher.finalize()
            };
            if decl_crc != actual_crc {
                return Err(GzipError::Corrupted(format!(
                    "全復元データの CRC が一致しません (期待 0x{decl_crc:08X}, 実際 0x{actual_crc:08X})"
                )));
            }

            if let Some(writer) = output.as_deref_mut() {
                writer.flush()?;
            }

            let elapsed_ms = t_total.elapsed().as_secs_f64() * 1000.0;
            let throughput = if elapsed_ms > 0.001 {
                (total_uncompressed as f64 / (1024.0 * 1024.0)) / (elapsed_ms / 1000.0)
            } else {
                0.0
            };
            let ratio = if total_uncompressed > 0 {
                (total_encoded_bytes as f64 / total_uncompressed as f64) * 100.0
            } else {
                100.0
            };

            let (adapter_name, adapter_backend) = if let Some(ctx) = &gpu_ctx {
                (ctx.probe.adapter_name.clone(), ctx.probe.backend.clone())
            } else {
                let p = gpu::probe_gpu_info();
                (p.adapter_name, p.backend)
            };

            let backend_used = match (gpu_chunks > 0, cpu_chunks > 0) {
                (true, true) => "hybrid(cpu+gpu)",
                (true, false) => "gpu",
                (false, _) => "cpu",
            };

            return Ok(ProcessStats {
                format: "CGA1".into(),
                backend_requested: backend.as_str().into(),
                backend_used: backend_used.into(),
                adapter_name,
                adapter_backend,
                input_bytes: total_encoded_bytes,
                output_bytes: total_uncompressed,
                compression_ratio_percent: ratio,
                chunk_count: frame_count,
                codec0_chunks,
                codec1_chunks,
                cpu_chunks,
                gpu_chunks,
                gpu_fallbacks,
                elapsed_ms,
                throughput_mib_per_sec: throughput,
                crc32: actual_crc,
                read_ms,
                compute_ms,
                gpu_upload_ms,
                gpu_kernel_ms,
                gpu_readback_ms,
                write_ms,
            });
        }
    }
}

fn read_chunk(input: &mut impl Read, max_len: usize) -> Result<Vec<u8>, GzipError> {
    let mut buf = vec![0u8; max_len];
    let mut total = 0usize;
    while total < max_len {
        match input.read(&mut buf[total..]) {
            Ok(0) => break,
            Ok(n) => total += n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(GzipError::Io(e.to_string())),
        }
    }
    buf.truncate(total);
    Ok(buf)
}

fn check_cancelled(cancel: Option<&AtomicBool>) -> Result<(), GzipError> {
    if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
        return Err(GzipError::Cancelled);
    }
    Ok(())
}
