//! CGA1 バイナリ仕様のエンコーダ・デコーダ・検査・検証モジュール。
//!
//! 仕様要点:
//! - 整数は符号なしリトルエンディアン
//! - CRC-32/ISO-HDLC (`0xEDB88320`, `123456789` -> `0xCBF43926`)
//! - 16バイト固定ヘッダー + 0件以上のデータフレーム (Codec 0=生 / Codec 1=共有辞書+独立セクション) + 24バイト終端 (EOF必須)

use std::collections::HashMap;
use std::hash::{BuildHasherDefault, Hasher};
use std::io::{Read, Write};

use rayon::prelude::*;

use serde::{Deserialize, Serialize};

pub const CGA1_MAGIC: [u8; 4] = *b"CGA1";
pub const CGA1_VERSION: u16 = 1;
pub const DEFAULT_NOMINAL_CHUNK_LEN: u32 = 4 * 1024 * 1024; // 4 MiB
pub const MIN_NOMINAL_CHUNK_LEN: u32 = 1 * 1024 * 1024; // 1 MiB
pub const MAX_NOMINAL_CHUNK_LEN: u32 = 8 * 1024 * 1024; // 8 MiB

pub const FRAME_TYPE_DATA: u8 = 1;
pub const FRAME_TYPE_END: u8 = 255;

pub const CODEC_RAW: u8 = 0;
pub const CODEC_PDEF: u8 = 1;

pub const MAX_DICT_COUNT: usize = 1024;
pub const FIXED_DICT_ELEM_LEN: usize = 16;
pub const MAX_SECTION_COUNT: usize = 128;

pub const OP_LITERAL: u8 = 0x00;
pub const OP_DICT_REPEAT: u8 = 0x01;

/// CGA1 実行上限（入力検証と出力保護）。
#[derive(Debug, Clone, Copy)]
pub struct CgaLimits {
    pub max_total_uncompressed: u64,
    pub max_frames: u64,
}

impl Default for CgaLimits {
    fn default() -> Self {
        Self {
            max_total_uncompressed: 16 * 1024 * 1024 * 1024, // 16 GiB
            max_frames: 1_000_000,
        }
    }
}

/// CGA1 処理エラー種別。
#[derive(Debug, Clone)]
pub enum CgaError {
    UnsupportedFormat(String),
    Corrupted(String),
    LimitExceeded(String),
    Io(String),
}

impl std::fmt::Display for CgaError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::UnsupportedFormat(msg) => write!(f, "未対応形式: {msg}"),
            Self::Corrupted(msg) => write!(f, "データ破損: {msg}"),
            Self::LimitExceeded(msg) => write!(f, "上限超過: {msg}"),
            Self::Io(msg) => write!(f, "I/Oエラー: {msg}"),
        }
    }
}

impl std::error::Error for CgaError {}

impl From<std::io::Error> for CgaError {
    fn from(value: std::io::Error) -> Self {
        Self::Io(value.to_string())
    }
}

/// CGA1 ストリーム検査結果。
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CgaInspectSummary {
    pub format: String,
    pub version: u16,
    pub nominal_chunk_len: u32,
    pub frame_count: u64,
    pub declared_uncompressed_bytes: u64,
    pub codec0_count: u64,
    pub codec1_count: u64,
    pub total_crc32: u32,
}

/// 共有辞書＋独立セクションを解析済みの Codec 1 フレーム本体。
#[derive(Debug, Clone)]
pub struct ParsedCodec1Frame {
    pub uncompressed_len: u32,
    pub dicts: Vec<Vec<u8>>,
    pub sections: Vec<SectionRangeMeta>,
    pub commands: Vec<u8>,
}

/// セクションの展開長・符号化長・オフセット。
#[derive(Debug, Clone, Copy)]
pub struct SectionRangeMeta {
    pub uncompressed_len: u32,
    pub encoded_len: u32,
    pub cmd_offset: usize,
    pub out_offset: usize,
}

/// CRC-32/ISO-HDLC を計算する。
pub fn crc32_iso_hdlc(data: &[u8]) -> u32 {
    crc32fast::hash(data)
}

/// 公称チャンク長が 1〜8 MiB の 2 のべき乗であるか検証する。
pub fn validate_nominal_chunk_len(chunk_len: u32) -> Result<u32, CgaError> {
    if !(MIN_NOMINAL_CHUNK_LEN..=MAX_NOMINAL_CHUNK_LEN).contains(&chunk_len)
        || !chunk_len.is_power_of_two()
    {
        return Err(CgaError::UnsupportedFormat(format!(
            "公称チャンク長は 1〜8 MiB の 2 のべき乗である必要があります: {chunk_len}"
        )));
    }
    Ok(chunk_len)
}

