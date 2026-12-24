using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3D11 = Vortice.Direct3D11.D3D11;

namespace CaptureZoo;

/// <summary>Captures an HDR desktop frame as FP16 scRGB and tone-maps it to sharing-safe sRGB.</summary>
internal static class HdrDesktopCapture
{
    // Rust stage 2 (capture-core): FP16 tone-map and BGRA readback conversion
    // run in capture_core.dll on the capture path. DXGI/D3D11 duplication
    // stays here; managed conversion below is the fallback only.
    static int _rustState; // 0=unprobed 1=available -1=unavailable
    internal static bool RustAvailable
    {
        get
        {
            if (_rustState == 0)
            {
                try { _rustState = CaptureCoreVersion() >= 2 ? 1 : -1; }
                catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { _rustState = -1; }
                AppLog.Info(_rustState == 1 ? "HdrDesktopCapture: Rust capture_core.dll active." : "HdrDesktopCapture: capture_core.dll unavailable, managed fallback.");
            }
            return _rustState == 1;
        }
    }
    [DllImport("capture_core.dll", EntryPoint = "capture_core_version", CallingConvention = CallingConvention.Cdecl)]
    static extern uint CaptureCoreVersion();
    [DllImport("capture_core.dll", EntryPoint = "capture_hdr_tonemap", CallingConvention = CallingConvention.Cdecl)]
    static extern int CaptureHdrTonemap(nint src, uint rowPitch, int offsetX, int offsetY, int width, int height, nint dst, int dstStride, out float maximum);
    [DllImport("capture_core.dll", EntryPoint = "capture_bgra_copy", CallingConvention = CallingConvention.Cdecl)]
    static extern int CaptureBgraCopy(nint src, uint rowPitch, int offsetX, int offsetY, int width, int height, nint dst, int dstStride, out int hasColor);

