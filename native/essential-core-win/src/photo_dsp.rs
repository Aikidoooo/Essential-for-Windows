use core::f32::consts::PI;

#[inline]
fn clamp01(v: f32) -> f32 {
    v.clamp(0.0, 1.0)
}

#[inline]
fn argb_bytes(px: u32) -> (u8, u8, u8, u8) {
    (
        ((px >> 24) & 0xFF) as u8,
        ((px >> 16) & 0xFF) as u8,
        ((px >> 8) & 0xFF) as u8,
        (px & 0xFF) as u8,
    )
}

#[inline]
fn pack_argb(a: u8, r: i32, g: i32, b: i32) -> u32 {
    ((a as u32) << 24)
        | ((r.clamp(0, 255) as u32) << 16)
        | ((g.clamp(0, 255) as u32) << 8)
        | (b.clamp(0, 255) as u32)
}

#[inline]
fn mask_weight_at(
    x: usize,
    y: usize,
    width: usize,
    height: usize,
    mask: Option<(&[u32], usize, usize)>,
    selection: Option<[f32; 4]>,
) -> f32 {
    if let Some((mp, mw, mh)) = mask {
        if mw > 0 && mh > 0 && mw.checked_mul(mh).is_some_and(|n| mp.len() >= n) {
            let sx = (((x as f32 + 0.5) * mw as f32 / width as f32) - 0.5)
                .clamp(0.0, (mw - 1) as f32);
            let sy = (((y as f32 + 0.5) * mh as f32 / height as f32) - 0.5)
                .clamp(0.0, (mh - 1) as f32);
            let left = sx.floor() as usize;
            let right = (left + 1).min(mw - 1);
            let top = sy.floor() as usize;
            let bottom = (top + 1).min(mh - 1);
            let bx = sx - left as f32;
            let by = sy - top as f32;
            let a_tl = ((mp[top * mw + left] >> 24) & 0xFF) as f32;
            let a_tr = ((mp[top * mw + right] >> 24) & 0xFF) as f32;
            let a_bl = ((mp[bottom * mw + left] >> 24) & 0xFF) as f32;
            let a_br = ((mp[bottom * mw + right] >> 24) & 0xFF) as f32;
            let top_v = a_tl * (1.0 - bx) + a_tr * bx;
            let bot_v = a_bl * (1.0 - bx) + a_br * bx;
            return (top_v * (1.0 - by) + bot_v * by) / 255.0;
        }
    }
    if let Some([sl, st, sr, sb]) = selection {
        let u = (x as f32 + 0.5) / width as f32;
        let v = (y as f32 + 0.5) / height as f32;
        if u >= sl && u < sr && v >= st && v < sb {
            return 1.0;
        }
    }
    0.0
}