/// 16バイト固定ヘッダーを書き込む。
pub fn write_header(out: &mut impl Write, nominal_chunk_len: u32) -> Result<(), CgaError> {
    validate_nominal_chunk_len(nominal_chunk_len)?;
    let mut hdr = [0u8; 16];
    hdr[0..4].copy_from_slice(&CGA1_MAGIC);
    hdr[4..6].copy_from_slice(&CGA1_VERSION.to_le_bytes());
    hdr[6..8].copy_from_slice(&0u16.to_le_bytes());
    hdr[8..12].copy_from_slice(&nominal_chunk_len.to_le_bytes());
    hdr[12..16].copy_from_slice(&0u32.to_le_bytes());
    out.write_all(&hdr)?;
    Ok(())
}

/// 20バイトデータフレームヘッダーと本文を書き込む。
pub fn write_data_frame(
    out: &mut impl Write,
    codec: u8,
    uncompressed_len: u32,
    chunk_crc32: u32,
    payload: &[u8],
) -> Result<(), CgaError> {
    let payload_len: u32 = payload
        .len()
        .try_into()
        .map_err(|_| CgaError::LimitExceeded("フレーム本文長が u32 上限を超えました".into()))?;
    let mut hdr = [0u8; 20];
    hdr[0] = FRAME_TYPE_DATA;
    hdr[1] = codec;
    hdr[2..4].copy_from_slice(&0u16.to_le_bytes());
    hdr[4..8].copy_from_slice(&uncompressed_len.to_le_bytes());
    hdr[8..12].copy_from_slice(&payload_len.to_le_bytes());
    hdr[12..16].copy_from_slice(&chunk_crc32.to_le_bytes());
    hdr[16..20].copy_from_slice(&0u32.to_le_bytes());
    out.write_all(&hdr)?;
    out.write_all(payload)?;
    Ok(())
}

/// 24バイト終端フレームを書き込む。
pub fn write_footer(
    out: &mut impl Write,
    frame_count: u64,
    total_uncompressed: u64,
    total_crc32: u32,
) -> Result<(), CgaError> {
    let mut ftr = [0u8; 24];
    ftr[0] = FRAME_TYPE_END;
    ftr[1] = 0;
    ftr[2] = 0;
    ftr[3] = 0;
    ftr[4..12].copy_from_slice(&frame_count.to_le_bytes());
    ftr[12..20].copy_from_slice(&total_uncompressed.to_le_bytes());
    ftr[20..24].copy_from_slice(&total_crc32.to_le_bytes());
    out.write_all(&ftr)?;
    Ok(())
}

/// 16バイト固定ヘッダーを読み取り検証する。返却値は公称チャンク長。
pub fn read_and_verify_header(input: &mut impl Read) -> Result<u32, CgaError> {
    let mut hdr = [0u8; 16];
    read_exact_checked(input, &mut hdr, "16バイト固定ヘッダーが途中で切断されました")?;
    if hdr[0..4] != CGA1_MAGIC {
        return Err(CgaError::UnsupportedFormat("CGA1 マジックと一致しません".into()));
    }
    let version = u16::from_le_bytes([hdr[4], hdr[5]]);
    if version != CGA1_VERSION {
        return Err(CgaError::UnsupportedFormat(format!(
            "未対応の CGA1 バージョンです: {version}"
        )));
    }
    let reserved1 = u16::from_le_bytes([hdr[6], hdr[7]]);
    if reserved1 != 0 {
        return Err(CgaError::Corrupted("ヘッダー予約領域1が0ではありません".into()));
    }
    let nominal_chunk_len = u32::from_le_bytes([hdr[8], hdr[9], hdr[10], hdr[11]]);
    validate_nominal_chunk_len(nominal_chunk_len)?;
    let reserved2 = u32::from_le_bytes([hdr[12], hdr[13], hdr[14], hdr[15]]);
    if reserved2 != 0 {
        return Err(CgaError::Corrupted("ヘッダー予約領域2が0ではありません".into()));
    }
    Ok(nominal_chunk_len)
}

/// 16 バイト固定長キー専用の超高速非暗号化ハッシャ（FxHash 系ミキシング）。
#[derive(Default)]
struct FastDictHasher(u64);

impl Hasher for FastDictHasher {
    #[inline]
    fn finish(&self) -> u64 {
        self.0
    }

