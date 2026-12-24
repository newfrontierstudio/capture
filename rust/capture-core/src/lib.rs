//! Capture core: stage 1 smooth-stroke curves, stage 2 HDR readback conversion,
//! stage 3 palette colour conversion, stage 4 stroke input filter + OCR selection.
//! Ported 1:1 from SmoothStroke.cs ApproximateAnchor/Curve (f32 math).
//! Called from the editor drawing path via P/Invoke; C# keeps a managed
//! fallback if this DLL is missing.

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Pt {
    pub x: f32,
    pub y: f32,
}

fn approximate_anchor(before: Pt, current: Pt, after: Pt, tolerance: f32) -> Pt {
    let ix = current.x - before.x;
    let iy = current.y - before.y;
    let ox = after.x - current.x;
    let oy = after.y - current.y;
    let incoming = (ix * ix + iy * iy).sqrt();
    let outgoing = (ox * ox + oy * oy).sqrt();
    if incoming < 0.001 || outgoing < 0.001 {
        return current;
    }
    let cosine = (ix * ox + iy * oy) / (incoming * outgoing);
    if cosine > 0.819152 || cosine < -0.965926 {
        return current;
    }
    let cx = after.x - before.x;
    let cy = after.y - before.y;
    let chord = cx * cx + cy * cy;
    if chord < 0.001 {
        return current;
    }
    let along = (((current.x - before.x) * cx + (current.y - before.y) * cy) / chord).clamp(0.0, 1.0);
    let mut dx = (before.x + cx * along - current.x) * 0.4;
    let mut dy = (before.y + cy * along - current.y) * 0.4;
    let length = (dx * dx + dy * dy).sqrt();
    let limit = tolerance.clamp(0.0, 16.0);
    if length > limit && length > 0.0 {
        dx *= limit / length;
        dy *= limit / length;
    }
    Pt { x: current.x + dx, y: current.y + dy }
}

fn control(origin: Pt, from: Pt, to: Pt, limit: f32, sign: f32) -> Pt {
    let mut x = (to.x - from.x) / 6.0;
    let mut y = (to.y - from.y) / 6.0;
    let length = (x * x + y * y).sqrt();
    if length > limit && length > 0.0 {
        x *= limit / length;
        y *= limit / length;
    }
    Pt { x: origin.x + sign * x, y: origin.y + sign * y }
}

/// Returns [start, c1, c2, end].
pub fn smooth_curve(a: Pt, b: Pt, c: Pt, d: Pt, keep_start: bool, keep_end: bool, tolerance: f32) -> [Pt; 4] {
    let start = if keep_start { b } else { approximate_anchor(a, b, c, tolerance) };
    let end = if keep_end { c } else { approximate_anchor(b, c, d, tolerance) };
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let limit = (dx * dx + dy * dy).sqrt() / 3.0;
    let c1 = if keep_start {
        Pt { x: start.x + dx / 3.0, y: start.y + dy / 3.0 }
    } else {
        control(start, a, c, limit, 1.0)
    };
    let c2 = if keep_end {
        Pt { x: end.x - dx / 3.0, y: end.y - dy / 3.0 }
    } else {
        control(end, b, d, limit, -1.0)
    };
    [start, c1, c2, end]
}

#[no_mangle]
pub extern "C" fn capture_core_version() -> u32 {
    5
}

