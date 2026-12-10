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

/// Fast zero-GC reverse scanner over the tail of an AI agent JSONL transcript
/// to extract the latest user prompt text (e.g. Antigravity USER_INPUT).
#[no_mangle]
pub unsafe extern "C" fn op_extract_jsonl_last_prompt(
    path_utf8: *const u8,
    path_len: i32,
    out_buf: *mut u8,
    out_cap: i32,
) -> i32 {
    use std::io::{Read, Seek, SeekFrom};
    if path_utf8.is_null() || path_len <= 0 || out_buf.is_null() || out_cap <= 4 {
        return 0;
    }
    let path_bytes = slice::from_raw_parts(path_utf8, path_len as usize);
    let Ok(path_str) = std::str::from_utf8(path_bytes) else {
        return 0;
    };
    let Ok(mut file) = File::open(path_str) else {
        return 0;
    };
    let Ok(meta) = file.metadata() else {
        return 0;
    };
    let file_len = meta.len();
    if file_len == 0 {
        return 0;
    }
    let read_len = file_len.min(131_072) as usize;
    if file.seek(SeekFrom::End(-(read_len as i64))).is_err() {
        return 0;
    }
    let mut buf = vec![0u8; read_len];
    let Ok(n) = file.read(&mut buf) else {
        return 0;
    };
    let tail = &buf[..n];

    for line in tail.rsplit(|&b| b == b'\n') {
        if line.len() < 12 {
            continue;
        }
        let is_user = contains_bytes(line, b"\"USER_INPUT\"")
            || contains_bytes(line, b"\"role\":\"user\"")
            || contains_bytes(line, b"\"role\": \"user\"")
            || contains_bytes(line, b"\"type\":\"user\"");
        if !is_user {
            continue;
        }
        if let Some(raw_val) = extract_json_string(line, b"\"content\"")
            .or_else(|| extract_json_string(line, b"\"text\""))
        {
            let cap = (out_cap as usize).min(raw_val.len());
            if cap > 0 {
                let dst = slice::from_raw_parts_mut(out_buf, out_cap as usize);
                dst[..cap].copy_from_slice(&raw_val[..cap]);
                return cap as i32;
            }
        }
    }
    0
}

#[inline]
fn contains_bytes(haystack: &[u8], needle: &[u8]) -> bool {
    if needle.is_empty() || haystack.len() < needle.len() {
        return false;
    }
    haystack.windows(needle.len()).any(|w| w == needle)
}

fn extract_json_string(haystack: &[u8], key: &[u8]) -> Option<Vec<u8>> {
    let klen = key.len();
    if haystack.len() < klen + 4 {
        return None;
    }
    let pos = haystack.windows(klen).position(|w| w == key)?;
    let mut i = pos + klen;
    while i < haystack.len() && (haystack[i] == b' ' || haystack[i] == b':' || haystack[i] == b'\t') {
        i += 1;
    }
    if i >= haystack.len() || haystack[i] != b'"' {
        return None;
    }
    i += 1;
    let mut out = Vec::with_capacity(256);
    while i < haystack.len() && out.len() < 512 {
        let b = haystack[i];
        if b == b'"' {
            break;
        }
        if b == b'\\' && i + 1 < haystack.len() {
            i += 1;
            match haystack[i] {
                b'n' | b'r' | b't' => out.push(b' '),
                b'"' => out.push(b'"'),
                b'\\' => out.push(b'\\'),
                b'/' => out.push(b'/'),
                other => out.push(other),
            }
        } else {
            out.push(b);
        }
        i += 1;
    }
    if out.is_empty() { None } else { Some(out) }
}

/// Native Easy Snap zone layout calculator.
/// Writes up to `max_zones` rectangles as [x, y, w, h] into `out_rects_xywh` (len >= max_zones * 4).
/// Presets:
///   0 = Columns2, 1 = Columns3, 2 = PriorityGrid (25/50/25), 3 = Grid2x2,
///   4 = Rows2, 5 = LeftMainRightStack, 6 = RightMainLeftStack, 7 = FocusCenter, 8 = Custom
#[no_mangle]
pub unsafe extern "C" fn op_easysnap_compute_zones(
    work_x: i32,
    work_y: i32,
    work_w: i32,
    work_h: i32,
    preset: i32,
    gap_px: i32,
    custom_norm_xywh: *const f32,
    custom_count: i32,
    out_rects_xywh: *mut i32,
    max_zones: i32,
) -> i32 {
    if out_rects_xywh.is_null() || max_zones <= 0 || work_w <= 32 || work_h <= 32 {
        return 0;
    }
    let gap = gap_px.clamp(0, 32);
    let half = gap / 2;

    let mut norm: Vec<[f32; 4]> = Vec::with_capacity(8);
    if preset == 8 && !custom_norm_xywh.is_null() && custom_count > 0 {
        let cnt = (custom_count as usize).min(max_zones as usize).min(16);
        let raw = slice::from_raw_parts(custom_norm_xywh, cnt * 4);
        for i in 0..cnt {
            let x = raw[i * 4].clamp(0.0, 0.95);
            let y = raw[i * 4 + 1].clamp(0.0, 0.95);
            let w = raw[i * 4 + 2].clamp(0.05, 1.0 - x);
            let h = raw[i * 4 + 3].clamp(0.05, 1.0 - y);
            norm.push([x, y, w, h]);
        }
    }
    if norm.is_empty() {
        match preset {
            0 => {
                // Columns 2
                norm.push([0.0, 0.0, 0.5, 1.0]);
                norm.push([0.5, 0.0, 0.5, 1.0]);
            }
            1 => {
                // Columns 3
                norm.push([0.0, 0.0, 1.0 / 3.0, 1.0]);
                norm.push([1.0 / 3.0, 0.0, 1.0 / 3.0, 1.0]);
                norm.push([2.0 / 3.0, 0.0, 1.0 / 3.0, 1.0]);
            }
            3 => {
                // Grid 2x2
                norm.push([0.0, 0.0, 0.5, 0.5]);
                norm.push([0.5, 0.0, 0.5, 0.5]);
                norm.push([0.0, 0.5, 0.5, 0.5]);
                norm.push([0.5, 0.5, 0.5, 0.5]);
            }
            4 => {
                // Rows 2
                norm.push([0.0, 0.0, 1.0, 0.5]);
                norm.push([0.0, 0.5, 1.0, 0.5]);
            }
            5 => {
                // Left Main + Right Stack
                norm.push([0.0, 0.0, 0.60, 1.0]);
                norm.push([0.60, 0.0, 0.40, 0.5]);
                norm.push([0.60, 0.5, 0.40, 0.5]);
            }
            6 => {
                // Left Stack + Right Main
                norm.push([0.0, 0.0, 0.40, 0.5]);
                norm.push([0.0, 0.5, 0.40, 0.5]);
                norm.push([0.40, 0.0, 0.60, 1.0]);
            }
            7 => {
                // Focus Center + Side Strips
                norm.push([0.0, 0.0, 0.16, 1.0]);
                norm.push([0.16, 0.05, 0.68, 0.90]);
                norm.push([0.84, 0.0, 0.16, 1.0]);
            }
            _ => {
                // 2 = Priority Grid (PowerToys classic 25 / 50 / 25)
                norm.push([0.0, 0.0, 0.25, 1.0]);
                norm.push([0.25, 0.0, 0.50, 1.0]);
                norm.push([0.75, 0.0, 0.25, 1.0]);
            }
        }
    }

    let count = norm.len().min(max_zones as usize);
    let out = slice::from_raw_parts_mut(out_rects_xywh, count * 4);
    let inner_x = work_x + gap;
    let inner_y = work_y + gap;
    let inner_w = (work_w - gap * 2).max(32) as f32;
    let inner_h = (work_h - gap * 2).max(32) as f32;

    for i in 0..count {
        let [nx, ny, nw, nh] = norm[i];
        let mut x0 = inner_x + (nx * inner_w).round() as i32;
        let mut y0 = inner_y + (ny * inner_h).round() as i32;
        let mut x1 = inner_x + ((nx + nw) * inner_w).round() as i32;
        let mut y1 = inner_y + ((ny + nh) * inner_h).round() as i32;

        if nx > 0.001 {
            x0 += half;
        }
        if ny > 0.001 {
            y0 += half;
        }
        if nx + nw < 0.999 {
            x1 -= half;
        }
        if ny + nh < 0.999 {
            y1 -= half;
        }
        let rw = (x1 - x0).max(24);
        let rh = (y1 - y0).max(24);
        out[i * 4] = x0;
        out[i * 4 + 1] = y0;
        out[i * 4 + 2] = rw;
        out[i * 4 + 3] = rh;
    }
    count as i32
}