    #[inline]
    fn write(&mut self, bytes: &[u8]) {
        let mut h = self.0;
        for chunk in bytes.chunks_exact(8) {
            let v = u64::from_le_bytes([
                chunk[0], chunk[1], chunk[2], chunk[3], chunk[4], chunk[5], chunk[6], chunk[7],
            ]);
            h = (h.rotate_left(5) ^ v).wrapping_mul(0x517c_c1b7_2722_0a95);
        }
        let rem = bytes.chunks_exact(8).remainder();
        for &b in rem {
            h = (h.rotate_left(5) ^ (b as u64)).wrapping_mul(0x517c_c1b7_2722_0a95);
        }
        self.0 = h;
    }

    #[inline]
    fn write_u128(&mut self, i: u128) {
        let lo = i as u64;
        let hi = (i >> 64) as u64;
        let h = (lo.wrapping_mul(0x9E37_79B9_7F4A_7C15)) ^ hi.rotate_left(17);
        self.0 = h.wrapping_mul(0x517c_c1b7_2722_0a95);
    }
}

/// チャンクの 4 バイト境界から 16 バイト固定長辞書を上位 1024 件抽出する。
/// 頻度降順、同頻度はバイト列昇順で決定する。
pub fn build_dictionary_16(chunk: &[u8]) -> Vec<[u8; FIXED_DICT_ELEM_LEN]> {
    if chunk.len() < FIXED_DICT_ELEM_LEN {
        return Vec::new();
    }
    let est = (chunk.len() / 16).min(131_072);
    let mut counts: HashMap<u128, u32, BuildHasherDefault<FastDictHasher>> =
        HashMap::with_capacity_and_hasher(est, BuildHasherDefault::default());
    let mut pos = 0usize;
    let limit = chunk.len() - FIXED_DICT_ELEM_LEN;
    while pos <= limit {
        let key = u128::from_ne_bytes(
            chunk[pos..pos + FIXED_DICT_ELEM_LEN]
                .try_into()
                .expect("16バイトスライス"),
        );
        *counts.entry(key).or_insert(0) += 1;
        pos += 4;
    }

    // 頻度1回のみの候補は辞書登録しても圧縮効果が出にくいため2回以上を優先する
    let mut entries: Vec<([u8; FIXED_DICT_ELEM_LEN], u32)> = counts
        .into_iter()
        .filter(|&(_, c)| c >= 2)
        .map(|(k, c)| (k.to_ne_bytes(), c))
        .collect();
    if entries.is_empty() {
        return Vec::new();
    }

    entries.sort_unstable_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
    entries.truncate(MAX_DICT_COUNT);
    entries.into_iter().map(|(k, _)| k).collect()
}

/// チャンクを最大 128 個の独立セクション範囲に分割する（最終以外は 4 バイト境界）。
pub fn compute_section_ranges(chunk_len: usize, nominal_chunk_len: usize) -> Vec<(usize, usize)> {
    if chunk_len == 0 {
        return Vec::new();
    }
    let stride = (nominal_chunk_len / MAX_SECTION_COUNT).max(32 * 1024);
    // stride が 4 の倍数であることを保証する
    let aligned_stride = (stride / 4).max(1) * 4;
    let mut ranges = Vec::new();
    let mut start = 0usize;
    while start < chunk_len {
        let mut end = (start + aligned_stride).min(chunk_len);
        // 128 セクション上限を守るため最終スロットに統合する
        if ranges.len() + 1 == MAX_SECTION_COUNT {
            end = chunk_len;
        }
        ranges.push((start, end));
        start = end;
    }
    ranges
}

/// 16 バイト辞書のオープンアドレスハッシュ索引テーブル（サイズ 4096、先頭 4 バイト基準）を構築する。
/// CPU・GPU 双方の一致探索を高速化する。
pub fn build_dict_hash_table(dicts: &[[u8; FIXED_DICT_ELEM_LEN]]) -> Vec<u32> {
    const TABLE_SIZE: usize = 4096;
    const EMPTY: u32 = u32::MAX;
    let mut table = vec![EMPTY; TABLE_SIZE];
    for (id, entry) in dicts.iter().enumerate() {
        let head = u32::from_le_bytes([entry[0], entry[1], entry[2], entry[3]]);
        let mut slot = ((head.wrapping_mul(2654435761)) >> 20) as usize & (TABLE_SIZE - 1);
        for _ in 0..TABLE_SIZE {
            if table[slot] == EMPTY {
                table[slot] = id as u32;
                break;
            }
            slot = (slot + 1) & (TABLE_SIZE - 1);
        }
    }
    table
}