/// out must point to 8 f32: start.x,start.y,c1.x,c1.y,c2.x,c2.y,end.x,end.y
/// Returns 1 on success, 0 on null out.
#[no_mangle]
pub extern "C" fn capture_smooth_curve(
    ax: f32, ay: f32, bx: f32, by: f32, cx: f32, cy: f32, dx: f32, dy: f32,
    keep_start: i32, keep_end: i32, tolerance: f32, out: *mut f32,
) -> i32 {
    if out.is_null() {
        return 0;
    }
    let seg = smooth_curve(
        Pt { x: ax, y: ay }, Pt { x: bx, y: by },
        Pt { x: cx, y: cy }, Pt { x: dx, y: dy },
        keep_start != 0, keep_end != 0, tolerance,
    );
    let vals = [seg[0].x, seg[0].y, seg[1].x, seg[1].y, seg[2].x, seg[2].y, seg[3].x, seg[3].y];
    unsafe {
        std::ptr::copy_nonoverlapping(vals.as_ptr(), out, 8);
    }
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pt(x: f32, y: f32) -> Pt { Pt { x, y } }

    #[test]
    fn abrupt_corner_approximated_within_tolerance() {
        // Mirrors SmoothStrokeTests approximation case: (0,0)->(40,0)->(40,40)
        let seg = smooth_curve(pt(0.0, 0.0), pt(0.0, 0.0), pt(40.0, 0.0), pt(40.0, 40.0), true, false, 2.25);
        let disp = ((seg[3].x - 40.0).powi(2) + seg[3].y.powi(2)).sqrt();
        assert!(disp > 1.0 && disp <= 2.251, "disp={disp}");
        assert_eq!(seg[0], pt(0.0, 0.0));
    }

    #[test]
    fn kept_ends_are_exact() {
        let seg = smooth_curve(pt(0.0, 0.0), pt(40.0, 0.0), pt(40.0, 40.0), pt(80.0, 40.0), true, true, 2.25);
        assert_eq!(seg[0], pt(40.0, 0.0));
        assert_eq!(seg[3], pt(40.0, 40.0));
        assert_eq!(seg[1].y, seg[0].y + (seg[3].y - seg[0].y) / 3.0);
    }

    #[test]
    fn straight_line_unchanged() {
        let seg = smooth_curve(pt(0.0, 0.0), pt(10.0, 0.0), pt(20.0, 0.0), pt(30.0, 0.0), false, false, 2.25);
        assert_eq!(seg[0], pt(10.0, 0.0));
        assert_eq!(seg[3], pt(20.0, 0.0));
        assert!(seg.iter().all(|p| p.y == 0.0 && p.x.is_finite()));
    }

    #[test]
    fn ffi_roundtrip_and_null() {
        let mut out = [0f32; 8];
        let rc = capture_smooth_curve(0.0, 0.0, 0.0, 0.0, 40.0, 0.0, 40.0, 40.0, 1, 0, 2.25, out.as_mut_ptr());
        assert_eq!(rc, 1);
        assert_eq!(out[0], 0.0);
        assert_eq!(capture_smooth_curve(0.0, 0.0, 0.0, 0.0, 1.0, 1.0, 2.0, 2.0, 1, 1, 2.25, std::ptr::null_mut()), 0);
        assert_eq!(capture_core_version(), 5);
    }
}

// ---- Rust stage 2: HdrDesktopCapture readback pixel conversion ----
// 1:1 port of HdrDesktopCapture.ToneMapRegion / CopyBgraRegion / ToSrgb.
// DXGI/D3D11 duplication stays in C# (Vortice); only the mapped staging
// readback conversion runs here, on the F9 capture path.

/// Exact IEEE-754 binary16 -> binary32 (matches BitConverter.UInt16BitsToHalf).
pub fn half_to_f32(raw: u16) -> f32 {
    let sign = ((raw >> 15) & 1) as u32;
    let exp = ((raw >> 10) & 0x1f) as i32;
    let frac = (raw & 0x3ff) as u32;
    let bits: u32 = if exp == 0 {
        if frac == 0 {
            sign << 31
        } else {
            // Subnormal: normalize.
            let mut e = -14i32;
            let mut f = frac;
            while f & 0x400 == 0 {
                f <<= 1;
                e -= 1;
            }
            f &= 0x3ff;
            (sign << 31) | (((e + 127) as u32) << 23) | (f << 13)
        }
    } else if exp == 31 {
        (sign << 31) | (0xff << 23) | (frac << 13)
    } else {
        (sign << 31) | (((exp - 15 + 127) as u32) << 23) | (frac << 13)
    };
    f32::from_bits(bits)
}

/// .NET Math.Max(float,float): NaN propagates (Rust f32::max ignores NaN).
fn dotnet_max(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() { f32::NAN } else if a >= b { a } else { b }
}

/// Port of HdrDesktopCapture.ToSrgb: Reinhard then sRGB encode.
/// NaN/Inf input maps to 0, matching the C# clamp of the converted value.
pub fn to_srgb(raw: u16) -> u8 {
    let linear = dotnet_max(0.0, half_to_f32(raw));
    let mapped = linear / (1.0 + linear);
    let srgb = if mapped <= 0.0031308 {
        12.92 * mapped
    } else {
        1.055 * mapped.powf(1.0 / 2.4) - 0.055
    };
    let v = (srgb * 255.0).round();
    if v.is_nan() { 0 } else { v.clamp(0.0, 255.0) as u8 }
}

/// Precomputed to_srgb for every binary16 value. The F9 path tone-maps a
/// full 3840x2160 frame; calling powf per channel (25M times) dominated the
/// capture latency, while a 64KiB table lookup is memory-bandwidth bound.
fn srgb_lut() -> &'static [u8; 65536] {
    static LUT: std::sync::OnceLock<Box<[u8; 65536]>> = std::sync::OnceLock::new();
    LUT.get_or_init(|| {
        let mut table = Box::new([0u8; 65536]);
        for (raw, entry) in table.iter_mut().enumerate() {
            *entry = to_srgb(raw as u16);
        }
        table
    })
}