/// PhotoDetailRenderer 互換の高速 YCbCr ディテール（シャープ・輝度NR・色NR）カーネル。
/// Y/Cb/Cr 平面を1回だけ事前展開することで、Kotlin版の1画素27回の色変換を完全に排除する。
#[allow(clippy::too_many_arguments)]
pub fn apply_details_argb(
    pixels: &mut [u32],
    width: usize,
    height: usize,
    mask: Option<(&[u32], usize, usize)>,
    selection: Option<[f32; 4]>,
    // all / subject / background × 10項目 = 30 floats
    params: &[f32],
) -> bool {
    let total = width.saturating_mul(height);
    if width == 0 || height == 0 || pixels.len() < total || params.len() < 30 {
        return false;
    }

    let mut y_plane = vec![0f32; total];
    let mut cb_plane = vec![0f32; total];
    let mut cr_plane = vec![0f32; total];
    for idx in 0..total {
        let (_, r, g, b) = argb_bytes(pixels[idx]);
        let rf = r as f32 / 255.0;
        let gf = g as f32 / 255.0;
        let bf = b as f32 / 255.0;
        y_plane[idx] = 0.2126 * rf + 0.7152 * gf + 0.0722 * bf;
        cb_plane[idx] = 0.5 - 0.168736 * rf - 0.331264 * gf + 0.5 * bf;
        cr_plane[idx] = 0.5 + 0.5 * rf - 0.418688 * gf - 0.081312 * bf;
    }

    let src = pixels[..total].to_vec();
    let w_isize = width as isize;
    let h_isize = height as isize;
    let idx_clamp = |x: isize, y: isize| -> usize {
        let cx = x.clamp(0, w_isize - 1) as usize;
        let cy = y.clamp(0, h_isize - 1) as usize;
        cy * width + cx
    };

    for y in 0..height {
        for x in 0..width {
            let center_idx = y * width + x;
            let original = src[center_idx];
            let alpha = ((original >> 24) & 0xFF) as u8;
            if alpha == 0 {
                continue;
            }
            let rw = mask_weight_at(x, y, width, height, mask, selection);
            let bw = 1.0 - rw;

            let mix_p = |off: usize| -> f32 {
                (params[off] + params[10 + off] * rw + params[20 + off] * bw).clamp(0.0, 1.0)
            };
            let sharpening = mix_p(0);
            let luminance_reduction = mix_p(4);
            let color_reduction = mix_p(7);
            if sharpening == 0.0 && luminance_reduction == 0.0 && color_reduction == 0.0 {
                continue;
            }
            let sharpening_radius = mix_p(1);
            let sharpening_detail = mix_p(2);
            let sharpening_masking = mix_p(3);
            let luminance_detail = mix_p(5);
            let luminance_contrast = mix_p(6);
            let color_detail = mix_p(8);
            let color_smoothness = mix_p(9);

            let cy = y_plane[center_idx];
            let ccb = cb_plane[center_idx];
            let ccr = cr_plane[center_idx];

            let mut luma_sum = 0f32;
            let mut cb_sum = 0f32;
            let mut cr_sum = 0f32;
            let mut edge_strength = 0f32;
            let mut color_edge = 0f32;
            let xi = x as isize;
            let yi = y as isize;

            for dy in -1..=1 {
                for dx in -1..=1 {
                    if dx == 0 && dy == 0 {
                        continue;
                    }
                    let ni = idx_clamp(xi + dx, yi + dy);
                    let nl = y_plane[ni];
                    let ncb = cb_plane[ni];
                    let ncr = cr_plane[ni];
                    luma_sum += nl;
                    cb_sum += ncb;
                    cr_sum += ncr;
                    let le = (cy - nl).abs();
                    if le > edge_strength {
                        edge_strength = le;
                    }
                    let ce = (ccb - ncb).abs().max((ccr - ncr).abs());
                    if ce > color_edge {
                        color_edge = ce;
                    }
                }
            }

            let avg_luma = luma_sum * 0.125;
            let preserve_luma = 1.0
                - (luminance_detail * 0.55 + luminance_contrast * 0.45)
                    * (edge_strength * 8.0).clamp(0.0, 1.0);
            let mut adj_y = cy + (avg_luma - cy) * luminance_reduction * preserve_luma;
            let chroma_weight = (1.0 - color_detail * color_edge * 8.0 * 0.75).clamp(0.0, 1.0);
            let color_factor = color_reduction * (0.4 + color_smoothness * 0.6) * chroma_weight;
            let adj_cb = ccb + (cb_sum * 0.125 - ccb) * color_factor;
            let adj_cr = ccr + (cr_sum * 0.125 - ccr) * color_factor;

            if sharpening > 0.0 {
                let step = (1.0 + sharpening_radius * 3.0).round().clamp(1.0, 4.0) as isize;
                let surrounding = y_plane[idx_clamp(xi - step, yi)]
                    + y_plane[idx_clamp(xi + step, yi)]
                    + y_plane[idx_clamp(xi, yi - step)]
                    + y_plane[idx_clamp(xi, yi + step)]
                    + y_plane[idx_clamp(xi - step, yi - step)]
                    + y_plane[idx_clamp(xi + step, yi - step)]
                    + y_plane[idx_clamp(xi - step, yi + step)]
                    + y_plane[idx_clamp(xi + step, yi + step)];
                let edge_mask = if sharpening_masking == 0.0 {
                    1.0
                } else {
                    ((edge_strength - sharpening_masking * 0.12) / 0.12).clamp(0.0, 1.0)
                };
                let strength = sharpening * (0.4 + sharpening_detail * 1.2) * edge_mask;
                adj_y += (cy - surrounding * 0.125) * strength;
            }

            let blue = adj_cb - 0.5;
            let red = adj_cr - 0.5;
            let out_r = ((adj_y + 1.402 * red) * 255.0).round() as i32;
            let out_g = ((adj_y - 0.344136 * blue - 0.714136 * red) * 255.0).round() as i32;
            let out_b = ((adj_y + 1.772 * blue) * 255.0).round() as i32;
            pixels[center_idx] = pack_argb(alpha, out_r, out_g, out_b);
        }
    }
    true
}