/// 先頭4バイトハッシュを使って一致辞書IDを探索し、同じ最長一致長なら最小IDを選ぶ。
fn find_best_dict_match(
    data: &[u8],
    pos: usize,
    dicts: &[[u8; FIXED_DICT_ELEM_LEN]],
    hash_table: &[u32],
) -> Option<(u16, usize)> {
    if pos + FIXED_DICT_ELEM_LEN > data.len() || dicts.is_empty() {
        return None;
    }

    let target_slice = &data[pos..pos + FIXED_DICT_ELEM_LEN];
    let target_u128 = u128::from_ne_bytes(target_slice.try_into().expect("16バイトスライス"));
    let target_head = u32::from_le_bytes([data[pos], data[pos + 1], data[pos + 2], data[pos + 3]]);
    let table_mask = hash_table.len() - 1;
    let mut slot = ((target_head.wrapping_mul(2654435761)) >> 20) as usize & table_mask;

    let mut best_id = u16::MAX;
    let mut best_len = 0usize;
    let max_avail = (data.len() - pos).min(u16::MAX as usize);

    for _ in 0..hash_table.len() {
        let raw_id = hash_table[slot];
        if raw_id == u32::MAX {
            break;
        }
        let dict_id = raw_id as usize;
        let dict = &dicts[dict_id];
        let dict_u128 = u128::from_ne_bytes(*dict);
        if dict_u128 == target_u128 {
            // 16バイト完全一致を確認後、循環パターンがどこまで伸びるか計測
            let mut matched = FIXED_DICT_ELEM_LEN;
            while matched < max_avail && data[pos + matched] == dict[matched & 15] {
                matched += 1;
            }
            if matched > best_len || (matched == best_len && (dict_id as u16) < best_id) {
                best_len = matched;
                best_id = dict_id as u16;
            }
        }
        slot = (slot + 1) & table_mask;
    }

    if best_len >= FIXED_DICT_ELEM_LEN {
        Some((best_id, best_len))
    } else {
        None
    }
}

/// 1セクションを CPU で符号化し、命令バイト列を返す。
pub fn encode_section_cpu(
    section_data: &[u8],
    dicts: &[[u8; FIXED_DICT_ELEM_LEN]],
    hash_table: &[u32],
) -> Vec<u8> {
    let mut cmds = Vec::with_capacity(section_data.len() / 2 + 16);
    let mut lit_start: Option<usize> = None;
    let mut pos = 0usize;

    let flush_literals = |cmds: &mut Vec<u8>, start_opt: &mut Option<usize>, end_pos: usize| {
        if let Some(start) = start_opt.take() {
            let mut cur = start;
            while cur < end_pos {
                let take = (end_pos - cur).min(u16::MAX as usize);
                cmds.push(OP_LITERAL);
                cmds.extend_from_slice(&(take as u16).to_le_bytes());
                cmds.extend_from_slice(&section_data[cur..cur + take]);
                cur += take;
            }
        }
    };

    while pos < section_data.len() {
        if let Some((dict_id, match_len)) = find_best_dict_match(section_data, pos, dicts, hash_table) {
            flush_literals(&mut cmds, &mut lit_start, pos);
            cmds.push(OP_DICT_REPEAT);
            cmds.extend_from_slice(&dict_id.to_le_bytes());
            cmds.extend_from_slice(&(match_len as u16).to_le_bytes());
            pos += match_len;
        } else {
            if lit_start.is_none() {
                lit_start = Some(pos);
            }
            if let Some(start) = lit_start
                && pos + 1 - start == u16::MAX as usize
            {
                flush_literals(&mut cmds, &mut lit_start, pos + 1);
            }
            pos += 1;
        }
    }
    flush_literals(&mut cmds, &mut lit_start, section_data.len());
    cmds
}

