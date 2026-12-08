use std::io::{Read, Seek, SeekFrom};

/// ISO BMFF (MP4/MOV) および Matroska (MKV/WebM) から抽出したメタデータ。
#[derive(Debug, Clone, PartialEq)]
pub struct ContainerInfo {
    pub is_video: bool,
    pub is_audio: bool,
    pub codec: String,
    pub is_dolby_vision: bool,
    pub width: u32,
    pub height: u32,
    pub duration_ms: u64,
    pub fps: f32,
}

impl Default for ContainerInfo {
    fn default() -> Self {
        Self {
            is_video: false,
            is_audio: false,
            codec: String::new(),
            is_dolby_vision: false,
            width: 0,
            height: 0,
            duration_ms: 0,
            fps: 0.0,
        }
    }
}

impl ContainerInfo {
    /// Kotlin側でのゼロオーバーヘッド分割用にタブ区切り文字列へ変換する。
    pub fn to_wire_string(&self) -> String {
        let kind = if self.is_video {
            "video"
        } else if self.is_audio {
            "audio"
        } else {
            "unknown"
        };
        format!(
            "v=1\ttype={}\tcodec={}\tdv={}\tw={}\th={}\tdur={}\tfps={:.3}",
            kind,
            self.codec,
            if self.is_dolby_vision { 1 } else { 0 },
            self.width,
            self.height,
            self.duration_ms,
            self.fps
        )
    }
}

pub fn inspect_seekable<R: Read + Seek>(reader: &mut R) -> Option<ContainerInfo> {
    let total_len = reader.seek(SeekFrom::End(0)).ok()?;
    if total_len < 12 {
        return None;
    }
    reader.seek(SeekFrom::Start(0)).ok()?;
    let mut magic = [0u8; 12];
    if reader.read_exact(&mut magic).is_err() {
        return None;
    }
    // EBML (MKV / WebM) マジックバイト: 1A 45 DF A3
    if magic[0..4] == [0x1A, 0x45, 0xDF, 0xA3] {
        reader.seek(SeekFrom::Start(0)).ok()?;
        return parse_matroska(reader, total_len);
    }
    // ISO BMFF (ftyp / moov / mdat / free / wide)
    let box_type = &magic[4..8];
    if matches!(
        box_type,
        b"ftyp" | b"moov" | b"mdat" | b"free" | b"skip" | b"wide" | b"pnot"
    ) {
        reader.seek(SeekFrom::Start(0)).ok()?;
        return parse_isobmff(reader, total_len);
    }
    None
}

fn read_be_u16(b: &[u8]) -> u16 {
    u16::from_be_bytes([b[0], b[1]])
}

fn read_be_u32(b: &[u8]) -> u32 {
    u32::from_be_bytes([b[0], b[1], b[2], b[3]])
}

fn read_be_u64(b: &[u8]) -> u64 {
    u64::from_be_bytes([b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7]])
}

fn read_be_i32(b: &[u8]) -> i32 {
    i32::from_be_bytes([b[0], b[1], b[2], b[3]])
}

fn read_exact_vec<R: Read>(reader: &mut R, len: usize) -> Option<Vec<u8>> {
    if len > 8 * 1024 * 1024 {
        return None;
    }
    let mut buf = vec![0u8; len];
    reader.read_exact(&mut buf).ok()?;
    Some(buf)
}

