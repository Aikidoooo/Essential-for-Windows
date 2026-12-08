use std::fs::File;
use std::io::{BufReader, BufWriter, Read, Seek, SeekFrom, Write};

#[derive(Debug, Clone, Copy)]
struct WavSpec {
    channels: u16,
    sample_rate: u32,
    bits_per_sample: u16,
    block_align: u16,
    data_offset: u64,
    data_bytes: u64,
}

fn read_le_u16(b: &[u8]) -> u16 {
    u16::from_le_bytes([b[0], b[1]])
}

fn read_le_u32(b: &[u8]) -> u32 {
    u32::from_le_bytes([b[0], b[1], b[2], b[3]])
}

fn parse_wav_spec<R: Read + Seek>(reader: &mut R) -> Option<WavSpec> {
    let total_len = reader.seek(SeekFrom::End(0)).ok()?;
    if total_len < 44 {
        return None;
    }
    reader.seek(SeekFrom::Start(0)).ok()?;
    let mut riff = [0u8; 12];
    reader.read_exact(&mut riff).ok()?;
    if &riff[0..4] != b"RIFF" || &riff[8..12] != b"WAVE" {
        return None;
    }

    let mut channels = 0u16;
    let mut sample_rate = 0u32;
    let mut bits_per_sample = 0u16;
    let mut block_align = 0u16;
    let mut format_ok = false;
    let mut pos = 12u64;

    while pos + 8 <= total_len {
        reader.seek(SeekFrom::Start(pos)).ok()?;
        let mut chdr = [0u8; 8];
        if reader.read_exact(&mut chdr).is_err() {
            break;
        }
        let cid = &chdr[0..4];
        let csize = read_le_u32(&chdr[4..8]) as u64;
        let data_pos = pos + 8;
        if cid == b"fmt " && csize >= 16 && data_pos + 16 <= total_len {
            let mut fmt = [0u8; 16];
            reader.read_exact(&mut fmt).ok()?;
            let audio_format = read_le_u16(&fmt[0..2]);
            channels = read_le_u16(&fmt[2..4]);
            sample_rate = read_le_u32(&fmt[4..8]);
            block_align = read_le_u16(&fmt[12..14]);
            bits_per_sample = read_le_u16(&fmt[14..16]);
            // PCM (1) かつ 16bit（チャンネル 1..=32、サンプルレート 1..=768kHz）を基本とする
            format_ok = audio_format == 1
                && bits_per_sample == 16
                && (1..=32).contains(&channels)
                && (1..=768_000).contains(&sample_rate);
        } else if cid == b"data" && format_ok {
            let clamped = csize.min(total_len.saturating_sub(data_pos));
            let Some(ba) = (if block_align > 0 {
                Some(block_align)
            } else {
                channels.checked_mul(bits_per_sample / 8)
            }) else {
                return None;
            };
            if ba == 0 {
                return None;
            }
            return Some(WavSpec {
                channels,
                sample_rate,
                bits_per_sample,
                block_align: ba,
                data_offset: data_pos,
                data_bytes: clamped,
            });
        }
        let padded = csize + (csize & 1);
        pos = data_pos.saturating_add(padded);
    }
    None
}

fn write_wav_header<W: Write>(writer: &mut W, channels: u16, sample_rate: u32, data_bytes: u32) -> std::io::Result<()> {
    let bits = 16u16;
    let block_align = channels
        .checked_mul(bits / 8)
        .ok_or_else(|| std::io::Error::new(std::io::ErrorKind::InvalidInput, "invalid channel count"))?;
    let byte_rate = sample_rate
        .checked_mul(block_align as u32)
        .ok_or_else(|| std::io::Error::new(std::io::ErrorKind::InvalidInput, "invalid sample rate"))?;
    let riff_size = 36u32.saturating_add(data_bytes);
    let mut hdr = [0u8; 44];
    hdr[0..4].copy_from_slice(b"RIFF");
    hdr[4..8].copy_from_slice(&riff_size.to_le_bytes());
    hdr[8..12].copy_from_slice(b"WAVE");
    hdr[12..16].copy_from_slice(b"fmt ");
    hdr[16..20].copy_from_slice(&16u32.to_le_bytes());
    hdr[20..22].copy_from_slice(&1u16.to_le_bytes());
    hdr[22..24].copy_from_slice(&channels.to_le_bytes());
    hdr[24..28].copy_from_slice(&sample_rate.to_le_bytes());
    hdr[28..32].copy_from_slice(&byte_rate.to_le_bytes());
    hdr[32..34].copy_from_slice(&block_align.to_le_bytes());
    hdr[34..36].copy_from_slice(&bits.to_le_bytes());
    hdr[36..40].copy_from_slice(b"data");
    hdr[40..44].copy_from_slice(&data_bytes.to_le_bytes());
    writer.write_all(&hdr)
}