/// 辞書・セクション範囲・各セクションの命令列から Codec 1 本文を組み立てる。
/// 圧縮効果が無い（本文長 >= チャンク長）場合は None を返す（Codec 0 選択の目安）。
pub fn assemble_codec1_payload(
    chunk_len: usize,
    dicts: &[[u8; FIXED_DICT_ELEM_LEN]],
    section_ranges: &[(usize, usize)],
    section_cmds: &[Vec<u8>],
) -> Option<Vec<u8>> {
    if dicts.is_empty() || section_ranges.is_empty() || section_ranges.len() != section_cmds.len() {
        return None;
    }
    let cmds_total: usize = section_cmds.iter().map(|c| c.len()).sum();
    let payload_len = 4 + dicts.len() * (1 + FIXED_DICT_ELEM_LEN) + section_ranges.len() * 8 + cmds_total;
    if payload_len >= chunk_len {
        return None;
    }

    let mut payload = Vec::with_capacity(payload_len);
    payload.extend_from_slice(&(dicts.len() as u16).to_le_bytes());
    payload.extend_from_slice(&(section_ranges.len() as u16).to_le_bytes());

    for dict in dicts {
        payload.push(FIXED_DICT_ELEM_LEN as u8);
        payload.extend_from_slice(dict);
    }

    for (idx, &(start, end)) in section_ranges.iter().enumerate() {
        let uncomp_len = (end - start) as u32;
        let enc_len = section_cmds[idx].len() as u32;
        if enc_len == 0 {
            return None;
        }
        payload.extend_from_slice(&uncomp_len.to_le_bytes());
        payload.extend_from_slice(&enc_len.to_le_bytes());
    }

    for cmd in section_cmds {
        payload.extend_from_slice(cmd);
    }
    Some(payload)
}

/// 1チャンクを CPU でエンコードし、(codec, payload) を返す。
pub fn encode_chunk_cpu(chunk: &[u8], nominal_chunk_len: usize) -> (u8, Vec<u8>) {
    let dicts = build_dictionary_16(chunk);
    if dicts.is_empty() {
        return (CODEC_RAW, chunk.to_vec());
    }
    let ranges = compute_section_ranges(chunk.len(), nominal_chunk_len);
    let hash_table = build_dict_hash_table(&dicts);
    let section_cmds: Vec<Vec<u8>> = ranges
        .par_iter()
        .map(|&(s, e)| encode_section_cpu(&chunk[s..e], &dicts, &hash_table))
        .collect();

    if let Some(payload) = assemble_codec1_payload(chunk.len(), &dicts, &ranges, &section_cmds) {
        (CODEC_PDEF, payload)
    } else {
        (CODEC_RAW, chunk.to_vec())
    }
}

/// Codec 1 フレーム本文を厳格に解析・境界検証する。
pub fn parse_codec1_payload(payload: &[u8], uncompressed_len: u32) -> Result<ParsedCodec1Frame, CgaError> {
    if payload.len() >= uncompressed_len as usize {
        return Err(CgaError::Corrupted(
            "Codec 1 本文長が展開長未満である必要があります".into(),
        ));
    }
    if payload.len() < 4 {
        return Err(CgaError::Corrupted("Codec 1 ヘッダが不足しています".into()));
    }
    let dict_count = u16::from_le_bytes([payload[0], payload[1]]) as usize;
    let section_count = u16::from_le_bytes([payload[2], payload[3]]) as usize;

    if dict_count > MAX_DICT_COUNT {
        return Err(CgaError::Corrupted(format!(
            "辞書件数が上限(1024)を超えています: {dict_count}"
        )));
    }
    if !(1..=MAX_SECTION_COUNT).contains(&section_count) {
        return Err(CgaError::Corrupted(format!(
            "セクション件数が範囲外(1..=128)です: {section_count}"
        )));
    }

    let mut cursor = 4usize;
    let mut dicts = Vec::with_capacity(dict_count);
    for _ in 0..dict_count {
        if cursor >= payload.len() {
            return Err(CgaError::Corrupted("辞書要素の途中で切断されています".into()));
        }
        let len = payload[cursor] as usize;
        cursor += 1;
        if !(4..=64).contains(&len) {
            return Err(CgaError::Corrupted(format!(
                "辞書要素長が範囲外(4..=64)です: {len}"
            )));
        }
        if cursor + len > payload.len() {
            return Err(CgaError::Corrupted("辞書要素バイトが不足しています".into()));
        }
        dicts.push(payload[cursor..cursor + len].to_vec());
        cursor += len;
    }

    let table_bytes = section_count
        .checked_mul(8)
        .ok_or_else(|| CgaError::LimitExceeded("セクション表長オーバーフロー".into()))?;
    if cursor + table_bytes > payload.len() {
        return Err(CgaError::Corrupted("セクション表が不足しています".into()));
    }

    let mut sections = Vec::with_capacity(section_count);
    let mut sum_uncomp = 0u64;
    let mut sum_enc = 0u64;
    let mut cmd_offset = 0usize;
    let mut out_offset = 0usize;

    for idx in 0..section_count {
        let s_uncomp = u32::from_le_bytes([
            payload[cursor],
            payload[cursor + 1],
            payload[cursor + 2],
            payload[cursor + 3],
        ]);
        let s_enc = u32::from_le_bytes([
            payload[cursor + 4],
            payload[cursor + 5],
            payload[cursor + 6],
            payload[cursor + 7],
        ]);
        cursor += 8;

        if s_uncomp == 0 || s_enc == 0 {
            return Err(CgaError::Corrupted("セクション長は1以上である必要があります".into()));
        }
        if idx + 1 < section_count && s_uncomp % 4 != 0 {
            return Err(CgaError::Corrupted(
                "最終セクション以外の展開長は4の倍数である必要があります".into(),
            ));
        }

        sum_uncomp = sum_uncomp
            .checked_add(s_uncomp as u64)
            .ok_or_else(|| CgaError::LimitExceeded("展開長合算オーバーフロー".into()))?;
        sum_enc = sum_enc
            .checked_add(s_enc as u64)
            .ok_or_else(|| CgaError::LimitExceeded("符号化長合算オーバーフロー".into()))?;

        sections.push(SectionRangeMeta {
            uncompressed_len: s_uncomp,
            encoded_len: s_enc,
            cmd_offset,
            out_offset,
        });
        cmd_offset = cmd_offset
            .checked_add(s_enc as usize)
            .ok_or_else(|| CgaError::LimitExceeded("命令オフセットオーバーフロー".into()))?;
        out_offset = out_offset
            .checked_add(s_uncomp as usize)
            .ok_or_else(|| CgaError::LimitExceeded("出力オフセットオーバーフロー".into()))?;
    }

    if sum_uncomp != uncompressed_len as u64 {
        return Err(CgaError::Corrupted(format!(
            "セクション展開長合計({sum_uncomp})がフレーム展開長({uncompressed_len})と一致しません"
        )));
    }
    let remaining = payload.len() - cursor;
    if sum_enc != remaining as u64 {
        return Err(CgaError::Corrupted(format!(
            "セクション符号化長合計({sum_enc})と残本文長({remaining})が一致しません"
        )));
    }

    Ok(ParsedCodec1Frame {
        uncompressed_len,
        dicts,
        sections,
        commands: payload[cursor..].to_vec(),
    })
}

