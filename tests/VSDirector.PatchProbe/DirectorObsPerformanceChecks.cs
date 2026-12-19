using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Windowing.Desktop;
using Vintagestory.API.Client;
using VSDirector.Rendering;

internal static class DirectorObsPerformanceChecks
{
    internal static void Run()
    {
        var assembly = typeof(VSDirector.VSDirectorModSystem).Assembly;
        var pacing = AccessTools.Method(assembly.GetType("VSDirector.Rendering.DirectorLiveFramePacing", true), "IsDue")!;
        long slot = -1;
        bool Due(long milliseconds, int rate)
        {
            object[] args = [milliseconds, rate, slot];
            bool result = (bool)pacing.Invoke(null, args)!;
            slot = (long)args[2];
            return result;
        }
        if (!Due(0, 30) || Due(10, 30) || !Due(34, 30) || Due(35, 30)
            || !Due(1000, 30) || Due(1001, 30))
            throw new Exception("OBS frame pacing must skip repeated slots and avoid catch-up renders.");

        using var window = new NativeWindow(new NativeWindowSettings
        {
            StartVisible = false, ClientSize = new(64, 64), APIVersion = new Version(3, 3)
        });
        window.MakeCurrent();
        CheckLiveFileCapture(assembly);
        CheckLivePixels(true, false);
        CheckLivePixels(false, false);
        if (Environment.GetEnvironmentVariable("VSDIRECTOR_BENCH_NVENC") == "1")
        {
            for (int i = 0; i < 3; i++)
            {
                CheckLivePixels(false, true);
                CheckLivePixels(true, true);
            }
        }
        if (!OperatingSystem.IsWindows()) return;
        DirectorObsPreviewChecks.Run();
        var type = assembly.GetType("VSDirector.Rendering.DirectorObsSharedTransport", true)!;
        using var transport = (IDisposable)Activator.CreateInstance(type,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [4, 3], null)!;
        using var map = MemoryMappedFile.OpenExisting("Local\\VSDirector.Live");
        using var view = map.CreateViewAccessor();
        byte[] source = Enumerable.Range(0, 48).Select(i => (byte)(i * 5)).ToArray();
        IntPtr pixels = Marshal.AllocHGlobal(source.Length);
        try
        {
            Marshal.Copy(source, 0, pixels, source.Length);
            var publish = AccessTools.Method(type, "PublishVideo")!;
            for (int i = 1; i <= 3; i++)
            {
                source[0] = (byte)i;
                Marshal.Copy(source, 0, pixels, source.Length);
                publish.Invoke(transport, [pixels, (long)i * 100]);
                int active = view.ReadInt32(40);
                byte[] actual = new byte[source.Length];
                view.ReadArray(512L + active * source.Length, actual, 0, actual.Length);
                if (view.ReadInt64(48) != i || view.ReadInt64(56) != i * 100L || !source.SequenceEqual(actual))
                    throw new Exception("OBS shared frame publication lost bytes or metadata.");
            }
        }
        finally { Marshal.FreeHGlobal(pixels); }
        Console.WriteLine("PASS OBS frame pacing and shared-memory frame publication");
        CheckAsyncPublication(assembly, transport, view);
    }

    private static void CheckAsyncPublication(Assembly assembly, IDisposable transport, MemoryMappedViewAccessor view)
    {
        var type = assembly.GetType("VSDirector.Rendering.DirectorObsSharedFrameSink", true)!;
        var id = Guid.NewGuid();
        using var sink = (IDisposable)Activator.CreateInstance(type,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [id, 4, 3, transport, 3], null)!;
        var prepare = AccessTools.Method(type, "PrepareLiveFrame").CreateDelegate<Func<bool, bool>>(sink);
        long initial = view.ReadInt64(48);
        void Submit(int i)
        {
            if (!prepare(true)) throw new Exception("OBS rejected a frame with space in the ring");
            GL.ClearColor(i == 0 ? 1 : 0, i == 1 ? 1 : 0, i == 2 ? 1 : 0, 1);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            ((IDirectorOffscreenFrameSink)sink).OnFrame(new(id, "probe", i, 40 * i, 4, 3, 0, 0, 0, 0));
            GL.Finish();
        }

        try
        {
            // Hold the publisher while GL completes. No render-thread copy, wait or
            // premature reuse is allowed even when every slot has been mapped.
            lock (AccessTools.Field(transport.GetType(), "videoSync").GetValue(transport)!)
            {
                for (int i = 0; i < 3; i++) Submit(i);
                if (prepare(true) || view.ReadInt64(48) != initial || view.ReadInt64(80) != 1)
                    throw new Exception("Full OBS ring did not reject work before drawing");
            }
            if (!SpinWait.SpinUntil(() => view.ReadInt64(48) == initial + 3, 3000))
                throw new Exception("OBS publisher did not drain in order");
            int active = view.ReadInt32(40);
            if (view.ReadByte(512 + active * 48) != 255) throw new Exception("Last OBS frame is not blue");
            Submit(3);
            if (prepare(false)) throw new Exception("OBS drew a frame outside its time slot");
        }
        finally
        {
            AccessTools.Method(type, "CompleteGpuCleanupOnRenderThread").Invoke(sink, null);
        }
        if (view.ReadInt64(48) != initial + 4 || GL.GetError() != ErrorCode.NoError)
            throw new Exception("OBS teardown released mapped memory before publication");
        Console.WriteLine("PASS asynchronous OBS pixels, full-ring rejection, recovery and shutdown");
    }