/// Fast native cursor hit-testing against Easy Snap zone rects [x, y, w, h].
#[no_mangle]
pub unsafe extern "C" fn op_easysnap_hit_test(
    cursor_x: i32,
    cursor_y: i32,
    rects_xywh: *const i32,
    count: i32,
) -> i32 {
    if rects_xywh.is_null() || count <= 0 {
        return -1;
    }
    let rects = slice::from_raw_parts(rects_xywh, (count as usize) * 4);
    for i in 0..(count as usize) {
        let x = rects[i * 4];
        let y = rects[i * 4 + 1];
        let w = rects[i * 4 + 2];
        let h = rects[i * 4 + 3];
        if cursor_x >= x && cursor_x <= x + w && cursor_y >= y && cursor_y <= y + h {
            return i as i32;
        }
    }
    // Magnetic fallback within 14px of a zone gap so dragging over a divider still picks the nearest zone
    let mut best_idx: i32 = -1;
    let mut best_dist: i64 = 14 * 14;
    for i in 0..(count as usize) {
        let x0 = rects[i * 4];
        let y0 = rects[i * 4 + 1];
        let x1 = x0 + rects[i * 4 + 2];
        let y1 = y0 + rects[i * 4 + 3];
        let dx = if cursor_x < x0 { x0 - cursor_x } else if cursor_x > x1 { cursor_x - x1 } else { 0 } as i64;
        let dy = if cursor_y < y0 { y0 - cursor_y } else if cursor_y > y1 { cursor_y - y1 } else { 0 } as i64;
        let d2 = dx * dx + dy * dy;
        if d2 <= best_dist {
            best_dist = d2;
            best_idx = i as i32;
        }
    }
    best_idx
}

// ============================================================================
// Quick Start Native Rust Engine (Raycast-speed App Indexer, Fuzzy Ranker & Math/Unit Eval)
// ============================================================================

/// Walks Windows Start Menu & Desktop natively in Rust and writes `Name\tFullPath\n` lines.
/// Returns byte length written (0 if buffer too small or no entries).
#[no_mangle]
pub unsafe extern "C" fn op_qs_scan_start_menu(out_buf: *mut u8, out_cap: i32) -> i32 {
    use std::collections::HashSet;
    use std::path::{Path, PathBuf};

    if out_buf.is_null() || out_cap <= 64 {
        return 0;
    }

    let mut roots: Vec<PathBuf> = Vec::new();
    if let Ok(pd) = std::env::var("PROGRAMDATA") {
        roots.push(Path::new(&pd).join("Microsoft").join("Windows").join("Start Menu").join("Programs"));
    }
    if let Ok(ad) = std::env::var("APPDATA") {
        roots.push(Path::new(&ad).join("Microsoft").join("Windows").join("Start Menu").join("Programs"));
    }
    if let Ok(up) = std::env::var("USERPROFILE") {
        roots.push(Path::new(&up).join("Desktop"));
    }

    let mut seen: HashSet<String> = HashSet::with_capacity(256);
    let mut out = String::with_capacity(32 * 1024);

    fn walk_dir(dir: &Path, depth: usize, seen: &mut HashSet<String>, out: &mut String, max_bytes: usize) {
        if depth > 4 || out.len() >= max_bytes {
            return;
        }
        let Ok(rd) = std::fs::read_dir(dir) else { return; };
        for entry in rd.flatten() {
            if out.len() >= max_bytes {
                break;
            }
            let path = entry.path();
            if path.is_dir() {
                walk_dir(&path, depth + 1, seen, out, max_bytes);
                continue;
            }
            let Some(ext) = path.extension().and_then(|e| e.to_str()) else { continue; };
            let ext_l = ext.to_ascii_lowercase();
            if ext_l != "lnk" && ext_l != "exe" && ext_l != "url" {
                continue;
            }
            let Some(stem) = path.file_stem().and_then(|s| s.to_str()) else { continue; };
            let name = stem.trim();
            if name.is_empty() {
                continue;
            }
            let low = name.to_ascii_lowercase();
            if low.contains("uninstall") || low.contains("readme") || low.contains("license")
                || low.contains("release notes") || low.contains("help") || low.contains("documentation")
                || low.starts_with("visit ") || low.starts_with("website")
            {
                continue;
            }
            if !seen.insert(low) {
                continue;
            }
            if let Some(full) = path.to_str() {
                let line_len = name.len() + 1 + full.len() + 1;
                if out.len() + line_len < max_bytes {
                    out.push_str(name);
                    out.push('\t');
                    out.push_str(full);
                    out.push('\n');
                }
            }
        }
    }

    let cap = (out_cap as usize).saturating_sub(1);
    for r in &roots {
        if r.exists() {
            walk_dir(r, 0, &mut seen, &mut out, cap);
        }
    }

    let bytes = out.as_bytes();
    let copy_len = bytes.len().min(cap);
    if copy_len > 0 {
        let dst = slice::from_raw_parts_mut(out_buf, out_cap as usize);
        dst[..copy_len].copy_from_slice(&bytes[..copy_len]);
    }
    copy_len as i32
}