/// Codec 1 の 1 セクションを CPU でデコードし、`out_slice` へ書き込む。
pub fn decode_section_cpu(
    cmd_slice: &[u8],
    dicts: &[Vec<u8>],
    out_slice: &mut [u8],
) -> Result<(), CgaError> {
    let mut in_pos = 0usize;
    let mut out_pos = 0usize;

    while in_pos < cmd_slice.len() {
        let op = cmd_slice[in_pos];
        in_pos += 1;
        match op {
            OP_LITERAL => {
                if in_pos + 2 > cmd_slice.len() {
                    return Err(CgaError::Corrupted("リテラル命令が途中で切断されています".into()));
                }
                let len = u16::from_le_bytes([cmd_slice[in_pos], cmd_slice[in_pos + 1]]) as usize;
                in_pos += 2;
                if len == 0 {
                    return Err(CgaError::Corrupted("リテラル長0は無効です".into()));
                }
                if in_pos + len > cmd_slice.len() {
                    return Err(CgaError::Corrupted("リテラル命令バイトが不足しています".into()));
                }
                if out_pos + len > out_slice.len() {
                    return Err(CgaError::Corrupted("リテラル展開長が出力領域を超過しました".into()));
                }
                out_slice[out_pos..out_pos + len].copy_from_slice(&cmd_slice[in_pos..in_pos + len]);
                in_pos += len;
                out_pos += len;
            }
            OP_DICT_REPEAT => {
                if in_pos + 4 > cmd_slice.len() {
                    return Err(CgaError::Corrupted("辞書参照命令が途中で切断されています".into()));
                }
                let dict_id = u16::from_le_bytes([cmd_slice[in_pos], cmd_slice[in_pos + 1]]) as usize;
                let len = u16::from_le_bytes([cmd_slice[in_pos + 2], cmd_slice[in_pos + 3]]) as usize;
                in_pos += 4;
                if dict_id >= dicts.len() {
                    return Err(CgaError::Corrupted(format!(
                        "範囲外の辞書IDです: {dict_id}"
                    )));
                }
                if len < 4 {
                    return Err(CgaError::Corrupted(format!(
                        "辞書参照長は4以上である必要があります: {len}"
                    )));
                }
                if out_pos + len > out_slice.len() {
                    return Err(CgaError::Corrupted("辞書参照展開長が出力領域を超過しました".into()));
                }
                let dict = &dicts[dict_id];
                let dlen = dict.len();
                for i in 0..len {
                    out_slice[out_pos + i] = dict[i % dlen];
                }
                out_pos += len;
            }
            unknown => {
                return Err(CgaError::Corrupted(format!(
                    "未知の命令コードです: 0x{unknown:02X}"
                )));
            }
        }
    }

    if out_pos != out_slice.len() {
        return Err(CgaError::Corrupted(format!(
            "セクション展開長不足: 実際 {out_pos} != 期待 {}",
            out_slice.len()
        )));
    }
    Ok(())
}

