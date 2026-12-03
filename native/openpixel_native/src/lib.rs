use std::fs::File;
use std::io::{BufRead, BufReader};
use std::slice;

/// Returns ABI version (1) so C# can verify the loaded DLL is valid.
#[no_mangle]
pub extern "C" fn op_native_version() -> i32 {
    1
}

/// Fused single-pass FNV-1a backdrop hash + Apple-style perceptual luminance
/// (blending mean * 0.70 + peak * 0.30) directly on a BGRA DIB buffer.
#[no_mangle]
pub unsafe extern "C" fn op_sample_hash_and_luminance(
    bgra: *const u8,
    width: i32,
    height: i32,
    out_hash: *mut u64,
    out_lum: *mut f32,
) -> i32 {
    if bgra.is_null() || width <= 0 || height <= 0 {
        return 0;
    }
    let total_pixels = (width as usize).saturating_mul(height as usize);
    let data = slice::from_raw_parts(bgra, total_pixels * 4);
    let step = (total_pixels / 48).max(1);

    let mut hash: u64 = 14695981039346656037;
    let mut lum_sum: f64 = 0.0;
    let mut lum_max: f64 = 0.0;
    let mut count: usize = 0;

    let mut i = 0;
    while i < total_pixels {
        let off = i * 4;
        let b = data[off];
        let g = data[off + 1];
        let r = data[off + 2];
        let a = data[off + 3];
        let px = u32::from_le_bytes([b, g, r, a]) as u64;
        hash ^= px;
        hash = hash.wrapping_mul(1099511628211);

        let lum = (0.2126 * (r as f64) + 0.7152 * (g as f64) + 0.0722 * (b as f64)) / 255.0;
        lum_sum += lum;
        if lum > lum_max {
            lum_max = lum;
        }
        count += 1;
        i += step;
    }

    if !out_hash.is_null() {
        *out_hash = hash;
    }
    if !out_lum.is_null() && count > 0 {
        let mean = lum_sum / (count as f64);
        *out_lum = ((mean * 0.70 + lum_max * 0.30).clamp(0.0, 1.0)) as f32;
    }
    1
}

/// Ultra-fast 3-pass separable sliding-window box blur (O(1) per pixel,
/// mathematically equivalent to Gaussian blur) + alpha-blended tint overlay.
/// Input: BGRA (opaque); Output: Format32bppPArgb (premultiplied BGRA).
#[no_mangle]
pub unsafe extern "C" fn op_glass_blur_and_tint(
    src_bgra: *const u8,
    dst_pargb: *mut u8,
    width: i32,
    height: i32,
    blur_radius: f32,
    tint_r: u8,
    tint_g: u8,
    tint_b: u8,
    tint_a: u8,
) -> i32 {
    if src_bgra.is_null() || dst_pargb.is_null() || width <= 2 || height <= 2 {
        return 0;
    }
    let w = width as usize;
    let h = height as usize;
    let len = w * h * 4;
    let src = slice::from_raw_parts(src_bgra, len);
    let dst = slice::from_raw_parts_mut(dst_pargb, len);

    let sigma = blur_radius.clamp(1.0, 40.0);
    // Standard 3-pass box blur radius matching Gaussian sigma
    let rad = (((12.0 * sigma * sigma / 3.0 + 1.0).sqrt() - 1.0) * 0.5)
        .round()
        .clamp(1.0, 48.0) as usize;

    let mut buf_a = vec![0u8; len];
    let mut buf_b = vec![0u8; len];
    buf_a.copy_from_slice(src);

    for _ in 0..3 {
        box_blur_h(&buf_a, &mut buf_b, w, h, rad);
        box_blur_v(&buf_b, &mut buf_a, w, h, rad);
    }

    // Apply tint overlay and write opaque premultiplied BGRA directly to output DIB
    let ta = (tint_a as u32) * 257; // 0..65535
    let inv_ta = 65535 - ta;
    let tr = (tint_r as u32) * ta;
    let tg = (tint_g as u32) * ta;
    let tb = (tint_b as u32) * ta;

    let mut idx = 0;
    while idx < len {
        let b = ((buf_a[idx] as u32) * inv_ta + tb + 32768) >> 16;
        let g = ((buf_a[idx + 1] as u32) * inv_ta + tg + 32768) >> 16;
        let r = ((buf_a[idx + 2] as u32) * inv_ta + tr + 32768) >> 16;
        dst[idx] = b.min(255) as u8;
        dst[idx + 1] = g.min(255) as u8;
        dst[idx + 2] = r.min(255) as u8;
        dst[idx + 3] = 255;
        idx += 4;
    }
    1
}