fn parse_isobmff<R: Read + Seek>(reader: &mut R, total_len: u64) -> Option<ContainerInfo> {
    let mut info = ContainerInfo::default();
    let mut pos = 0u64;
    let mut boxes_scanned = 0usize;
    while pos + 8 <= total_len && boxes_scanned < 256 {
        boxes_scanned += 1;
        reader.seek(SeekFrom::Start(pos)).ok()?;
        let mut hdr = [0u8; 8];
        if reader.read_exact(&mut hdr).is_err() {
            break;
        }
        let raw_size = read_be_u32(&hdr[0..4]) as u64;
        let fourcc = [hdr[4], hdr[5], hdr[6], hdr[7]];
        let (box_size, header_len) = if raw_size == 1 {
            let mut ext = [0u8; 8];
            if reader.read_exact(&mut ext).is_err() {
                break;
            }
            (read_be_u64(&ext), 16u64)
        } else if raw_size == 0 {
            (total_len.saturating_sub(pos), 8u64)
        } else {
            (raw_size, 8u64)
        };
        if box_size < header_len || pos.checked_add(box_size).is_none_or(|end| end > total_len) {
            break;
        }
        if &fourcc == b"ftyp" && box_size >= 12 {
            let read_len = (box_size - header_len).min(64) as usize;
            if let Some(ftyp_data) = read_exact_vec(reader, read_len) {
                if ftyp_data.len() >= 4 {
                    let brand = &ftyp_data[0..4];
                    // HEIC / AVIF 静止画のみコンテナは動画誤認しない
                    if matches!(brand, b"heic" | b"heix" | b"mif1" | b"msf1" | b"avif" | b"avis") {
                        return None;
                    }
                }
            }
        } else if &fourcc == b"moov" {
            let payload_len = box_size - header_len;
            if payload_len <= 8 * 1024 * 1024 {
                if let Some(moov_bytes) = read_exact_vec(reader, payload_len as usize) {
                    parse_moov_bytes(&moov_bytes, &mut info);
                }
            }
        } else if matches!(
            &fourcc,
            b"dvcC" | b"dvvC" | b"dvwC" | b"dvhe" | b"dvh1" | b"dvav" | b"dva1"
        ) {
            info.is_dolby_vision = true;
        }
        pos = pos.saturating_add(box_size);
    }
    if info.is_video || info.is_audio {
        Some(info)
    } else {
        None
    }
}

fn iter_boxes(data: &[u8]) -> Vec<([u8; 4], &[u8])> {
    let mut out = Vec::new();
    let mut off = 0usize;
    while off.checked_add(8).is_some_and(|h_end| h_end <= data.len()) {
        let raw_size = read_be_u32(&data[off..off + 4]);
        let fourcc = [data[off + 4], data[off + 5], data[off + 6], data[off + 7]];
        let (size, hdr_len) = if raw_size == 1 {
            if off.checked_add(16).is_none_or(|h_end| h_end > data.len()) {
                break;
            }
            let sz64 = read_be_u64(&data[off + 8..off + 16]);
            let Ok(sz) = usize::try_from(sz64) else {
                break;
            };
            (sz, 16usize)
        } else if raw_size == 0 {
            (data.len() - off, 8usize)
        } else {
            let Ok(sz) = usize::try_from(raw_size) else {
                break;
            };
            (sz, 8usize)
        };
        let Some(end) = off.checked_add(size) else {
            break;
        };
        if size < hdr_len || end > data.len() {
            break;
        }
        out.push((fourcc, &data[off + hdr_len..end]));
        off = end;
    }
    out
}

fn parse_moov_bytes(moov: &[u8], info: &mut ContainerInfo) {
    for (tag, body) in iter_boxes(moov) {
        if &tag == b"mvhd" && body.len() >= 20 {
            let version = body[0];
            if version == 0 && body.len() >= 20 {
                let timescale = read_be_u32(&body[12..16]) as u64;
                let duration = read_be_u32(&body[16..20]) as u64;
                if timescale > 0 && duration > 0 {
                    info.duration_ms = info.duration_ms.max(duration.saturating_mul(1000) / timescale);
                }
            } else if version == 1 && body.len() >= 32 {
                let timescale = read_be_u32(&body[20..24]) as u64;
                let duration = read_be_u64(&body[24..32]);
                if timescale > 0 && duration > 0 {
                    info.duration_ms = info.duration_ms.max(duration.saturating_mul(1000) / timescale);
                }
            }
        } else if &tag == b"trak" {
            parse_trak_bytes(body, info);
        }
    }
}