/// FP16 RGBA staging rows -> BGRA bytes. Returns the maximum linear RGB
/// component (alpha ignored), with .NET Math.Max NaN semantics.
/// # Safety: src/dst must cover the addressed rows.
pub unsafe fn hdr_tonemap(
    src: *const u8, row_pitch: usize, offset_x: i32, offset_y: i32,
    width: i32, height: i32, dst: *mut u8, dst_stride: usize,
) -> f32 {
    // One row band. Maximum tracking uses raw half bits: for sign=0 values
    // the bit pattern orders like the value, negatives never beat the 0.0
    // start, and any NaN (exponent all ones, fraction non-zero) must
    // propagate like .NET Math.Max. This avoids 3 half_to_f32 per pixel.
    unsafe fn band(
        src: usize, row_pitch: usize, offset_x: i32, offset_y: i32,
        width: i32, y0: i32, y1: i32, dst: usize, dst_stride: usize,
        lut: &[u8; 65536],
    ) -> f32 {
        let mut max_raw: u16 = 0;
        let mut saw_nan = false;
        for y in y0..y1 {
            let srow = (src + ((offset_y + y) as usize) * row_pitch) as *const u16;
            let drow = (dst + (y as usize) * dst_stride) as *mut u8;
            for x in 0..width {
                let px = srow.add(((offset_x + x) as usize) * 4);
                let (r, g, b) = (*px, *px.add(1), *px.add(2));
                let d = drow.add((x as usize) * 4);
                *d = lut[b as usize];
                *d.add(1) = lut[g as usize];
                *d.add(2) = lut[r as usize];
                *d.add(3) = 255;
                for raw in [r, g, b] {
                    if raw & 0x7c00 == 0x7c00 && raw & 0x03ff != 0 {
                        saw_nan = true;
                    } else if raw & 0x8000 == 0 && raw > max_raw {
                        max_raw = raw;
                    }
                }
            }
        }
        if saw_nan { f32::NAN } else { half_to_f32(max_raw) }
    }

    let lut = srgb_lut();
    let pixels = width as i64 * height as i64;
    let threads = if pixels >= 1_000_000 {
        std::thread::available_parallelism().map(|n| n.get()).unwrap_or(1).min(8)
    } else {
        1
    };
    if threads <= 1 || height < threads as i32 {
        return band(src as usize, row_pitch, offset_x, offset_y, width, 0, height, dst as usize, dst_stride, lut);
    }
    // Full-frame F9 tone-mapping is the capture latency; split rows across
    // cores. Bands write disjoint dst rows and read disjoint src rows.
    let band_rows = (height + threads as i32 - 1) / threads as i32;
    let src_addr = src as usize;
    let dst_addr = dst as usize;
    std::thread::scope(|scope| {
        let mut handles = Vec::new();
        let mut y0 = 0;
        while y0 < height {
            let y1 = (y0 + band_rows).min(height);
            handles.push(scope.spawn(move || unsafe {
                band(src_addr, row_pitch, offset_x, offset_y, width, y0, y1, dst_addr, dst_stride, lut)
            }));
            y0 = y1;
        }
        let mut maximum = 0.0f32;
        for handle in handles {
            maximum = dotnet_max(maximum, handle.join().unwrap_or(f32::NAN));
        }
        maximum
    })
}

/// BGRA staging rows -> BGRA bytes with alpha forced opaque.
/// Returns true if any copied pixel has non-zero RGB (black-frame check).
/// # Safety: src/dst must cover the addressed rows.
pub unsafe fn bgra_copy(
    src: *const u8, row_pitch: usize, offset_x: i32, offset_y: i32,
    width: i32, height: i32, dst: *mut u8, dst_stride: usize,
) -> bool {
    let mut has_color = false;
    for y in 0..height {
        let srow = src.add(((offset_y + y) as usize) * row_pitch) as *const u32;
        let drow = dst.add((y as usize) * dst_stride) as *mut u32;
        for x in 0..width {
            let rgb = *srow.add((offset_x + x) as usize) & 0x00ff_ffff;
            has_color |= rgb != 0;
            *drow.add(x as usize) = rgb | 0xff00_0000;
        }
    }
    has_color
}

#[no_mangle]
pub extern "C" fn capture_hdr_tonemap(
    src: *const u8, row_pitch: u32, offset_x: i32, offset_y: i32,
    width: i32, height: i32, dst: *mut u8, dst_stride: i32, out_maximum: *mut f32,
) -> i32 {
    if src.is_null() || dst.is_null() || out_maximum.is_null() || width < 0 || height < 0 || dst_stride < 0 {
        return 0;
    }
    let maximum = unsafe {
        hdr_tonemap(src, row_pitch as usize, offset_x, offset_y, width, height, dst, dst_stride as usize)
    };
    unsafe { *out_maximum = maximum; }
    1
}

