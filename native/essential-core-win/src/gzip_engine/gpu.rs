//! `wgpu` + WGSL による GPU 並列圧縮・展開エンジン。
//! - シングルトンキャッシュにより 2 回目以降の GPU 起動オーバーヘッドを最小化
//! - `COZIP_DISABLE_GPU=1` 環境変数およびアダプター不在環境へのグレースフル対応
//! - GPU アップロード / カーネル実行 / 読み戻し時間の精密計測

use std::sync::{Arc, Mutex, OnceLock};
use std::time::Instant;

use bytemuck::{Pod, Zeroable};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use wgpu::{
    BindGroupDescriptor, BindGroupEntry, BindGroupLayout, BindGroupLayoutDescriptor,
    BindGroupLayoutEntry, BindingType, BufferBindingType, BufferDescriptor, BufferUsages,
    CommandEncoderDescriptor, ComputePassDescriptor, ComputePipeline, ComputePipelineDescriptor,
    Device, DeviceDescriptor, Instance, InstanceDescriptor, Limits, Maintain, MapMode,
    PipelineLayoutDescriptor, PowerPreference, Queue, RequestAdapterOptions, ShaderModuleDescriptor,
    ShaderSource, ShaderStages,
};

use crate::gzip_engine::cga1::{
    self, CgaError, CODEC_PDEF, CODEC_RAW, FIXED_DICT_ELEM_LEN, ParsedCodec1Frame,
};

/// GPU デバイス情報（プローブ結果）。
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GpuProbeInfo {
    pub available: bool,
    pub disabled_by_env: bool,
    pub adapter_name: String,
    pub backend: String,
    pub device_type: String,
    pub driver: String,
    pub max_storage_buffer_bytes: u64,
}

/// GPU バッチ処理の詳細時間計測。
#[derive(Debug, Clone, Default)]
pub struct GpuBatchTiming {
    pub upload_ms: f64,
    pub kernel_ms: f64,
    pub readback_ms: f64,
}

/// GPU コンピュートエンジン実行結果。
#[derive(Debug, Clone)]
pub struct GpuEncodeBatchOutput {
    pub frames: Vec<(u8, Vec<u8>)>, // 各チャンクの (codec, payload)
    pub timing: GpuBatchTiming,
    pub overflow_indices: Vec<usize>, // バッファ不足になったチャンク添字（Auto 時は CPU 再処理用）
}