/// ファイルが PCM16 WAV または生 PCM16 なら 64KB チャンク読み込みで波形ピークを抽出する。
pub fn compute_waveform_from_file(path: &str, channels_hint: usize, out_peaks: &mut [f32]) -> Result<(), ()> {
    out_peaks.fill(0.0);
    if out_peaks.is_empty() {
        return Err(());
    }
    let mut file = File::open(path).map_err(|_| ())?;
    let (data_offset, data_bytes, ch) = if let Some(spec) = parse_wav_spec(&mut file) {
        (spec.data_offset, spec.data_bytes, spec.channels as usize)
    } else {
        let len = file.seek(SeekFrom::End(0)).map_err(|_| ())?;
        (0u64, len, channels_hint.clamp(1, 32))
    };

    let bytes_per_frame = (ch.clamp(1, 32) * 2) as u64;
    if bytes_per_frame == 0 || bytes_per_frame > 65_536 {
        return Err(());
    }
    let total_frames = data_bytes / bytes_per_frame;
    if total_frames == 0 {
        return Ok(());
    }

    file.seek(SeekFrom::Start(data_offset)).map_err(|_| ())?;
    let buckets = out_peaks.len() as u64;
    let step = bytes_per_frame as usize;
    let buf_len = (65_536 / step) * step;
    if buf_len == 0 {
        return Err(());
    }
    let mut buf = vec![0u8; buf_len];
    let mut remaining = data_bytes;
    let mut frame_idx = 0u64;

    while remaining >= bytes_per_frame {
        let to_read = (remaining as usize).min(buf.len());
        let n = file.read(&mut buf[..to_read]).map_err(|_| ())?;
        if n == 0 {
            break;
        }
        let usable = n - (n % bytes_per_frame as usize);
        for frame_bytes in buf[..usable].chunks_exact(bytes_per_frame as usize) {
            let mut frame_peak = 0i32;
            for ch_bytes in frame_bytes.chunks_exact(2) {
                let val = i16::from_le_bytes([ch_bytes[0], ch_bytes[1]]) as i32;
                let a = val.abs();
                if a > frame_peak {
                    frame_peak = a;
                }
            }
            let b = ((frame_idx * buckets) / total_frames).min(buckets - 1) as usize;
            let norm = (frame_peak as f32 / 32768.0).min(1.0);
            if norm > out_peaks[b] {
                out_peaks[b] = norm;
            }
            frame_idx += 1;
        }
        remaining -= n as u64;
    }
    Ok(())
}

/// PCM16 WAV ファイルの指定区間（ミリ秒）を再エンコードなしで高速切り出しする。
pub fn trim_wav_file(src_path: &str, dst_path: &str, start_ms: u64, end_ms: u64) -> Result<(), ()> {
    if end_ms <= start_ms {
        return Err(());
    }
    let mut src = File::open(src_path).map_err(|_| ())?;
    let spec = parse_wav_spec(&mut src).ok_or(())?;
    if spec.bits_per_sample != 16 || spec.block_align == 0 {
        return Err(());
    }
    let total_frames = spec.data_bytes / (spec.block_align as u64);
    let start_frame = (((start_ms as u128) * (spec.sample_rate as u128)) / 1000u128)
        .min(total_frames as u128) as u64;
    let end_frame = (((end_ms as u128) * (spec.sample_rate as u128)) / 1000u128)
        .min(total_frames as u128) as u64;
    if end_frame <= start_frame {
        return Err(());
    }
    let copy_bytes = (end_frame - start_frame)
        .checked_mul(spec.block_align as u64)
        .ok_or(())?;
    if copy_bytes > (u32::MAX as u64 - 36) {
        return Err(());
    }
    let start_byte_offset = start_frame
        .checked_mul(spec.block_align as u64)
        .and_then(|off| spec.data_offset.checked_add(off))
        .ok_or(())?;

    src.seek(SeekFrom::Start(start_byte_offset))
        .map_err(|_| ())?;
    let dst = File::create(dst_path).map_err(|_| ())?;
    let mut writer = BufWriter::new(dst);
    write_wav_header(&mut writer, spec.channels, spec.sample_rate, copy_bytes as u32).map_err(|_| ())?;

    let mut buf = vec![0u8; 65_536];
    let mut left = copy_bytes;
    while left > 0 {
        let chunk = (left as usize).min(buf.len());
        let n = src.read(&mut buf[..chunk]).map_err(|_| ())?;
        if n == 0 {
            break;
        }
        writer.write_all(&buf[..n]).map_err(|_| ())?;
        left -= n as u64;
    }
    writer.flush().map_err(|_| ())?;
    Ok(())
}