#[no_mangle]
pub extern "C" fn capture_bgra_copy(
    src: *const u8, row_pitch: u32, offset_x: i32, offset_y: i32,
    width: i32, height: i32, dst: *mut u8, dst_stride: i32, out_has_color: *mut i32,
) -> i32 {
    if src.is_null() || dst.is_null() || out_has_color.is_null() || width < 0 || height < 0 || dst_stride < 0 {
        return 0;
    }
    let has_color = unsafe {
        bgra_copy(src, row_pitch as usize, offset_x, offset_y, width, height, dst, dst_stride as usize)
    };
    unsafe { *out_has_color = has_color as i32; }
    1
}

#[cfg(test)]
mod hdr_tests {
    use super::*;

    // half encodings: 0=0x0000, 1=0x3c00, 0.5=0x3800, 2=0x4000, -1=0xbc00,
    // inf=0x7c00, nan=0x7e00, min subnormal=0x0001, max=0x7bff (65504)
    #[test]
    fn half_conversion_exact() {
        assert_eq!(half_to_f32(0x0000), 0.0);
        assert_eq!(half_to_f32(0x3c00), 1.0);
        assert_eq!(half_to_f32(0x3800), 0.5);
        assert_eq!(half_to_f32(0x4000), 2.0);
        assert_eq!(half_to_f32(0xbc00), -1.0);
        assert_eq!(half_to_f32(0x7bff), 65504.0);
        assert!(half_to_f32(0x7c00).is_infinite());
        assert!(half_to_f32(0x7e00).is_nan());
        assert_eq!(half_to_f32(0x0001), f32::powi(2.0, -24));
        assert_eq!(half_to_f32(0x03ff), 1023.0 * f32::powi(2.0, -24));
        assert_eq!(half_to_f32(0x0400), f32::powi(2.0, -14));
    }

    #[test]
    fn to_srgb_matches_curve() {
        assert_eq!(to_srgb(0x0000), 0);          // black
        assert_eq!(to_srgb(0xbc00), 0);          // negative clamps to 0
        assert_eq!(to_srgb(0x7e00), 0);          // NaN -> 0 (C# clamp)
        assert_eq!(to_srgb(0x7c00), 0);          // Inf -> NaN mapped -> 0
        // linear 1.0 -> mapped 0.5 -> sRGB 0.73536 -> 188 (round 187.5+)
        assert_eq!(to_srgb(0x3c00), 188);
        // linear 0.5 -> mapped 1/3 -> 1.055*(1/3)^(1/2.4)-0.055 = 0.6130 -> 156
        assert_eq!(to_srgb(0x3800), 156);
        // monotonic over a sweep of positive halves
        let mut prev = 0u8;
        for raw in (0x0000u16..=0x7bff).step_by(37) {
            let v = to_srgb(raw);
            assert!(v >= prev, "raw={raw:#x} v={v} prev={prev}");
            prev = v;
        }
        assert_eq!(to_srgb(0x7bff), 255);
    }

    #[test]
    fn srgb_lut_matches_to_srgb_for_every_half() {
        let lut = srgb_lut();
        for raw in 0..=u16::MAX {
            assert_eq!(lut[raw as usize], to_srgb(raw), "raw={raw:#06x}");
        }
    }

    #[test]
    fn tonemap_region_offsets_pitch_and_maximum() {
        // 3x2 source, pitch 3*8+8 padding; crop x=1..3,y=1..2 (2x1)
        let mut src = vec![0u16; 3 * 4 * 2 + 4];
        let pitch = 3 * 8 + 8; // bytes
        let set = |src: &mut Vec<u16>, x: usize, y: usize, px: [u16; 4]| {
            let base = y * (pitch / 2) + x * 4;
            src[base..base + 4].copy_from_slice(&px);
        };
        set(&mut src, 0, 0, [0x7bff, 0x7bff, 0x7bff, 0x3c00]); // outside crop: must not count
        set(&mut src, 1, 1, [0x3c00, 0x3800, 0x0000, 0x0000]); // R=1,G=.5,B=0
        set(&mut src, 2, 1, [0x0000, 0x0000, 0x4000, 0x3c00]); // B=2
        let mut dst = vec![0u8; 2 * 4 + 4];
        let maximum = unsafe {
            hdr_tonemap(src.as_ptr() as *const u8, pitch, 1, 1, 2, 1, dst.as_mut_ptr(), 12)
        };
        assert_eq!(maximum, 2.0);
        assert_eq!(&dst[0..4], &[0, 156, 188, 255]);       // B,G,R,A
        assert_eq!(dst[4], to_srgb(0x4000));
        assert_eq!(&dst[5..8], &[0, 0, 255]);
    }