/// PhotoEffectsRenderer 互換の高速エフェクトカーネル（Texture / Clarity / Dehaze / Vignette / Glow）。
/// 全画素の255スケール輝度配列を1回だけ前計算し、Texture(4点)+Clarity(8点)近傍参照の乗算負荷を大幅削減する。
#[allow(clippy::too_many_arguments)]
pub fn apply_effects_argb(
    pixels: &mut [u32],
    width: usize,
    height: usize,
    mask: Option<(&[u32], usize, usize)>,
    selection: Option<[f32; 4]>,
    // [texture, clarity, dehaze, vignette, midpoint, roundness, feather, highlights, glow_amount] × 3 (all, subj, bg) = 27 floats
    params: &[f32],
    glow_all: Option<(&[u32], usize, usize)>,
    glow_subj: Option<(&[u32], usize, usize)>,
    glow_bg: Option<(&[u32], usize, usize)>,
) -> bool {
    let total = width.saturating_mul(height);
    if width == 0 || height == 0 || pixels.len() < total || params.len() < 27 {
        return false;
    }

    let mut luma255 = vec![0f32; total];
    for i in 0..total {
        let (_, r, g, b) = argb_bytes(pixels[i]);
        luma255[i] = 0.2126 * r as f32 + 0.7152 * g as f32 + 0.0722 * b as f32;
    }

    let src = pixels[..total].to_vec();
    let w_isize = width as isize;
    let h_isize = height as isize;
    let aspect = (width as f32 / height as f32).clamp(0.25, 4.0);
    let aspect_sq = aspect * aspect;

    let sample_luma = |x: isize, y: isize| -> f32 {
        let cx = x.clamp(0, w_isize - 1) as usize;
        let cy = y.clamp(0, h_isize - 1) as usize;
        luma255[cy * width + cx]
    };

    let sample_glow = |glow: Option<(&[u32], usize, usize)>, x: usize, y: usize| -> u32 {
        let Some((gp, gw, gh)) = glow else {
            return 0;
        };
        if gw == 0 || gh == 0 || gw.checked_mul(gh).is_none_or(|n| gp.len() < n) {
            return 0;
        }
        let gx = ((x as u64 * gw as u64) / width as u64).min((gw - 1) as u64) as usize;
        let gy = ((y as u64 * gh as u64) / height as u64).min((gh - 1) as u64) as usize;
        gp[gy * gw + gx]
    };

    const TEX_OFF: [(isize, isize); 4] = [(1, 0), (-1, 0), (0, 1), (0, -1)];
    const CLR_OFF: [(isize, isize); 8] = [
        (2, 0),
        (-2, 0),
        (0, 2),
        (0, -2),
        (1, 1),
        (-1, 1),
        (1, -1),
        (-1, -1),
    ];

    for y in 0..height {
        let ny = ((y as f32 + 0.5) / height as f32 - 0.5) * 2.0;
        let yi = y as isize;
        for x in 0..width {
            let idx = y * width + x;
            let original = src[idx];
            let alpha = ((original >> 24) & 0xFF) as u8;
            if alpha == 0 {
                continue;
            }
            let rw = mask_weight_at(x, y, width, height, mask, selection);
            let bw = 1.0 - rw;

            let texture = (params[0] + params[9] * rw + params[18] * bw).clamp(-1.0, 1.0);
            let clarity = (params[1] + params[10] * rw + params[19] * bw).clamp(-1.0, 1.0);
            let dehaze = (params[2] + params[11] * rw + params[20] * bw).clamp(-1.0, 1.0);
            let vignette = (params[3] + params[12] * rw + params[21] * bw).clamp(-1.0, 1.0);

            let mut vig_idx = 0usize;
            let mut vig_str = params[3].abs();
            let subj_vig = params[12].abs() * rw;
            if subj_vig > vig_str {
                vig_idx = 9;
                vig_str = subj_vig;
            }
            if params[21].abs() * bw > vig_str {
                vig_idx = 18;
            }
            let vig_mid = params[vig_idx + 4];
            let vig_round = params[vig_idx + 5];
            let vig_feather = params[vig_idx + 6];
            let vig_hi = params[vig_idx + 7];

            let (_, r0, g0, b0) = argb_bytes(original);
            let mut rf = r0 as f32;
            let mut gf = g0 as f32;
            let mut bf = b0 as f32;

            if texture != 0.0 || clarity != 0.0 {
                let center = luma255[idx];
                let xi = x as isize;
                let mut tex_total = 0f32;
                for &(dx, dy) in &TEX_OFF {
                    tex_total += sample_luma(xi + dx, yi + dy);
                }
                let mut clr_total = 0f32;
                for &(dx, dy) in &CLR_OFF {
                    clr_total += sample_luma(xi + dx, yi + dy);
                }
                let detail = (center - tex_total * 0.25) * texture * 0.8
                    + (center - clr_total * 0.125) * clarity * 1.25;
                rf += detail;
                gf += detail;
                bf += detail;
            }

            if dehaze != 0.0 {
                if dehaze > 0.0 {
                    let gain = 1.0 + dehaze * 0.65;
                    rf = 128.0 + (rf - 128.0) * gain;
                    gf = 128.0 + (gf - 128.0) * gain;
                    bf = 128.0 + (bf - 128.0) * gain;
                    let luma = 0.2126 * rf + 0.7152 * gf + 0.0722 * bf;
                    let sat = 1.0 + dehaze * 0.22;
                    rf = luma + (rf - luma) * sat;
                    gf = luma + (gf - luma) * sat;
                    bf = luma + (bf - luma) * sat;
                } else {
                    let veil = -dehaze * 0.32;
                    rf = rf * (1.0 - veil) + 128.0 * veil;
                    gf = gf * (1.0 - veil) + 128.0 * veil;
                    bf = bf * (1.0 - veil) + 128.0 * veil;
                }
            }

            if vignette != 0.0 {
                let nx = ((x as f32 + 0.5) / width as f32 - 0.5) * 2.0;
                let dist =
                    (nx * nx * (1.0 - vig_round * 0.55) + ny * ny * (1.0 + vig_round * 0.55) * aspect_sq)
                        .sqrt();
                let edge = (dist - (0.3 + vig_mid * 0.55)).max(0.0);
                let amt_factor = (edge / (0.015 + vig_feather * 0.65)).clamp(0.0, 1.0) * vignette.abs();
                let factor = if vignette < 0.0 {
                    let protected = vig_hi * (luma255[idx] / 255.0);
                    1.0 - amt_factor * (1.0 - protected * 0.8)
                } else {
                    1.0 + amt_factor * 0.55
                };
                rf *= factor;
                gf *= factor;
                bf *= factor;
            }

            let all_amt = params[8];
            let subj_amt = params[17] * rw;
            let bg_amt = params[26] * bw;
            if all_amt > 0.0 || subj_amt > 0.0 || bg_amt > 0.0 {
                let ga = sample_glow(glow_all, x, y);
                let gs = sample_glow(glow_subj, x, y);
                let gb = sample_glow(glow_bg, x, y);
                let (_, gar, gag, gab) = argb_bytes(ga);
                let (_, gsr, gsg, gsb) = argb_bytes(gs);
                let (_, gbr, gbg, gbb) = argb_bytes(gb);
                rf += (gar as f32 * all_amt + gsr as f32 * subj_amt + gbr as f32 * bg_amt) * 0.55;
                gf += (gag as f32 * all_amt + gsg as f32 * subj_amt + gbg as f32 * bg_amt) * 0.55;
                bf += (gab as f32 * all_amt + gsb as f32 * subj_amt + gbb as f32 * bg_amt) * 0.55;
            }

            pixels[idx] = pack_argb(
                alpha,
                rf.round() as i32,
                gf.round() as i32,
                bf.round() as i32,
            );
        }
    }
    true
}