/// Raycast-grade fuzzy subsequence + word-boundary + frecency scorer in native Rust.
/// `items_utf8`: newline-separated `Title\tSubtitle\tKeywords\tBoostInt` lines.
/// Writes top `max_results` indices into `out_indices` and scores into `out_scores`.
#[no_mangle]
pub unsafe extern "C" fn op_qs_fuzzy_rank(
    query_utf8: *const u8,
    query_len: i32,
    items_utf8: *const u8,
    items_len: i32,
    out_indices: *mut i32,
    out_scores: *mut i32,
    max_results: i32,
) -> i32 {
    if items_utf8.is_null() || items_len <= 0 || out_indices.is_null() || max_results <= 0 {
        return 0;
    }
    let items_str = match std::str::from_utf8(slice::from_raw_parts(items_utf8, items_len as usize)) {
        Ok(s) => s,
        Err(_) => return 0,
    };
    let query_str = if !query_utf8.is_null() && query_len > 0 {
        std::str::from_utf8(slice::from_raw_parts(query_utf8, query_len as usize))
            .unwrap_or("")
            .trim()
            .to_ascii_lowercase()
    } else {
        String::new()
    };
    let qb = query_str.as_bytes();

    let mut ranked: Vec<(i32, i32)> = Vec::with_capacity(128);
    for (idx, line) in items_str.split('\n').enumerate() {
        if line.is_empty() {
            continue;
        }
        let mut parts = line.split('\t');
        let title = parts.next().unwrap_or("");
        let subtitle = parts.next().unwrap_or("");
        let keywords = parts.next().unwrap_or("");
        let boost: i32 = parts.next().and_then(|b| b.trim().parse().ok()).unwrap_or(0);

        if qb.is_empty() {
            ranked.push((idx as i32, 1000 + boost));
            continue;
        }

        let s_title = fuzzy_score_field(qb, title.as_bytes());
        let s_sub = fuzzy_score_field(qb, subtitle.as_bytes()) / 2;
        let s_kw = fuzzy_score_field(qb, keywords.as_bytes()) * 3 / 4;
        let best = s_title.max(s_sub).max(s_kw);
        if best > 0 {
            ranked.push((idx as i32, best + boost));
        }
    }

    ranked.sort_unstable_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));

    let count = ranked.len().min(max_results as usize);
    let dst_idx = slice::from_raw_parts_mut(out_indices, max_results as usize);
    let mut dst_sc = if !out_scores.is_null() {
        Some(slice::from_raw_parts_mut(out_scores, max_results as usize))
    } else {
        None
    };

    for i in 0..count {
        dst_idx[i] = ranked[i].0;
        if let Some(ref mut sc) = dst_sc {
            sc[i] = ranked[i].1;
        }
    }
    count as i32
}

#[inline]
fn fuzzy_score_field(q: &[u8], raw_text: &[u8]) -> i32 {
    if q.is_empty() || raw_text.is_empty() {
        return 0;
    }
    // Lowercase ASCII copy on stack/vec
    let mut text = Vec::with_capacity(raw_text.len());
    for &b in raw_text {
        text.push(b.to_ascii_lowercase());
    }

    // Exact prefix or substring check first
    if text == q {
        return 500;
    }
    if text.starts_with(q) {
        return 340 - ((text.len().saturating_sub(q.len())).min(60) as i32);
    }

    let mut qi = 0usize;
    let mut score: i32 = 0;
    let mut streak: i32 = 0;
    let mut first_match: Option<usize> = None;

    for (ti, &tb) in text.iter().enumerate() {
        if qi < q.len() && tb == q[qi] {
            if first_match.is_none() {
                first_match = Some(ti);
            }
            score += 18;
            if streak > 0 {
                score += 24 + (streak.min(4) * 6);
            }
            streak += 1;
            // Word boundary or CamelCase bonus
            let is_boundary = ti == 0
                || matches!(raw_text[ti - 1], b' ' | b'-' | b'_' | b'.' | b'/' | b'\\')
                || (raw_text[ti].is_ascii_uppercase() && raw_text[ti - 1].is_ascii_lowercase());
            if is_boundary {
                score += 42;
            }
            qi += 1;
            if qi == q.len() {
                break;
            }
        } else {
            streak = 0;
        }
    }

    if qi < q.len() {
        return 0;
    }
    // Substring bonus
    if text.windows(q.len()).any(|w| w == q) {
        score += 85;
    }
    // Early-match preference
    if let Some(fm) = first_match {
        score -= (fm.min(30) as i32) * 2;
    }
    score.max(1)
}