    #[test]
    fn tonemap_black_and_nan_maximum() {
        let src = vec![0u16; 4];
        let mut dst = vec![9u8; 4];
        let maximum = unsafe { hdr_tonemap(src.as_ptr() as *const u8, 8, 0, 0, 1, 1, dst.as_mut_ptr(), 4) };
        assert_eq!(maximum, 0.0);
        assert_eq!(dst, vec![0, 0, 0, 255]);
        // NaN component propagates into maximum (.NET Math.Max), so the
        // C# black check (maximum < 0.00001) stays false like before.
        let src = vec![0x7e00u16, 0, 0, 0x3c00];
        let maximum = unsafe { hdr_tonemap(src.as_ptr() as *const u8, 8, 0, 0, 1, 1, dst.as_mut_ptr(), 4) };
        assert!(maximum.is_nan());
    }

    #[test]
    fn bgra_copy_black_detection_and_alpha() {
        // Mirrors CaptureSelfTest.CheckBgraFallback fixture.
        let mut source: [u32; 8] = [0x0000ff00, 0xff000000, 0, 0xffffffff, 5, 0, 0xff000000, 9];
        let mut dst = [0u32; 4];
        let has = unsafe {
            bgra_copy(source.as_ptr() as *const u8, 16, 1, 0, 2, 2, dst.as_mut_ptr() as *mut u8, 8)
        };
        assert!(!has);
        assert!(dst.iter().all(|p| *p == 0xff00_0000));
        source[6] = 0x0000_0001;
        let has = unsafe {
            bgra_copy(source.as_ptr() as *const u8, 16, 1, 0, 2, 2, dst.as_mut_ptr() as *mut u8, 8)
        };
        assert!(has);
        assert_eq!(dst[3], 0xff00_0001);
    }

    #[test]
    fn ffi_null_guards() {
        let mut m = 0f32;
        let mut c = 0i32;
        let mut dst = [0u8; 4];
        assert_eq!(capture_hdr_tonemap(std::ptr::null(), 8, 0, 0, 1, 1, dst.as_mut_ptr(), 4, &mut m), 0);
        assert_eq!(capture_bgra_copy(std::ptr::null(), 4, 0, 0, 1, 1, dst.as_mut_ptr(), 4, &mut c), 0);
        let src = [0u16; 4];
        assert_eq!(capture_hdr_tonemap(src.as_ptr() as *const u8, 8, 0, 0, 1, 1, dst.as_mut_ptr(), 4, &mut m), 1);
        assert_eq!(m, 0.0);
    }
}

#[cfg(test)]
mod stride_tests {
    use super::*;
    #[test]
    fn odd_dst_stride_and_wide_pitch() {
        // 2x2 FP16 white-ish, src pitch wider than width, dst stride 13 (not multiple of 4)
        let px = [0x3c00u16, 0x3c00, 0x3c00, 0x3c00];
        let mut src = vec![0u16; 64];
        for y in 0..2 { for x in 0..2 {
            let base = y * 16 + x * 4;
            src[base..base + 4].copy_from_slice(&px);
        } }
        let mut dst = vec![7u8; 13 * 2];
        let maximum = unsafe { hdr_tonemap(src.as_ptr() as *const u8, 32, 0, 0, 2, 2, dst.as_mut_ptr(), 13) };
        assert_eq!(maximum, 1.0);
        for y in 0..2 {
            assert_eq!(&dst[y * 13..y * 13 + 8], &[188, 188, 188, 255, 188, 188, 188, 255]);
            assert!(dst[y * 13 + 8..y * 13 + 13].iter().all(|b| *b == 7), "padding untouched");
        }
    }
}