    // Diagnostic only (--capture-diagnostic): logs the acquired texture's real
    // format, frame info and sampled non-zero bytes for both duplication
    // paths, without showing any UI. Used to pin down black-frame captures.
    internal static int Diagnose()
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                var adapterResult = factory.EnumAdapters(adapterIndex, out IDXGIAdapter? adapter);
                if (adapterResult.Failure || adapter is null) break;
                using (adapter)
                {
                    for (uint outputIndex = 0; ; outputIndex++)
                    {
                        var outputResult = adapter.EnumOutputs(outputIndex, out IDXGIOutput? output);
                        if (outputResult.Failure || output is null) break;
                        using (output)
                        {
                            var desktop = output.Description.DesktopCoordinates;
                            string colorSpace = "unknown";
                            try
                            {
                                using var output6 = output.QueryInterface<IDXGIOutput6>();
                                colorSpace = $"{output6.Description1.ColorSpace} bitsPerColor={output6.Description1.BitsPerColor}";
                            }
                            catch (Exception e) { colorSpace = $"unavailable ({e.GetType().Name})"; }
                            AppLog.Info($"DIAG output {desktop} device={output.Description.DeviceName} colorSpace={colorSpace}");
                            DiagnosePath(adapter, output, fp16: true);
                            DiagnosePath(adapter, output, fp16: false);
                            var region = new Rectangle(desktop.Left, desktop.Top, desktop.Right - desktop.Left, desktop.Bottom - desktop.Top);
                            for (var i = 0; i < 3; i++)
                            {
                                var watch = System.Diagnostics.Stopwatch.StartNew();
                                var ok = TryCapture(region, out var image);
                                AppLog.Info($"DIAG TryCapture[{i}] ok={ok} ms={watch.ElapsedMilliseconds} size={(ok ? $"{image.Width}x{image.Height}" : "-")}");
                                image?.Dispose();
                            }
                        }
                    }
                }
            }
            return 0;
        }
        catch (Exception error)
        {
            AppLog.Error(error);
            return 1;
        }
    }

    private static unsafe void DiagnosePath(IDXGIAdapter adapter, IDXGIOutput output, bool fp16)
    {
        var label = fp16 ? "FP16" : "BGRA";
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        var createResult = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, levels, out var device);
        if (createResult.Failure || device is null) { AppLog.Info($"DIAG {label}: device create failed {createResult.Code}"); return; }
        using (device)
        {
            var context = device.ImmediateContext;
            IDXGIOutputDuplication duplication;
            if (fp16)
            {
                using var output5 = output.QueryInterface<IDXGIOutput5>();
                duplication = output5.DuplicateOutput1(device, new[] { Format.R16G16B16A16_Float });
            }
            else
            {
                using var output1 = output.QueryInterface<IDXGIOutput1>();
                duplication = output1.DuplicateOutput(device);
            }
            using (duplication)
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var acquire = duplication.AcquireNextFrame(500, out var frameInfo, out IDXGIResource? resource);
                    var acquireMs = watch.ElapsedMilliseconds;
                    if (acquire.Failure || resource is null)
                    {
                        AppLog.Info($"DIAG {label} attempt={attempt} acquire failed code=0x{acquire.Code:X8} after {acquireMs}ms");
                        resource?.Dispose();
                        continue;
                    }
                    try
                    {
                        using var texture = resource.QueryInterface<ID3D11Texture2D>();
                        var desc = texture.Description;
                        var stagingDesc = new Texture2DDescription
                        {
                            Width = desc.Width, Height = desc.Height, MipLevels = 1, ArraySize = 1,
                            Format = desc.Format, SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
                        };
                        using var staging = device.CreateTexture2D(stagingDesc);
                        watch.Restart();
                        context.CopyResource(staging, texture);
                        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                        var copyMapMs = watch.ElapsedMilliseconds;
                        try
                        {
                            long sampled = 0, nonzero = 0;
                            var rows = (int)desc.Height;
                            var rowBytes = (int)Math.Min(mapped.RowPitch, desc.Width * 8);
                            for (var y = 0; y < rows; y += 7)
                            {
                                var row = (byte*)mapped.DataPointer + y * mapped.RowPitch;
                                for (var x = 0; x < rowBytes; x += 997) { sampled++; if (row[x] != 0) nonzero++; }
                            }
                            AppLog.Info($"DIAG {label} attempt={attempt} format={desc.Format} size={desc.Width}x{desc.Height} accumulated={frameInfo.AccumulatedFrames} lastPresent={frameInfo.LastPresentTime} protectedMasked={frameInfo.ProtectedContentMaskedOut} acquireMs={acquireMs} copyMapMs={copyMapMs} sampled={sampled} nonzero={nonzero}");
                        }
                        finally { context.Unmap(staging, 0); }
                    }
                    finally
                    {
                        resource.Dispose();
                        duplication.ReleaseFrame();
                    }
                }
            }
        }
    }

    // Black-frame memory (insurance): if both duplication paths return black
    // twice in a row, skip DXGI for a while and go straight to GDI instead of
    // paying the failed attempts on every F9. A success clears the streak.
    private static int _dxgiBlackStreak;
    private static DateTime _dxgiCooldownUntilUtc = DateTime.MinValue;

    public static bool TryCapture(Rectangle region, out Bitmap image)
    {
        image = null!;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (DateTime.UtcNow < _dxgiCooldownUntilUtc)
            {
                AppLog.Info("DXGI black-frame cooldown active; skipping to GDI.");
                return false;
            }
            AppLog.Info($"HDR capture request: {region}.");
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                var adapterResult = factory.EnumAdapters(adapterIndex, out IDXGIAdapter? adapter);
                if (adapterResult.Failure || adapter is null) break;
                using (adapter)
                {
                    for (uint outputIndex = 0; ; outputIndex++)
                    {
                        var outputResult = adapter.EnumOutputs(outputIndex, out IDXGIOutput? output);
                        if (outputResult.Failure || output is null) break;
                        using (output)
                        {
                            var desktop = output.Description.DesktopCoordinates;
                            AppLog.Info($"DXGI output: {desktop}; device={output.Description.DeviceName}.");
                            if (region.Right > desktop.Right || region.Bottom > desktop.Bottom || region.Left < desktop.Left || region.Top < desktop.Top) continue;
                            var captured = CaptureOutput(adapter, output, region, out image);
                            AppLog.Info($"DXGI capture {(captured ? "succeeded" : "failed")} in {watch.ElapsedMilliseconds}ms.");
                            return captured;
                        }
                    }
                }
            }
        }
        catch (Exception error)
        {
            // SDR displays, unsupported drivers, and secure desktops fall back to the GDI preview capture.
            AppLog.Error(error);
            ClearDxgiCache();
            AppLog.Info($"DXGI capture failed in {watch.ElapsedMilliseconds}ms.");
        }
        return false;
    }

    private enum CaptureOutcome { Captured, BlackFrame, Failed, Timeout }

    private static bool CaptureOutput(IDXGIAdapter adapter, IDXGIOutput output, Rectangle region, out Bitmap image)
    {
        image = null!;
        // HDR support frozen (2026-12-24, user instruction): 24-bit colour
        // only. The FP16 duplication / Rust tone-map path stays in the code
        // but is not entered; capture is BGRA (8 bits per channel), with
        // GDI as the fallback in DesktopSnapshot.
        var outcome = CaptureDuplication(adapter, output, region, fp16: false, out image);
        if (outcome == CaptureOutcome.BlackFrame)
            AppLog.Info("BGRA DirectX returned an entirely black frame; falling back to GDI.");
        if (outcome == CaptureOutcome.Captured)
        {
            _dxgiBlackStreak = 0;
            return true;
        }
        if (outcome == CaptureOutcome.Timeout) return false;
        ClearDxgiCache();
        if (outcome == CaptureOutcome.BlackFrame && ++_dxgiBlackStreak >= 2)
        {
            _dxgiCooldownUntilUtc = DateTime.UtcNow.AddMinutes(30);
            AppLog.Info("DXGI returned black frames twice; skipping DXGI for 30 minutes (GDI direct).");
        }
        return false;
    }

    // The first frame after DuplicateOutput is empty on this machine
    // (AccumulatedFrames=0, LastPresentTime=0, all zero; measured
    // 2026-12-24). The old code converted that empty frame, judged it black,
    // repeated the same mistake on the BGRA path, and only then used GDI:
    // ~0.6s before the overlay appeared. Discard empty frames and take the
    // next presented one instead.
    private static IDXGIResource? AcquireUsableFrame(IDXGIOutputDuplication duplication, string label, out bool timedOut)
    {
        timedOut = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var timeout = attempt == 0 ? 250u : 100u;
            var result = duplication.AcquireNextFrame(timeout, out var frameInfo, out IDXGIResource? resource);
            if (result.Failure)
            {
                resource?.Dispose();
                if (result.Code == unchecked((int)0x887A0027)) // DXGI_ERROR_WAIT_TIMEOUT
                {
                    AppLog.Info($"{label}: no presented frame within {timeout}ms (attempt {attempt}).");
                    timedOut = true;
                    return null;
                }
                result.CheckError();
                return null;
            }
            if (resource is null) return null;
            if (frameInfo.AccumulatedFrames == 0 && attempt < 3)
            {
                AppLog.Info($"{label}: discarding empty first frame (accumulated=0).");
                resource.Dispose();
                duplication.ReleaseFrame();
                continue;
            }
            return resource;
        }
        return null;
    }

    // Device/duplication/staging cache: creating them per F9 cost ~140ms
    // (measured 2026-12-24). The tray process is long-lived and capture runs
    // on the UI thread, so keep one duplication alive between presses and
    // drop it on any failure, mode change, or path switch.
    private static ID3D11Device? _cachedDevice;
    private static IDXGIOutputDuplication? _cachedDuplication;
    private static bool _cachedFp16;
    private static Rectangle _cachedDesktop;
    private static ID3D11Texture2D? _cachedStaging;
    private static (uint Width, uint Height, Format Format) _cachedStagingKey;

    private static void ClearDxgiCache()
    {
        _cachedStaging?.Dispose();
        _cachedStaging = null;
        _cachedDuplication?.Dispose();
        _cachedDuplication = null;
        _cachedDevice?.Dispose();
        _cachedDevice = null;
    }

    private static CaptureOutcome CaptureDuplication(IDXGIAdapter adapter, IDXGIOutput output, Rectangle region, bool fp16, out Bitmap image)
    {
        image = null!;
        var label = fp16 ? "FP16" : "BGRA";
        var desktopRect = output.Description.DesktopCoordinates;
        var desktop = new Rectangle(desktopRect.Left, desktopRect.Top, desktopRect.Right - desktopRect.Left, desktopRect.Bottom - desktopRect.Top);
        if (_cachedDuplication is null || _cachedDevice is null || _cachedFp16 != fp16 || _cachedDesktop != desktop)
        {
            ClearDxgiCache();
            var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
            var createResult = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, levels, out var device);
            if (createResult.Failure || device is null) return CaptureOutcome.Failed;
            _cachedDevice = device;
            if (fp16)
            {
                using var output5 = output.QueryInterface<IDXGIOutput5>();
                _cachedDuplication = output5.DuplicateOutput1(device, new[] { Format.R16G16B16A16_Float });
            }
            else
            {
                using var output1 = output.QueryInterface<IDXGIOutput1>();
                _cachedDuplication = output1.DuplicateOutput(device);
            }
            _cachedFp16 = fp16;
            _cachedDesktop = desktop;
        }
        var context = _cachedDevice.ImmediateContext;
        var duplication = _cachedDuplication;
        var resource = AcquireUsableFrame(duplication, label, out var timedOut);
        if (resource is null) return timedOut ? CaptureOutcome.Timeout : CaptureOutcome.BlackFrame;
        try
        {
            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            var desc = texture.Description;
            // Staging must match the acquired texture's real format:
            // CopyResource does not convert formats, and the BGRA
            // path's first frame is FP16 on an HDR desktop.
            var stagingKey = (desc.Width, desc.Height, desc.Format);
            if (_cachedStaging is null || _cachedStagingKey != stagingKey)
            {
                _cachedStaging?.Dispose();
                _cachedStaging = _cachedDevice.CreateTexture2D(new Texture2DDescription
                {
                    Width = desc.Width, Height = desc.Height, MipLevels = 1, ArraySize = 1,
                    Format = desc.Format, SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
                });
                _cachedStagingKey = stagingKey;
            }
            context.CopyResource(_cachedStaging, texture);
            var mapped = context.Map(_cachedStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                if (desc.Format == Format.R16G16B16A16_Float)
                {
                    image = ToneMapRegion(mapped, region, desktop.Left, desktop.Top, out var maximum);
                    if (maximum < 0.00001f)
                    {
                        image.Dispose();
                        image = null!;
                        return CaptureOutcome.BlackFrame;
                    }
                    return CaptureOutcome.Captured;
                }
                if (desc.Format == Format.B8G8R8A8_UNorm)
                {
                    var copied = CopyBgraRegion(mapped.DataPointer, mapped.RowPitch, region, desktop.Left, desktop.Top);
                    if (copied is null) return CaptureOutcome.BlackFrame;
                    image = copied;
                    return CaptureOutcome.Captured;
                }
                AppLog.Info($"{label}: unsupported duplication texture format {desc.Format}; falling back.");
                return CaptureOutcome.Failed;
            }
            finally { context.Unmap(_cachedStaging, 0); }
        }
        finally
        {
            resource.Dispose();
            duplication.ReleaseFrame();
        }
    }

    private static unsafe Bitmap ToneMapRegion(MappedSubresource mapped, Rectangle region, int outputLeft, int outputTop, out float maximum)
    {
        var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppPArgb);
        var bits = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            var offsetX = region.Left - outputLeft;
            var offsetY = region.Top - outputTop;
            if (RustAvailable && CaptureHdrTonemap(mapped.DataPointer, mapped.RowPitch, offsetX, offsetY, region.Width, region.Height, bits.Scan0, bits.Stride, out maximum) == 1)
            {
                AppLog.Info($"HDR FP16 maximum linear component: {maximum:F5}.");
                return bitmap;
            }
            maximum = 0f;
            for (var y = 0; y < region.Height; y++)
            {
                var source = (ushort*)((byte*)mapped.DataPointer + (offsetY + y) * mapped.RowPitch) + offsetX * 4;
                var destination = (byte*)bits.Scan0 + y * bits.Stride;
                for (var x = 0; x < region.Width; x++)
                {
                    // DXGI FP16 capture is scRGB linear. Apply a compact HDR-to-SDR tone curve then sRGB encode.
                    destination[x * 4] = ToSrgb(source[x * 4 + 2]);
                    destination[x * 4 + 1] = ToSrgb(source[x * 4 + 1]);
                    destination[x * 4 + 2] = ToSrgb(source[x * 4]);
                    destination[x * 4 + 3] = 255;
                    maximum = Math.Max(maximum, Math.Max((float)BitConverter.UInt16BitsToHalf(source[x * 4]), Math.Max((float)BitConverter.UInt16BitsToHalf(source[x * 4 + 1]), (float)BitConverter.UInt16BitsToHalf(source[x * 4 + 2]))));
                }
            }
            AppLog.Info($"HDR FP16 maximum linear component: {maximum:F5}.");
        }
        finally { bitmap.UnlockBits(bits); }
        return bitmap;
    }

    internal static unsafe Bitmap? CopyBgraRegion(nint pixels, uint rowPitch, Rectangle region, int outputLeft, int outputTop)
    {
        var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppPArgb);
        bool hasColor = false;
        try
        {
            var bits = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                int offsetX = region.Left - outputLeft;
                int offsetY = region.Top - outputTop;
                if (RustAvailable && CaptureBgraCopy(pixels, rowPitch, offsetX, offsetY, region.Width, region.Height, bits.Scan0, bits.Stride, out var rustHasColor) == 1)
                {
                    hasColor = rustHasColor != 0;
                }
                else
                {
                for (int y = 0; y < region.Height; y++)
                {
                    var source = (uint*)((byte*)pixels + (offsetY + y) * rowPitch) + offsetX;
                    var destination = (uint*)((byte*)bits.Scan0 + y * bits.Stride);
                    for (int x = 0; x < region.Width; x++)
                    {
                        uint rgb = source[x] & 0x00FFFFFFu;
                        hasColor |= rgb != 0;
                        destination[x] = rgb | 0xFF000000u;
                    }
                }
                }
            }
            finally { bitmap.UnlockBits(bits); }

            if (hasColor) return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        bitmap.Dispose();
        return null;
    }

    private static byte ToSrgb(ushort raw)
    {
        var linear = Math.Max(0f, (float)BitConverter.UInt16BitsToHalf(raw));
        var mapped = linear / (1f + linear); // Reinhard: keeps HDR highlights instead of clipping them.
        var srgb = mapped <= 0.0031308f ? 12.92f * mapped : 1.055f * MathF.Pow(mapped, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }
}