#[derive(Debug, Clone)]
pub struct GpuDecodeBatchOutput {
    pub decoded_chunks: Vec<Result<Vec<u8>, CgaError>>,
    pub timing: GpuBatchTiming,
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct DecodeDictEntryMeta {
    byte_offset: u32,
    byte_len: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct DecodeDictFrameMeta {
    dict_entry_start: u32,
    dict_count: u32,
    pad0: u32,
    pad1: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct DecodeSectionDesc {
    in_byte_offset: u32,
    in_byte_len: u32,
    out_word_offset: u32,
    out_byte_len: u32,
    frame_idx: u32,
    pad0: u32,
    pad1: u32,
    pad2: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct EncodeSectionDesc {
    in_byte_offset: u32,
    in_byte_len: u32,
    out_byte_offset: u32,
    out_byte_cap: u32,
    dict_word_base: u32,
    dict_count: u32,
    hash_base: u32,
    pad0: u32,
}

pub struct GpuContext {
    pub probe: GpuProbeInfo,
    device: Arc<Device>,
    queue: Arc<Queue>,
    encode_layout: BindGroupLayout,
    encode_pipeline: ComputePipeline,
    decode_layout: BindGroupLayout,
    decode_pipeline: ComputePipeline,
}

static GPU_CACHE: OnceLock<Mutex<Option<Arc<GpuContext>>>> = OnceLock::new();

fn is_disabled_by_env() -> bool {
    std::env::var("COZIP_DISABLE_GPU")
        .map(|v| v == "1" || v.eq_ignore_ascii_case("true"))
        .unwrap_or(false)
}

/// 共有 GPU コンテキストを取得または初期化する。
pub fn acquire_gpu_context() -> Result<Arc<GpuContext>, String> {
    if is_disabled_by_env() {
        return Err("環境変数 COZIP_DISABLE_GPU=1 により GPU バックエンドが無効化されています".into());
    }

    let lock = GPU_CACHE.get_or_init(|| Mutex::new(None));
    let mut guard = lock.lock().map_err(|_| "GPU ロック取得に失敗しました".to_string())?;
    if let Some(ctx) = guard.as_ref() {
        return Ok(Arc::clone(ctx));
    }

    let created = Arc::new(init_gpu_context()?);
    *guard = Some(Arc::clone(&created));
    Ok(created)
}

/// GPU エラー発生時にキャッシュを破棄して次回再初期化できるようにする。
pub fn invalidate_gpu_cache() {
    if let Some(lock) = GPU_CACHE.get()
        && let Ok(mut guard) = lock.lock()
    {
        *guard = None;
    }
}

/// GPU アダプター情報を照会する（エラーにせず構造体で返す）。
pub fn probe_gpu_info() -> GpuProbeInfo {
    if is_disabled_by_env() {
        return GpuProbeInfo {
            available: false,
            disabled_by_env: true,
            adapter_name: "CPU のみ (COZIP_DISABLE_GPU=1)".into(),
            backend: "None".into(),
            device_type: "Cpu".into(),
            driver: String::new(),
            max_storage_buffer_bytes: 0,
        };
    }

    match acquire_gpu_context() {
        Ok(ctx) => ctx.probe.clone(),
        Err(reason) => GpuProbeInfo {
            available: false,
            disabled_by_env: false,
            adapter_name: reason,
            backend: "None".into(),
            device_type: "Other".into(),
            driver: String::new(),
            max_storage_buffer_bytes: 0,
        },
    }
}

fn init_gpu_context() -> Result<GpuContext, String> {
    let instance = Instance::new(&InstanceDescriptor::default());
    let adapter = pollster::block_on(instance.request_adapter(&RequestAdapterOptions {
        power_preference: PowerPreference::HighPerformance,
        compatible_surface: None,
        force_fallback_adapter: false,
    }))
    .ok_or_else(|| "wgpu 対応 GPU アダプターが見つかりませんでした".to_string())?;

    let info = adapter.get_info();
    let adapter_limits = adapter.limits();
    let max_storage = adapter_limits.max_storage_buffer_binding_size.min(256 * 1024 * 1024);
    let max_buf = adapter_limits.max_buffer_size.min(512 * 1024 * 1024);

    let mut req_limits = Limits::default();
    req_limits.max_storage_buffer_binding_size = max_storage;
    req_limits.max_buffer_size = max_buf;
    req_limits.max_storage_buffers_per_shader_stage = 8;

    let (device, queue) = pollster::block_on(adapter.request_device(
        &DeviceDescriptor {
            label: Some("essential_gzip_wgpu_device"),
            required_features: wgpu::Features::empty(),
            required_limits: req_limits,
            memory_hints: wgpu::MemoryHints::Performance,
        },
        None,
    ))
    .map_err(|e| format!("GPU デバイスの初期化に失敗しました: {e}"))?;

    let device = Arc::new(device);
    let queue = Arc::new(queue);

    // エンコードシェーダー＆パイプライン
    let encode_shader = device.create_shader_module(ShaderModuleDescriptor {
        label: Some("cga1_encode_shader"),
        source: ShaderSource::Wgsl(include_str!("shader_encode.wgsl").into()),
    });
    let encode_layout = device.create_bind_group_layout(&BindGroupLayoutDescriptor {
        label: Some("cga1_encode_bgl"),
        entries: &[
            ro_storage(0),
            ro_storage(1),
            ro_storage(2),
            ro_storage(3),
            rw_storage(4),
            rw_storage(5),
        ],
    });
    let encode_pl_layout = device.create_pipeline_layout(&PipelineLayoutDescriptor {
        label: Some("cga1_encode_pl"),
        bind_group_layouts: &[&encode_layout],
        push_constant_ranges: &[],
    });
    let encode_pipeline = device.create_compute_pipeline(&ComputePipelineDescriptor {
        label: Some("cga1_encode_pipe"),
        layout: Some(&encode_pl_layout),
        module: &encode_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });

    // デコードシェーダー＆パイプライン
    let decode_shader = device.create_shader_module(ShaderModuleDescriptor {
        label: Some("cga1_decode_shader"),
        source: ShaderSource::Wgsl(include_str!("shader_decode.wgsl").into()),
    });
    let decode_layout = device.create_bind_group_layout(&BindGroupLayoutDescriptor {
        label: Some("cga1_decode_bgl"),
        entries: &[
            ro_storage(0),
            ro_storage(1),
            ro_storage(2),
            ro_storage(3),
            ro_storage(4),
            rw_storage(5),
            rw_storage(6),
        ],
    });
    let decode_pl_layout = device.create_pipeline_layout(&PipelineLayoutDescriptor {
        label: Some("cga1_decode_pl"),
        bind_group_layouts: &[&decode_layout],
        push_constant_ranges: &[],
    });
    let decode_pipeline = device.create_compute_pipeline(&ComputePipelineDescriptor {
        label: Some("cga1_decode_pipe"),
        layout: Some(&decode_pl_layout),
        module: &decode_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });

    let probe = GpuProbeInfo {
        available: true,
        disabled_by_env: false,
        adapter_name: info.name,
        backend: format!("{:?}", info.backend),
        device_type: format!("{:?}", info.device_type),
        driver: info.driver_info,
        max_storage_buffer_bytes: max_storage as u64,
    };

    Ok(GpuContext {
        probe,
        device,
        queue,
        encode_layout,
        encode_pipeline,
        decode_layout,
        decode_pipeline,
    })
}

fn ro_storage(binding: u32) -> BindGroupLayoutEntry {
    BindGroupLayoutEntry {
        binding,
        visibility: ShaderStages::COMPUTE,
        ty: BindingType::Buffer {
            ty: BufferBindingType::Storage { read_only: true },
            has_dynamic_offset: false,
            min_binding_size: None,
        },
        count: None,
    }
}

fn rw_storage(binding: u32) -> BindGroupLayoutEntry {
    BindGroupLayoutEntry {
        binding,
        visibility: ShaderStages::COMPUTE,
        ty: BindingType::Buffer {
            ty: BufferBindingType::Storage { read_only: false },
            has_dynamic_offset: false,
            min_binding_size: None,
        },
        count: None,
    }
}

fn bytes_to_padded_words(bytes: &[u8]) -> Vec<u32> {
    // 非アライン読み取りの末尾ガード用に +1 ワード余裕を持たせる
    let word_len = bytes.len().div_ceil(4) + 1;
    let mut words = Vec::with_capacity(word_len.max(1));
    let exact = bytes.chunks_exact(4);
    let rem = exact.remainder();
    for chunk in exact {
        words.push(u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]));
    }
    if !rem.is_empty() {
        let mut buf = [0u8; 4];
        buf[..rem.len()].copy_from_slice(rem);
        words.push(u32::from_le_bytes(buf));
    }
    words.push(0);
    words
}

fn create_ro_buffer(self_ctx: &GpuContext, label: &str, bytes: &[u8]) -> wgpu::Buffer {
    let size = (bytes.len().max(16) as u64 + 3) & !3;
    let buf = self_ctx.device.create_buffer(&BufferDescriptor {
        label: Some(label),
        size,
        usage: BufferUsages::STORAGE | BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    if !bytes.is_empty() {
        let mut padded = Vec::new();
        if bytes.len() % 4 != 0 {
            padded.extend_from_slice(bytes);
            padded.resize((bytes.len() + 3) & !3, 0);
            self_ctx.queue.write_buffer(&buf, 0, &padded);
        } else {
            self_ctx.queue.write_buffer(&buf, 0, bytes);
        }
    }
    buf
}

fn create_rw_buffer(ctx: &GpuContext, label: &str, byte_size: usize) -> wgpu::Buffer {
    let aligned = (byte_size.max(16) as u64 + 3) & !3;
    ctx.device.create_buffer(&BufferDescriptor {
        label: Some(label),
        size: aligned,
        usage: BufferUsages::STORAGE | BufferUsages::COPY_SRC,
        mapped_at_creation: false,
    })
}

fn readback_buffer_bytes(ctx: &GpuContext, src: &wgpu::Buffer, byte_len: usize) -> Result<Vec<u8>, String> {
    if byte_len == 0 {
        return Ok(Vec::new());
    }
    let copy_size = ((byte_len as u64) + 3) & !3;
    let staging = ctx.device.create_buffer(&BufferDescriptor {
        label: Some("essential_gzip_readback_staging"),
        size: copy_size,
        usage: BufferUsages::MAP_READ | BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });

    let mut encoder = ctx
        .device
        .create_command_encoder(&CommandEncoderDescriptor { label: Some("readback_enc") });
    encoder.copy_buffer_to_buffer(src, 0, &staging, 0, copy_size);
    ctx.queue.submit(Some(encoder.finish()));

    let slice = staging.slice(0..copy_size);
    let (tx, rx) = std::sync::mpsc::channel();
    slice.map_async(MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    ctx.device.poll(Maintain::Wait);
    rx.recv()
        .map_err(|_| "GPU 読み戻し同期チャネルエラー".to_string())?
        .map_err(|e| format!("GPU バッファのマッピングに失敗しました: {e:?}"))?;

    let view = slice.get_mapped_range();
    let result = view[..byte_len].to_vec();
    drop(view);
    staging.unmap();
    Ok(result)
}

impl GpuContext {
    /// 複数チャンクを 1 バッチとして GPU 上で Codec 1 エンコードする（バッチ上限は呼び出し側で 4 等に分割）。
    pub fn encode_batch(
        &self,
        chunks: &[&[u8]],
        nominal_chunk_len: usize,
    ) -> Result<GpuEncodeBatchOutput, String> {
        let mut timing = GpuBatchTiming::default();
        if chunks.is_empty() {
            return Ok(GpuEncodeBatchOutput {
                frames: Vec::new(),
                timing,
                overflow_indices: Vec::new(),
            });
        }

        let t_up = Instant::now();

        // チャンクごとに辞書生成・セクション分割を実施（CPU担当）
        struct ChunkPlan {
            dicts: Vec<[u8; FIXED_DICT_ELEM_LEN]>,
            ranges: Vec<(usize, usize)>,
            sec_out_offsets: Vec<u32>,
            sec_out_caps: Vec<u32>,
            sec_global_start: usize,
        }

        let mut plans: Vec<Option<ChunkPlan>> = Vec::with_capacity(chunks.len());
        let mut concat_input = Vec::<u8>::new();
        let mut all_dict_words = Vec::<u32>::new();
        let mut all_hash_tables = Vec::<u32>::new();
        let mut all_sections = Vec::<EncodeSectionDesc>::new();
        let mut total_out_bytes: usize = 0;

        let prepared: Vec<Option<(Vec<[u8; FIXED_DICT_ELEM_LEN]>, Vec<(usize, usize)>, Vec<u32>)>> = chunks
            .par_iter()
            .map(|&chunk| {
                let dicts = cga1::build_dictionary_16(chunk);
                if dicts.is_empty() {
                    return None;
                }
                let ranges = cga1::compute_section_ranges(chunk.len(), nominal_chunk_len);
                if ranges.is_empty() {
                    return None;
                }
                let hash_table = cga1::build_dict_hash_table(&dicts);
                Some((dicts, ranges, hash_table))
            })
            .collect();

        for (c_idx, (chunk_ref, prep)) in chunks.iter().zip(prepared).enumerate() {
            let chunk = *chunk_ref;
            let Some((dicts, ranges, hash_table)) = prep else {
                plans.push(None);
                continue;
            };

            let hash_base = all_hash_tables.len() as u32;
            all_hash_tables.extend_from_slice(&hash_table);

            let dict_word_base = all_dict_words.len() as u32;
            for d in &dicts {
                for w in 0..4 {
                    let off = w * 4;
                    all_dict_words.push(u32::from_le_bytes([d[off], d[off + 1], d[off + 2], d[off + 3]]));
                }
            }

            let in_chunk_base = concat_input.len() as u32;
            concat_input.extend_from_slice(chunk);

            let sec_global_start = all_sections.len();
            let mut sec_out_offsets = Vec::with_capacity(ranges.len());
            let mut sec_out_caps = Vec::with_capacity(ranges.len());

            for &(s, e) in &ranges {
                let sec_len = e - s;
                // リテラル100%でも余裕で収まる容量（4バイト境界丸め）を予約する
                let raw_cap = sec_len + (sec_len / 65535 + 1) * 4 + 64;
                let cap_aligned = ((raw_cap + 3) & !3) as u32;
                let out_offset = total_out_bytes as u32;
                total_out_bytes += cap_aligned as usize;

                sec_out_offsets.push(out_offset);
                sec_out_caps.push(cap_aligned);

                all_sections.push(EncodeSectionDesc {
                    in_byte_offset: in_chunk_base + s as u32,
                    in_byte_len: sec_len as u32,
                    out_byte_offset: out_offset,
                    out_byte_cap: cap_aligned,
                    dict_word_base,
                    dict_count: dicts.len() as u32,
                    hash_base,
                    pad0: c_idx as u32,
                });
            }

            plans.push(Some(ChunkPlan {
                dicts,
                ranges,
                sec_out_offsets,
                sec_out_caps,
                sec_global_start,
            }));
        }

        if all_sections.is_empty() {
            // すべて辞書候補ゼロだった場合はそのまま生フレームを返す
            let frames = chunks.iter().map(|&c| (CODEC_RAW, c.to_vec())).collect();
            return Ok(GpuEncodeBatchOutput {
                frames,
                timing,
                overflow_indices: Vec::new(),
            });
        }

        let total_budget = concat_input.len()
            + all_dict_words.len() * 4
            + all_hash_tables.len() * 4
            + total_out_bytes;
        if total_budget as u64 > self.probe.max_storage_buffer_bytes * 2 {
            return Err("GPU バッファ予約量が上限を超過しました".into());
        }

        let input_words = bytes_to_padded_words(&concat_input);
        let buf_input = create_ro_buffer(self, "enc_input", bytemuck::cast_slice(&input_words));
        let buf_dicts = create_ro_buffer(self, "enc_dicts", bytemuck::cast_slice(&all_dict_words));
        let buf_hash = create_ro_buffer(self, "enc_hash", bytemuck::cast_slice(&all_hash_tables));
        let buf_secs = create_ro_buffer(self, "enc_secs", bytemuck::cast_slice(&all_sections));
        let buf_out_cmds = create_rw_buffer(self, "enc_out_cmds", total_out_bytes);
        let buf_out_lens = create_rw_buffer(self, "enc_out_lens", all_sections.len() * 4);

        let bg = self.device.create_bind_group(&BindGroupDescriptor {
            label: Some("cga1_encode_bg"),
            layout: &self.encode_layout,
            entries: &[
                BindGroupEntry { binding: 0, resource: buf_input.as_entire_binding() },
                BindGroupEntry { binding: 1, resource: buf_dicts.as_entire_binding() },
                BindGroupEntry { binding: 2, resource: buf_hash.as_entire_binding() },
                BindGroupEntry { binding: 3, resource: buf_secs.as_entire_binding() },
                BindGroupEntry { binding: 4, resource: buf_out_cmds.as_entire_binding() },
                BindGroupEntry { binding: 5, resource: buf_out_lens.as_entire_binding() },
            ],
        });

        timing.upload_ms = t_up.elapsed().as_secs_f64() * 1000.0;

        let t_kern = Instant::now();
        let mut encoder = self
            .device
            .create_command_encoder(&CommandEncoderDescriptor { label: Some("cga1_enc_cmd") });
        {
            let mut pass = encoder.begin_compute_pass(&ComputePassDescriptor {
                label: Some("cga1_enc_pass"),
                timestamp_writes: None,
            });
            pass.set_pipeline(&self.encode_pipeline);
            pass.set_bind_group(0, &bg, &[]);
            let groups = ((all_sections.len() as u32) + 63) / 64;
            pass.dispatch_workgroups(groups, 1, 1);
        }
        self.queue.submit(Some(encoder.finish()));
        self.device.poll(Maintain::Wait);
        timing.kernel_ms = t_kern.elapsed().as_secs_f64() * 1000.0;

        let t_rb = Instant::now();
        let raw_lens = readback_buffer_bytes(self, &buf_out_lens, all_sections.len() * 4)?;
        let out_cmd_bytes = readback_buffer_bytes(self, &buf_out_cmds, total_out_bytes)?;
        timing.readback_ms = t_rb.elapsed().as_secs_f64() * 1000.0;

        let sec_lens: Vec<u32> = raw_lens
            .chunks_exact(4)
            .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
            .collect();

        let mut result_frames = Vec::with_capacity(chunks.len());
        let mut overflow_indices = Vec::new();

        for (c_idx, plan_opt) in plans.into_iter().enumerate() {
            let chunk = chunks[c_idx];
            let Some(plan) = plan_opt else {
                result_frames.push((CODEC_RAW, chunk.to_vec()));
                continue;
            };

            let mut section_cmds = Vec::with_capacity(plan.ranges.len());
            let mut overflowed = false;
            for local_i in 0..plan.ranges.len() {
                let g_idx = plan.sec_global_start + local_i;
                let written_len = sec_lens[g_idx];
                if written_len == u32::MAX || written_len > plan.sec_out_caps[local_i] {
                    overflowed = true;
                    break;
                }
                let start = plan.sec_out_offsets[local_i] as usize;
                let end = start + written_len as usize;
                section_cmds.push(out_cmd_bytes[start..end].to_vec());
            }

            if overflowed {
                overflow_indices.push(c_idx);
                // 仮プレースホルダー（呼び出し側が Auto なら CPU 再処理、Gpu ならエラー）
                result_frames.push((CODEC_RAW, chunk.to_vec()));
                continue;
            }

            if let Some(payload) = cga1::assemble_codec1_payload(
                chunk.len(),
                &plan.dicts,
                &plan.ranges,
                &section_cmds,
            ) {
                result_frames.push((CODEC_PDEF, payload));
            } else {
                result_frames.push((CODEC_RAW, chunk.to_vec()));
            }
        }

        Ok(GpuEncodeBatchOutput {
            frames: result_frames,
            timing,
            overflow_indices,
        })
    }

    /// 複数解析済み Codec 1 フレームを GPU 上でセクション並列デコードする。
    pub fn decode_batch(&self, frames: &[&ParsedCodec1Frame]) -> Result<GpuDecodeBatchOutput, String> {
        let mut timing = GpuBatchTiming::default();
        if frames.is_empty() {
            return Ok(GpuDecodeBatchOutput {
                decoded_chunks: Vec::new(),
                timing,
            });
        }

        let t_up = Instant::now();

        let mut dict_data_bytes = Vec::<u8>::new();
        let mut dict_entries = Vec::<DecodeDictEntryMeta>::new();
        let mut dict_frames = Vec::<DecodeDictFrameMeta>::with_capacity(frames.len());
        let mut cmd_bytes = Vec::<u8>::new();
        let mut sec_descs = Vec::<DecodeSectionDesc>::new();
        let mut total_out_words: usize = 0;

        struct FrameOutPlan {
            out_word_start: usize,
            uncompressed_len: usize,
            sec_start: usize,
            sec_count: usize,
        }
        let mut out_plans = Vec::with_capacity(frames.len());

        for (f_idx, &frame) in frames.iter().enumerate() {
            let dict_entry_start = dict_entries.len() as u32;
            for d in &frame.dicts {
                let offset = dict_data_bytes.len() as u32;
                dict_data_bytes.extend_from_slice(d);
                dict_entries.push(DecodeDictEntryMeta {
                    byte_offset: offset,
                    byte_len: d.len() as u32,
                });
            }
            dict_frames.push(DecodeDictFrameMeta {
                dict_entry_start,
                dict_count: frame.dicts.len() as u32,
                pad0: 0,
                pad1: 0,
            });

            let cmd_base = cmd_bytes.len() as u32;
            cmd_bytes.extend_from_slice(&frame.commands);

            let frame_out_word_start = total_out_words;
            let sec_start = sec_descs.len();

            for (s_i, sec) in frame.sections.iter().enumerate() {
                // 最終セクション以外は 4 の倍数なので sec.out_offset も 4 の倍数
                let sec_out_words = (sec.uncompressed_len as usize + 3) / 4;
                let out_word_offset = total_out_words as u32;
                total_out_words += sec_out_words;

                sec_descs.push(DecodeSectionDesc {
                    in_byte_offset: cmd_base + sec.cmd_offset as u32,
                    in_byte_len: sec.encoded_len,
                    out_word_offset,
                    out_byte_len: sec.uncompressed_len,
                    frame_idx: f_idx as u32,
                    pad0: s_i as u32,
                    pad1: 0,
                    pad2: 0,
                });
            }

            out_plans.push(FrameOutPlan {
                out_word_start: frame_out_word_start,
                uncompressed_len: frame.uncompressed_len as usize,
                sec_start,
                sec_count: frame.sections.len(),
            });
        }

        // dict_entries や dict_data が空の場合も 1 ダミー要素を入れてゼロサイズバインディングを防ぐ
        if dict_entries.is_empty() {
            dict_entries.push(DecodeDictEntryMeta { byte_offset: 0, byte_len: 0 });
        }
        let dict_data_words = bytes_to_padded_words(&dict_data_bytes);
        let cmd_words = bytes_to_padded_words(&cmd_bytes);

        let buf_dict_data = create_ro_buffer(self, "dec_dict_data", bytemuck::cast_slice(&dict_data_words));
        let buf_dict_entries = create_ro_buffer(self, "dec_dict_entries", bytemuck::cast_slice(&dict_entries));
        let buf_dict_frames = create_ro_buffer(self, "dec_dict_frames", bytemuck::cast_slice(&dict_frames));
        let buf_cmds = create_ro_buffer(self, "dec_cmds", bytemuck::cast_slice(&cmd_words));
        let buf_secs = create_ro_buffer(self, "dec_secs", bytemuck::cast_slice(&sec_descs));

        let out_total_bytes = total_out_words * 4;
        let buf_out = create_rw_buffer(self, "dec_out", out_total_bytes);
        let buf_status = create_rw_buffer(self, "dec_status", sec_descs.len() * 4);

        let bg = self.device.create_bind_group(&BindGroupDescriptor {
            label: Some("cga1_decode_bg"),
            layout: &self.decode_layout,
            entries: &[
                BindGroupEntry { binding: 0, resource: buf_dict_data.as_entire_binding() },
                BindGroupEntry { binding: 1, resource: buf_dict_entries.as_entire_binding() },
                BindGroupEntry { binding: 2, resource: buf_dict_frames.as_entire_binding() },
                BindGroupEntry { binding: 3, resource: buf_cmds.as_entire_binding() },
                BindGroupEntry { binding: 4, resource: buf_secs.as_entire_binding() },
                BindGroupEntry { binding: 5, resource: buf_out.as_entire_binding() },
                BindGroupEntry { binding: 6, resource: buf_status.as_entire_binding() },
            ],
        });

        timing.upload_ms = t_up.elapsed().as_secs_f64() * 1000.0;

        let t_kern = Instant::now();
        let mut encoder = self
            .device
            .create_command_encoder(&CommandEncoderDescriptor { label: Some("cga1_dec_cmd") });
        {
            let mut pass = encoder.begin_compute_pass(&ComputePassDescriptor {
                label: Some("cga1_dec_pass"),
                timestamp_writes: None,
            });
            pass.set_pipeline(&self.decode_pipeline);
            pass.set_bind_group(0, &bg, &[]);
            let groups = ((sec_descs.len() as u32) + 63) / 64;
            pass.dispatch_workgroups(groups, 1, 1);
        }
        self.queue.submit(Some(encoder.finish()));
        self.device.poll(Maintain::Wait);
        timing.kernel_ms = t_kern.elapsed().as_secs_f64() * 1000.0;

        let t_rb = Instant::now();
        let raw_status = readback_buffer_bytes(self, &buf_status, sec_descs.len() * 4)?;
        let raw_out = readback_buffer_bytes(self, &buf_out, out_total_bytes)?;
        timing.readback_ms = t_rb.elapsed().as_secs_f64() * 1000.0;

        let statuses: Vec<u32> = raw_status
            .chunks_exact(4)
            .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
            .collect();

        let mut decoded_chunks = Vec::with_capacity(frames.len());
        for plan in out_plans {
            let mut failed_code: Option<u32> = None;
            for i in 0..plan.sec_count {
                let st = statuses[plan.sec_start + i];
                if (st & 0x80000000u32) == 0 {
                    failed_code = Some(st);
                    break;
                }
            }
            if let Some(code) = failed_code {
                decoded_chunks.push(Err(CgaError::Corrupted(format!(
                    "GPU デコード検証エラー (code={code})"
                ))));
            } else {
                let byte_start = plan.out_word_start * 4;
                let byte_end = byte_start + plan.uncompressed_len;
                decoded_chunks.push(Ok(raw_out[byte_start..byte_end].to_vec()));
            }
        }

        Ok(GpuDecodeBatchOutput {
            decoded_chunks,
            timing,
        })
    }
}
