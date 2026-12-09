//! WinZip AES-256 (AE-2) 暗号化および AE-1 / AE-2 (AES-128/192/256) 高速並列復号モジュール。
//! - 7-Zip (`-tzip -mem=AES256`)・WinRAR・標準 WinZip と完全互換
//! - PBKDF2-HMAC-SHA1 (1000回) + 128-bit Little-Endian AES-CTR (rayon 全コア並列 + AES-NI) + HMAC-SHA1-80
//! - 導出鍵・パスワード関連メモリは `Zeroizing` により Drop 時に必ずゼロ消去

use aes::cipher::{BlockEncrypt, BlockSizeUser, KeyInit};
use aes::{Aes128, Aes192, Aes256, Block};
use hmac::{Hmac, Mac};
use pbkdf2::pbkdf2_hmac;
use rayon::prelude::*;
use sha1::Sha1;
use zeroize::Zeroizing;

use crate::gzip_engine::GzipError;

/// WinZip AES 暗号化 ZIP エントリの圧縮方式番号（Method 99）。
pub const ZIP_METHOD_WINZIP_AES: u16 = 99;
/// WinZip AES Extra Field タグ（0x9901）。
pub const EXTRA_TAG_WINZIP_AES: u16 = 0x9901;
/// WinZip AES 暗号化バージョン：AE-2（CRC-32=0、HMAC-SHA1-80 で完全性認証）。
pub const WINZIP_AE_VERSION_2: u16 = 0x0002;
/// WinZip AES 強度：AES-256。
pub const WINZIP_AES_STRENGTH_256: u8 = 0x03;
/// AES-256 Salt 長（16 バイト）。
pub const AES256_SALT_LEN: usize = 16;
/// パスワード検証値長（2 バイト）。
pub const PWD_VERIFY_LEN: usize = 2;
/// 認証コード長（HMAC-SHA1 先頭 10 バイト）。
pub const AUTH_CODE_LEN: usize = 10;
/// 並列 AES-CTR 処理単位（2 MiB、16 バイトブロック境界の倍数）。
const CTR_PARALLEL_CHUNK_BYTES: usize = 2 * 1024 * 1024;
/// 4 ブロック一括暗号化バッチ（AES-NI パイプライン飽和用）。
const CTR_BATCH_BLOCKS: usize = 4;

type HmacSha1 = Hmac<Sha1>;

/// WinZip AES Extra Field (`0x9901`) の解析結果。
#[derive(Debug, Clone, Copy)]
pub struct WinZipAesInfo {
    pub ae_version: u16,      // 1 (AE-1) または 2 (AE-2)
    pub strength: u8,         // 1 (AES-128), 2 (AES-192), 3 (AES-256)
    pub actual_method: u16,   // 0 (Stored) または 8 (Deflated)
}

impl WinZipAesInfo {
    pub fn key_len(self) -> Option<usize> {
        match self.strength {
            1 => Some(16),
            2 => Some(24),
            3 => Some(32),
            _ => None,
        }
    }

    pub fn salt_len(self) -> Option<usize> {
        match self.strength {
            1 => Some(8),
            2 => Some(12),
            3 => Some(16),
            _ => None,
        }
    }
}

/// WinZip AES-256 (AE-2) Extra Field (11 バイト: Tag 2B + Size 2B + Data 7B) を書き出す。
pub fn append_winzip_aes256_extra(target: &mut Vec<u8>, actual_method: u16) {
    target.extend_from_slice(&EXTRA_TAG_WINZIP_AES.to_le_bytes());
    target.extend_from_slice(&7u16.to_le_bytes());
    target.extend_from_slice(&WINZIP_AE_VERSION_2.to_le_bytes());
    target.extend_from_slice(b"AE");
    target.push(WINZIP_AES_STRENGTH_256);
    target.extend_from_slice(&actual_method.to_le_bytes());
}

/// Extra Field バイト列から WinZip AES (`0x9901`) メタデータを解析する。
pub fn parse_winzip_aes_extra(extra: Option<&[u8]>) -> Option<WinZipAesInfo> {
    let raw = extra?;
    let mut pos = 0usize;
    while pos + 4 <= raw.len() {
        let tag = u16::from_le_bytes([raw[pos], raw[pos + 1]]);
        let size = u16::from_le_bytes([raw[pos + 2], raw[pos + 3]]) as usize;
        pos += 4;
        if pos + size > raw.len() {
            return None;
        }
        if tag == EXTRA_TAG_WINZIP_AES && size >= 7 {
            let body = &raw[pos..pos + size];
            let ae_version = u16::from_le_bytes([body[0], body[1]]);
            if &body[2..4] != b"AE" || !(ae_version == 1 || ae_version == 2) {
                return None;
            }
            let strength = body[4];
            if !(1..=3).contains(&strength) {
                return None;
            }
            let actual_method = u16::from_le_bytes([body[5], body[6]]);
            return Some(WinZipAesInfo {
                ae_version,
                strength,
                actual_method,
            });
        }
        pos += size;
    }
    None
}