/// 解析済み Codec 1 フレーム全体を CPU でデコードする。
pub fn decode_codec1_cpu(parsed: &ParsedCodec1Frame) -> Result<Vec<u8>, CgaError> {
    let mut output = vec![0u8; parsed.uncompressed_len as usize];
    for sec in &parsed.sections {
        let cmd_slice = &parsed.commands[sec.cmd_offset..sec.cmd_offset + sec.encoded_len as usize];
        let out_slice = &mut output[sec.out_offset..sec.out_offset + sec.uncompressed_len as usize];
        decode_section_cpu(cmd_slice, &parsed.dicts, out_slice)?;
    }
    Ok(output)
}

/// CGA1 ストリームから次のフレームヘッダ種別を読む（DATA か END、および中身）。
pub enum FrameHeaderRaw {
    Data {
        codec: u8,
        uncompressed_len: u32,
        payload_len: u32,
        chunk_crc32: u32,
    },
    End {
        frame_count: u64,
        total_uncompressed: u64,
        total_crc32: u32,
    },
}

/// フレーム種別バイト以降を読み込み・厳格検証する。
pub fn read_frame_header(input: &mut impl Read) -> Result<FrameHeaderRaw, CgaError> {
    let mut first = [0u8; 1];
    read_exact_checked(input, &mut first, "フレーム先頭が途中で切断されました")?;
    match first[0] {
        FRAME_TYPE_DATA => {
            let mut rest = [0u8; 19];
            read_exact_checked(input, &mut rest, "データフレームヘッダーが途中で切断されました")?;
            let codec = rest[0];
            if codec != CODEC_RAW && codec != CODEC_PDEF {
                return Err(CgaError::UnsupportedFormat(format!(
                    "未知のコーデック番号です: {codec}"
                )));
            }
            let reserved1 = u16::from_le_bytes([rest[1], rest[2]]);
            if reserved1 != 0 {
                return Err(CgaError::Corrupted("フレーム予約領域1が0ではありません".into()));
            }
            let uncompressed_len = u32::from_le_bytes([rest[3], rest[4], rest[5], rest[6]]);
            let payload_len = u32::from_le_bytes([rest[7], rest[8], rest[9], rest[10]]);
            let chunk_crc32 = u32::from_le_bytes([rest[11], rest[12], rest[13], rest[14]]);
            let reserved2 = u32::from_le_bytes([rest[15], rest[16], rest[17], rest[18]]);
            if reserved2 != 0 {
                return Err(CgaError::Corrupted("フレーム予約領域2が0ではありません".into()));
            }
            Ok(FrameHeaderRaw::Data {
                codec,
                uncompressed_len,
                payload_len,
                chunk_crc32,
            })
        }
        FRAME_TYPE_END => {
            let mut rest = [0u8; 23];
            read_exact_checked(input, &mut rest, "終端フレームが途中で切断されました")?;
            if rest[0] != 0 || rest[1] != 0 || rest[2] != 0 {
                return Err(CgaError::Corrupted("終端フレーム予約3バイトが0ではありません".into()));
            }
            let frame_count = u64::from_le_bytes(rest[3..11].try_into().unwrap());
            let total_uncompressed = u64::from_le_bytes(rest[11..19].try_into().unwrap());
            let total_crc32 = u32::from_le_bytes(rest[19..23].try_into().unwrap());
            Ok(FrameHeaderRaw::End {
                frame_count,
                total_uncompressed,
                total_crc32,
            })
        }
        other => Err(CgaError::Corrupted(format!(
            "不正なフレーム種別です: {other}"
        ))),
    }
}

/// 終端フレーム後の余分データがないこと（EOF）を検証する。
pub fn ensure_eof(input: &mut impl Read) -> Result<(), CgaError> {
    let mut probe = [0u8; 1];
    let n = input.read(&mut probe)?;
    if n != 0 {
        return Err(CgaError::Corrupted(
            "終端フレームの後に余分なデータが存在します".into(),
        ));
    }
    Ok(())
}