#[inline]
fn soft_limit(sample: f32, limit: f32) -> i16 {
    let clamped = if limit > 0.0 && sample.abs() > limit {
        let sign = sample.signum();
        let excess = sample.abs() - limit;
        sign * (limit + (1.0 - limit) * (excess / (1.0 + excess)))
    } else {
        sample
    };
    let scaled = (clamped * 32767.0).round().clamp(-32768.0, 32767.0);
    scaled as i16
}

/// 2本の PCM16 WAV を1パスで音量調整・混合（個別2ファイル＋合算1ファイルを同時生成）する。
pub fn mix_two_stems_wav(
    vocals_path: &str,
    acc_path: &str,
    out_v_path: &str,
    out_a_path: &str,
    out_mix_path: &str,
    v_gain: f32,
    a_gain: f32,
) -> Result<(), ()> {
    let mut fv = File::open(vocals_path).map_err(|_| ())?;
    let mut fa = File::open(acc_path).map_err(|_| ())?;
    let sv = parse_wav_spec(&mut fv).ok_or(())?;
    let sa = parse_wav_spec(&mut fa).ok_or(())?;
    if sv.channels != sa.channels || sv.sample_rate != sa.sample_rate || sv.bits_per_sample != 16 || sa.bits_per_sample != 16 {
        return Err(());
    }

    let mix_bytes = sv.data_bytes.max(sa.data_bytes);
    if mix_bytes > (u32::MAX as u64 - 36) {
        return Err(());
    }

    fv.seek(SeekFrom::Start(sv.data_offset)).map_err(|_| ())?;
    fa.seek(SeekFrom::Start(sa.data_offset)).map_err(|_| ())?;

    let mut rv = BufReader::new(fv);
    let mut ra = BufReader::new(fa);
    let mut wv = BufWriter::new(File::create(out_v_path).map_err(|_| ())?);
    let mut wa = BufWriter::new(File::create(out_a_path).map_err(|_| ())?);
    let mut wm = BufWriter::new(File::create(out_mix_path).map_err(|_| ())?);

    write_wav_header(&mut wv, sv.channels, sv.sample_rate, sv.data_bytes as u32).map_err(|_| ())?;
    write_wav_header(&mut wa, sa.channels, sa.sample_rate, sa.data_bytes as u32).map_err(|_| ())?;
    write_wav_header(&mut wm, sv.channels, sv.sample_rate, mix_bytes as u32).map_err(|_| ())?;

    const SAMPLES_CHUNK: usize = 16_384;
    let total_samples = mix_bytes / 2;
    let v_total = sv.data_bytes / 2;
    let a_total = sa.data_bytes / 2;

    let mut bv = vec![0u8; SAMPLES_CHUNK * 2];
    let mut ba = vec![0u8; SAMPLES_CHUNK * 2];
    let mut ov = Vec::with_capacity(SAMPLES_CHUNK * 2);
    let mut oa = Vec::with_capacity(SAMPLES_CHUNK * 2);
    let mut om = Vec::with_capacity(SAMPLES_CHUNK * 2);

    let mut processed = 0u64;
    while processed < total_samples {
        let step = (total_samples - processed).min(SAMPLES_CHUNK as u64) as usize;
        let v_step = v_total.saturating_sub(processed).min(step as u64) as usize;
        let a_step = a_total.saturating_sub(processed).min(step as u64) as usize;
        if v_step > 0 {
            rv.read_exact(&mut bv[..v_step * 2]).map_err(|_| ())?;
        }
        if a_step > 0 {
            ra.read_exact(&mut ba[..a_step * 2]).map_err(|_| ())?;
        }
        ov.clear();
        oa.clear();
        om.clear();
        for i in 0..step {
            let sv_norm = if i < v_step {
                (i16::from_le_bytes([bv[i * 2], bv[i * 2 + 1]]) as f32 / 32768.0) * v_gain
            } else {
                0.0
            };
            let sa_norm = if i < a_step {
                (i16::from_le_bytes([ba[i * 2], ba[i * 2 + 1]]) as f32 / 32768.0) * a_gain
            } else {
                0.0
            };
            if i < v_step {
                ov.extend_from_slice(&soft_limit(sv_norm, 0.99).to_le_bytes());
            }
            if i < a_step {
                oa.extend_from_slice(&soft_limit(sa_norm, 0.99).to_le_bytes());
            }
            om.extend_from_slice(&soft_limit(sv_norm + sa_norm, 0.98).to_le_bytes());
        }
        if !ov.is_empty() {
            wv.write_all(&ov).map_err(|_| ())?;
        }
        if !oa.is_empty() {
            wa.write_all(&oa).map_err(|_| ())?;
        }
        wm.write_all(&om).map_err(|_| ())?;
        processed += step as u64;
    }

    wv.flush().map_err(|_| ())?;
    wa.flush().map_err(|_| ())?;
    wm.flush().map_err(|_| ())?;
    Ok(())
}