fn parse_trak_bytes(trak: &[u8], info: &mut ContainerInfo) {
    let mut track_width = 0u32;
    let mut track_height = 0u32;
    let mut rotated_90 = false;
    let mut handler_type = [0u8; 4];
    let mut mdhd_timescale = 0u64;
    let mut mdhd_duration = 0u64;
    let mut stts_first_delta = 0u64;
    let mut track_video = false;
    let mut track_audio = false;

    for (tag, body) in iter_boxes(trak) {
        if &tag == b"tkhd" {
            if let Some((w, h, r90)) = parse_tkhd_dimensions(body) {
                track_width = w;
                track_height = h;
                rotated_90 = r90;
            }
        } else if &tag == b"mdia" {
            for (mtag, mbody) in iter_boxes(body) {
                if &mtag == b"mdhd" && mbody.len() >= 20 {
                    let v = mbody[0];
                    if v == 0 && mbody.len() >= 20 {
                        mdhd_timescale = read_be_u32(&mbody[12..16]) as u64;
                        mdhd_duration = read_be_u32(&mbody[16..20]) as u64;
                    } else if v == 1 && mbody.len() >= 32 {
                        mdhd_timescale = read_be_u32(&mbody[20..24]) as u64;
                        mdhd_duration = read_be_u64(&mbody[24..32]);
                    }
                } else if &mtag == b"hdlr" && mbody.len() >= 12 {
                    handler_type.copy_from_slice(&mbody[8..12]);
                    if &handler_type == b"vide" {
                        track_video = true;
                    } else if &handler_type == b"soun" {
                        track_audio = true;
                    }
                } else if &mtag == b"minf" {
                    for (ftag, fbody) in iter_boxes(mbody) {
                        if &ftag == b"vmhd" {
                            track_video = true;
                        } else if &ftag == b"smhd" {
                            track_audio = true;
                        } else if &ftag == b"stbl" {
                            for (stag, sbody) in iter_boxes(fbody) {
                                if &stag == b"stsd" {
                                    parse_stsd(sbody, &mut track_video, &mut track_audio, info);
                                } else if &stag == b"stts" && sbody.len() >= 16 {
                                    let entry_count = read_be_u32(&sbody[4..8]);
                                    if entry_count >= 1 {
                                        stts_first_delta = read_be_u32(&sbody[12..16]) as u64;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if track_video {
        info.is_video = true;
        if mdhd_timescale > 0 && stts_first_delta > 0 && info.fps <= 0.0 {
            let computed = mdhd_timescale as f64 / stts_first_delta as f64;
            if computed.is_finite() && computed > 1.0 && computed <= 240.0 {
                info.fps = computed as f32;
            }
        }
        if mdhd_timescale > 0 && mdhd_duration > 0 && info.duration_ms == 0 {
            info.duration_ms = mdhd_duration.saturating_mul(1000) / mdhd_timescale;
        }
        if info.width == 0 && track_width > 0 && track_height > 0 {
            if rotated_90 {
                info.width = track_height;
                info.height = track_width;
            } else {
                info.width = track_width;
                info.height = track_height;
            }
        }
    } else if track_audio {
        info.is_audio = true;
        if mdhd_timescale > 0 && mdhd_duration > 0 && info.duration_ms == 0 {
            info.duration_ms = mdhd_duration.saturating_mul(1000) / mdhd_timescale;
        }
    }
}

fn parse_tkhd_dimensions(tkhd: &[u8]) -> Option<(u32, u32, bool)> {
    if tkhd.len() < 4 {
        return None;
    }
    let version = tkhd[0];
    let matrix_off = if version == 0 { 40 } else { 52 };
    let dims_off = if version == 0 { 76 } else { 88 };
    if tkhd.len() < dims_off + 8 {
        return None;
    }
    let a = read_be_i32(&tkhd[matrix_off..matrix_off + 4]);
    let b = read_be_i32(&tkhd[matrix_off + 4..matrix_off + 8]);
    let w = read_be_u32(&tkhd[dims_off..dims_off + 4]) >> 16;
    let h = read_be_u32(&tkhd[dims_off + 4..dims_off + 8]) >> 16;
    // 90° / 270° 回転行列では a ≈ 0 かつ b != 0
    let rotated_90 = a == 0 && b != 0;
    Some((w, h, rotated_90))
}

fn parse_stsd(stsd: &[u8], track_video: &mut bool, track_audio: &mut bool, info: &mut ContainerInfo) {
    if stsd.len() < 8 {
        return;
    }
    let entries_slice = &stsd[8..];
    for (codec_4cc, entry) in iter_boxes(entries_slice) {
        let name = core::str::from_utf8(&codec_4cc).unwrap_or("");
        match &codec_4cc {
            b"dvh1" | b"dvhe" | b"dvav" | b"dva1" => {
                *track_video = true;
                info.is_dolby_vision = true;
                if info.codec.is_empty() {
                    info.codec = "HEVC".to_string();
                }
            }
            b"hvc1" | b"hev1" => {
                *track_video = true;
                if info.codec.is_empty() {
                    info.codec = "HEVC".to_string();
                }
            }
            b"avc1" | b"avc3" => {
                *track_video = true;
                if info.codec.is_empty() {
                    info.codec = "AVC".to_string();
                }
            }
            b"av01" => {
                *track_video = true;
                if info.codec.is_empty() {
                    info.codec = "AV1".to_string();
                }
            }
            b"vp09" | b"vp08" => {
                *track_video = true;
                if info.codec.is_empty() {
                    info.codec = "VP9".to_string();
                }
            }
            b"mp4v" => {
                *track_video = true;
                if info.codec.is_empty() {
                    info.codec = "MPEG4".to_string();
                }
            }
            b"mp4a" | b"ac-3" | b"ec-3" | b"Opus" | b"fLaC" | b"alac" | b"lpcm" | b"sowt" => {
                *track_audio = true;
                if !*track_video && info.codec.is_empty() {
                    info.codec = name.trim().to_uppercase();
                }
            }
            _ => {}
        }
        // VisualSampleEntry の固定長 78 バイト（header 8バイト差し引き後 70バイト）以降に子ボックス群がある
        if *track_video && entry.len() >= 70 {
            let vw = read_be_u16(&entry[16..18]) as u32;
            let vh = read_be_u16(&entry[18..20]) as u32;
            if info.width == 0 && vw > 0 && vh > 0 {
                info.width = vw;
                info.height = vh;
            }
            for (sub_4cc, sub_body) in iter_boxes(&entry[70..]) {
                if matches!(&sub_4cc, b"dvcC" | b"dvvC" | b"dvwC") {
                    info.is_dolby_vision = true;
                } else if sub_body.windows(4).any(|w| matches!(w, b"dvcC" | b"dvvC")) {
                    info.is_dolby_vision = true;
                }
            }
        }
    }
}

// --- Matroska / WebM EBML パーサー ---

fn read_vint_id(buf: &[u8], pos: usize) -> Option<(u64, usize)> {
    if pos >= buf.len() {
        return None;
    }
    let first = buf[pos];
    if first == 0 {
        return None;
    }
    let len = first.leading_zeros() as usize + 1;
    if len > 4 || pos + len > buf.len() {
        return None;
    }
    let mut id = 0u64;
    for i in 0..len {
        id = (id << 8) | (buf[pos + i] as u64);
    }
    Some((id, len))
}

fn read_vint_size(buf: &[u8], pos: usize) -> Option<(u64, bool, usize)> {
    if pos >= buf.len() {
        return None;
    }
    let first = buf[pos];
    if first == 0 {
        return None;
    }
    let len = first.leading_zeros() as usize + 1;
    if len > 8 || pos + len > buf.len() {
        return None;
    }
    let mask = if len == 8 { 0u8 } else { (1u8 << (8 - len)) - 1 };
    let mut val = (first & mask) as u64;
    let mut all_ones = (first & mask) == mask;
    for i in 1..len {
        let b = buf[pos + i];
        if b != 0xFF {
            all_ones = false;
        }
        val = (val << 8) | (b as u64);
    }
    Some((val, all_ones, len))
}

fn read_ebml_uint(buf: &[u8]) -> u64 {
    let mut val = 0u64;
    for &b in buf.iter().take(8) {
        val = (val << 8) | (b as u64);
    }
    val
}

fn read_ebml_float(buf: &[u8]) -> f64 {
    match buf.len() {
        4 => f32::from_be_bytes([buf[0], buf[1], buf[2], buf[3]]) as f64,
        8 => f64::from_be_bytes([
            buf[0], buf[1], buf[2], buf[3], buf[4], buf[5], buf[6], buf[7],
        ]),
        _ => 0.0,
    }
}

fn parse_matroska<R: Read + Seek>(reader: &mut R, total_len: u64) -> Option<ContainerInfo> {
    // EBML 先頭 + Segment 内の Info / Tracks を先頭 512KB 以内、またはシークで辿る
    let mut info = ContainerInfo::default();
    let head_len = total_len.min(512 * 1024) as usize;
    let buf = read_exact_vec(reader, head_len)?;
    let mut pos = 0usize;
    let mut info_parsed = false;
    let mut tracks_parsed = false;
    let mut timecode_scale: u64 = 1_000_000;
    let mut raw_duration: f64 = 0.0;

    while pos < buf.len() {
        let Some((id, id_len)) = read_vint_id(&buf, pos) else {
            break;
        };
        let Some((size, unknown, sz_len)) = read_vint_size(&buf, pos + id_len) else {
            break;
        };
        let data_pos = pos + id_len + sz_len;
        if id == 0x1A45DFA3 {
            // EBML header
            let Ok(sz_usize) = usize::try_from(size) else {
                break;
            };
            let Some(end) = data_pos.checked_add(sz_usize) else {
                break;
            };
            if unknown || end > buf.len() {
                break;
            }
            pos = end;
            continue;
        }
        if id == 0x18538067 {
            // Segment: 中に入る
            let seg_end = if unknown {
                total_len
            } else {
                (data_pos as u64).saturating_add(size).min(total_len)
            };
            let mut cur = data_pos as u64;
            let mut elems = 0usize;
            while cur < seg_end && elems < 128 {
                elems += 1;
                let mut hdr = [0u8; 16];
                reader.seek(SeekFrom::Start(cur)).ok()?;
                let n = reader.read(&mut hdr).ok()?;
                if n < 2 {
                    break;
                }
                let Some((eid, eid_len)) = read_vint_id(&hdr[..n], 0) else {
                    break;
                };
                let Some((esize, eunknown, esz_len)) = read_vint_size(&hdr[..n], eid_len) else {
                    break;
                };
                let edata_pos = cur + (eid_len + esz_len) as u64;
                if eunknown {
                    break;
                }
                if eid == 0x1549A966 && esize <= 256 * 1024 {
                    reader.seek(SeekFrom::Start(edata_pos)).ok()?;
                    if let Some(sub) = read_exact_vec(reader, esize as usize) {
                        parse_mkv_info(&sub, &mut timecode_scale, &mut raw_duration);
                        info_parsed = true;
                    }
                } else if eid == 0x1654AE6B && esize <= 1024 * 1024 {
                    reader.seek(SeekFrom::Start(edata_pos)).ok()?;
                    if let Some(sub) = read_exact_vec(reader, esize as usize) {
                        parse_mkv_tracks(&sub, &mut info);
                        tracks_parsed = true;
                    }
                }
                if info_parsed && tracks_parsed {
                    break;
                }
                if eid == 0x1F43B675 && (info_parsed || tracks_parsed) {
                    // Cluster に到達して既にトラック情報があれば探索を止める（Info/Tracks 末尾配置でない限り高速終了）
                    break;
                }
                cur = edata_pos.saturating_add(esize);
            }
            break;
        }
        if unknown {
            break;
        }
        let Ok(sz_usize) = usize::try_from(size) else {
            break;
        };
        let Some(next_pos) = data_pos.checked_add(sz_usize) else {
            break;
        };
        pos = next_pos;
    }

    if raw_duration > 0.0 && timecode_scale > 0 {
        let ms = (raw_duration * (timecode_scale as f64)) / 1_000_000.0;
        if ms.is_finite() && ms > 0.0 {
            info.duration_ms = ms.round() as u64;
        }
    }
    if info.is_video || info.is_audio {
        Some(info)
    } else {
        None
    }
}

fn iter_ebml(buf: &[u8]) -> Vec<(u64, &[u8])> {
    let mut out = Vec::new();
    let mut pos = 0usize;
    while pos < buf.len() {
        let Some((id, id_len)) = read_vint_id(buf, pos) else {
            break;
        };
        let Some((size, unknown, sz_len)) = read_vint_size(buf, pos + id_len) else {
            break;
        };
        let data_pos = pos + id_len + sz_len;
        if unknown {
            break;
        }
        let Ok(sz_usize) = usize::try_from(size) else {
            break;
        };
        let Some(end) = data_pos.checked_add(sz_usize) else {
            break;
        };
        if end > buf.len() {
            break;
        }
        out.push((id, &buf[data_pos..end]));
        pos = end;
    }
    out
}

fn parse_mkv_info(buf: &[u8], timecode_scale: &mut u64, raw_duration: &mut f64) {
    for (id, body) in iter_ebml(buf) {
        if id == 0x2AD7B1 {
            let scale = read_ebml_uint(body);
            if scale > 0 {
                *timecode_scale = scale;
            }
        } else if id == 0x4489 {
            *raw_duration = read_ebml_float(body);
        }
    }
}

fn parse_mkv_tracks(buf: &[u8], info: &mut ContainerInfo) {
    for (id, entry) in iter_ebml(buf) {
        if id != 0xAE {
            continue;
        }
        let mut track_type = 0u64;
        let mut codec_id = String::new();
        let mut vw = 0u32;
        let mut vh = 0u32;
        let mut default_dur_ns = 0u64;
        let mut entry_dv = false;

        for (tid, tbody) in iter_ebml(entry) {
            match tid {
                0x83 => track_type = read_ebml_uint(tbody),
                0x86 => codec_id = String::from_utf8_lossy(tbody).to_string(),
                0x23E383 => default_dur_ns = read_ebml_uint(tbody),
                0xE0 => {
                    for (vid, vbody) in iter_ebml(tbody) {
                        if vid == 0xB0 {
                            vw = read_ebml_uint(vbody) as u32;
                        } else if vid == 0xBA {
                            vh = read_ebml_uint(vbody) as u32;
                        }
                    }
                }
                0x41E4 => {
                    // BlockAdditionMapping: BlockAddIDType = dvcC (0x64766343) / dvvC (0x64767643)
                    for (bid, bbody) in iter_ebml(tbody) {
                        if bid == 0x41E7 {
                            let val = read_ebml_uint(bbody);
                            if val == 0x64766343 || val == 0x64767643 {
                                entry_dv = true;
                            }
                        } else if bbody.windows(4).any(|w| matches!(w, b"dvcC" | b"dvvC")) {
                            entry_dv = true;
                        }
                    }
                }
                0x63A2 => {
                    if tbody.windows(4).any(|w| matches!(w, b"dvcC" | b"dvvC")) {
                        entry_dv = true;
                    }
                }
                _ => {}
            }
        }

        if track_type == 1 {
            info.is_video = true;
            if info.codec.is_empty() {
                info.codec = if codec_id.contains("HEVC") {
                    "HEVC".to_string()
                } else if codec_id.contains("AVC") {
                    "AVC".to_string()
                } else if codec_id.contains("VP9") {
                    "VP9".to_string()
                } else if codec_id.contains("AV1") {
                    "AV1".to_string()
                } else {
                    codec_id
                };
            }
            if info.width == 0 && vw > 0 && vh > 0 {
                info.width = vw;
                info.height = vh;
            }
            if default_dur_ns > 0 && info.fps <= 0.0 {
                let fps = 1_000_000_000.0 / (default_dur_ns as f64);
                if fps.is_finite() && fps > 1.0 && fps <= 240.0 {
                    info.fps = fps as f32;
                }
            }
            if entry_dv {
                info.is_dolby_vision = true;
            }
        } else if track_type == 2 {
            info.is_audio = true;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::inspect_seekable;
    use std::io::Cursor;

    fn box_with(fourcc: &[u8; 4], payload: &[u8]) -> Vec<u8> {
        let len = (8 + payload.len()) as u32;
        let mut v = Vec::with_capacity(len as usize);
        v.extend_from_slice(&len.to_be_bytes());
        v.extend_from_slice(fourcc);
        v.extend_from_slice(payload);
        v
    }

    fn ebml_elem(id: &[u8], payload: &[u8]) -> Vec<u8> {
        let len = payload.len();
        let mut out = Vec::new();
        out.extend_from_slice(id);
        if len < 127 {
            out.push(0x80 | (len as u8));
        } else {
            out.push(0x40 | ((len >> 8) as u8));
            out.push((len & 0xFF) as u8);
        }
        out.extend_from_slice(payload);
        out
    }

    #[test]
    fn parses_isobmff_with_tail_moov_and_dolby_vision_box() {
        let ftyp = box_with(b"ftyp", b"isom\x00\x00\x02\x00isommp41");
        let mdat = box_with(b"mdat", &[0x11u8; 1024]);

        let mut mvhd_payload = vec![0u8; 96];
        mvhd_payload[12..16].copy_from_slice(&1000u32.to_be_bytes());
        mvhd_payload[16..20].copy_from_slice(&2500u32.to_be_bytes());
        let mvhd = box_with(b"mvhd", &mvhd_payload);

        let mut tkhd_payload = vec![0u8; 84];
        tkhd_payload[40..44].copy_from_slice(&0x00010000u32.to_be_bytes());
        tkhd_payload[76..80].copy_from_slice(&(1920u32 << 16).to_be_bytes());
        tkhd_payload[80..84].copy_from_slice(&(1080u32 << 16).to_be_bytes());
        let tkhd = box_with(b"tkhd", &tkhd_payload);

        let dvvc = box_with(b"dvvC", &[0x03, 0x00, 0x08, 0x10]);
        let mut sample_entry = vec![0u8; 70];
        sample_entry[16..18].copy_from_slice(&1920u16.to_be_bytes());
        sample_entry[18..20].copy_from_slice(&1080u16.to_be_bytes());
        sample_entry.extend_from_slice(&dvvc);
        let hvc1 = box_with(b"hvc1", &sample_entry);
        let mut stsd_payload = vec![0u8; 8];
        stsd_payload[4..8].copy_from_slice(&1u32.to_be_bytes());
        stsd_payload.extend_from_slice(&hvc1);
        let stsd = box_with(b"stsd", &stsd_payload);
        let stbl = box_with(b"stbl", &stsd);
        let vmhd = box_with(b"vmhd", &[0u8; 12]);
        let minf = box_with(b"minf", &[vmhd, stbl].concat());
        let mut hdlr_payload = vec![0u8; 24];
        hdlr_payload[8..12].copy_from_slice(b"vide");
        let hdlr = box_with(b"hdlr", &hdlr_payload);
        let mdia = box_with(b"mdia", &[hdlr, minf].concat());
        let trak = box_with(b"trak", &[tkhd, mdia].concat());
        let moov = box_with(b"moov", &[mvhd, trak].concat());

        let mp4 = [ftyp, mdat, moov].concat();
        let mut cursor = Cursor::new(mp4);
        let parsed = inspect_seekable(&mut cursor).expect("MP4 parsed");
        assert!(parsed.is_video);
        assert!(parsed.is_dolby_vision);
        assert_eq!(parsed.codec, "HEVC");
        assert_eq!(parsed.width, 1920);
        assert_eq!(parsed.height, 1080);
        assert_eq!(parsed.duration_ms, 2500);
    }

    #[test]
    fn detects_top_level_dvcc_box_after_moov() {
        let ftyp = box_with(b"ftyp", b"isom\0\0\0\0");
        let mut mvhd_payload = vec![0u8; 20];
        mvhd_payload[12..16].copy_from_slice(&1000u32.to_be_bytes());
        mvhd_payload[16..20].copy_from_slice(&1000u32.to_be_bytes());
        let mvhd = box_with(b"mvhd", &mvhd_payload);
        let mut hdlr_payload = vec![0u8; 24];
        hdlr_payload[8..12].copy_from_slice(b"vide");
        let hdlr = box_with(b"hdlr", &hdlr_payload);
        let mdia = box_with(b"mdia", &hdlr);
        let trak = box_with(b"trak", &mdia);
        let moov = box_with(b"moov", &[mvhd, trak].concat());
        let trailing_dvcc = box_with(b"dvcC", &[1, 0, 5, 0]);
        let mp4 = [ftyp, moov, trailing_dvcc].concat();
        let mut cursor = Cursor::new(mp4);
        let parsed = inspect_seekable(&mut cursor).expect("MP4 parsed");
        assert!(parsed.is_video);
        assert!(parsed.is_dolby_vision);
    }

    #[test]
    fn parses_matroska_video_and_dolby_vision_block_addition() {
        let ebml = ebml_elem(&[0x1A, 0x45, 0xDF, 0xA3], &ebml_elem(&[0x42, 0x82], b"matroska"));
        let scale = ebml_elem(&[0x2A, 0xD7, 0xB1], &1_000_000u32.to_be_bytes());
        let dur = ebml_elem(&[0x44, 0x89], &3500.0f64.to_be_bytes());
        let info = ebml_elem(&[0x15, 0x49, 0xA9, 0x66], &[scale, dur].concat());

        let ttype = ebml_elem(&[0x83], &[1]);
        let codec = ebml_elem(&[0x86], b"V_MPEGH/ISO/HEVC");
        let w = ebml_elem(&[0xB0], &1280u16.to_be_bytes());
        let h = ebml_elem(&[0xBA], &720u16.to_be_bytes());
        let video = ebml_elem(&[0xE0], &[w, h].concat());
        let dv_type = ebml_elem(&[0x41, 0xE7], &0x64767643u32.to_be_bytes());
        let bam = ebml_elem(&[0x41, 0xE4], &dv_type);
        let track = ebml_elem(&[0xAE], &[ttype, codec, video, bam].concat());
        let tracks = ebml_elem(&[0x16, 0x54, 0xAE, 0x6B], &track);
        let segment = ebml_elem(&[0x18, 0x53, 0x80, 0x67], &[info, tracks].concat());

        let mkv = [ebml, segment].concat();
        let mut cursor = Cursor::new(mkv);
        let parsed = inspect_seekable(&mut cursor).expect("MKV parsed");
        assert!(parsed.is_video);
        assert!(parsed.is_dolby_vision);
        assert_eq!(parsed.codec, "HEVC");
        assert_eq!(parsed.width, 1280);
        assert_eq!(parsed.height, 720);
        assert_eq!(parsed.duration_ms, 3500);
    }
}