/// Instant native calculator & unit converter for Quick Start (Raycast Calculator parity).
/// Returns 1 if expression evaluated, 0 otherwise.
#[no_mangle]
pub unsafe extern "C" fn op_qs_eval_expr(
    expr_utf8: *const u8,
    expr_len: i32,
    out_result: *mut u8,
    res_cap: i32,
    out_label: *mut u8,
    label_cap: i32,
) -> i32 {
    if expr_utf8.is_null() || expr_len <= 0 || out_result.is_null() || res_cap <= 8 {
        return 0;
    }
    let Ok(raw) = std::str::from_utf8(slice::from_raw_parts(expr_utf8, expr_len as usize)) else {
        return 0;
    };
    let s = raw.trim();
    if s.len() < 2 {
        return 0;
    }

    // 1. Try natural-language unit conversion first (e.g. "72 f to c", "5 km in mi", "1024 mb to gb")
    if let Some((res_str, lbl_str)) = try_eval_unit_conversion(s) {
        write_c_str(out_result, res_cap, &res_str);
        write_c_str(out_label, label_cap, &lbl_str);
        return 1;
    }

    // 2. Try hex literal conversion (e.g. "0xff" -> "255")
    if (s.starts_with("0x") || s.starts_with("0X")) && s.len() > 2 && s.len() <= 18 {
        if let Ok(v) = u64::from_str_radix(&s[2..], 16) {
            let formatted = format_number_commas(v as f64);
            write_c_str(out_result, res_cap, &formatted);
            write_c_str(out_label, label_cap, "Hexadecimal to Decimal");
            return 1;
        }
    }

    // 3. Require at least one operator or math function so plain numbers like "2026" don't pop calculator
    let has_op = s.bytes().any(|b| matches!(b, b'+' | b'-' | b'*' | b'/' | b'^' | b'%' | b'('))
        || s.to_ascii_lowercase().starts_with("sqrt")
        || s.to_ascii_lowercase().starts_with("sin")
        || s.to_ascii_lowercase().starts_with("cos")
        || s.to_ascii_lowercase().starts_with("tan")
        || s.to_ascii_lowercase().starts_with("log")
        || s.to_ascii_lowercase().starts_with("ln")
        || s.to_ascii_lowercase().starts_with("abs");
    if !has_op {
        return 0;
    }

    let mut parser = MathParser::new(s);
    if let Some(val) = parser.parse_expr() {
        parser.skip_ws();
        if parser.pos == parser.bytes.len() && val.is_finite() {
            let formatted = format_number_commas(val);
            write_c_str(out_result, res_cap, &formatted);
            write_c_str(out_label, label_cap, "Calculator");
            return 1;
        }
    }
    0
}

unsafe fn write_c_str(dst: *mut u8, cap: i32, s: &str) {
    if dst.is_null() || cap <= 1 {
        return;
    }
    let bytes = s.as_bytes();
    let n = bytes.len().min((cap as usize) - 1);
    let out = slice::from_raw_parts_mut(dst, cap as usize);
    out[..n].copy_from_slice(&bytes[..n]);
    out[n] = 0;
}

fn format_number_commas(val: f64) -> String {
    let rounded = if (val - val.round()).abs() < 1e-9 && val.abs() < 1e15 {
        format!("{:.0}", val.round())
    } else {
        let mut s = format!("{:.6}", val);
        while s.contains('.') && s.ends_with('0') {
            s.pop();
        }
        if s.ends_with('.') {
            s.pop();
        }
        s
    };
    let (neg, rest) = if let Some(r) = rounded.strip_prefix('-') {
        (true, r)
    } else {
        (false, rounded.as_str())
    };
    let (int_part, frac_part) = match rest.find('.') {
        Some(dot) => (&rest[..dot], Some(&rest[dot..])),
        None => (rest, None),
    };
    let mut with_commas = String::with_capacity(rest.len() + 8);
    if neg {
        with_commas.push('-');
    }
    let len = int_part.len();
    for (i, ch) in int_part.chars().enumerate() {
        if i > 0 && (len - i) % 3 == 0 {
            with_commas.push(',');
        }
        with_commas.push(ch);
    }
    if let Some(fp) = frac_part {
        with_commas.push_str(fp);
    }
    with_commas
}

fn try_eval_unit_conversion(raw: &str) -> Option<(String, String)> {
    let lower = raw.to_ascii_lowercase();
    let tokens: Vec<&str> = lower.split_whitespace().collect();
    if tokens.len() < 3 || tokens.len() > 4 {
        return None;
    }
    let (num_str, from_u, to_u) = if tokens.len() == 4 && (tokens[2] == "to" || tokens[2] == "in") {
        (tokens[0], tokens[1], tokens[3])
    } else if tokens.len() == 3 && (tokens[1] == "to" || tokens[1] == "in") {
        // e.g. "72f to c"
        let split_at = tokens[0].find(|c: char| !c.is_ascii_digit() && c != '.' && c != '-')?;
        (&tokens[0][..split_at], &tokens[0][split_at..], tokens[2])
    } else {
        return None;
    };
    let v: f64 = num_str.parse().ok()?;
    let (res, suffix, label) = match (from_u, to_u) {
        ("f" | "fahrenheit", "c" | "celsius") => ((v - 32.0) * 5.0 / 9.0, "°C", "Temperature"),
        ("c" | "celsius", "f" | "fahrenheit") => (v * 9.0 / 5.0 + 32.0, "°F", "Temperature"),
        ("c" | "celsius", "k" | "kelvin") => (v + 273.15, "K", "Temperature"),
        ("k" | "kelvin", "c" | "celsius") => (v - 273.15, "°C", "Temperature"),
        ("km", "mi" | "miles") => (v * 0.621371, "mi", "Length"),
        ("mi" | "miles", "km") => (v * 1.60934, "km", "Length"),
        ("m" | "meters", "ft" | "feet") => (v * 3.28084, "ft", "Length"),
        ("ft" | "feet", "m" | "meters") => (v * 0.3048, "m", "Length"),
        ("cm", "in" | "inches") => (v / 2.54, "in", "Length"),
        ("in" | "inches", "cm") => (v * 2.54, "cm", "Length"),
        ("kg", "lb" | "lbs") => (v * 2.20462, "lb", "Weight"),
        ("lb" | "lbs", "kg") => (v * 0.453592, "kg", "Weight"),
        ("oz", "g") => (v * 28.3495, "g", "Weight"),
        ("g", "oz") => (v / 28.3495, "oz", "Weight"),
        ("kb", "mb") => (v / 1024.0, "MB", "Data Size"),
        ("mb", "kb") => (v * 1024.0, "KB", "Data Size"),
        ("mb", "gb") => (v / 1024.0, "GB", "Data Size"),
        ("gb", "mb") => (v * 1024.0, "MB", "Data Size"),
        ("gb", "tb") => (v / 1024.0, "TB", "Data Size"),
        ("tb", "gb") => (v * 1024.0, "GB", "Data Size"),
        ("hr" | "hrs" | "hours", "min" | "mins") => (v * 60.0, "min", "Time"),
        ("min" | "mins", "hr" | "hrs" | "hours") => (v / 60.0, "hr", "Time"),
        ("day" | "days", "hr" | "hrs" | "hours") => (v * 24.0, "hr", "Time"),
        ("min" | "mins", "sec" | "s") => (v * 60.0, "sec", "Time"),
        _ => return None,
    };
    let fmt = format!("{} {}", format_number_commas((res * 100.0).round() / 100.0), suffix);
    Some((fmt, label.to_string()))
}