/// 複数の PCM16 WAV を1パスでゲイン加算＋ソフトリミッター合成して出力する。
pub fn mix_multi_stems_wav(paths: &[String], gains: &[f32], limit: f32, out_path: &str) -> Result<(), ()> {
    if paths.is_empty() || paths.len() != gains.len() {
        return Err(());
    }
    let mut readers = Vec::with_capacity(paths.len());
    let mut sample_counts = Vec::with_capacity(paths.len());
    let mut base_ch = 0u16;
    let mut base_sr = 0u32;

    for p in paths {
        let mut f = File::open(p).map_err(|_| ())?;
        let spec = parse_wav_spec(&mut f).ok_or(())?;
        if base_ch == 0 {
            base_ch = spec.channels;
            base_sr = spec.sample_rate;
        } else if spec.channels != base_ch || spec.sample_rate != base_sr {
            return Err(());
        }
        f.seek(SeekFrom::Start(spec.data_offset)).map_err(|_| ())?;
        sample_counts.push(spec.data_bytes / 2);
        readers.push(BufReader::new(f));
    }

    // 入力の中で最長に合わせる（各トラック同長が基本）
    let total_samples = *sample_counts.iter().max().unwrap_or(&0);
    let out_bytes = total_samples * 2;
    if out_bytes > (u32::MAX as u64 - 36) {
        return Err(());
    }

    let mut out = BufWriter::new(File::create(out_path).map_err(|_| ())?);
    write_wav_header(&mut out, base_ch, base_sr, out_bytes as u32).map_err(|_| ())?;

    const CHUNK: usize = 8_192;
    let mut temp_in = vec![0u8; CHUNK * 2];
    let mut accum = vec![0f32; CHUNK];
    let mut out_bytes_buf = Vec::with_capacity(CHUNK * 2);

    let mut processed = 0u64;
    while processed < total_samples {
        let step = (total_samples - processed).min(CHUNK as u64) as usize;
        accum[..step].fill(0.0);
        for (idx, reader) in readers.iter_mut().enumerate() {
            let take = sample_counts[idx].saturating_sub(processed).min(step as u64) as usize;
            if take == 0 {
                continue;
            }
            reader.read_exact(&mut temp_in[..take * 2]).map_err(|_| ())?;
            let gain = gains[idx];
            for i in 0..take {
                let s = i16::from_le_bytes([temp_in[i * 2], temp_in[i * 2 + 1]]) as f32 / 32768.0;
                accum[i] += s * gain;
            }
        }
        out_bytes_buf.clear();
        for &val in &accum[..step] {
            out_bytes_buf.extend_from_slice(&soft_limit(val, limit).to_le_bytes());
        }
        out.write_all(&out_bytes_buf).map_err(|_| ())?;
        processed += step as u64;
    }
    out.flush().map_err(|_| ())?;
    Ok(())
}

