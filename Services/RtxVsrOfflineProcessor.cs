using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RtxIptvPlayer.Services;

/// <summary>
/// Headless Direct3D 11 Video Processor that bakes REAL NVIDIA RTX Video Super Resolution
/// (and optional NVIDIA RTX Video HDR -> 10-bit HDR10) offline directly into an HEVC NVENC MP4 file.
/// Uses the exact same NVIDIA D3D11 VideoProcessorSetStreamExtension GUIDs as mpv's d3d11vpp.
/// </summary>
public static class RtxVsrOfflineProcessor
{
    private static readonly Guid NvidiaVsrGuid =
        new(0xd43ce1b3, 0x1f4b, 0x48ac, 0xba, 0xee, 0xc3, 0xc2, 0x53, 0x75, 0xe6, 0xf7);

    private static readonly Guid NvidiaTrueHdrGuid =
        new(0xfdd62bb4, 0x620b, 0x4fd7, 0x9a, 0xb3, 0x1e, 0x59, 0xd0, 0xd5, 0x44, 0xb3);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvidiaVsrExt
    {
        public uint Version;
        public uint Method;
        public uint Enable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvidiaTrueHdrExt
    {
        public uint Version;
        public uint Method;
        public uint Enable;
    }

    public sealed record VideoProbeInfo(int Width, int Height, int FpsNum, int FpsDen, double DurationSec)
    {
        public double Fps => FpsDen > 0 ? (double)FpsNum / FpsDen : 60.0;
        public int EstimatedFrames => Math.Max(1, (int)Math.Round(DurationSec * Fps));
    }

    public static async Task<string> BakeRtxVsrAsync(
        string inputPath,
        string outputPath,
        double scaleFactor,
        bool enableRtxHdr,
        double basePct,
        double pctSpan,
        IProgress<DualPassProgress> progress,
        CancellationToken ct,
        string? audioFilter = null)
    {
        var info = await ProbeFullAsync(inputPath, ct).ConfigureAwait(false);
        if (info.Width <= 0 || info.Height <= 0)
            throw new InvalidOperationException("Could not determine video dimensions for Pass 2 RTX VSR.");

        int inW = info.Width & ~1;
        int inH = info.Height & ~1;
        double clampedScale = Math.Clamp(scaleFactor, 1.25, 4.0);
        int outW = Math.Min(3840, ((int)Math.Round(inW * clampedScale)) & ~1);
        int outH = Math.Min(2160, ((int)Math.Round(inH * clampedScale)) & ~1);

        // Keep aspect ratio clean if clamped to 4K max
        if (outW == 3840 && (int)Math.Round(inW * clampedScale) > 3840)
            outH = ((int)Math.Round(inH * (3840.0 / inW))) & ~1;
        if (outH == 2160 && (int)Math.Round(inH * clampedScale) > 2160)
            outW = ((int)Math.Round(inW * (2160.0 / inH))) & ~1;

        outW = Math.Max(inW, outW) & ~1;
        outH = Math.Max(inH, outH) & ~1;

        return await Task.Run(() => RunPipelineSync(
            inputPath, outputPath, inW, inH, outW, outH, info, enableRtxHdr,
            basePct, pctSpan, progress, ct, audioFilter), ct);
    }

    private static unsafe string RunPipelineSync(
        string inputPath,
        string outputPath,
        int inW,
        int inH,
        int outW,
        int outH,
        VideoProbeInfo info,
        bool requestRtxHdr,
        double basePct,
        double pctSpan,
        IProgress<DualPassProgress> progress,
        CancellationToken ct,
        string? audioFilter)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? nvidiaAdapter = null;
        string adapterName = "Default GPU";

        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            var desc = adapter.Description1;
            if (desc.VendorId == 0x10DE) // NVIDIA
            {
                nvidiaAdapter = adapter;
                adapterName = desc.Description.TrimEnd('\0');
                break;
            }
            adapter.Dispose();
        }

        if (nvidiaAdapter == null)
            throw new InvalidOperationException("No NVIDIA RTX GPU adapter found via DXGI for offline RTX VSR baking.");