/// PhotoBackgroundBlurRenderer 互換の高速分離スライディング Box Blur（768px級縮小面向け）。
pub fn box_blur_argb(pixels: &mut [u32], width: usize, height: usize, radius: usize) -> bool {
    let Some(total) = width.checked_mul(height) else {
        return false;
    };
    if width == 0 || height == 0 || pixels.len() < total || radius > 512 {
        return false;
    }
    if radius == 0 {
        return true;
    }
    let diameter = (radius * 2 + 1) as i32;
    let r_isize = radius as isize;
    let w_isize = width as isize;
    let h_isize = height as isize;
    let mut horizontal = vec![0u32; total];

    for y in 0..height {
        let row_off = y * width;
        let mut r_acc = 0i32;
        let mut g_acc = 0i32;
        let mut b_acc = 0i32;
        for off in -r_isize..=r_isize {
            let cx = off.clamp(0, w_isize - 1) as usize;
            let (_, r, g, b) = argb_bytes(pixels[row_off + cx]);
            r_acc += r as i32;
            g_acc += g as i32;
            b_acc += b as i32;
        }
        for x in 0..width {
            let a = ((pixels[row_off + x] >> 24) & 0xFF) as u8;
            horizontal[row_off + x] = pack_argb(a, r_acc / diameter, g_acc / diameter, b_acc / diameter);
            let lx = (x as isize - r_isize).clamp(0, w_isize - 1) as usize;
            let ex = (x as isize + r_isize + 1).clamp(0, w_isize - 1) as usize;
            let (_, lr, lg, lb) = argb_bytes(pixels[row_off + lx]);
            let (_, er, eg, eb) = argb_bytes(pixels[row_off + ex]);
            r_acc += er as i32 - lr as i32;
            g_acc += eg as i32 - lg as i32;
            b_acc += eb as i32 - lb as i32;
        }
    }

    for x in 0..width {
        let mut r_acc = 0i32;
        let mut g_acc = 0i32;
        let mut b_acc = 0i32;
        for off in -r_isize..=r_isize {
            let cy = off.clamp(0, h_isize - 1) as usize;
            let (_, r, g, b) = argb_bytes(horizontal[cy * width + x]);
            r_acc += r as i32;
            g_acc += g as i32;
            b_acc += b as i32;
        }
        for y in 0..height {
            let idx = y * width + x;
            let a = ((horizontal[idx] >> 24) & 0xFF) as u8;
            pixels[idx] = pack_argb(a, r_acc / diameter, g_acc / diameter, b_acc / diameter);
            let ly = (y as isize - r_isize).clamp(0, h_isize - 1) as usize;
            let ey = (y as isize + r_isize + 1).clamp(0, h_isize - 1) as usize;
            let (_, lr, lg, lb) = argb_bytes(horizontal[ly * width + x]);
            let (_, er, eg, eb) = argb_bytes(horizontal[ey * width + x]);
            r_acc += er as i32 - lr as i32;
            g_acc += eg as i32 - lg as i32;
            b_acc += eb as i32 - lb as i32;
        }
    }
    true
}

#[inline]
fn lerp_argb(first: u32, second: u32, amount: f32) -> u32 {
    let inv = 1.0 - amount;
    let (_, r1, g1, b1) = argb_bytes(first);
    let (_, r2, g2, b2) = argb_bytes(second);
    pack_argb(
        255,
        (r1 as f32 * inv + r2 as f32 * amount).round() as i32,
        (g1 as f32 * inv + g2 as f32 * amount).round() as i32,
        (b1 as f32 * inv + b2 as f32 * amount).round() as i32,
    )
}