/// 平文チャンク群を WinZip AES-256 (AE-2) 形式 `[salt(16)][pwd_verify(2)][ciphertext][hmac80(10)]` へ並列暗号化する。
/// 戻り値は `(header_18b, encrypted_chunks, auth_code_10b)`。
pub fn encrypt_winzip_aes256_chunks(
    password: &[u8],
    plain_chunks: Vec<Vec<u8>>,
) -> Result<([u8; AES256_SALT_LEN + PWD_VERIFY_LEN], Vec<Vec<u8>>, [u8; AUTH_CODE_LEN]), GzipError> {
    let mut salt = [0u8; AES256_SALT_LEN];
    getrandom::fill(&mut salt)
        .map_err(|e| GzipError::Io(format!("暗号乱数生成に失敗しました: {e}")))?;

    let mut dk = Zeroizing::new(vec![0u8; 32 + 32 + 2]);
    pbkdf2_hmac::<Sha1>(password, &salt, 1000, &mut dk);
    let enc_key = &dk[0..32];
    let auth_key = &dk[32..64];
    let pwd_verify = [dk[64], dk[65]];

    // 各チャンクの開始バイトオフセットを算出（16B 境界をまたいでも正確に CTR ストリームを並列適用）
    let mut offsets = Vec::with_capacity(plain_chunks.len());
    let mut acc = 0u64;
    for c in &plain_chunks {
        offsets.push(acc);
        acc = acc
            .checked_add(c.len() as u64)
            .ok_or_else(|| GzipError::LimitExceeded("暗号化長オーバーフロー".into()))?;
    }

    let cipher = Aes256::new_from_slice(enc_key)
        .map_err(|_| GzipError::Io("AES-256 鍵初期化エラー".into()))?;

    let mut encrypted = plain_chunks;
    if encrypted.len() == 1 && encrypted[0].len() >= CTR_PARALLEL_CHUNK_BYTES {
        apply_aes256_ctr_parallel(&cipher, &mut encrypted[0], 0);
    } else {
        encrypted
            .par_iter_mut()
            .zip(offsets.par_iter())
            .for_each(|(chunk, &base_off)| {
                apply_aes256_ctr_range(&cipher, chunk, base_off);
            });
    }

    let mut mac = <HmacSha1 as Mac>::new_from_slice(auth_key)
        .map_err(|_| GzipError::Io("HMAC-SHA1 初期化エラー".into()))?;
    for c in &encrypted {
        mac.update(c);
    }
    let full_tag = mac.finalize().into_bytes();
    let mut auth_code = [0u8; AUTH_CODE_LEN];
    auth_code.copy_from_slice(&full_tag[..AUTH_CODE_LEN]);

    let mut header = [0u8; AES256_SALT_LEN + PWD_VERIFY_LEN];
    header[..AES256_SALT_LEN].copy_from_slice(&salt);
    header[AES256_SALT_LEN..].copy_from_slice(&pwd_verify);
    Ok((header, encrypted, auth_code))
}

/// ストリーミング巨大ファイル向けの WinZip AES-256 暗号化セッション。
pub struct WinZipAes256StreamEncryptor {
    cipher: Aes256,
    mac: HmacSha1,
    header: [u8; AES256_SALT_LEN + PWD_VERIFY_LEN],
    byte_offset: u64,
}

impl WinZipAes256StreamEncryptor {
    pub fn new(password: &[u8]) -> Result<Self, GzipError> {
        let mut salt = [0u8; AES256_SALT_LEN];
        getrandom::fill(&mut salt)
            .map_err(|e| GzipError::Io(format!("暗号乱数生成に失敗しました: {e}")))?;

        let mut dk = Zeroizing::new(vec![0u8; 32 + 32 + 2]);
        pbkdf2_hmac::<Sha1>(password, &salt, 1000, &mut dk);
        let cipher = Aes256::new_from_slice(&dk[0..32])
            .map_err(|_| GzipError::Io("AES-256 鍵初期化エラー".into()))?;
        let mac = <HmacSha1 as Mac>::new_from_slice(&dk[32..64])
            .map_err(|_| GzipError::Io("HMAC-SHA1 初期化エラー".into()))?;

        let mut header = [0u8; AES256_SALT_LEN + PWD_VERIFY_LEN];
        header[..AES256_SALT_LEN].copy_from_slice(&salt);
        header[AES256_SALT_LEN..].copy_from_slice(&dk[64..66]);

        Ok(Self {
            cipher,
            mac,
            header,
            byte_offset: 0,
        })
    }