        using var _adapterGuard = nvidiaAdapter;

        var hrCreate = D3D11.D3D11CreateDevice(
            nvidiaAdapter,
            DriverType.Unknown,
            DeviceCreationFlags.VideoSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out ID3D11Device device,
            out ID3D11DeviceContext context);

        if (hrCreate.Failure || device == null || context == null)
            throw new InvalidOperationException($"D3D11CreateDevice failed on {adapterName}: {hrCreate}");

        using var _devGuard = device;
        using var _ctxGuard = context;
        using var videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        using var videoContext = context.QueryInterface<ID3D11VideoContext>();
        using var videoContext1 = context.QueryInterfaceOrNull<ID3D11VideoContext1>();

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational((uint)Math.Max(1, info.FpsNum), (uint)Math.Max(1, info.FpsDen)),
            InputWidth = (uint)inW,
            InputHeight = (uint)inH,
            OutputFrameRate = new Rational((uint)Math.Max(1, info.FpsNum), (uint)Math.Max(1, info.FpsDen)),
            OutputWidth = (uint)outW,
            OutputHeight = (uint)outH,
            Usage = VideoUsage.PlaybackNormal
        };

        using var vpEnum = videoDevice.CreateVideoProcessorEnumerator(contentDesc);
        using var vp = videoDevice.CreateVideoProcessor(vpEnum, 0);

        // Disable driver auto-processing, set exact source/dest rects
        videoContext.VideoProcessorSetStreamAutoProcessingMode(vp, 0, false);
        var srcRect = new RawRect(0, 0, inW, inH);
        var dstRect = new RawRect(0, 0, outW, outH);
        videoContext.VideoProcessorSetStreamSourceRect(vp, 0, true, srcRect);
        videoContext.VideoProcessorSetStreamDestRect(vp, 0, true, dstRect);
        videoContext.VideoProcessorSetOutputTargetRect(vp, true, dstRect);

        // Enable NVIDIA RTX Video Super Resolution extension
        var vsrExt = new NvidiaVsrExt { Version = 1, Method = 2, Enable = 1 };
        var vsrGuid = NvidiaVsrGuid;
        videoContext.VideoProcessorSetStreamExtension(vp, 0, vsrGuid, (uint)sizeof(NvidiaVsrExt), (IntPtr)(&vsrExt));

        // Optional: Enable NVIDIA RTX Video HDR (requires R10G10B10A2_UNorm + PQ/BT.2020 output)
        bool rtxHdrActive = false;
        if (requestRtxHdr && videoContext1 != null)
        {
            uint supported = 0;
            var hdrGuid = NvidiaTrueHdrGuid;
            try
            {
                videoContext.VideoProcessorGetStreamExtension(vp, 0, hdrGuid, sizeof(uint), (IntPtr)(&supported));
                if (supported != 0)
                {
                    var hdrExt = new NvidiaTrueHdrExt { Version = 4, Method = 3, Enable = 1 };
                    videoContext.VideoProcessorSetStreamExtension(vp, 0, hdrGuid, (uint)sizeof(NvidiaTrueHdrExt), (IntPtr)(&hdrExt));
                    videoContext1.VideoProcessorSetStreamColorSpace1(vp, 0, ColorSpaceType.YcbcrStudioG22LeftP709);
                    videoContext1.VideoProcessorSetOutputColorSpace1(vp, ColorSpaceType.RgbFullG2084NoneP2020);
                    rtxHdrActive = true;
                }
            }
            catch
            {
                rtxHdrActive = false;
            }
        }

        if (!rtxHdrActive && videoContext1 != null)
        {
            var cs = inH >= 720 ? ColorSpaceType.YcbcrStudioG22LeftP709 : ColorSpaceType.YcbcrStudioG22LeftP601;
            videoContext1.VideoProcessorSetStreamColorSpace1(vp, 0, cs);
            videoContext1.VideoProcessorSetOutputColorSpace1(vp, cs);
        }

        Format outFormat = rtxHdrActive ? Format.R10G10B10A2_UNorm : Format.NV12;

        // Allocate D3D11 input + output GPU and staging textures
        using var inTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)inW,
            Height = (uint)inH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None
        });

        using var inStaging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)inW,
            Height = (uint)inH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Write
        });

        using var outTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)outW,
            Height = (uint)outH,
            MipLevels = 1,
            ArraySize = 1,
            Format = outFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget
        });

        using var outStaging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)outW,
            Height = (uint)outH,
            MipLevels = 1,
            ArraySize = 1,
            Format = outFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        var inViewDesc = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
        };
        using var inView = videoDevice.CreateVideoProcessorInputView(inTex, vpEnum, inViewDesc);

        var outViewDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
        };
        using var outView = videoDevice.CreateVideoProcessorOutputView(outTex, vpEnum, outViewDesc);

        // Spawn FFmpeg decoder (raw NV12 frames) & HEVC NVENC encoder
        var decPsi = new ProcessStartInfo
        {
            FileName = YouTubeService.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        decPsi.ArgumentList.Add("-v");
        decPsi.ArgumentList.Add("error");
        decPsi.ArgumentList.Add("-hwaccel");
        decPsi.ArgumentList.Add("d3d11va");
        decPsi.ArgumentList.Add("-i");
        decPsi.ArgumentList.Add(inputPath);
        decPsi.ArgumentList.Add("-vf");
        decPsi.ArgumentList.Add($"scale={inW}:{inH}");
        decPsi.ArgumentList.Add("-f");
        decPsi.ArgumentList.Add("rawvideo");
        decPsi.ArgumentList.Add("-pix_fmt");
        decPsi.ArgumentList.Add("nv12");
        decPsi.ArgumentList.Add("-");

        string fpsStr = $"{Math.Max(1, info.FpsNum)}/{Math.Max(1, info.FpsDen)}";
        var encPsi = new ProcessStartInfo
        {
            FileName = YouTubeService.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        encPsi.ArgumentList.Add("-y");
        encPsi.ArgumentList.Add("-v");
        encPsi.ArgumentList.Add("error");
        encPsi.ArgumentList.Add("-f");
        encPsi.ArgumentList.Add("rawvideo");
        encPsi.ArgumentList.Add("-pix_fmt");
        encPsi.ArgumentList.Add(rtxHdrActive ? "x2bgr10le" : "nv12");
        encPsi.ArgumentList.Add("-s");
        encPsi.ArgumentList.Add($"{outW}x{outH}");
        encPsi.ArgumentList.Add("-r");
        encPsi.ArgumentList.Add(fpsStr);
        encPsi.ArgumentList.Add("-i");
        encPsi.ArgumentList.Add("-");
        encPsi.ArgumentList.Add("-i");
        encPsi.ArgumentList.Add(inputPath);
        encPsi.ArgumentList.Add("-map");
        encPsi.ArgumentList.Add("0:v:0");
        encPsi.ArgumentList.Add("-map");
        encPsi.ArgumentList.Add("1:a?");
        encPsi.ArgumentList.Add("-c:v");
        encPsi.ArgumentList.Add("hevc_nvenc");
        encPsi.ArgumentList.Add("-preset");
        encPsi.ArgumentList.Add("p5");
        encPsi.ArgumentList.Add("-cq");
        encPsi.ArgumentList.Add("18");
        encPsi.ArgumentList.Add("-tag:v");
        encPsi.ArgumentList.Add("hvc1");

        if (rtxHdrActive)
        {
            encPsi.ArgumentList.Add("-pix_fmt");
            encPsi.ArgumentList.Add("p010le");
            encPsi.ArgumentList.Add("-profile:v");
            encPsi.ArgumentList.Add("main10");
            encPsi.ArgumentList.Add("-color_primaries");
            encPsi.ArgumentList.Add("bt2020");
            encPsi.ArgumentList.Add("-color_trc");
            encPsi.ArgumentList.Add("smpte2084");
            encPsi.ArgumentList.Add("-colorspace");
            encPsi.ArgumentList.Add("bt2020nc");
        }
        else
        {
            encPsi.ArgumentList.Add("-pix_fmt");
            encPsi.ArgumentList.Add("nv12");
        }

        if (!string.IsNullOrWhiteSpace(audioFilter))
        {
            encPsi.ArgumentList.Add("-af");
            encPsi.ArgumentList.Add(audioFilter);
            encPsi.ArgumentList.Add("-c:a");
            encPsi.ArgumentList.Add("aac");
            encPsi.ArgumentList.Add("-b:a");
            encPsi.ArgumentList.Add("192k");
        }
        else
        {
            encPsi.ArgumentList.Add("-c:a");
            encPsi.ArgumentList.Add("aac");
            encPsi.ArgumentList.Add("-b:a");
            encPsi.ArgumentList.Add("192k");
        }
        encPsi.ArgumentList.Add("-shortest");
        encPsi.ArgumentList.Add("-movflags");
        encPsi.ArgumentList.Add("+faststart");
        encPsi.ArgumentList.Add(outputPath);

        using var decProc = Process.Start(decPsi) ?? throw new InvalidOperationException("Failed to start FFmpeg decoder.");
        using var encProc = Process.Start(encPsi) ?? throw new InvalidOperationException("Failed to start FFmpeg NVENC encoder.");

        using var reg = ct.Register(() =>
        {
            try { if (!decProc.HasExited) decProc.Kill(true); } catch { }
            try { if (!encProc.HasExited) encProc.Kill(true); } catch { }
        });

        var decErrTask = decProc.StandardError.ReadToEndAsync();
        var encErrTask = encProc.StandardError.ReadToEndAsync();

        int inFrameSize = inW * inH * 3 / 2;
        int outFrameSize = rtxHdrActive ? (outW * outH * 4) : (outW * outH * 3 / 2);
        byte[] inBuf = new byte[inFrameSize];
        byte[] outBuf = new byte[outFrameSize];

        var decStream = decProc.StandardOutput.BaseStream;
        using var encStream = new BufferedStream(encProc.StandardInput.BaseStream, 4 * 1024 * 1024);

        var streams = new VideoProcessorStream[]
        {
            new()
            {
                Enable = true,
                OutputIndex = 0,
                InputFrameOrField = 0,
                PastFrames = 0,
                FutureFrames = 0,
                InputSurface = inView
            }
        };

        string stageLabel = rtxHdrActive
            ? $"Pass 2 — Baking NVIDIA RTX VSR + RTX HDR ({outW}×{outH})"
            : $"Pass 2 — Baking NVIDIA RTX VSR ({outW}×{outH})";

        progress.Report(new DualPassProgress(stageLabel, $"Initialized {adapterName} D3D11 Video Processor...", basePct));

        int totalEst = info.EstimatedFrames;
        uint frameIndex = 0;
        var sw = Stopwatch.StartNew();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!ReadExact(decStream, inBuf, inFrameSize))
                    break;

                // Upload NV12 frame to input staging texture
                var mapIn = context.Map(inStaging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    fixed (byte* pSrc = inBuf)
                    {
                        byte* pDst = (byte*)mapIn.DataPointer;
                        int dstPitch = (int)mapIn.RowPitch;

                        // Y plane
                        for (int y = 0; y < inH; y++)
                            Buffer.MemoryCopy(pSrc + (long)y * inW, pDst + (long)y * dstPitch, dstPitch, inW);

                        // UV plane (starts immediately after inH rows of dstPitch)
                        byte* pSrcUv = pSrc + (long)inW * inH;
                        byte* pDstUv = pDst + (long)dstPitch * inH;
                        int uvH = inH / 2;
                        for (int y = 0; y < uvH; y++)
                            Buffer.MemoryCopy(pSrcUv + (long)y * inW, pDstUv + (long)y * dstPitch, dstPitch, inW);
                    }
                }
                finally
                {
                    context.Unmap(inStaging, 0);
                }

                context.CopyResource(inTex, inStaging);

                // Run REAL NVIDIA RTX Video Super Resolution (+ optional RTX Video HDR) on RTX Tensor Cores
                videoContext.VideoProcessorBlt(vp, outView, frameIndex, 1, streams);

                context.CopyResource(outStaging, outTex);

                // Readback upscaled frame
                var mapOut = context.Map(outStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    fixed (byte* pDst = outBuf)
                    {
                        byte* pSrc = (byte*)mapOut.DataPointer;
                        int srcPitch = (int)mapOut.RowPitch;

                        if (rtxHdrActive)
                        {
                            int rowBytes = outW * 4;
                            for (int y = 0; y < outH; y++)
                                Buffer.MemoryCopy(pSrc + (long)y * srcPitch, pDst + (long)y * rowBytes, rowBytes, rowBytes);
                        }
                        else
                        {
                            // NV12 Y plane
                            for (int y = 0; y < outH; y++)
                                Buffer.MemoryCopy(pSrc + (long)y * srcPitch, pDst + (long)y * outW, outW, outW);

                            // NV12 UV plane
                            byte* pSrcUv = pSrc + (long)srcPitch * outH;
                            byte* pDstUv = pDst + (long)outW * outH;
                            int uvH = outH / 2;
                            for (int y = 0; y < uvH; y++)
                                Buffer.MemoryCopy(pSrcUv + (long)y * srcPitch, pDstUv + (long)y * outW, outW, outW);
                        }
                    }
                }
                finally
                {
                    context.Unmap(outStaging, 0);
                }

                encStream.Write(outBuf, 0, outFrameSize);
                frameIndex++;

                if (frameIndex % 15 == 0 || frameIndex == 1)
                {
                    double fps = frameIndex / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    double ratio = Math.Clamp((double)frameIndex / totalEst, 0.0, 0.99);
                    progress.Report(new DualPassProgress(
                        stageLabel,
                        $"Frame {frameIndex:N0} / ~{totalEst:N0}  •  RTX VSR Speed: {fps:0.#} fps",
                        basePct + ratio * pctSpan));
                }
            }
        }
        finally
        {
            try { encStream.Flush(); } catch { }
            try { encProc.StandardInput.Close(); } catch { }
        }

        ct.ThrowIfCancellationRequested();

        decProc.WaitForExit();
        encProc.WaitForExit();

        string decErr = decErrTask.GetAwaiter().GetResult().Trim();
        string encErr = encErrTask.GetAwaiter().GetResult().Trim();

        if (encProc.ExitCode != 0 || !File.Exists(outputPath) || frameIndex == 0)
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw new InvalidOperationException(
                $"Pass 2 RTX VSR encode failed (frames={frameIndex}, dec={decProc.ExitCode}, enc={encProc.ExitCode}).\n{decErr}\n{encErr}");
        }

        return outputPath;
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = stream.Read(buffer, offset, count - offset);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    public static async Task<VideoProbeInfo> ProbeFullAsync(string path, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = YouTubeService.FfprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add("v:0");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("stream=width,height,avg_frame_rate:format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(path);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffprobe.exe.");
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        var lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        int w = lines.Length > 0 && int.TryParse(lines[0], out var pw) ? pw : 1920;
        int h = lines.Length > 1 && int.TryParse(lines[1], out var ph) ? ph : 1080;

        int fpsNum = 60, fpsDen = 1;
        if (lines.Length > 2)
        {
            var parts = lines[2].Split('/');
            if (parts.Length == 2 && int.TryParse(parts[0], out var n) && int.TryParse(parts[1], out var d) && d > 0)
            {
                fpsNum = n;
                fpsDen = d;
            }
            else if (double.TryParse(lines[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f > 1)
            {
                fpsNum = (int)Math.Round(f * 1000);
                fpsDen = 1000;
            }
        }

        double dur = lines.Length > 3 && double.TryParse(lines[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var pd) ? pd : 0;
        return new VideoProbeInfo(w, h, fpsNum, fpsDen, dur);
    }
}