/// フル解像度画像と縮小ぼかし面＋被写体マスクを一括バイリニア合成する。
#[allow(clippy::too_many_arguments)]
pub fn upsample_blend_background_blur(
    full_pixels: &mut [u32],
    width: usize,
    height: usize,
    blurred: &[u32],
    bw: usize,
    bh: usize,
    mask: &[u32],
    mw: usize,
    mh: usize,
    amount: f32,
    exposure_gain: f32,
    saturation: f32,
) -> bool {
    let Some(total) = width.checked_mul(height) else {
        return false;
    };
    let Some(blurred_len) = bw.checked_mul(bh) else {
        return false;
    };
    let Some(mask_len) = mw.checked_mul(mh) else {
        return false;
    };
    if width == 0
        || height == 0
        || bw == 0
        || bh == 0
        || mw == 0
        || mh == 0
        || full_pixels.len() < total
        || blurred.len() < blurred_len
        || mask.len() < mask_len
    {
        return false;
    }
    let clamped_amount = if amount.is_finite() { amount.clamp(0.0, 1.0) } else { 0.0 };

    let mut mask_xs = Vec::with_capacity(width);
    let mut blur_xs = Vec::with_capacity(width);
    for x in 0..width {
        let mx = (((x as f32 + 0.5) * mw as f32 / width as f32) - 0.5).clamp(0.0, (mw - 1) as f32);
        let ml = mx.floor() as usize;
        mask_xs.push((ml, (ml + 1).min(mw - 1), mx - ml as f32));

        let bx = (((x as f32 + 0.5) * bw as f32 / width as f32) - 0.5).clamp(0.0, (bw - 1) as f32);
        let bl = bx.floor() as usize;
        blur_xs.push((bl, (bl + 1).min(bw - 1), bx - bl as f32));
    }
    let mut blurred_row = vec![0u32; bw];

    for y in 0..height {
        let my = (((y as f32 + 0.5) * mh as f32 / height as f32) - 0.5).clamp(0.0, (mh - 1) as f32);
        let m_top = my.floor() as usize;
        let m_bot = (m_top + 1).min(mh - 1);
        let m_blend = my - m_top as f32;

        let by = (((y as f32 + 0.5) * bh as f32 / height as f32) - 0.5).clamp(0.0, (bh - 1) as f32);
        let b_top = by.floor() as usize;
        let b_bot = (b_top + 1).min(bh - 1);
        let b_blend = by - b_top as f32;

        for bx in 0..bw {
            blurred_row[bx] = lerp_argb(blurred[b_top * bw + bx], blurred[b_bot * bw + bx], b_blend);
        }

        let row_off = y * width;
        for x in 0..width {
            let (ml, mr, m_hb) = mask_xs[x];
            let a_tl = ((mask[m_top * mw + ml] >> 24) & 0xFF) as f32;
            let a_tr = ((mask[m_top * mw + mr] >> 24) & 0xFF) as f32;
            let a_bl = ((mask[m_bot * mw + ml] >> 24) & 0xFF) as f32;
            let a_br = ((mask[m_bot * mw + mr] >> 24) & 0xFF) as f32;
            let m_t = a_tl * (1.0 - m_hb) + a_tr * m_hb;
            let m_b = a_bl * (1.0 - m_hb) + a_br * m_hb;
            let subj_alpha = (m_t * (1.0 - m_blend) + m_b * m_blend) / 255.0;

            let (bl, br, b_hb) = blur_xs[x];
            let blr = lerp_argb(blurred_row[bl], blurred_row[br], b_hb);
            let (_, br_u, bg_u, bb_u) = argb_bytes(blr);
            let mut brf = br_u as f32 * exposure_gain;
            let mut bgf = bg_u as f32 * exposure_gain;
            let mut bbf = bb_u as f32 * exposure_gain;
            if saturation != 1.0 {
                let lum = 0.2126 * brf + 0.7152 * bgf + 0.0722 * bbf;
                brf = lum + (brf - lum) * saturation;
                bgf = lum + (bgf - lum) * saturation;
                bbf = lum + (bbf - lum) * saturation;
            }
            let adj_r = brf.round().clamp(0.0, 255.0);
            let adj_g = bgf.round().clamp(0.0, 255.0);
            let adj_b = bbf.round().clamp(0.0, 255.0);

            let orig = full_pixels[row_off + x];
            let (oa, or_u, og_u, ob_u) = argb_bytes(orig);
            let w = (1.0 - subj_alpha) * clamped_amount;
            let inv_w = 1.0 - w;
            full_pixels[row_off + x] = pack_argb(
                oa,
                (or_u as f32 * inv_w + adj_r * w).round() as i32,
                (og_u as f32 * inv_w + adj_g * w).round() as i32,
                (ob_u as f32 * inv_w + adj_b * w).round() as i32,
            );
        }
    }
    true
}