#[inline]
fn box_blur_h(src: &[u8], dst: &mut [u8], w: usize, h: usize, r: usize) {
    let diam = (r * 2 + 1) as u32;
    let w_minus_1 = w - 1;
    for y in 0..h {
        let row = y * w * 4;
        let mut sb: u32 = 0;
        let mut sg: u32 = 0;
        let mut sr: u32 = 0;

        let first = row;
        let r_plus_1 = (r + 1) as u32;
        sb += (src[first] as u32) * r_plus_1;
        sg += (src[first + 1] as u32) * r_plus_1;
        sr += (src[first + 2] as u32) * r_plus_1;
        for j in 1..=r {
            let x = j.min(w_minus_1);
            let p = row + x * 4;
            sb += src[p] as u32;
            sg += src[p + 1] as u32;
            sr += src[p + 2] as u32;
        }

        for x in 0..w {
            let out = row + x * 4;
            dst[out] = (sb / diam) as u8;
            dst[out + 1] = (sg / diam) as u8;
            dst[out + 2] = (sr / diam) as u8;
            dst[out + 3] = 255;

            let add_x = (x + r + 1).min(w_minus_1);
            let sub_x = x.saturating_sub(r);
            let pa = row + add_x * 4;
            let ps = row + sub_x * 4;
            sb = sb + (src[pa] as u32) - (src[ps] as u32);
            sg = sg + (src[pa + 1] as u32) - (src[ps + 1] as u32);
            sr = sr + (src[pa + 2] as u32) - (src[ps + 2] as u32);
        }
    }
}

#[inline]
fn box_blur_v(src: &[u8], dst: &mut [u8], w: usize, h: usize, r: usize) {
    let diam = (r * 2 + 1) as u32;
    let h_minus_1 = h - 1;
    let stride = w * 4;
    for x in 0..w {
        let col = x * 4;
        let mut sb: u32 = 0;
        let mut sg: u32 = 0;
        let mut sr: u32 = 0;

        let r_plus_1 = (r + 1) as u32;
        sb += (src[col] as u32) * r_plus_1;
        sg += (src[col + 1] as u32) * r_plus_1;
        sr += (src[col + 2] as u32) * r_plus_1;
        for j in 1..=r {
            let y = j.min(h_minus_1);
            let p = y * stride + col;
            sb += src[p] as u32;
            sg += src[p + 1] as u32;
            sr += src[p + 2] as u32;
        }

        for y in 0..h {
            let out = y * stride + col;
            dst[out] = (sb / diam) as u8;
            dst[out + 1] = (sg / diam) as u8;
            dst[out + 2] = (sr / diam) as u8;
            dst[out + 3] = 255;

            let add_y = (y + r + 1).min(h_minus_1);
            let sub_y = y.saturating_sub(r);
            let pa = add_y * stride + col;
            let ps = sub_y * stride + col;
            sb = sb + (src[pa] as u32) - (src[ps] as u32);
            sg = sg + (src[pa + 1] as u32) - (src[ps + 1] as u32);
            sr = sr + (src[pa + 2] as u32) - (src[ps + 2] as u32);
        }
    }
}

/// Fast zero-GC native JSONL token sum scanner for Antigravity / Claude / Codex logs.
/// Extracts input_tokens, output_tokens, and cache_read_tokens at native byte speed.
#[no_mangle]
pub unsafe extern "C" fn op_scan_jsonl_tokens(
    path_utf8: *const u8,
    path_len: i32,
    out_in: *mut i64,
    out_out: *mut i64,
    out_cache: *mut i64,
) -> i32 {
    if path_utf8.is_null() || path_len <= 0 {
        return 0;
    }
    let bytes = slice::from_raw_parts(path_utf8, path_len as usize);
    let Ok(path_str) = std::str::from_utf8(bytes) else {
        return 0;
    };
    let Ok(file) = File::open(path_str) else {
        return 0;
    };

    let mut reader = BufReader::with_capacity(64 * 1024, file);
    let mut line = String::with_capacity(4096);
    let mut total_in: i64 = 0;
    let mut total_out: i64 = 0;
    let mut total_cache: i64 = 0;

    while let Ok(n) = reader.read_line(&mut line) {
        if n == 0 {
            break;
        }
        let b = line.as_bytes();
        if let Some(v) = find_json_i64(b, b"\"input_tokens\"") {
            total_in += v;
        }
        if let Some(v) = find_json_i64(b, b"\"output_tokens\"") {
            total_out += v;
        }
        if let Some(v) = find_json_i64(b, b"\"cache_read_tokens\"")
            .or_else(|| find_json_i64(b, b"\"cache_read_input_tokens\""))
        {
            total_cache += v;
        }
        line.clear();
    }

    if !out_in.is_null() {
        *out_in = total_in;
    }
    if !out_out.is_null() {
        *out_out = total_out;
    }
    if !out_cache.is_null() {
        *out_cache = total_cache;
    }
    1
}

#[inline]
fn find_json_i64(haystack: &[u8], key: &[u8]) -> Option<i64> {
    let klen = key.len();
    if haystack.len() < klen + 2 {
        return None;
    }
    let pos = haystack.windows(klen).position(|w| w == key)?;
    let mut i = pos + klen;
    while i < haystack.len() && (haystack[i] == b' ' || haystack[i] == b':' || haystack[i] == b'\t') {
        i += 1;
    }
    let mut val: i64 = 0;
    let mut digits = 0;
    while i < haystack.len() && haystack[i].is_ascii_digit() {
        val = val.saturating_mul(10).saturating_add((haystack[i] - b'0') as i64);
        digits += 1;
        i += 1;
    }
    if digits > 0 { Some(val) } else { None }
}