/// Videodesk MediaCodec 出力（s16le または f32le）チャンクから時刻対応ピンポイント波形バケットを更新する。
/// Kotlin の step=16 ループを置換し、全サンプルを高密度・低CPUで処理する。
pub fn update_peaks_timed_pcm_bytes(
    bytes: &[u8],
    offset: usize,
    byte_count: usize,
    is_float: bool,
    pts_us: i64,
    duration_us: i64,
    rate_channels: i64,
    out_peaks: &mut [f32],
) {
    if out_peaks.is_empty() || byte_count == 0 || offset >= bytes.len() {
        return;
    }
    let avail = bytes.len() - offset;
    let len = byte_count.min(avail);
    let slice = &bytes[offset..offset + len];
    let stride = if is_float { 4usize } else { 2usize };
    let samples = len / stride;
    if samples == 0 {
        return;
    }
    let dur = duration_us.max(1) as i128;
    let rc = rate_channels.max(1) as i128;
    let buckets = out_peaks.len() as i128;
    let max_idx = (out_peaks.len() - 1) as i128;

    if is_float {
        for s in 0..samples {
            let t = (pts_us as i128) + ((s as i128) * 1_000_000i128) / rc;
            let bin = ((t * buckets) / dur).clamp(0, max_idx) as usize;
            let o = s * 4;
            let val = f32::from_le_bytes([slice[o], slice[o + 1], slice[o + 2], slice[o + 3]])
                .abs()
                .clamp(0.0, 1.0);
            if val > out_peaks[bin] {
                out_peaks[bin] = val;
            }
        }
    } else {
        for s in 0..samples {
            let t = (pts_us as i128) + ((s as i128) * 1_000_000i128) / rc;
            let bin = ((t * buckets) / dur).clamp(0, max_idx) as usize;
            let o = s * 2;
            let raw = i16::from_le_bytes([slice[o], slice[o + 1]]) as i32;
            let val = (raw.abs() as f32 / 32768.0).clamp(0.0, 1.0);
            if val > out_peaks[bin] {
                out_peaks[bin] = val;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_wav(tag: &str, samples: &[i16]) -> String {
        let nanos = SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos();
        let path = std::env::temp_dir().join(format!("essential-{}-{}.wav", tag, nanos));
        let mut w = BufWriter::new(File::create(&path).unwrap());
        write_wav_header(&mut w, 2, 44100, (samples.len() * 2) as u32).unwrap();
        for &s in samples {
            w.write_all(&s.to_le_bytes()).unwrap();
        }
        w.flush().unwrap();
        path.to_string_lossy().into_owned()
    }

    #[test]
    fn waveform_and_trim_work_on_pcm16_wav() {
        let mut samples = vec![0i16; 8820 * 2]; // 200ms stereo 44.1kHz
        for i in 0..4410 {
            samples[(4410 + i) * 2] = 16384;
            samples[(4410 + i) * 2 + 1] = -16384;
        }
        let src = unique_wav("wave-src", &samples);
        let trimmed = unique_wav("wave-trim", &[]);
        let mut peaks = [0f32; 4];
        compute_waveform_from_file(&src, 2, &mut peaks).unwrap();
        assert!(peaks[0] < 0.01);
        assert!(peaks[3] > 0.45);

        trim_wav_file(&src, &trimmed, 100, 200).unwrap();
        let mut f = File::open(&trimmed).unwrap();
        let spec = parse_wav_spec(&mut f).unwrap();
        assert_eq!(spec.data_bytes, 4410 * 4);

        let _ = std::fs::remove_file(&src);
        let _ = std::fs::remove_file(&trimmed);
    }

    #[test]
    fn mix_two_and_multi_stems_produce_accurate_scaled_wavs() {
        let v = unique_wav("mix-v", &[8000, 8000, 8000, 8000]);
        let a = unique_wav("mix-a", &[4000, -4000, 4000, -4000]);
        let ov = unique_wav("mix-ov", &[]);
        let oa = unique_wav("mix-oa", &[]);
        let om = unique_wav("mix-om", &[]);
        mix_two_stems_wav(&v, &a, &ov, &oa, &om, 0.5, 1.0).unwrap();

        let mut fm = File::open(&om).unwrap();
        let spec = parse_wav_spec(&mut fm).unwrap();
        fm.seek(SeekFrom::Start(spec.data_offset)).unwrap();
        let mut raw = [0u8; 8];
        fm.read_exact(&mut raw).unwrap();
        let s0 = i16::from_le_bytes([raw[0], raw[1]]);
        let s1 = i16::from_le_bytes([raw[2], raw[3]]);
        assert!((s0 - 8000).abs() <= 4);
        assert!(s1.abs() <= 4);

        let om2 = unique_wav("mix-multi", &[]);
        mix_multi_stems_wav(&[v.clone(), a.clone()], &[0.5, 1.0], 0.95, &om2).unwrap();
        let mut fm2 = File::open(&om2).unwrap();
        let spec2 = parse_wav_spec(&mut fm2).unwrap();
        assert_eq!(spec2.data_bytes, 8);

        for p in [v, a, ov, oa, om, om2] {
            let _ = std::fs::remove_file(p);
        }
    }
}