/// CGA1 のフレーム長と終端のみを走査検査する (`inspect` コマンド仕様)。
pub fn inspect_stream(input: &mut impl Read, limits: CgaLimits) -> Result<CgaInspectSummary, CgaError> {
    let nominal_chunk_len = read_and_verify_header(input)?;
    let mut frame_count = 0u64;
    let mut total_uncompressed = 0u64;
    let mut codec0_count = 0u64;
    let mut codec1_count = 0u64;
    let mut saw_short_frame = false;

    loop {
        match read_frame_header(input)? {
            FrameHeaderRaw::Data {
                codec,
                uncompressed_len,
                payload_len,
                ..
            } => {
                if saw_short_frame {
                    return Err(CgaError::Corrupted(
                        "公称チャンク長未満のフレームの後にデータフレームが続いています".into(),
                    ));
                }
                if uncompressed_len == 0 || uncompressed_len > nominal_chunk_len {
                    return Err(CgaError::Corrupted(format!(
                        "フレーム展開長が範囲外(1..={nominal_chunk_len})です: {uncompressed_len}"
                    )));
                }
                if uncompressed_len < nominal_chunk_len {
                    saw_short_frame = true;
                }
                frame_count = frame_count
                    .checked_add(1)
                    .ok_or_else(|| CgaError::LimitExceeded("フレーム数オーバーフロー".into()))?;
                if frame_count > limits.max_frames {
                    return Err(CgaError::LimitExceeded("フレーム数が上限を超過しました".into()));
                }
                total_uncompressed = total_uncompressed
                    .checked_add(uncompressed_len as u64)
                    .ok_or_else(|| CgaError::LimitExceeded("総展開サイズオーバーフロー".into()))?;
                if total_uncompressed > limits.max_total_uncompressed {
                    return Err(CgaError::LimitExceeded("展開総量が上限を超過しました".into()));
                }
                if codec == CODEC_RAW {
                    if payload_len != uncompressed_len {
                        return Err(CgaError::Corrupted(
                            "Codec 0 の本文長が展開長と一致しません".into(),
                        ));
                    }
                    codec0_count += 1;
                } else {
                    if payload_len >= uncompressed_len {
                        return Err(CgaError::Corrupted(
                            "Codec 1 の本文長は展開長未満である必要があります".into(),
                        ));
                    }
                    codec1_count += 1;
                }

                // 本文をスキップ読み捨て
                skip_exact(input, payload_len as u64)?;
            }
            FrameHeaderRaw::End {
                frame_count: decl_frames,
                total_uncompressed: decl_bytes,
                total_crc32,
            } => {
                ensure_eof(input)?;
                if decl_frames != frame_count {
                    return Err(CgaError::Corrupted(format!(
                        "終端のフレーム数({decl_frames})が実測({frame_count})と一致しません"
                    )));
                }
                if decl_bytes != total_uncompressed {
                    return Err(CgaError::Corrupted(format!(
                        "終端の展開総量({decl_bytes})が実測({total_uncompressed})と一致しません"
                    )));
                }
                if frame_count == 0 && total_crc32 != 0 {
                    return Err(CgaError::Corrupted("空入力時の終端CRCが0ではありません".into()));
                }
                return Ok(CgaInspectSummary {
                    format: "CGA1".into(),
                    version: CGA1_VERSION,
                    nominal_chunk_len,
                    frame_count,
                    declared_uncompressed_bytes: decl_bytes,
                    codec0_count,
                    codec1_count,
                    total_crc32,
                });
            }
        }
    }
}

fn read_exact_checked(input: &mut impl Read, mut buf: &mut [u8], eof_msg: &str) -> Result<(), CgaError> {
    while !buf.is_empty() {
        match input.read(buf) {
            Ok(0) => return Err(CgaError::Corrupted(eof_msg.to_string())),
            Ok(n) => buf = &mut buf[n..],
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(CgaError::Io(e.to_string())),
        }
    }
    Ok(())
}

/// フレーム本文をチャンク単位で丸ごと読み込む。
pub fn read_payload_exact(input: &mut impl Read, payload_len: usize) -> Result<Vec<u8>, CgaError> {
    let mut buf = vec![0u8; payload_len];
    read_exact_checked(input, &mut buf, "データフレーム本文が途中で切断されました")?;
    Ok(buf)
}

fn skip_exact(input: &mut impl Read, mut remaining: u64) -> Result<(), CgaError> {
    let mut scratch = [0u8; 8192];
    while remaining > 0 {
        let to_read = (remaining as usize).min(scratch.len());
        match input.read(&mut scratch[..to_read]) {
            Ok(0) => return Err(CgaError::Corrupted("データフレーム本文の読み飛ばし中に切断されました".into())),
            Ok(n) => remaining -= n as u64,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(CgaError::Io(e.to_string())),
        }
    }
    Ok(())
}