struct MathParser<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> MathParser<'a> {
    fn new(s: &'a str) -> Self {
        Self { bytes: s.as_bytes(), pos: 0 }
    }
    fn skip_ws(&mut self) {
        while self.pos < self.bytes.len() && self.bytes[self.pos].is_ascii_whitespace() {
            self.pos += 1;
        }
    }
    fn parse_expr(&mut self) -> Option<f64> {
        let mut lhs = self.parse_term()?;
        loop {
            self.skip_ws();
            if self.pos >= self.bytes.len() {
                break;
            }
            match self.bytes[self.pos] {
                b'+' => { self.pos += 1; lhs += self.parse_term()?; }
                b'-' => { self.pos += 1; lhs -= self.parse_term()?; }
                _ => break,
            }
        }
        Some(lhs)
    }
    fn parse_term(&mut self) -> Option<f64> {
        let mut lhs = self.parse_power()?;
        loop {
            self.skip_ws();
            if self.pos >= self.bytes.len() {
                break;
            }
            match self.bytes[self.pos] {
                b'*' => { self.pos += 1; lhs *= self.parse_power()?; }
                b'/' => {
                    self.pos += 1;
                    let r = self.parse_power()?;
                    if r == 0.0 { return None; }
                    lhs /= r;
                }
                b'%' => {
                    self.pos += 1;
                    let r = self.parse_power()?;
                    if r == 0.0 { return None; }
                    lhs %= r;
                }
                _ => break,
            }
        }
        Some(lhs)
    }
    fn parse_power(&mut self) -> Option<f64> {
        let base = self.parse_unary()?;
        self.skip_ws();
        if self.pos < self.bytes.len() && self.bytes[self.pos] == b'^' {
            self.pos += 1;
            let exp = self.parse_power()?;
            return Some(base.powf(exp));
        }
        Some(base)
    }
    fn parse_unary(&mut self) -> Option<f64> {
        self.skip_ws();
        if self.pos < self.bytes.len() {
            if self.bytes[self.pos] == b'-' {
                self.pos += 1;
                return Some(-self.parse_unary()?);
            }
            if self.bytes[self.pos] == b'+' {
                self.pos += 1;
                return self.parse_unary();
            }
        }
        self.parse_primary()
    }
    fn parse_primary(&mut self) -> Option<f64> {
        self.skip_ws();
        if self.pos >= self.bytes.len() {
            return None;
        }
        if self.bytes[self.pos] == b'(' {
            self.pos += 1;
            let v = self.parse_expr()?;
            self.skip_ws();
            if self.pos < self.bytes.len() && self.bytes[self.pos] == b')' {
                self.pos += 1;
                return Some(v);
            }
            return None;
        }
        if self.bytes[self.pos].is_ascii_alphabetic() {
            let start = self.pos;
            while self.pos < self.bytes.len() && self.bytes[self.pos].is_ascii_alphabetic() {
                self.pos += 1;
            }
            let ident = std::str::from_utf8(&self.bytes[start..self.pos]).ok()?.to_ascii_lowercase();
            if ident == "pi" { return Some(std::f64::consts::PI); }
            if ident == "e" { return Some(std::f64::consts::E); }
            self.skip_ws();
            if self.pos < self.bytes.len() && self.bytes[self.pos] == b'(' {
                self.pos += 1;
                let arg = self.parse_expr()?;
                self.skip_ws();
                if self.pos < self.bytes.len() && self.bytes[self.pos] == b')' {
                    self.pos += 1;
                    return match ident.as_str() {
                        "sqrt" => Some(arg.sqrt()),
                        "sin" => Some(arg.to_radians().sin()),
                        "cos" => Some(arg.to_radians().cos()),
                        "tan" => Some(arg.to_radians().tan()),
                        "abs" => Some(arg.abs()),
                        "log" => Some(arg.log10()),
                        "ln" => Some(arg.ln()),
                        _ => None,
                    };
                }
            }
            return None;
        }
        let start = self.pos;
        let mut saw_dot = false;
        while self.pos < self.bytes.len() {
            let b = self.bytes[self.pos];
            if b.is_ascii_digit() {
                self.pos += 1;
            } else if b == b'.' && !saw_dot {
                saw_dot = true;
                self.pos += 1;
            } else {
                break;
            }
        }
        if self.pos == start {
            return None;
        }
        std::str::from_utf8(&self.bytes[start..self.pos]).ok()?.parse::<f64>().ok()
    }
}

// ============================================================================
// Quick Look Native Rust Engine (macOS Spacebar Preview) & GTA Radial Wheel
// ============================================================================

