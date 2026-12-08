// CGA1 Codec 1 GPU 並列エンコード用 WGSL コンピュートシェーダー
// 仕様書 5.2 準拠: セクション単位で共有辞書の一致探索と命令列生成を並列実行する。

struct EncodeSectionDesc {
    in_byte_offset: u32,
    in_byte_len: u32,
    out_byte_offset: u32,
    out_byte_cap: u32,
    dict_word_base: u32,
    dict_count: u32,
    hash_base: u32,
    pad0: u32,
};

@group(0) @binding(0) var<storage, read> input_words: array<u32>;
@group(0) @binding(1) var<storage, read> dict_words: array<u32>;
@group(0) @binding(2) var<storage, read> dict_hash: array<u32>;
@group(0) @binding(3) var<storage, read> sections: array<EncodeSectionDesc>;
@group(0) @binding(4) var<storage, read_write> out_cmd_words: array<u32>;
@group(0) @binding(5) var<storage, read_write> out_lengths: array<u32>;

fn read_in_u8(byte_idx: u32) -> u32 {
    let w = input_words[byte_idx >> 2u];
    return (w >> ((byte_idx & 3u) * 8u)) & 0xFFu;
}

fn read_in_u32_unaligned(byte_idx: u32) -> u32 {
    let word_idx = byte_idx >> 2u;
    let rem = byte_idx & 3u;
    if (rem == 0u) {
        return input_words[word_idx];
    }
    let shift = rem * 8u;
    let lo = input_words[word_idx] >> shift;
    let hi = input_words[word_idx + 1u] << (32u - shift);
    return lo | hi;
}

fn read_dict_u8(dict_word_start: u32, idx_in_16: u32) -> u32 {
    let w = dict_words[dict_word_start + (idx_in_16 >> 2u)];
    return (w >> ((idx_in_16 & 3u) * 8u)) & 0xFFu;
}