/// PhotoPsdCodec 互換 PackBits 1行圧縮。
pub fn packbits_encode_row(src: &[u8], out: &mut Vec<u8>) {
    let length = src.len();
    let mut i = 0usize;
    while i < length {
        let current = src[i];
        let mut run = 1usize;
        while i + run < length && run < 128 && src[i + run] == current {
            run += 1;
        }
        if run >= 3 {
            out.push(((1isize - run as isize) & 0xFF) as u8);
            out.push(current);
            i += run;
        } else {
            let lit_start = i;
            let mut lit_len = 0usize;
            while i + lit_len < length && lit_len < 128 {
                let b = src[i + lit_len];
                let mut repeat = 1usize;
                while i + lit_len + repeat < length && repeat < 3 && src[i + lit_len + repeat] == b {
                    repeat += 1;
                }
                if repeat >= 3 {
                    break;
                }
                lit_len += 1;
            }
            if lit_len == 0 {
                lit_len = 1;
            }
            out.push(((lit_len - 1) & 0xFF) as u8);
            out.extend_from_slice(&src[lit_start..lit_start + lit_len]);
            i += lit_len;
        }
    }
}

/// ARGB ピクセル群から指定チャンネル列を抽出し、全行の BE 行長テーブル + PackBits 圧縮データを1配列で返す。
pub fn psd_encode_packbits_planes(
    pixels: &[u32],
    width: usize,
    height: usize,
    channel_ids: &[i32],
) -> Option<Vec<u8>> {
    let total = width.checked_mul(height)?;
    if width == 0 || height == 0 || pixels.len() < total || channel_ids.is_empty() {
        return None;
    }
    let total_rows = channel_ids.len() * height;
    let table_bytes = total_rows * 2;
    let mut compressed_body = Vec::with_capacity(total * channel_ids.len());
    let mut row_buf = vec![0u8; width];
    let mut row_lens = Vec::with_capacity(total_rows);

    for &cid in channel_ids {
        let shift = match cid {
            -1 => 24,
            0 => 16,
            1 => 8,
            2 => 0,
            _ => return None,
        };
        for y in 0..height {
            let row_off = y * width;
            for x in 0..width {
                row_buf[x] = ((pixels[row_off + x] >> shift) & 0xFF) as u8;
            }
            let before = compressed_body.len();
            packbits_encode_row(&row_buf, &mut compressed_body);
            let row_len = compressed_body.len() - before;
            if row_len > u16::MAX as usize {
                return None;
            }
            row_lens.push(row_len as u16);
        }
    }

    let mut out = Vec::with_capacity(table_bytes + compressed_body.len());
    for len in row_lens {
        out.extend_from_slice(&len.to_be_bytes());
    }
    out.extend_from_slice(&compressed_body);
    Some(out)
}

fn srgb_to_linear_lut() -> [f32; 256] {
    let mut lut = [0f32; 256];
    for (i, slot) in lut.iter_mut().enumerate() {
        let n = i as f32 / 255.0;
        *slot = if n <= 0.04045 {
            n / 12.92
        } else {
            ((n + 0.055) / 1.055).powf(2.4)
        };
    }
    lut
}

#[inline]
fn bracket_luminance(px: u32, lut: &[f32; 256]) -> f32 {
    let r = ((px >> 16) & 255) as usize;
    let g = ((px >> 8) & 255) as usize;
    let b = (px & 255) as usize;
    let max_c = r.max(g).max(b);
    if max_c > 248 || max_c < 5 {
        return -1.0;
    }
    0.2126 * lut[r] + 0.7152 * lut[g] + 0.0722 * lut[b]
}

#[inline]
fn bracket_pixel_matches(reference: u32, candidate: u32, gain: f32, lut: &[f32; 256]) -> bool {
    for shift in [0u32, 8, 16] {
        let a = ((reference >> shift) & 255) as usize;
        let b = ((candidate >> shift) & 255) as usize;
        if !(5..=248).contains(&a) || !(5..=248).contains(&b) {
            continue;
        }
        let anchor = lut[a];
        let other = lut[b] * gain;
        if (anchor - other).abs() > 0.018f32.max(0.28 * anchor.max(other)) {
            return false;
        }
    }
    true
}