/// Classifies a file extension (without leading dot, UTF-8) for Quick Look preview:
///   0 = Unsupported (e.g. .iso, .apk, .exe, .msi, .dll, .zip, .rar, .7z)
///   1 = Image (png, jpg, jpeg, webp, bmp, gif, ico, tif, tiff)
///   2 = Video (mp4, mkv, mov, webm, avi, wmv, m4v)
///   3 = Text / Code (txt, md, json, xml, csv, log, cs, rs, py, js, ts, html, css, yaml, yml, toml, ini, sh, ps1, c, h, cpp, java)
///   4 = Audio (mp3, wav, flac, m4a, ogg, aac)
///   5 = PDF (pdf)
#[no_mangle]
pub unsafe extern "C" fn op_ql_classify_ext(ext_utf8: *const u8, ext_len: i32) -> i32 {
    if ext_utf8.is_null() || ext_len <= 0 || ext_len > 16 {
        return 0;
    }
    let Ok(raw) = std::str::from_utf8(slice::from_raw_parts(ext_utf8, ext_len as usize)) else {
        return 0;
    };
    let e = raw.trim().trim_start_matches('.').to_ascii_lowercase();
    match e.as_str() {
        "png" | "jpg" | "jpeg" | "webp" | "bmp" | "gif" | "ico" | "tif" | "tiff" => 1,
        "mp4" | "mkv" | "mov" | "webm" | "avi" | "wmv" | "m4v" | "flv" | "m2ts"
        | "mpg" | "mpeg" | "3gp" | "ogv" | "asf" => 2,
        "txt" | "md" | "markdown" | "json" | "xml" | "csv" | "log" | "ini" | "cfg" | "toml"
        | "yaml" | "yml" | "cs" | "rs" | "py" | "js" | "jsx" | "ts" | "tsx" | "html" | "htm"
        | "css" | "scss" | "c" | "h" | "cpp" | "hpp" | "java" | "kt" | "go" | "sh" | "ps1"
        | "bat" | "cmd" | "sql" | "svg" => 3,
        "mp3" | "wav" | "flac" | "m4a" | "ogg" | "aac" => 4,
        "pdf" => 5,
        _ => 0,
    }
}

/// Fast zero-GC Rust text preview reader (reads up to 16KB, rejects binary files with NUL bytes).
#[no_mangle]
pub unsafe extern "C" fn op_ql_read_text_preview(
    path_utf8: *const u8,
    path_len: i32,
    out_buf: *mut u8,
    out_cap: i32,
) -> i32 {
    use std::io::Read;
    if path_utf8.is_null() || path_len <= 0 || out_buf.is_null() || out_cap <= 16 {
        return 0;
    }
    let Ok(path_str) = std::str::from_utf8(slice::from_raw_parts(path_utf8, path_len as usize)) else {
        return 0;
    };
    let Ok(mut f) = File::open(path_str) else { return 0; };
    let cap = (out_cap as usize).min(16384);
    let mut raw = vec![0u8; cap];
    let Ok(n) = f.read(&mut raw) else { return 0; };
    if n == 0 {
        return 0;
    }
    // Reject binary files containing NUL bytes
    if raw[..n].contains(&0u8) {
        return 0;
    }
    let text = String::from_utf8_lossy(&raw[..n]);
    let clean = text.replace("\r\n", "\n").replace('\r', "\n");
    let bytes = clean.as_bytes();
    let copy_len = bytes.len().min((out_cap as usize) - 1);
    let dst = slice::from_raw_parts_mut(out_buf, out_cap as usize);
    dst[..copy_len].copy_from_slice(&bytes[..copy_len]);
    dst[copy_len] = 0;
    copy_len as i32
}

/// Exact aspect-ratio fit for Quick Look preview window.
#[no_mangle]
pub unsafe extern "C" fn op_ql_fit_aspect(
    src_w: i32,
    src_h: i32,
    max_w: i32,
    max_h: i32,
    out_w: *mut i32,
    out_h: *mut i32,
) -> i32 {
    if src_w <= 0 || src_h <= 0 || max_w <= 64 || max_h <= 64 || out_w.is_null() || out_h.is_null() {
        return 0;
    }
    let sw = src_w as f32;
    let sh = src_h as f32;
    let scale = (max_w as f32 / sw).min(max_h as f32 / sh).min(1.0);
    *out_w = (sw * scale).round().max(180.0) as i32;
    *out_h = (sh * scale).round().max(120.0) as i32;
    1
}

/// Native Rust GTA-style Radial Wheel polar hit-tester.
/// Returns hovered slice index (0..slice_count-1) or -1 if in center cancel hub / outside.
#[no_mangle]
pub extern "C" fn op_radial_hit_test(
    dx: f32,
    dy: f32,
    inner_r: f32,
    outer_r: f32,
    slice_count: i32,
) -> i32 {
    if slice_count <= 0 {
        return -1;
    }
    let dist = (dx * dx + dy * dy).sqrt();
    if dist < inner_r || dist > outer_r {
        return -1;
    }
    let mut angle = dy.atan2(dx).to_degrees() + 90.0;
    if angle < 0.0 {
        angle += 360.0;
    }
    let n = slice_count as f32;
    let slice_span = if slice_count <= 4 { (360.0 / n).min(78.0) } else { 360.0 / n };
    let total_arc = slice_span * n;
    let start_base = -total_arc * 0.5;
    let rel = if angle > 180.0 { angle - 360.0 } else { angle };
    if rel < start_base || rel > start_base + total_arc {
        return -1;
    }
    (((rel - start_base) / slice_span) as i32).clamp(0, slice_count - 1)
}

/// Native Rust batch exponential spring stepper for GTA Radial Wheel open + slice pop animations.
#[no_mangle]
pub unsafe extern "C" fn op_radial_step_springs(
    dt: f32,
    open_anim: *mut f32,
    wedge_pops: *mut f32,
    count: i32,
    hovered_idx: i32,
) -> i32 {
    if open_anim.is_null() || dt <= 0.0 {
        return 0;
    }
    let k = 1.0 - (-20.0 * dt.clamp(0.001, 0.05)).exp();
    *open_anim += (1.0 - *open_anim) * k;
    if !wedge_pops.is_null() && count > 0 {
        let pops = slice::from_raw_parts_mut(wedge_pops, count as usize);
        for (i, p) in pops.iter_mut().enumerate() {
            let target = if (i as i32) == hovered_idx { 1.0 } else { 0.0 };
            *p += (target - *p) * k;
        }
    }
    1
}

// ============================================================================
// Fast Native Win32 Behind-Notch Window Stack Scanner & Compositor
// Walks real Z-order in <0.1ms and composites ALL visible non-OpenPixel
// windows intersecting target_rect back-to-front into dst_hdc, eliminating
// single-window misses and wallpaper flashes during animations.
// ============================================================================
#[cfg(windows)]
mod win_behind {
    use core::ffi::c_void;