// ---- Stage 3: palette colour conversion (24-bit) ----
pub fn hsv_to_rgb(h: f64, s: f64, v: f64) -> [u8; 3] {
    let h = ((h % 360.0) + 360.0) % 360.0;
    let s = s.clamp(0.0, 1.0); let v = v.clamp(0.0, 1.0);
    let c = v * s;
    let x = c * (1.0 - ((h / 60.0) % 2.0 - 1.0).abs());
    let m = v - c;
    let (r, g, b) = if h < 60.0 { (c, x, 0.0) } else if h < 120.0 { (x, c, 0.0) }
        else if h < 180.0 { (0.0, c, x) } else if h < 240.0 { (0.0, x, c) }
        else if h < 300.0 { (x, 0.0, c) } else { (c, 0.0, x) };
    let byte = |n: f64| ((n + m) * 255.0).round().clamp(0.0, 255.0) as u8;
    [byte(r), byte(g), byte(b)]
}
pub fn rgb_to_hsv(r: u8, g: u8, b: u8) -> [f64; 3] {
    let (r, g, b) = (r as f64 / 255.0, g as f64 / 255.0, b as f64 / 255.0);
    let max = r.max(g).max(b); let min = r.min(g).min(b); let d = max - min;
    let h = if d == 0.0 { 0.0 } else if max == r { 60.0 * (((g - b) / d) % 6.0) }
        else if max == g { 60.0 * ((b - r) / d + 2.0) } else { 60.0 * ((r - g) / d + 4.0) };
    [((h % 360.0) + 360.0) % 360.0, if max == 0.0 { 0.0 } else { d / max }, max]
}
pub fn parse_hex24(text: &[u8]) -> Option<[u8; 3]> {
    let text = if text.first() == Some(&b'#') { &text[1..] } else { text };
    if text.len() != 6 { return None; }
    let nib = |c: u8| match c { b'0'..=b'9' => Some(c - b'0'), b'a'..=b'f' => Some(c - b'a' + 10), b'A'..=b'F' => Some(c - b'A' + 10), _ => None };
    let mut out = [0u8; 3];
    for i in 0..3 { out[i] = (nib(text[2*i])? << 4) | nib(text[2*i+1])?; }
    Some(out)
}
/// out: 3 bytes R,G,B. Returns 1 on success.
#[no_mangle]
pub extern "C" fn capture_hsv_to_rgb(h: f64, s: f64, v: f64, out: *mut u8) -> i32 {
    if out.is_null() { return 0; }
    unsafe { std::ptr::copy_nonoverlapping(hsv_to_rgb(h, s, v).as_ptr(), out, 3); }
    1
}
/// out: 3 f64 H(deg),S,V. Returns 1 on success.
#[no_mangle]
pub extern "C" fn capture_rgb_to_hsv(r: u8, g: u8, b: u8, out: *mut f64) -> i32 {
    if out.is_null() { return 0; }
    unsafe { std::ptr::copy_nonoverlapping(rgb_to_hsv(r, g, b).as_ptr(), out, 3); }
    1
}
/// text: RRGGBB or #RRGGBB, out: 3 bytes. Returns 1 valid, 0 invalid.
#[no_mangle]
pub extern "C" fn capture_parse_hex24(text: *const u8, len: i32, out: *mut u8) -> i32 {
    if text.is_null() || out.is_null() || len < 0 { return 0; }
    let slice = unsafe { std::slice::from_raw_parts(text, len as usize) };
    match parse_hex24(slice) {
        Some(rgb) => { unsafe { std::ptr::copy_nonoverlapping(rgb.as_ptr(), out, 3); } 1 }
        None => 0,
    }
}
#[cfg(test)]
mod color_tests {
    use super::*;
    #[test]
    fn hsv_rgb_known_colors() {
        assert_eq!(hsv_to_rgb(338.2, 1.0, 1.0), [255, 0, 93]); // FF005D
        assert_eq!(hsv_to_rgb(0.0, 1.0, 1.0), [255, 0, 0]);
        assert_eq!(hsv_to_rgb(120.0, 1.0, 1.0), [0, 255, 0]);
        assert_eq!(hsv_to_rgb(360.0, 0.0, 0.5), [128, 128, 128]);
        let hsv = rgb_to_hsv(255, 0, 93);
        assert!((hsv[0] - 338.1176).abs() < 0.01 && hsv[1] == 1.0 && hsv[2] == 1.0);
        assert_eq!(hsv_to_rgb(hsv[0], hsv[1], hsv[2]), [255, 0, 93]);
    }
    #[test]
    fn hex24_parse() {
        assert_eq!(parse_hex24(b"FF005D"), Some([255, 0, 93]));
        assert_eq!(parse_hex24(b"#00ff10"), Some([0, 255, 16]));
        assert_eq!(parse_hex24(b"FF005"), None);
        assert_eq!(parse_hex24(b"GG005D"), None);
        assert_eq!(parse_hex24(b""), None);
    }
}

// ---- Stage 4: stroke input filter + OCR selection geometry ----
// 1:1 port of SmoothStroke.Add filtering and OcrSelection.Bounds/Dragged.
// Both run on live input paths (mouse move while drawing, OCR drag select).

/// Filter one stroke sample against the previous accepted point.
/// Returns (accepted, filtered point, previous point counts as stopped).
/// Mirrors SmoothStroke.Add: sub-0.5px moves are dropped, the sample is
/// pulled toward the previous point by a distance-banded weight, an exact
/// duplicate is dropped, and a >=120ms pause marks the previous vertex
/// as stopped (kept, not rounded). Final samples skip filtering.
pub fn stroke_filter(
    prev: Pt, point: Pt, is_final: bool, elapsed_ms: f64,
) -> (bool, Pt, bool) {
    let mut point = point;
    if !is_final {
        let dx = point.x - prev.x;
        let dy = point.y - prev.y;
        let distance = (dx * dx + dy * dy).sqrt();
        if distance < 0.5 {
            return (false, point, false);
        }
        let weight = if distance < 2.0 { 0.3 } else if distance < 8.0 { 0.5 }
            else if distance < 24.0 { 0.8 } else { 1.0 };
        point = Pt { x: prev.x + dx * weight, y: prev.y + dy * weight };
    }
    if prev.x == point.x && prev.y == point.y {
        return (false, point, false);
    }
    let stopped_prev = !is_final && elapsed_ms >= 120.0;
    (true, point, stopped_prev)
}

