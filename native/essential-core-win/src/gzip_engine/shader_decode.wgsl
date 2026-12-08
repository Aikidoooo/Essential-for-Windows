// CGA1 Codec 1 GPU 並列デコード用 WGSL コンピュートシェーダー
// 仕様書 5.3 準拠: セクション単位の並列復号、u32ワード単位書き込み、境界・範囲検証を実行。

struct DictEntryMeta {
    byte_offset: u32,
    byte_len: u32,
};

struct DictFrameMeta {
    dict_entry_start: u32,
    dict_count: u32,
    pad0: u32,
    pad1: u32,
};

struct SectionDesc {
    in_byte_offset: u32,
    in_byte_len: u32,
    out_word_offset: u32,
    out_byte_len: u32,
    frame_idx: u32,
    pad0: u32,
    pad1: u32,
    pad2: u32,
};

@group(0) @binding(0) var<storage, read> dict_data_words: array<u32>;
@group(0) @binding(1) var<storage, read> dict_entries: array<DictEntryMeta>;
@group(0) @binding(2) var<storage, read> dict_frames: array<DictFrameMeta>;
@group(0) @binding(3) var<storage, read> cmd_words: array<u32>;
@group(0) @binding(4) var<storage, read> sections: array<SectionDesc>;
@group(0) @binding(5) var<storage, read_write> out_words: array<u32>;
@group(0) @binding(6) var<storage, read_write> status_words: array<u32>;

fn read_cmd_u8(byte_idx: u32) -> u32 {
    let w = cmd_words[byte_idx >> 2u];
    return (w >> ((byte_idx & 3u) * 8u)) & 0xFFu;
}

fn read_cmd_u16(byte_idx: u32) -> u32 {
    return read_cmd_u8(byte_idx) | (read_cmd_u8(byte_idx + 1u) << 8u);
}

fn read_dict_u8(byte_idx: u32) -> u32 {
    let w = dict_data_words[byte_idx >> 2u];
    return (w >> ((byte_idx & 3u) * 8u)) & 0xFFu;
}

@compute @workgroup_size(64)
fn main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let sec_idx = gid.x;
    if (sec_idx >= arrayLength(&sections)) {
        return;
    }

    let sec = sections[sec_idx];
    let fmeta = dict_frames[sec.frame_idx];
    var in_pos = sec.in_byte_offset;
    let in_end = sec.in_byte_offset + sec.in_byte_len;
    var out_pos: u32 = 0u;
    var word_acc: u32 = 0u;
    var err_code: u32 = 0u;

    loop {
        if (in_pos >= in_end) {
            break;
        }
        let op = read_cmd_u8(in_pos);
        in_pos = in_pos + 1u;

        if (op == 0x00u) {
            // リテラル出力: 長さ u16 (1..=65535) + 生バイト
            if (in_pos + 2u > in_end) {
                err_code = 1u;
                break;
            }
            let lit_len = read_cmd_u16(in_pos);
            in_pos = in_pos + 2u;
            if (lit_len == 0u || in_pos + lit_len > in_end || out_pos + lit_len > sec.out_byte_len) {
                err_code = 2u;
                break;
            }
            for (var i: u32 = 0u; i < lit_len; i = i + 1u) {
                let b = read_cmd_u8(in_pos + i);
                let lane = out_pos & 3u;
                word_acc = word_acc | (b << (lane * 8u));
                if (lane == 3u) {
                    out_words[sec.out_word_offset + (out_pos >> 2u)] = word_acc;
                    word_acc = 0u;
                }
                out_pos = out_pos + 1u;
            }
            in_pos = in_pos + lit_len;
        } else if (op == 0x01u) {
            // 共有辞書循環コピー: 辞書ID u16 + 長さ u16 (4..=65535)
            if (in_pos + 4u > in_end) {
                err_code = 3u;
                break;
            }
            let dict_id = read_cmd_u16(in_pos);
            let rep_len = read_cmd_u16(in_pos + 2u);
            in_pos = in_pos + 4u;
            if (dict_id >= fmeta.dict_count || rep_len < 4u || out_pos + rep_len > sec.out_byte_len) {
                err_code = 4u;
                break;
            }
            let dmeta = dict_entries[fmeta.dict_entry_start + dict_id];
            let dlen = dmeta.byte_len;
            if (dlen < 4u) {
                err_code = 5u;
                break;
            }
            for (var i: u32 = 0u; i < rep_len; i = i + 1u) {
                let b = read_dict_u8(dmeta.byte_offset + (i % dlen));
                let lane = out_pos & 3u;
                word_acc = word_acc | (b << (lane * 8u));
                if (lane == 3u) {
                    out_words[sec.out_word_offset + (out_pos >> 2u)] = word_acc;
                    word_acc = 0u;
                }
                out_pos = out_pos + 1u;
            }
        } else {
            err_code = 6u;
            break;
        }
    }

    if (err_code == 0u && out_pos != sec.out_byte_len) {
        err_code = 7u;
    }

    if (err_code == 0u) {
        if ((out_pos & 3u) != 0u) {
            out_words[sec.out_word_offset + (out_pos >> 2u)] = word_acc;
        }
        status_words[sec_idx] = 0x80000000u | out_pos;
    } else {
        status_words[sec_idx] = err_code;
    }
}