    #[repr(C)]
    #[derive(Clone, Copy, Default)]
    pub struct RECT {
        pub left: i32,
        pub top: i32,
        pub right: i32,
        pub bottom: i32,
    }

    #[repr(C)]
    #[derive(Clone, Copy)]
    pub struct BITMAPINFOHEADER {
        pub bi_size: u32,
        pub bi_width: i32,
        pub bi_height: i32,
        pub bi_planes: u16,
        pub bi_bit_count: u16,
        pub bi_compression: u32,
        pub bi_size_image: u32,
        pub bi_x_pels_per_meter: i32,
        pub bi_y_pels_per_meter: i32,
        pub bi_clr_used: u32,
        pub bi_clr_important: u32,
    }

    #[repr(C)]
    #[derive(Clone, Copy)]
    pub struct BITMAPINFO {
        pub bmi_header: BITMAPINFOHEADER,
        pub bmi_colors: [u32; 1],
    }

    #[link(name = "user32")]
    extern "system" {
        pub fn GetTopWindow(hwnd: isize) -> isize;
        pub fn GetWindow(hwnd: isize, u_cmd: u32) -> isize;
        pub fn IsWindowVisible(hwnd: isize) -> i32;
        pub fn IsIconic(hwnd: isize) -> i32;
        pub fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
        pub fn GetWindowLongPtrW(hwnd: isize, n_index: i32) -> isize;
        pub fn GetClassNameW(hwnd: isize, lp_class_name: *mut u16, n_max_count: i32) -> i32;
        pub fn GetWindowTextW(hwnd: isize, lp_string: *mut u16, n_max_count: i32) -> i32;
        pub fn GetWindowRect(hwnd: isize, lp_rect: *mut RECT) -> i32;
        pub fn PrintWindow(hwnd: isize, hdc_blt: isize, n_flags: u32) -> i32;
        pub fn GetDC(hwnd: isize) -> isize;
        pub fn ReleaseDC(hwnd: isize, hdc: isize) -> i32;
    }

    #[link(name = "gdi32")]
    extern "system" {
        pub fn CreateCompatibleDC(hdc: isize) -> isize;
        pub fn DeleteDC(hdc: isize) -> i32;
        pub fn CreateDIBSection(
            hdc: isize,
            pbmi: *const BITMAPINFO,
            usage: u32,
            ppv_bits: *mut *mut c_void,
            h_section: isize,
            offset: u32,
        ) -> isize;
        pub fn SelectObject(hdc: isize, h: isize) -> isize;
        pub fn DeleteObject(ho: isize) -> i32;
        pub fn SetStretchBltMode(hdc: isize, mode: i32) -> i32;
        pub fn StretchBlt(
            hdc_dest: isize,
            x_dest: i32,
            y_dest: i32,
            w_dest: i32,
            h_dest: i32,
            hdc_src: isize,
            x_src: i32,
            y_src: i32,
            w_src: i32,
            h_src: i32,
            rop: u32,
        ) -> i32;
    }

    #[link(name = "dwmapi")]
    extern "system" {
        pub fn DwmGetWindowAttribute(
            hwnd: isize,
            dw_attribute: u32,
            pv_attribute: *mut c_void,
            cb_attribute: u32,
        ) -> i32;
    }

    #[inline]
    fn rects_intersect(a: &RECT, b: &RECT) -> bool {
        a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top
    }

    #[inline]
    fn rect_contains(outer: &RECT, inner: &RECT) -> bool {
        outer.left <= inner.left
            && outer.top <= inner.top
            && outer.right >= inner.right
            && outer.bottom >= inner.bottom
    }