@compute @workgroup_size(64)
fn main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let sec_idx = gid.x;
    if (sec_idx >= arrayLength(&sections)) {
        return;
    }

    let sec = sections[sec_idx];
    let in_base = sec.in_byte_offset;
    let in_len = sec.in_byte_len;
    let out_word_base = sec.out_byte_offset >> 2u;
    let out_cap = sec.out_byte_cap;

    var out_pos: u32 = 0u;
    var word_acc: u32 = 0u;
    var overflow: bool = false;

    // 1バイト書き込みヘルパー相当の内部ロジックは変数インライン展開で扱う
    var lit_active: bool = false;
    var lit_start: u32 = 0u;
    var pos: u32 = 0u;

    loop {
        if (pos >= in_len || overflow) {
            break;
        }

        // 16バイト以上の辞書一致探索（同じ最長一致なら最小辞書IDを選択）
        var best_id: u32 = 0xFFFFFFFFu;
        var best_len: u32 = 0u;

        if (pos + 16u <= in_len && sec.dict_count > 0u) {
            let w0 = read_in_u32_unaligned(in_base + pos);
            let w1 = read_in_u32_unaligned(in_base + pos + 4u);
            let w2 = read_in_u32_unaligned(in_base + pos + 8u);
            let w3 = read_in_u32_unaligned(in_base + pos + 12u);

            var slot = ((w0 * 2654435761u) >> 20u) & 4095u;
            let max_avail = min(in_len - pos, 65535u);

            for (var probe: u32 = 0u; probe < 4096u; probe = probe + 1u) {
                let d_id = dict_hash[sec.hash_base + slot];
                if (d_id == 0xFFFFFFFFu) {
                    break;
                }
                let dw_base = sec.dict_word_base + d_id * 4u;
                if (dict_words[dw_base] == w0 &&
                    dict_words[dw_base + 1u] == w1 &&
                    dict_words[dw_base + 2u] == w2 &&
                    dict_words[dw_base + 3u] == w3) {
                    var matched: u32 = 16u;
                    loop {
                        if (matched >= max_avail) {
                            break;
                        }
                        if (read_in_u8(in_base + pos + matched) != read_dict_u8(dw_base, matched & 15u)) {
                            break;
                        }
                        matched = matched + 1u;
                    }
                    if (matched > best_len || (matched == best_len && d_id < best_id)) {
                        best_len = matched;
                        best_id = d_id;
                    }
                }
                slot = (slot + 1u) & 4095u;
            }
        }

        if (best_len >= 16u) {
            // 溜まっていたリテラル列を書き出す
            if (lit_active) {
                var cur = lit_start;
                loop {
                    if (cur >= pos || overflow) {
                        break;
                    }
                    let take = min(pos - cur, 65535u);
                    if (out_pos + 3u + take > out_cap) {
                        overflow = true;
                        break;
                    }
                    // OP_LITERAL (0x00), len_lo, len_hi
                    let header_bytes = array<u32, 3>(0x00u, take & 0xFFu, (take >> 8u) & 0xFFu);
                    for (var h: u32 = 0u; h < 3u; h = h + 1u) {
                        let lane = out_pos & 3u;
                        word_acc = word_acc | (header_bytes[h] << (lane * 8u));
                        if (lane == 3u) {
                            out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                            word_acc = 0u;
                        }
                        out_pos = out_pos + 1u;
                    }
                    for (var j: u32 = 0u; j < take; j = j + 1u) {
                        let b = read_in_u8(in_base + cur + j);
                        let lane = out_pos & 3u;
                        word_acc = word_acc | (b << (lane * 8u));
                        if (lane == 3u) {
                            out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                            word_acc = 0u;
                        }
                        out_pos = out_pos + 1u;
                    }
                    cur = cur + take;
                }
                lit_active = false;
            }

            if (overflow || out_pos + 5u > out_cap) {
                overflow = true;
                break;
            }

            // OP_DICT_REPEAT (0x01), dict_id (u16), len (u16)
            let rep_bytes = array<u32, 5>(
                0x01u,
                best_id & 0xFFu,
                (best_id >> 8u) & 0xFFu,
                best_len & 0xFFu,
                (best_len >> 8u) & 0xFFu
            );
            for (var r: u32 = 0u; r < 5u; r = r + 1u) {
                let lane = out_pos & 3u;
                word_acc = word_acc | (rep_bytes[r] << (lane * 8u));
                if (lane == 3u) {
                    out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                    word_acc = 0u;
                }
                out_pos = out_pos + 1u;
            }
            pos = pos + best_len;
        } else {
            if (!lit_active) {
                lit_active = true;
                lit_start = pos;
            }
            pos = pos + 1u;
            if (pos - lit_start >= 65535u) {
                let take = 65535u;
                if (out_pos + 3u + take > out_cap) {
                    overflow = true;
                    break;
                }
                let header_bytes = array<u32, 3>(0x00u, take & 0xFFu, (take >> 8u) & 0xFFu);
                for (var h: u32 = 0u; h < 3u; h = h + 1u) {
                    let lane = out_pos & 3u;
                    word_acc = word_acc | (header_bytes[h] << (lane * 8u));
                    if (lane == 3u) {
                        out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                        word_acc = 0u;
                    }
                    out_pos = out_pos + 1u;
                }
                for (var j: u32 = 0u; j < take; j = j + 1u) {
                    let b = read_in_u8(in_base + lit_start + j);
                    let lane = out_pos & 3u;
                    word_acc = word_acc | (b << (lane * 8u));
                    if (lane == 3u) {
                        out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                        word_acc = 0u;
                    }
                    out_pos = out_pos + 1u;
                }
                lit_active = false;
            }
        }
    }

    // 末尾に残ったリテラルを書き出す
    if (!overflow && lit_active && lit_start < in_len) {
        var cur = lit_start;
        loop {
            if (cur >= in_len || overflow) {
                break;
            }
            let take = min(in_len - cur, 65535u);
            if (out_pos + 3u + take > out_cap) {
                overflow = true;
                break;
            }
            let header_bytes = array<u32, 3>(0x00u, take & 0xFFu, (take >> 8u) & 0xFFu);
            for (var h: u32 = 0u; h < 3u; h = h + 1u) {
                let lane = out_pos & 3u;
                word_acc = word_acc | (header_bytes[h] << (lane * 8u));
                if (lane == 3u) {
                    out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                    word_acc = 0u;
                }
                out_pos = out_pos + 1u;
            }
            for (var j: u32 = 0u; j < take; j = j + 1u) {
                let b = read_in_u8(in_base + cur + j);
                let lane = out_pos & 3u;
                word_acc = word_acc | (b << (lane * 8u));
                if (lane == 3u) {
                    out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
                    word_acc = 0u;
                }
                out_pos = out_pos + 1u;
            }
            cur = cur + take;
        }
    }

    if (overflow) {
        out_lengths[sec_idx] = 0xFFFFFFFFu;
    } else {
        if ((out_pos & 3u) != 0u) {
            out_cmd_words[out_word_base + (out_pos >> 2u)] = word_acc;
        }
        out_lengths[sec_idx] = out_pos;
    }
}
