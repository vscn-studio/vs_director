using System.Diagnostics;
using System.Threading.Channels;

namespace VSDirector.Rendering;

internal sealed class DirectorObsSharedFrameSink : IDirectorOffscreenFrameSink, IDisposable
{
    private readonly Guid viewId;
    private readonly int width;
    private readonly int height;
    private readonly DirectorObsSharedTransport transport;
    private readonly ReadbackSlot[] slots;
    private DirectorOpenGlPboApi? gl;
    private readonly Channel<ReadbackSlot> copies;
    private Task? publisher;
    private Exception? publishFailure;
    internal string FailureMessage => Volatile.Read(ref publishFailure)?.GetBaseException().Message ?? string.Empty;
    private long sequence;
    private int renderThreadId;
    private bool disposed;

    internal DirectorObsSharedFrameSink(
        Guid viewId,
        int width,
        int height,
        DirectorObsSharedTransport transport,
        int pboRingSize = 3)
    {
        this.viewId = viewId;
        this.width = width;
        this.height = height;
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        slots = Enumerable.Range(0, Math.Clamp(pboRingSize, 3, 8))
            .Select(_ => new ReadbackSlot())
            .ToArray();
        copies = Channel.CreateBounded<ReadbackSlot>(new BoundedChannelOptions(slots.Length)
        {
            SingleWriter = true,
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
    }

    internal bool PrepareLiveFrame(bool due)
    {
        if (disposed || Volatile.Read(ref publishFailure) is not null) return false;
        if (gl is not null)
        {
            EnsureGpuResources();
            DrainReadySlots();
        }
        if (!due) return false;
        if (FindFreeSlot() is not null) return true;
        transport.ReportDroppedVideoFrame();
        return false;
    }

    private ReadbackSlot? FindFreeSlot()
    {
        foreach (var slot in slots)
            if (slot.Fence == IntPtr.Zero && slot.Pixels == IntPtr.Zero) return slot;
        return null;
    }

    public void OnFrame(in DirectorOffscreenFrame frame)
    {
        if (disposed || frame.ViewId != viewId)
        {
            return;
        }
        if (frame.Width != width || frame.Height != height)
        {
            throw new InvalidOperationException("OBS offscreen frame dimensions changed during capture.");
        }

        EnsureGpuResources();
        ReadbackSlot? slot = FindFreeSlot();
        if (slot is null)
        {
            transport.ReportDroppedVideoFrame();
            return;
        }

        slot.Sequence = ++sequence;
        long timestamp = Stopwatch.GetTimestamp();
        slot.TimestampNanoseconds = timestamp / Stopwatch.Frequency * 1_000_000_000L
            + timestamp % Stopwatch.Frequency * 1_000_000_000L / Stopwatch.Frequency;
        slot.Fence = gl!.SubmitRead(slot.BufferId, width, height);
    }

    // Only the CPU copy runs off-thread. The GL thread keeps the buffer mapped
    // and unavailable for reuse until it observes CopyComplete.
    private async Task PublishFramesAsync()
    {
        await foreach (var slot in copies.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                transport.PublishVideo(slot.Pixels, slot.TimestampNanoseconds);
            }
            catch (Exception exception)
            {
                Volatile.Write(ref publishFailure, exception);
            }
            finally
            {
                Volatile.Write(ref slot.CopyComplete, true);
            }
        }
    }

    private void EnsureGpuResources()
    {
        if (gl is not null)
        {
            if (renderThreadId != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("OBS offscreen readback moved to another GL thread.");
            }
            return;
        }
        if (!DirectorOpenGlPboApi.TryCreate(out gl, out string error) || gl is null)
        {
            throw new NotSupportedException("OpenGL PBO readback is unavailable: " + error);
        }

        renderThreadId = Environment.CurrentManagedThreadId;
        publisher = Task.Run(PublishFramesAsync);
        foreach (ReadbackSlot slot in slots)
        {
            slot.BufferId = gl.CreatePixelPackBuffer(transport.FrameBytes);
        }
    }

    private void DrainReadySlots()
    {
        foreach (var completed in slots)
        {
            if (!Volatile.Read(ref completed.CopyComplete)) continue;
            if (!gl!.Unmap(completed.BufferId)) transport.ReportDroppedVideoFrame();
            completed.Pixels = IntPtr.Zero;
            completed.CopyComplete = false;
        }

        while (true)
        {
            ReadbackSlot? slot = null;
            foreach (ReadbackSlot candidate in slots)
                if (candidate.Fence != IntPtr.Zero && (slot is null || candidate.Sequence < slot.Sequence))
                    slot = candidate;
            if (slot is null) break;
            DirectorOpenGlPboApi.FenceStatus status = gl!.PollFence(slot.Fence);
            if (status == DirectorOpenGlPboApi.FenceStatus.Pending)
            {
                break;
            }
            if (status == DirectorOpenGlPboApi.FenceStatus.Failed)
            {
                ReleaseFence(slot);
                transport.ReportDroppedVideoFrame();
                continue;
            }

            IntPtr pointer = gl.MapReadOnly(slot.BufferId, transport.FrameBytes);
            if (pointer == IntPtr.Zero)
            {
                ReleaseFence(slot);
                transport.ReportDroppedVideoFrame();
                continue;
            }

            ReleaseFence(slot);
            slot.Pixels = pointer;
            if (!copies.Writer.TryWrite(slot))
            {
                _ = gl.Unmap(slot.BufferId);
                slot.Pixels = IntPtr.Zero;
                transport.ReportDroppedVideoFrame();
            }
        }
    }

    private void ReleaseFence(ReadbackSlot slot)
    {
        gl!.DeleteFence(slot.Fence);
        slot.Fence = IntPtr.Zero;
    }

    internal void CompleteGpuCleanupOnRenderThread()
    {
        Dispose();
        if (gl is null)
        {
            return;
        }
        if (renderThreadId != Environment.CurrentManagedThreadId)
        {
            throw new InvalidOperationException("OBS offscreen GPU cleanup must run on the GL thread.");
        }

        foreach (ReadbackSlot slot in slots)
        {
            if (slot.Fence != IntPtr.Zero)
            {
                gl.DeleteFence(slot.Fence);
                slot.Fence = IntPtr.Zero;
            }
            if (slot.Pixels != IntPtr.Zero)
            {
                _ = gl.Unmap(slot.BufferId);
                slot.Pixels = IntPtr.Zero;
            }
            gl.DeletePixelPackBuffer(slot.BufferId);
            slot.BufferId = 0;
        }
        gl = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        copies.Writer.TryComplete();
        publisher?.GetAwaiter().GetResult();
    }

    private sealed class ReadbackSlot
    {
        internal int BufferId;
        internal IntPtr Fence;
        internal IntPtr Pixels;
        internal bool CopyComplete;
        internal long Sequence;
        internal long TimestampNanoseconds;
    }
}