/// out_xy: 2 f32 filtered point; out_stopped: previous vertex stopped flag.
/// Returns 1 accepted, 0 rejected, -1 on null out.
#[no_mangle]
pub extern "C" fn capture_stroke_filter(
    prev_x: f32, prev_y: f32, x: f32, y: f32, is_final: i32,
    elapsed_ms: f64, out_xy: *mut f32, out_stopped: *mut i32,
) -> i32 {
    if out_xy.is_null() || out_stopped.is_null() {
        return -1;
    }
    let (accepted, point, stopped) = stroke_filter(
        Pt { x: prev_x, y: prev_y }, Pt { x, y }, is_final != 0, elapsed_ms,
    );
    unsafe {
        *out_xy = point.x;
        *out_xy.add(1) = point.y;
        *out_stopped = stopped as i32;
    }
    accepted as i32
}

/// Display-space drag (start/end on canvas) -> image-space rectangle.
/// Mirrors OcrSelection.Bounds: letterboxed scale, start must land on the
/// image, coordinates clamped to the image, floor/ceil outward, intersect
/// with the image, empty result is None.
pub fn ocr_bounds(
    start_x: i32, start_y: i32, end_x: i32, end_y: i32,
    canvas_w: i32, canvas_h: i32, image_w: i32, image_h: i32,
) -> Option<[i32; 4]> {
    if canvas_w <= 0 || canvas_h <= 0 || image_w <= 0 || image_h <= 0 {
        return None;
    }
    let scale = (canvas_w as f32 / image_w as f32).min(canvas_h as f32 / image_h as f32);
    let ox = (canvas_w as f32 - image_w as f32 * scale) / 2.0;
    let oy = (canvas_h as f32 - image_h as f32 * scale) / 2.0;
    // RectangleF.Contains: left/top inclusive, right/bottom exclusive.
    let (sx, sy) = (start_x as f32, start_y as f32);
    if !(ox <= sx && sx < ox + image_w as f32 * scale
        && oy <= sy && sy < oy + image_h as f32 * scale) {
        return None;
    }
    let map_x = |v: i32| ((v as f32 - ox) / scale).clamp(0.0, image_w as f32);
    let map_y = |v: i32| ((v as f32 - oy) / scale).clamp(0.0, image_h as f32);
    let left = map_x(start_x).min(map_x(end_x)).floor() as i32;
    let top = map_y(start_y).min(map_y(end_y)).floor() as i32;
    let right = map_x(start_x).max(map_x(end_x)).ceil() as i32;
    let bottom = map_y(start_y).max(map_y(end_y)).ceil() as i32;
    // Rectangle.Intersect with (0,0,image_w,image_h).
    let (l, t) = (left.max(0), top.max(0));
    let (r, b) = (right.min(image_w), bottom.min(image_h));
    if r - l > 0 && b - t > 0 { Some([l, t, r, b]) } else { None }
}

/// out_ltrb: 4 i32. Returns 1 with a rectangle, 0 for none, -1 on null out.
#[no_mangle]
pub extern "C" fn capture_ocr_bounds(
    start_x: i32, start_y: i32, end_x: i32, end_y: i32,
    canvas_w: i32, canvas_h: i32, image_w: i32, image_h: i32,
    out_ltrb: *mut i32,
) -> i32 {
    if out_ltrb.is_null() {
        return -1;
    }
    match ocr_bounds(start_x, start_y, end_x, end_y, canvas_w, canvas_h, image_w, image_h) {
        Some(ltrb) => {
            unsafe { std::ptr::copy_nonoverlapping(ltrb.as_ptr(), out_ltrb, 4); }
            1
        }
        None => 0,
    }
}

/// Mirrors OcrSelection.Dragged: at least 4px on either axis.
#[no_mangle]
pub extern "C" fn capture_ocr_dragged(
    start_x: i32, start_y: i32, end_x: i32, end_y: i32,
) -> i32 {
    ((end_x - start_x).abs() >= 4 || (end_y - start_y).abs() >= 4) as i32
}

#[cfg(test)]
mod stage4_tests {
    use super::*;
    fn pt(x: f32, y: f32) -> Pt { Pt { x, y } }