    pub fn header(&self) -> &[u8] {
        &self.header
    }

    pub fn encrypt_in_place(&mut self, data: &mut [u8]) {
        if data.len() >= CTR_PARALLEL_CHUNK_BYTES {
            apply_aes256_ctr_parallel(&self.cipher, data, self.byte_offset);
        } else {
            apply_aes256_ctr_range(&self.cipher, data, self.byte_offset);
        }
        self.mac.update(data);
        self.byte_offset += data.len() as u64;
    }

    pub fn finalize_auth_code(self) -> [u8; AUTH_CODE_LEN] {
        let full = self.mac.finalize().into_bytes();
        let mut code = [0u8; AUTH_CODE_LEN];
        code.copy_from_slice(&full[..AUTH_CODE_LEN]);
        code
    }
}

/// WinZip AES (AE-1/AE-2, AES-128/192/256) の暗号化ペイロード全体を検証付きで並列復号する。
pub fn decrypt_winzip_aes_payload(
    password: &[u8],
    info: WinZipAesInfo,
    raw_payload: &mut [u8],
) -> Result<(usize, usize), GzipError> {
    let key_len = info
        .key_len()
        .ok_or_else(|| GzipError::UnsupportedFormat("未対応の WinZip AES 鍵長です".into()))?;
    let salt_len = info
        .salt_len()
        .ok_or_else(|| GzipError::UnsupportedFormat("未対応の WinZip AES Salt 長です".into()))?;

    let min_overhead = salt_len + PWD_VERIFY_LEN + AUTH_CODE_LEN;
    if raw_payload.len() < min_overhead {
        return Err(GzipError::Corrupted("WinZip AES ペイロード長が不足しています".into()));
    }

    let salt = &raw_payload[..salt_len];
    let file_pwd_verify = &raw_payload[salt_len..salt_len + PWD_VERIFY_LEN];
    let cipher_start = salt_len + PWD_VERIFY_LEN;
    let cipher_end = raw_payload.len() - AUTH_CODE_LEN;
    let file_auth_code = &raw_payload[cipher_end..];

    let mut dk = Zeroizing::new(vec![0u8; key_len * 2 + PWD_VERIFY_LEN]);
    pbkdf2_hmac::<Sha1>(password, salt, 1000, &mut dk);
    let enc_key = &dk[0..key_len];
    let auth_key = &dk[key_len..key_len * 2];
    let expected_pwd_verify = &dk[key_len * 2..key_len * 2 + PWD_VERIFY_LEN];

    if !ct_eq_bytes(file_pwd_verify, expected_pwd_verify) {
        return Err(GzipError::InvalidPassword(
            "パスワードが一致しません。正しいパスワードを入力してください。".into(),
        ));
    }

    // 復号前に暗号文全体の HMAC-SHA1-80 を定数時間比較で検証（改ざんデータを 1 バイトも展開させない）
    let mut mac = <HmacSha1 as Mac>::new_from_slice(auth_key)
        .map_err(|_| GzipError::Io("HMAC-SHA1 初期化エラー".into()))?;
    mac.update(&raw_payload[cipher_start..cipher_end]);
    let computed_tag = mac.finalize().into_bytes();
    if !ct_eq_bytes(file_auth_code, &computed_tag[..AUTH_CODE_LEN]) {
        return Err(GzipError::Corrupted(
            "AES-256 暗号化データの認証コード (HMAC-SHA1) が一致しません（データ改ざんまたは誤パスワード）".into(),
        ));
    }

    let ciphertext = &mut raw_payload[cipher_start..cipher_end];
    match info.strength {
        1 => {
            let cipher = Aes128::new_from_slice(enc_key)
                .map_err(|_| GzipError::Io("AES-128 鍵初期化エラー".into()))?;
            apply_aes_ctr_generic(&cipher, ciphertext, 0);
        }
        2 => {
            let cipher = Aes192::new_from_slice(enc_key)
                .map_err(|_| GzipError::Io("AES-192 鍵初期化エラー".into()))?;
            apply_aes_ctr_generic(&cipher, ciphertext, 0);
        }
        3 => {
            let cipher = Aes256::new_from_slice(enc_key)
                .map_err(|_| GzipError::Io("AES-256 鍵初期化エラー".into()))?;
            if ciphertext.len() >= CTR_PARALLEL_CHUNK_BYTES {
                apply_aes256_ctr_parallel(&cipher, ciphertext, 0);
            } else {
                apply_aes256_ctr_range(&cipher, ciphertext, 0);
            }
        }
        _ => return Err(GzipError::UnsupportedFormat("未対応の AES 強度です".into())),
    }

    Ok((cipher_start, cipher_end))
}

