using System;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

internal sealed class GpuPreview : IDisposable
{
    internal const long MappingSize = 64 + 8192L * 4320 * 4;
    private readonly MemoryMappedViewAccessor exchange;
    private readonly int[] sizes = new int[4];
    private int completed, pending;
    private IntPtr capture;

    [DllImport("GameTranslateCapture.dll")] private static extern int GpuOpen(IntPtr game, IntPtr window, out IntPtr capture);
    [DllImport("GameTranslateCapture.dll")] private static extern void GpuClose(IntPtr capture);
    [DllImport("GameTranslateCapture.dll")] private static extern int GpuPoll(IntPtr capture, out int width, out int height);
    [DllImport("GameTranslateCapture.dll")] private static extern int GpuPresent(IntPtr capture, int x, int y, int width, int height);
    [DllImport("GameTranslateCapture.dll")] private static extern int GpuOverlay(IntPtr capture, IntPtr pixels, int width, int height, int stride);
    [DllImport("GameTranslateCapture.dll")] private static extern int GpuReadStart(IntPtr capture, int scan,
        int x, int y, int width, int height, [Out] int[] sizes);
    [DllImport("GameTranslateCapture.dll")] private static extern int GpuReadFinish(IntPtr capture, IntPtr pixels);
    [DllImport("GameTranslateCapture.dll")] private static extern long GpuSnapshotTime(IntPtr capture);
    private bool hasSnapshotTime = true;

    internal GpuPreview(MemoryMappedViewAccessor exchange) { this.exchange = exchange; }
    internal bool Active { get { return capture != IntPtr.Zero; } }

    internal bool Open(IntPtr game, IntPtr window)
    {
        Dispose();
        try { return GpuOpen(game, window, out capture) >= 0 && Active; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
    }

    internal int Poll(out int width, out int height) { return GpuPoll(capture, out width, out height); }
    internal int Present(Rectangle bounds)
    {
        return GpuPresent(capture, bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    internal bool SetOverlay(Bitmap bitmap)
    {
        var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try { return GpuOverlay(capture, bits.Scan0, bitmap.Width, bitmap.Height, bits.Stride) >= 0; }
        finally { bitmap.UnlockBits(bits); }
    }

    internal unsafe void ReadForOcr(int revision)
    {
        int requested = exchange.ReadInt32(0);
        if (requested == 0 || requested == completed) return;
        System.Threading.Thread.MemoryBarrier();
        if (exchange.ReadInt32(4) != revision) { Complete(requested, -1); return; }
        if (pending != requested)
        {
            int kind = exchange.ReadInt32(8);
            if (kind != 1 && kind != 2) { Complete(requested, -1); return; }
            if (GpuReadStart(capture, kind == 1 ? 1 : 0, exchange.ReadInt32(12), exchange.ReadInt32(16),
                exchange.ReadInt32(20), exchange.ReadInt32(24), sizes) < 0)
            {
                Complete(requested, -1);
                return;
            }
            pending = requested;
        }
        byte* pointer = null;
        exchange.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        int result;
        try { result = GpuReadFinish(capture, new IntPtr(pointer + exchange.PointerOffset + 64)); }
        finally { exchange.SafeMemoryMappedViewHandle.ReleasePointer(); }
        if (result != 0) Complete(requested, result);
    }

    private void Complete(int requested, int result)
    {
        exchange.Write(36, result);
        if (result > 0)
        {
            for (int index = 0; index < sizes.Length; index++) exchange.Write(40 + index * 4, sizes[index]);
            long timestamp = 0;
            if (hasSnapshotTime)
                try { timestamp = GpuSnapshotTime(capture); }
                catch (EntryPointNotFoundException) { hasSnapshotTime = false; }
            exchange.Write(56, timestamp);
        }
        System.Threading.Thread.MemoryBarrier();
        exchange.Write(32, requested);
        completed = requested;
        pending = 0;
    }

    public void Dispose()
    {
        if (!Active) return;
        GpuClose(capture);
        capture = IntPtr.Zero;
        pending = 0;
    }
}