/// PhotoExposureFusion 互換のブラケット HDR 位置合わせ＆露出融合＋Reinhard トーンマップ。
#[allow(clippy::too_many_arguments)]
pub fn fuse_exposure_bracket_and_tonemap(
    flat_pixels: &[u32],
    exposures: &[f32],
    width: usize,
    height: usize,
    max_shift: usize,
    suppress_ghosting: bool,
    max_rotation_deg: f32,
    out_linear: &mut [f32],
) -> bool {
    let n_frames = exposures.len();
    let Some(total) = width.checked_mul(height) else {
        return false;
    };
    let Some(flat_needed) = total.checked_mul(n_frames) else {
        return false;
    };
    let Some(linear_needed) = total.checked_mul(3) else {
        return false;
    };
    if n_frames < 2
        || width == 0
        || height == 0
        || flat_pixels.len() < flat_needed
        || out_linear.len() < linear_needed
    {
        return false;
    }
    let lut = srgb_to_linear_lut();
    let scales: Vec<f32> = exposures.iter().map(|&ev| 2f32.powf(-ev)).collect();
    let mut anchor = 0usize;
    for i in 1..n_frames {
        if exposures[i].abs() < exposures[anchor].abs() {
            anchor = i;
        }
    }
    let rel_gains: Vec<f32> = scales.iter().map(|&s| s / scales[anchor]).collect();
    let margin = max_shift.min((width.min(height).saturating_sub(1)) / 3);
    let anchor_slice = &flat_pixels[anchor * total..(anchor + 1) * total];

    let mut shifts = vec![(0i32, 0i32, 0.0f32); n_frames];
    if margin > 0 || max_rotation_deg > 0.0 {
        let step = (width.max(height) / 64).max(1);
        let rot_margin = if max_rotation_deg > 0.0 {
            let rad = max_rotation_deg * PI / 180.0;
            (width.max(height) as f32 * 0.5 * rad.sin()).round() as usize + 1
        } else {
            0
        };
        let safe_margin = (margin + rot_margin).min((width.min(height).saturating_sub(1)) / 3);
        let mut anchors = Vec::new();
        for y in (safe_margin..height.saturating_sub(safe_margin)).step_by(step) {
            for x in (safe_margin..width.saturating_sub(safe_margin)).step_by(step) {
                let lum = bracket_luminance(anchor_slice[y * width + x], &lut);
                if lum >= 0.0 {
                    anchors.push((x as f32, y as f32, lum));
                }
            }
        }
        if anchors.len() >= 12 {
            let cx = (width as f32 - 1.0) * 0.5;
            let cy = (height as f32 - 1.0) * 0.5;
            let angles: Vec<f32> = if max_rotation_deg > 0.0 {
                let steps = (max_rotation_deg * 2.0).round().max(1.0) as i32;
                (-steps..=steps).map(|s| s as f32 * 0.5).collect()
            } else {
                vec![0.0]
            };
            let min_count = 12usize.max(anchors.len() / 2);
            let m_i = margin as i32;
            let w_i = width as i32;
            let h_i = height as i32;

            for fidx in 0..n_frames {
                if fidx == anchor {
                    continue;
                }
                let cand = &flat_pixels[fidx * total..(fidx + 1) * total];
                let gain = rel_gains[fidx];
                let mut best = (0i32, 0i32, 0.0f32);
                let mut best_err = f32::INFINITY;
                for &angle in &angles {
                    let rad = angle * PI / 180.0;
                    let cos_a = rad.cos();
                    let sin_a = rad.sin();
                    for dy in -m_i..=m_i {
                        for dx in -m_i..=m_i {
                            let mut err = 0.0f32;
                            let mut cnt = 0usize;
                            for &(ax, ay, al) in &anchors {
                                let rx = ax - cx;
                                let ry = ay - cy;
                                let sx = (rx * cos_a - ry * sin_a + cx + dx as f32).round() as i32;
                                let sy = (rx * sin_a + ry * cos_a + cy + dy as f32).round() as i32;
                                if sx < 0 || sx >= w_i || sy < 0 || sy >= h_i {
                                    continue;
                                }
                                let other = bracket_luminance(cand[sy as usize * width + sx as usize], &lut);
                                if other < 0.0 {
                                    continue;
                                }
                                let norm = other * gain;
                                err += (al - norm).abs() / (0.01 + al + norm);
                                cnt += 1;
                            }
                            if cnt < min_count {
                                continue;
                            }
                            let mean = err / cnt as f32;
                            let dist = dx.abs() as f32 + dy.abs() as f32 + angle.abs();
                            let bdist = best.0.abs() as f32 + best.1.abs() as f32 + best.2.abs();
                            if mean < best_err || (mean == best_err && dist < bdist) {
                                best = (dx, dy, angle);
                                best_err = mean;
                            }
                        }
                    }
                }
                shifts[fidx] = best;
            }
        }
    }

    let cx = (width as f32 - 1.0) * 0.5;
    let cy = (height as f32 - 1.0) * 0.5;
    let cos_angles: Vec<f32> = shifts.iter().map(|s| (s.2 * PI / 180.0).cos()).collect();
    let sin_angles: Vec<f32> = shifts.iter().map(|s| (s.2 * PI / 180.0).sin()).collect();
    let w_i = width as i32;
    let h_i = height as i32;
    let mut frame_indices = vec![-1isize; n_frames];

    for pixel_idx in 0..total {
        let base_x = (pixel_idx % width) as i32;
        let base_y = (pixel_idx / width) as i32;
        let rx = base_x as f32 - cx;
        let ry = base_y as f32 - cy;
        let anchor_px = anchor_slice[pixel_idx];
        for fidx in 0..n_frames {
            let (dx, dy, ang) = shifts[fidx];
            let (sx, sy) = if ang == 0.0 {
                (base_x + dx, base_y + dy)
            } else {
                (
                    (rx * cos_angles[fidx] - ry * sin_angles[fidx] + cx + dx as f32).round() as i32,
                    (rx * sin_angles[fidx] + ry * cos_angles[fidx] + cy + dy as f32).round() as i32,
                )
            };
            let src_idx = if sx >= 0 && sx < w_i && sy >= 0 && sy < h_i {
                (sy as usize * width + sx as usize) as isize
            } else {
                -1
            };
            frame_indices[fidx] = if !suppress_ghosting
                || src_idx < 0
                || fidx == anchor
                || bracket_pixel_matches(
                    anchor_px,
                    flat_pixels[fidx * total + src_idx as usize],
                    rel_gains[fidx],
                    &lut,
                ) {
                src_idx
            } else {
                -1
            };
        }

        for ch in 0..3usize {
            let bit_shift = (2 - ch) * 8;
            let mut weighted = 0.0f32;
            let mut total_w = 0.0f32;
            let mut fallback = 0.0f32;
            for fidx in 0..n_frames {
                let fi = frame_indices[fidx];
                if fi < 0 {
                    continue;
                }
                let sample = ((flat_pixels[fidx * total + fi as usize] >> bit_shift) & 255) as usize;
                let linear = lut[sample] * scales[fidx];
                let weight = (sample.min(255 - sample)) as f32 / 127.0;
                weighted += linear * weight;
                total_w += weight;
                if sample == 255 && linear > fallback {
                    fallback = linear;
                }
            }
            out_linear[pixel_idx * 3 + ch] = if total_w > 0.0 {
                weighted / total_w
            } else {
                fallback
            };
        }
    }
    true
}