    #[test]
    fn stroke_filter_bands_and_rejects() {
        // Sub-0.5px move dropped; exactly 0.5 accepted (C# uses <).
        assert!(!stroke_filter(pt(0.0, 0.0), pt(0.49, 0.0), false, 0.0).0);
        let (ok, p, _) = stroke_filter(pt(0.0, 0.0), pt(0.5, 0.0), false, 0.0);
        assert!(ok && (p.x - 0.15).abs() < 1e-6); // weight 0.3 band
        // Bands: <2 -> 0.3, <8 -> 0.5, <24 -> 0.8, else 1.0.
        assert!((stroke_filter(pt(0.0, 0.0), pt(1.0, 0.0), false, 0.0).1.x - 0.3).abs() < 1e-6);
        assert!((stroke_filter(pt(0.0, 0.0), pt(4.0, 0.0), false, 0.0).1.x - 2.0).abs() < 1e-6);
        assert!((stroke_filter(pt(0.0, 0.0), pt(10.0, 0.0), false, 0.0).1.x - 8.0).abs() < 1e-6);
        assert_eq!(stroke_filter(pt(0.0, 0.0), pt(30.0, 0.0), false, 0.0).1, pt(30.0, 0.0));
        // Exact duplicate dropped; final sample unfiltered but duplicate still dropped.
        assert!(!stroke_filter(pt(5.0, 5.0), pt(5.0, 5.0), false, 0.0).0);
        assert!(!stroke_filter(pt(5.0, 5.0), pt(5.0, 5.0), true, 0.0).0);
        assert_eq!(stroke_filter(pt(0.0, 0.0), pt(0.1, 0.0), true, 0.0).1, pt(0.1, 0.0));
    }

    #[test]
    fn stroke_filter_pause_marks_stopped() {
        assert!(!stroke_filter(pt(0.0, 0.0), pt(10.0, 0.0), false, 119.0).2);
        assert!(stroke_filter(pt(0.0, 0.0), pt(10.0, 0.0), false, 120.0).2);
        assert!(!stroke_filter(pt(0.0, 0.0), pt(10.0, 0.0), true, 500.0).2);
        // FFI null guard.
        let mut xy = [0f32; 2];
        let mut stopped = 0i32;
        assert_eq!(capture_stroke_filter(0.0, 0.0, 10.0, 0.0, 0, 130.0, xy.as_mut_ptr(), &mut stopped), 1);
        assert_eq!(stopped, 1);
        assert_eq!(capture_stroke_filter(0.0, 0.0, 10.0, 0.0, 0, 0.0, std::ptr::null_mut(), &mut stopped), -1);
    }

    #[test]
    fn ocr_bounds_letterbox_and_clamp() {
        // Canvas 800x600, image 400x400: scale 1.5, x offset 100, y offset 0.
        assert_eq!(ocr_bounds(100, 0, 700, 600, 800, 600, 400, 400), Some([0, 0, 400, 400]));
        assert_eq!(ocr_bounds(250, 150, 100, 0, 800, 600, 400, 400), Some([0, 0, 100, 100]));
        // Start in the letterbox margin -> none; right edge exclusive.
        assert_eq!(ocr_bounds(99, 300, 400, 300, 800, 600, 400, 400), None);
        assert_eq!(ocr_bounds(700, 300, 400, 300, 800, 600, 400, 400), None);
        // End beyond image clamps.
        assert_eq!(ocr_bounds(400, 300, 5000, 5000, 800, 600, 400, 400), Some([200, 200, 400, 400]));
        // Degenerate sizes -> none.
        assert_eq!(ocr_bounds(0, 0, 10, 10, 0, 600, 400, 400), None);
        assert_eq!(ocr_bounds(0, 0, 10, 10, 800, 600, 400, 0), None);
        // Floor/ceil outward at scale 3 (canvas 1200x1200, image 400x400).
        assert_eq!(ocr_bounds(301, 302, 305, 308, 1200, 1200, 400, 400), Some([100, 100, 102, 103]));
    }

    #[test]
    fn ocr_dragged_threshold() {
        assert_eq!(capture_ocr_dragged(10, 10, 13, 10), 0);
        assert_eq!(capture_ocr_dragged(10, 10, 14, 10), 1);
        assert_eq!(capture_ocr_dragged(10, 10, 10, 6), 1);
        let mut ltrb = [0i32; 4];
        assert_eq!(capture_ocr_bounds(100, 0, 700, 600, 800, 600, 400, 400, ltrb.as_mut_ptr()), 1);
        assert_eq!(ltrb, [0, 0, 400, 400]);
        assert_eq!(capture_ocr_bounds(0, 0, 1, 1, 800, 600, 400, 400, std::ptr::null_mut()), -1);
    }
}