    private static void CheckLivePixels(bool convert, bool benchmark)
    {
        // An even width that cannot be packed in four-byte texels must stay on BGRA.
        int w = benchmark ? 1920 : (convert ? 256 : 258), h = benchmark ? 1080 : 144, count = benchmark ? 120 : 4;
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) => ProbeDispatchProxy.DefaultValue(m.ReturnType));
        int texture = GL.GenTexture(), fbo = GL.GenFramebuffer();
        var id = Guid.NewGuid();
        string file = Path.Combine(Path.GetTempPath(), $"vsdirector-nv12-{id:N}.mp4");
        try
        {
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, w, h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, texture, 0);
            GL.Viewport(0, 0, w, h);
            GL.ClearColor(0, 0, 1, 1);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            GL.Enable(EnableCap.ScissorTest);
            GL.Scissor(0, h/2, w, h/2);
            GL.ClearColor(1, 0, 0, 1);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            GL.Disable(EnableCap.ScissorTest);
            using var sink = new DirectorOffscreenFfmpegSink(api, new()
            {
                ViewId = id, OutputPath = file, Width = w, Height = h, FramesPerSecond = 60, VideoQuality = 18,
                Encoder = benchmark ? DirectorOffscreenVideoEncoder.NvidiaNvenc : DirectorOffscreenVideoEncoder.Libx264,
                AllowSoftwareFallback = false
            });
            if (convert || !benchmark) AccessTools.Method(sink.GetType(), "PrepareLiveVideo").Invoke(sink, null);
            if ((int)AccessTools.Property(sink.GetType(), "FrameBytes").GetValue(sink)! != (convert ? w*h*3/2 : w*h*4))
                throw new Exception("Unexpected live readback size.");
            var prepare = AccessTools.Method(sink.GetType(), "PrepareLiveFrame").CreateDelegate<Func<long, bool, bool>>(sink);
            sink.Start();
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                long ms = (i * 1000L + 59) / 60;
                while (!prepare(ms, true))
                {
                    if (timer.Elapsed.TotalSeconds > 12 || sink.FailureMessage != "") throw new Exception("Video pipe stalled " + sink.FailureMessage);
                    Thread.Yield();
                }
                if (convert && i == 0)
                {
                    GL.PixelStore(PixelStoreParameter.PackRowLength, w + 4);
                    GL.PixelStore(PixelStoreParameter.PackSkipRows, 2);
                    GL.PixelStore(PixelStoreParameter.PackSkipPixels, 1);
                }
                sink.OnFrame(new(id, "live", i, ms, w, h, fbo, texture, 0, 0));
                if (convert && i == 0)
                {
                    int[] viewport = new int[4];
                    GL.GetInteger(GetPName.Viewport, viewport);
                    if (GL.GetInteger(GetPName.PackRowLength) != w + 4 || GL.GetInteger(GetPName.PackSkipRows) != 2
                        || GL.GetInteger(GetPName.PackSkipPixels) != 1 || !viewport.SequenceEqual([0, 0, w, h]))
                        throw new Exception("NV12 changed the engine's viewport or pixel packing.");
                    GL.PixelStore(PixelStoreParameter.PackRowLength, 0);
                    GL.PixelStore(PixelStoreParameter.PackSkipRows, 0);
                    GL.PixelStore(PixelStoreParameter.PackSkipPixels, 0);
                }
                if (i == 9) timer.Restart();
            }
            GL.Finish();
            var result = sink.Stop();
            timer.Stop();
            if (!result.Success || result.Statistics.EncodedFrames != count || result.Statistics.DuplicatedFrames != 0
                || GL.GetInteger(GetPName.DrawFramebufferBinding) != fbo || GL.GetInteger(GetPName.ReadFramebufferBinding) != fbo
                || GL.GetError() != ErrorCode.NoError) throw new Exception($"Live pixel conversion failed: {result}");
            var decode = new ProcessStartInfo("ffmpeg") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true };
            foreach (string arg in new[] { "-v","error","-i",file,"-frames:v","1","-f","rawvideo","-pix_fmt","rgb24","pipe:1" })
                decode.ArgumentList.Add(arg);
            using var process = Process.Start(decode)!;
            var rgb = new byte[w*h*3];
            process.StandardOutput.BaseStream.ReadExactly(rgb);
            process.WaitForExit();
            for (int y = 0; y < h; y++)
            {
                if (Math.Abs(y - h/2) < 4) continue;
                for (int x = 0; x < w; x += 17)
                    for (int c = 0; c < 3; c++)
                        if (Math.Abs(rgb[(y*w+x)*3+c] - (c == (y < h/2 ? 0 : 2) ? 255 : 0)) > 12)
                            throw new Exception($"Wrong live color or orientation at {x},{y}, channel {c}.");
            }
            Console.WriteLine($"PASS {result.Codec} {(convert ? "NV12" : "BGRA")} quality 18, red above blue, {count} frames, {timer.Elapsed.TotalMilliseconds:F1} ms");
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
            GL.Viewport(0, 0, 64, 64);
            GL.DeleteFramebuffer(fbo);
            GL.DeleteTexture(texture);
            File.Delete(file);
        }
    }

    private static void CheckLiveFileCapture(Assembly assembly)
    {
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) => ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var renderer = (DirectorOffscreenMultiViewRenderer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DirectorOffscreenMultiViewRenderer));
        var type = assembly.GetType("VSDirector.Rendering.DirectorLiveOffscreenSession", true)!;
        Guid id = Guid.NewGuid();
        string video = Path.Combine(Path.GetTempPath(), $"vsdirector-live-{id:N}.mp4");
        try
        {
            using var sink = new DirectorOffscreenFfmpegSink(api, new()
            {
                ViewId = id, OutputPath = video, Width = 64, Height = 64, FramesPerSecond = 30,
                Encoder = DirectorOffscreenVideoEncoder.Libx264
            });
            sink.Start();
            var session = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
                [renderer, id, "probe", 64, 64, (Func<double, DirectorOffscreenCameraPose?>)(_ => null), sink, false, ""], null)!;
            var render = AccessTools.Method(type, "ShouldRenderView")
                .CreateDelegate<Func<DirectorOffscreenMultiViewRenderer, DirectorOffscreenViewRequest, bool>>(session);
            var delta = AccessTools.Method(type, "RenderDelta")
                .CreateDelegate<Func<DirectorOffscreenMultiViewRenderer, DirectorOffscreenViewRequest, float, float>>(session);
            int drawn = 0;
            for (int i = 0; i < 120; i++)
            {
                long now = 123 + i * 1000 / 120;
                var view = new DirectorOffscreenViewRequest { ViewId = id, CaptureClockMilliseconds = now };
                if (!render(renderer, new DirectorOffscreenViewRequest()))
                    throw new Exception("Live pacing throttled a preview");
                if (!render(renderer, view)) continue;
                float dt = delta(renderer, view, 1f / 120);
                if (drawn > 0 && (dt < .024f || dt > .043f)) throw new Exception("Lost live animation time");
                GL.Clear(ClearBufferMask.ColorBufferBit);
                sink.OnFrame(new(id, "probe", i, now, 64, 64, 0, 0, 0, 0));
                drawn++;
                GL.Finish();
                // Poll on the render thread just as a non-output game frame would.
                if (render(renderer, view))
                    throw new Exception("Duplicate render in the same time slot");
                if (!SpinWait.SpinUntil(() => sink.Statistics.EncodedFrames == drawn, 3000))
                    throw new Exception("Skipped frames did not service pending FFmpeg readbacks");
            }
            var result = sink.Stop();
            if (!result.Success || drawn != 30 || result.Statistics.SubmittedReadbacks != 30
                || result.Statistics.EncodedFrames != 30 || result.Statistics.DuplicatedFrames != 0)
                throw new Exception($"Live 120 Hz to 30 fps capture failed: {drawn} renders, {result}");
            Console.WriteLine("PASS live FFmpeg at 120 Hz, 30 draws and 30 encoded frames, independent preview");
        }
        finally { File.Delete(video); }
    }
}