pub fn tonemap_hdr_pixels(linear_rgb: &[f32], out_pixels: &mut [u32]) -> bool {
    let pixel_count = out_pixels.len();
    if pixel_count == 0 || linear_rgb.len() < pixel_count * 3 {
        return false;
    }
    let mut max_lum = 1.0f32;
    for i in 0..pixel_count {
        let o = i * 3;
        let lum = 0.2126 * linear_rgb[o].max(0.0)
            + 0.7152 * linear_rgb[o + 1].max(0.0)
            + 0.0722 * linear_rgb[o + 2].max(0.0);
        if lum > max_lum {
            max_lum = lum;
        }
    }
    let inv_white_sq = 1.0 / (max_lum * max_lum);
    let encode = |v: f32| -> i32 {
        let s = clamp01(v);
        let enc = if s <= 0.0031308 {
            12.92 * s
        } else {
            1.055 * s.powf(1.0 / 2.4) - 0.055
        };
        (enc * 255.0).round() as i32
    };
    for i in 0..pixel_count {
        let o = i * 3;
        let r = linear_rgb[o].max(0.0);
        let g = linear_rgb[o + 1].max(0.0);
        let b = linear_rgb[o + 2].max(0.0);
        let lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        let scale = if lum > 1e-6 {
            let mapped = (lum * (1.0 + lum * inv_white_sq)) / (1.0 + lum);
            mapped / lum
        } else {
            1.0
        };
        out_pixels[i] = pack_argb(255, encode(r * scale), encode(g * scale), encode(b * scale));
    }
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn packbits_planes_encode_handles_runs_and_literals() {
        let pixels = vec![0xFF102030, 0xFF102030, 0xFF102030, 0xFF102030, 0xFF010203];
        let encoded = psd_encode_packbits_planes(&pixels, 5, 1, &[0, 1, 2]).expect("encoded");
        // 3 channels × 1 row = 6 byte table header + payloads
        assert!(encoded.len() > 6);
        let r_len = u16::from_be_bytes([encoded[0], encoded[1]]) as usize;
        assert!(r_len >= 4 && r_len <= 6);
    }

    #[test]
    fn details_and_effects_and_boxblur_modify_pixels_safely() {
        let mut pixels = vec![0xFF406080; 16 * 16];
        pixels[8 * 16 + 8] = 0xFFFFFFFF;
        let mut detail_params = [0f32; 30];
        detail_params[0] = 0.7; // sharpening
        detail_params[4] = 0.4; // lum NR
        detail_params[7] = 0.4; // color NR
        assert!(apply_details_argb(&mut pixels, 16, 16, None, None, &detail_params));
        assert_ne!(pixels[8 * 16 + 8], 0xFF406080);

        let mut effect_params = [0f32; 27];
        effect_params[0] = 0.5;
        effect_params[1] = 0.5;
        effect_params[3] = -0.5;
        effect_params[5] = 0.5;
        effect_params[6] = 0.5;
        assert!(apply_effects_argb(&mut pixels, 16, 16, None, None, &effect_params, None, None, None));

        assert!(box_blur_argb(&mut pixels, 16, 16, 2));
    }

    #[test]
    fn hdr_fusion_and_tonemap_produce_valid_pixels() {
        let dark = vec![0xFF202020u32; 32 * 32];
        let mid = vec![0xFF707070u32; 32 * 32];
        let bright = vec![0xFFC0C0C0u32; 32 * 32];
        let flat = [dark, mid, bright].concat();
        let mut linear = vec![0f32; 32 * 32 * 3];
        assert!(fuse_exposure_bracket_and_tonemap(
            &flat,
            &[-2.0, 0.0, 2.0],
            32,
            32,
            2,
            true,
            1.0,
            &mut linear,
        ));
        let mut argb = vec![0u32; 32 * 32];
        assert!(tonemap_hdr_pixels(&linear, &mut argb));
        assert!(argb.iter().all(|&p| (p >> 24) == 0xFF));
    }
}