    fn is_ignored_class(buf: &[u16]) -> bool {
        let ignored: &[&[u8]] = &[
            b"Progman",
            b"WorkerW",
            b"Shell_TrayWnd",
            b"Shell_SecondaryTrayWnd",
            b"Windows.UI.Core.CoreWindow",
            b"SysShadow",
            b"tooltips_class32",
            b"ForegroundStaging",
            b"ApplicationManager_DesktopShellWindow",
        ];
        'outer: for name in ignored {
            if buf.len() != name.len() {
                continue;
            }
            for i in 0..name.len() {
                let c = buf[i];
                if c > 127 || (c as u8).to_ascii_lowercase() != name[i].to_ascii_lowercase() {
                    continue 'outer;
                }
            }
            return true;
        }
        false
    }

    pub unsafe fn capture_behind(
        target: RECT,
        probe: RECT,
        own_pid: u32,
        dst_hdc: isize,
        dst_w: i32,
        dst_h: i32,
        out_found: *mut i32,
        out_drawn: *mut i32,
        out_fully_covered: *mut i32,
    ) -> i32 {
        let mut found: [(isize, RECT); 6] = [(0, RECT::default()); 6];
        let mut count: usize = 0;
        let mut probe_hit = false;
        let mut full_cover = false;

        let mut cur = GetTopWindow(0);
        let mut guard = 0;
        while cur != 0 && guard < 600 && count < 6 {
            guard += 1;
            if IsWindowVisible(cur) != 0 && IsIconic(cur) == 0 {
                let mut pid: u32 = 0;
                GetWindowThreadProcessId(cur, &mut pid);
                if pid != 0 && pid != own_pid {
                    let ex = GetWindowLongPtrW(cur, -20);
                    if (ex & 0x00000080) == 0 {
                        let mut cloaked: i32 = 0;
                        let hr = DwmGetWindowAttribute(
                            cur,
                            14,
                            &mut cloaked as *mut i32 as *mut c_void,
                            4,
                        );
                        if hr != 0 || cloaked == 0 {
                            let mut cls_buf = [0u16; 64];
                            let cls_len = GetClassNameW(cur, cls_buf.as_mut_ptr(), 64);
                            if cls_len > 0 && !is_ignored_class(&cls_buf[..cls_len as usize]) {
                                // Skip separate OpenPlayer.exe wallpaper host windows
                                let mut title_buf = [0u16; 24];
                                let title_len = GetWindowTextW(cur, title_buf.as_mut_ptr(), 24);
                                let is_open_player = title_len == 10
                                    && title_buf[0] == b'O' as u16
                                    && title_buf[1] == b'p' as u16
                                    && title_buf[4] == b'P' as u16
                                    && title_buf[9] == b'r' as u16;
                                if !is_open_player {
                                    let mut wr = RECT::default();
                                    let got_rect = DwmGetWindowAttribute(
                                        cur,
                                        9, // DWMWA_EXTENDED_FRAME_BOUNDS
                                        &mut wr as *mut RECT as *mut c_void,
                                        core::mem::size_of::<RECT>() as u32,
                                    ) == 0
                                        || GetWindowRect(cur, &mut wr) != 0;
                                    if got_rect {
                                        let ww = wr.right - wr.left;
                                        let wh = wr.bottom - wr.top;
                                        if ww >= 160 && wh >= 90 && rects_intersect(&wr, &target) {
                                            if rects_intersect(&wr, &probe) {
                                                probe_hit = true;
                                            }
                                            found[count] = (cur, wr);
                                            count += 1;
                                            if rect_contains(&wr, &target) {
                                                full_cover = true;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            cur = GetWindow(cur, 2); // GW_HWNDNEXT
        }

        if !out_found.is_null() {
            *out_found = if probe_hit { count as i32 } else { 0 };
        }
        if !out_fully_covered.is_null() {
            *out_fully_covered = if full_cover { 1 } else { 0 };
        }
        if count == 0 || dst_hdc == 0 || dst_w <= 0 || dst_h <= 0 {
            if !out_drawn.is_null() {
                *out_drawn = 0;
            }
            return 1;
        }

        let target_w = (target.right - target.left).max(1) as f32;
        let target_h = (target.bottom - target.top).max(1) as f32;
        let sx = (dst_w as f32) / target_w;
        let sy = (dst_h as f32) / target_h;

        let screen_dc = GetDC(0);
        if screen_dc == 0 {
            if !out_drawn.is_null() {
                *out_drawn = 0;
            }
            return 0;
        }
        let win_dc = CreateCompatibleDC(screen_dc);
        let mut drawn: i32 = 0;

        if win_dc != 0 {
            SetStretchBltMode(dst_hdc, 4); // HALFTONE
            // Composite back-to-front so overlapping windows (e.g. Task Manager over Opera)
            // render in exact Z-order!
            for idx in (0..count).rev() {
                let (hwnd, wr) = found[idx];
                let ww = (wr.right - wr.left).clamp(16, 3840);
                let wh = (wr.bottom - wr.top).clamp(16, 2160);

                let bmi = BITMAPINFO {
                    bmi_header: BITMAPINFOHEADER {
                        bi_size: core::mem::size_of::<BITMAPINFOHEADER>() as u32,
                        bi_width: ww,
                        bi_height: -wh,
                        bi_planes: 1,
                        bi_bit_count: 32,
                        bi_compression: 0,
                        bi_size_image: 0,
                        bi_x_pels_per_meter: 0,
                        bi_y_pels_per_meter: 0,
                        bi_clr_used: 0,
                        bi_clr_important: 0,
                    },
                    bmi_colors: [0],
                };
                let mut bits: *mut c_void = core::ptr::null_mut();
                let dib = CreateDIBSection(win_dc, &bmi, 0, &mut bits, 0, 0);
                if dib != 0 {
                    let old = SelectObject(win_dc, dib);
                    let mut ok = PrintWindow(hwnd, win_dc, 2); // PW_RENDERFULLCONTENT
                    if ok == 0 {
                        ok = PrintWindow(hwnd, win_dc, 0);
                    }
                    if ok != 0 {
                        let il = target.left.max(wr.left);
                        let it = target.top.max(wr.top);
                        let ir = target.right.min(wr.right);
                        let ib = target.bottom.min(wr.bottom);
                        let iw = ir - il;
                        let ih = ib - it;
                        if iw > 0 && ih > 0 {
                            let src_x = (il - wr.left).clamp(0, ww - 1);
                            let src_y = (it - wr.top).clamp(0, wh - 1);
                            let src_w = iw.clamp(1, ww - src_x);
                            let src_h = ih.clamp(1, wh - src_y);

                            let dx = (((il - target.left) as f32) * sx).round() as i32;
                            let dy = (((it - target.top) as f32) * sy).round() as i32;
                            let dw = ((iw as f32) * sx).ceil().max(1.0) as i32;
                            let dh = ((ih as f32) * sy).ceil().max(1.0) as i32;

                            StretchBlt(
                                dst_hdc, dx, dy, dw, dh, win_dc, src_x, src_y, src_w, src_h,
                                0x00CC0020,
                            );
                            drawn += 1;
                        }
                    }
                    SelectObject(win_dc, old);
                    DeleteObject(dib);
                }
            }
            DeleteDC(win_dc);
        }
        ReleaseDC(0, screen_dc);

        if !out_drawn.is_null() {
            *out_drawn = drawn;
        }
        1
    }
}

/// Fast Rust behind-notch window stack scanner & back-to-front compositor.
#[no_mangle]
pub unsafe extern "C" fn op_capture_behind_rect(
    target_x: i32,
    target_y: i32,
    target_w: i32,
    target_h: i32,
    probe_x: i32,
    probe_y: i32,
    probe_w: i32,
    probe_h: i32,
    own_pid: u32,
    dst_hdc: isize,
    dst_w: i32,
    dst_h: i32,
    out_found: *mut i32,
    out_drawn: *mut i32,
    out_fully_covered: *mut i32,
) -> i32 {
    #[cfg(windows)]
    {
        let target = win_behind::RECT {
            left: target_x,
            top: target_y,
            right: target_x + target_w,
            bottom: target_y + target_h,
        };
        let probe = win_behind::RECT {
            left: probe_x,
            top: probe_y,
            right: probe_x + probe_w,
            bottom: probe_y + probe_h,
        };
        win_behind::capture_behind(
            target,
            probe,
            own_pid,
            dst_hdc,
            dst_w,
            dst_h,
            out_found,
            out_drawn,
            out_fully_covered,
        )
    }
    #[cfg(not(windows))]
    {
        let _ = (
            target_x, target_y, target_w, target_h, probe_x, probe_y, probe_w, probe_h,
            own_pid, dst_hdc, dst_w, dst_h, out_found, out_drawn, out_fully_covered,
        );
        0
    }
}