fn apply_aes256_ctr_parallel(cipher: &Aes256, data: &mut [u8], base_byte_offset: u64) {
    // 2 MiB は 16 の倍数だが、念のため任意の base_byte_offset に対応
    data.par_chunks_mut(CTR_PARALLEL_CHUNK_BYTES)
        .enumerate()
        .for_each(|(idx, chunk)| {
            let off = base_byte_offset + (idx as u64) * (CTR_PARALLEL_CHUNK_BYTES as u64);
            apply_aes256_ctr_range(cipher, chunk, off);
        });
}

#[inline]
fn make_le_counter_block(counter: u128) -> Block {
    Block::from(counter.to_le_bytes())
}

fn apply_aes256_ctr_range(cipher: &Aes256, data: &mut [u8], base_byte_offset: u64) {
    apply_aes_ctr_generic(cipher, data, base_byte_offset);
}

/// タイミング攻撃を防ぐための定数時間バイト列比較。
#[inline]
fn ct_eq_bytes(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0u8;
    for (&x, &y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    std::hint::black_box(diff) == 0
}

/// WinZip 仕様の 128-bit Little-Endian カウンタ (初期値 1) で任意オフセットから AES-CTR を適用する。
fn apply_aes_ctr_generic<C>(cipher: &C, mut data: &mut [u8], base_byte_offset: u64)
where
    C: BlockEncrypt + BlockSizeUser<BlockSize = <Aes256 as BlockSizeUser>::BlockSize>,
{
    if data.is_empty() {
        return;
    }
    let mut counter: u128 = 1 + (base_byte_offset as u128) / 16;
    let head_misalign = (base_byte_offset % 16) as usize;
    if head_misalign != 0 {
        let mut ks = make_le_counter_block(counter);
        cipher.encrypt_block(&mut ks);
        let take = (16 - head_misalign).min(data.len());
        for i in 0..take {
            data[i] ^= ks[head_misalign + i];
        }
        data = &mut data[take..];
        counter = counter.wrapping_add(1);
    }

    // 4 ブロック (64 バイト) 単位でバッチ処理して AES-NI 命令パイプラインを最大化
    let mut blocks = [Block::default(); CTR_BATCH_BLOCKS];
    while data.len() >= 16 * CTR_BATCH_BLOCKS {
        for b in &mut blocks {
            *b = make_le_counter_block(counter);
            counter = counter.wrapping_add(1);
        }
        cipher.encrypt_blocks(&mut blocks);
        for (i, b) in blocks.iter().enumerate() {
            let slice = &mut data[i * 16..(i + 1) * 16];
            for j in 0..16 {
                slice[j] ^= b[j];
            }
        }
        data = &mut data[16 * CTR_BATCH_BLOCKS..];
    }

    while data.len() >= 16 {
        let mut ks = make_le_counter_block(counter);
        counter = counter.wrapping_add(1);
        cipher.encrypt_block(&mut ks);
        for j in 0..16 {
            data[j] ^= ks[j];
        }
        data = &mut data[16..];
    }

    if !data.is_empty() {
        let mut ks = make_le_counter_block(counter);
        cipher.encrypt_block(&mut ks);
        for j in 0..data.len() {
            data[j] ^= ks[j];
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn aes256_parallel_ctr_roundtrip_and_tamper_rejection() {
        let mut plain = vec![0u8; 5 * 1024 * 1024 + 37];
        for (i, b) in plain.iter_mut().enumerate() {
            *b = ((i * 29) ^ (i >> 6)) as u8;
        }
        let pass = b"Essential-AES256-Test!";
        let chunks = vec![plain[..100_003].to_vec(), plain[100_003..].to_vec()];
        let (hdr, enc_chunks, auth) = encrypt_winzip_aes256_chunks(pass, chunks).unwrap();

        let mut combined = Vec::with_capacity(hdr.len() + plain.len() + auth.len());
        combined.extend_from_slice(&hdr);
        for c in enc_chunks {
            combined.extend_from_slice(&c);
        }
        combined.extend_from_slice(&auth);

        let info = WinZipAesInfo {
            ae_version: WINZIP_AE_VERSION_2,
            strength: WINZIP_AES_STRENGTH_256,
            actual_method: 8,
        };

        // 誤パスワード拒否
        let mut wrong_copy = combined.clone();
        assert!(matches!(
            decrypt_winzip_aes_payload(b"wrong-password", info, &mut wrong_copy),
            Err(GzipError::InvalidPassword(_))
        ));

        // 改ざん拒否
        let mut tampered = combined.clone();
        tampered[25] ^= 0x01;
        assert!(matches!(
            decrypt_winzip_aes_payload(pass, info, &mut tampered),
            Err(GzipError::Corrupted(_))
        ));

        // 正常復号完全一致
        let (s, e) = decrypt_winzip_aes_payload(pass, info, &mut combined).unwrap();
        assert_eq!(&combined[s..e], plain.as_slice());
    }
}
