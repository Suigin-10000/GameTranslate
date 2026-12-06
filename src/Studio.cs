using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class GamePreview : Control
{
    private static readonly Color Phosphor = Color.FromArgb(153, 217, 166);
    private Bitmap bezel;
    private Rectangle bezelBounds;
    internal Image Frame;
    internal int[] Pixels;
    internal int PixelWidth, PixelHeight;
    internal long FrameSerial;
    internal GpuPreview Gpu;
    private Size gpuSize;
    private bool overlayDirty, presentDirty;
    internal bool HasFrame { get { return Frame != null || Pixels != null || !gpuSize.IsEmpty; } }
    private IList<CaptionBounds> readingRanges = new CaptionBounds[0];
    private Point? dragStart;
    private Point dragEnd;
    internal bool SelectingRange { get; private set; }
    internal event Action<CaptionBounds> RangeSelected;
    internal event Action<int> RangeRemoved;

    internal void SetReadingRanges(IList<CaptionBounds> ranges)
    {
        readingRanges = ranges;
        RedrawRange();
    }

    internal void SelectRange(bool selecting)
    {
        SelectingRange = selecting;
        dragStart = null;
        Capture = false;
        Cursor = selecting ? Cursors.Cross : Cursors.Default;
        RedrawRange();
    }

    private void RedrawRange()
    {
        overlayDirty = true;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!SelectingRange)
        {
            if (placements.Exists(caption => caption.Bounds.Contains(e.Location) && caption.TextHeight > caption.Body.Height))
                Focus();
            return;
        }
        if (e.Button != MouseButtons.Left || !VideoBounds().Contains(e.Location)) return;
        dragStart = dragEnd = e.Location;
        Capture = true;
        RedrawRange();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragStart.HasValue) return;
        Rectangle video = VideoBounds();
        dragEnd = new Point(Math.Max(video.Left, Math.Min(video.Right, e.X)),
            Math.Max(video.Top, Math.Min(video.Bottom, e.Y)));
        RedrawRange();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture || !dragStart.HasValue) return;
        dragStart = null;
        RedrawRange();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        Rectangle video = VideoBounds();
        if (SelectingRange && e.Button == MouseButtons.Right && RangeRemoved != null)
        {
            for (int i = readingRanges.Count - 1; i >= 0; i--)
            {
                if (!ToPixels(readingRanges[i], video).Contains(e.Location)) continue;
                RangeRemoved(i);
                break;
            }
            return;
        }
        if (!dragStart.HasValue || e.Button != MouseButtons.Left) return;
        OnMouseMove(e);
        Rectangle box = DragBounds();
        dragStart = null;
        Capture = false;
        RedrawRange();
        if (box.Width < 8 || box.Height < 8 || video.IsEmpty) return;
        if (RangeSelected != null)
            RangeSelected(new CaptionBounds { x = (float)(box.X - video.X) / video.Width,
                y = (float)(box.Y - video.Y) / video.Height, w = (float)box.Width / video.Width,
                h = (float)box.Height / video.Height });
    }

    private Rectangle DragBounds()
    {
        Point start = dragStart.Value;
        return Rectangle.FromLTRB(Math.Min(start.X, dragEnd.X), Math.Min(start.Y, dragEnd.Y),
            Math.Max(start.X, dragEnd.X), Math.Max(start.Y, dragEnd.Y));
    }

    private void PaintReadingRange(Graphics graphics, Rectangle video)
    {
        if (!SelectingRange || !HasFrame) return;
        var boxes = new List<Rectangle>(readingRanges.Count + 1);
        foreach (CaptionBounds range in readingRanges) boxes.Add(ToPixels(range, video));
        if (dragStart.HasValue) boxes.Add(DragBounds());
        using (var shade = new Region(video))
        using (var dim = new SolidBrush(Color.FromArgb(94, 0, 0, 0)))
        using (var stroke = new Pen(Phosphor))
        {
            foreach (Rectangle box in boxes) shade.Exclude(box);
            graphics.FillRegion(dim, shade);
            foreach (Rectangle box in boxes)
                graphics.DrawRectangle(stroke, box.X, box.Y, Math.Max(0, box.Width - 1), Math.Max(0, box.Height - 1));
        }
        TextRenderer.DrawText(graphics, "ドラッグで追加  ・  右クリックで削除  ・  Esc で終了", titleFont,
            new Rectangle(video.Left + 6, video.Top + 6, video.Width - 12, 23), Phosphor,
            InstrumentSkin.Dark, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dib
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, Bits;
        internal uint Compression, ImageSize;
        internal int XPixels, YPixels;
        internal uint Colors, Important;
    }

    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern int StretchDIBits(IntPtr dc, int x, int y, int w, int h,
        int sx, int sy, int sw, int sh, IntPtr bits, ref Dib format, uint usage, uint operation);
    private Caption[] captions = new Caption[0];
    private Caption[] layoutSource;
    private Rectangle layoutViewport;
    private readonly List<CaptionPlacement> placements = new List<CaptionPlacement>();
    private bool measureNextPaint;
    internal event Action<CaptionMeasurement> CaptionPainted;
    private readonly Font captionFont = new Font("Yu Gothic UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
    internal int OverflowCount { get; private set; }

    internal Caption[] Captions
    {
        get { return captions; }
        set
        {
            bool matches = captions.Length == value.Length;
            for (int i = 0; matches && i < captions.Length; i++)
                matches = captions[i].text == value[i].text && captions[i].x == value[i].x
                    && captions[i].y == value[i].y && captions[i].w == value[i].w && captions[i].h == value[i].h
                    && captions[i].anchored == value[i].anchored && captions[i].paper == value[i].paper
                    && (captions[i].measurement == null ? 0 : captions[i].measurement.id)
                        == (value[i].measurement == null ? 0 : value[i].measurement.id)
                    && captions[i].source_lines == value[i].source_lines && SameBounds(captions[i].stamp, value[i].stamp)
                    && SameBounds(captions[i].source, value[i].source);
            if (matches) return;
            overlayDirty = true;
            captions = value;
            measureNextPaint = captions.Length > 0;
            if (captions.Length == 0)
            {
                OverflowCount = 0;
            }
            Invalidate();
        }
    }

    private sealed class CaptionPlacement
    {
        internal Rectangle Bounds, Body, Stamp, Mask;
        internal string Text;
        internal int TextHeight, Scroll;
        internal float FontSize;
        internal bool Anchored;
        internal int? Paper;
        internal CaptionMeasurement Measurement;
    }
    private static bool SameBounds(CaptionBounds a, CaptionBounds b)
    {
        return a == b || a != null && b != null && a.x == b.x && a.y == b.y && a.w == b.w && a.h == b.h;
    }
    internal string EmptyMessage = "ゲームをまっています";
    private readonly Font titleFont = new Font("Yu Gothic UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);

    internal GamePreview()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.Selectable, true);
        ResizeRedraw = true;
        BackColor = InstrumentSkin.Dark;
        ForeColor = Phosphor;
    }

    internal void SetFrame(Image next)
    {
        var old = Frame;
        Frame = next;
        Pixels = null;
        gpuSize = Size.Empty;
        overlayDirty = true;
        presentDirty = false;
        DoubleBuffered = true;
        if (old != null) old.Dispose();
        Invalidate();
    }

    internal int[] SetPixels(int[] pixels, int width, int height)
    {
        var old = Pixels;
        bool changed = PixelWidth != width || PixelHeight != height || old == null;
        Pixels = pixels;
        PixelWidth = width;
        PixelHeight = height;
        FrameSerial++;
        if (changed) Invalidate();
        else Invalidate(VideoBounds());
        return old;
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    private unsafe void PaintPixels(Graphics graphics, Rectangle viewport)
    {
        var format = new Dib { Size = 40, Width = PixelWidth, Height = -PixelHeight, Planes = 1, Bits = 32 };
        IntPtr dc = graphics.GetHdc();
        try
        {
            SetStretchBltMode(dc, 3);
            fixed (int* data = Pixels)
                StretchDIBits(dc, viewport.Left, viewport.Top, viewport.Width, viewport.Height,
                    0, 0, PixelWidth, PixelHeight, new IntPtr(data), ref format, 0, 0x00CC0020);
        }
        finally { graphics.ReleaseHdc(dc); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (Frame != null) Frame.Dispose();
            if (bezel != null) bezel.Dispose();
            titleFont.Dispose();
            captionFont.Dispose();
        }
        base.Dispose(disposing);
    }

    internal Rectangle VideoBounds()
    {
        var opening = Rectangle.Inflate(ClientRectangle, -10, -9);
        if (opening.Width < 16 || opening.Height < 16) return Rectangle.Empty;
        if (!HasFrame) return opening;
        int nativeWidth = !gpuSize.IsEmpty ? gpuSize.Width : Pixels != null ? PixelWidth : Frame.Width;
        int nativeHeight = !gpuSize.IsEmpty ? gpuSize.Height : Pixels != null ? PixelHeight : Frame.Height;
        double scale = Math.Min((double)opening.Width / nativeWidth, (double)opening.Height / nativeHeight);
        int width = Math.Max(1, (int)Math.Floor(nativeWidth * scale));
        int height = Math.Max(1, (int)Math.Floor(nativeHeight * scale));
        return new Rectangle(opening.Left + (opening.Width - width) / 2,
            opening.Top + (opening.Height - height) / 2, width, height);
    }

    private void EnsureBezel(Rectangle viewport)
    {
        if (bezel == null || bezel.Size != ClientSize || bezelBounds != viewport)
        {
            if (bezel != null) bezel.Dispose();
            bezel = InstrumentSkin.RenderBezel(ClientSize, viewport);
            bezelBounds = viewport;
        }
    }

    internal bool RememberGpuFrame(int width, int height)
    {
        bool frameArrived = width > 0 && height > 0;
        if (frameArrived && gpuSize != new Size(width, height))
        {
            gpuSize = new Size(width, height);
            overlayDirty = true;
        }
        return frameArrived;
    }

    internal void RequestPresent() { presentDirty = true; }

    internal int PresentGpu(int width, int height)
    {
        bool frameArrived = RememberGpuFrame(width, height);
        if (gpuSize.IsEmpty || (!frameArrived && !overlayDirty && !presentDirty)) return 0;
        DoubleBuffered = false;
        Rectangle viewport = VideoBounds();
        if (viewport.IsEmpty) return 0;
        if (overlayDirty || bezel == null || bezel.Size != ClientSize || bezelBounds != viewport)
        {
            EnsureBezel(viewport);
            using (var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb))
            {
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    var clip = graphics.Save();
                    graphics.ExcludeClip(viewport);
                    graphics.DrawImageUnscaled(bezel, 0, 0);
                    graphics.Restore(clip);
                    PaintCaptions(graphics, viewport);
                    PaintReadingRange(graphics, viewport);
                }
                if (!Gpu.SetOverlay(bitmap)) return -1;
            }
            overlayDirty = false;
        }
        int presented = Gpu.Present(viewport);
        presentDirty = presented == 0;
        if (presented > 0)
        {
            FrameSerial++;
            ReportPaint(viewport);
        }
        return presented;
    }

    protected override void OnResize(EventArgs e)
    {
        overlayDirty = true;
        base.OnResize(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!gpuSize.IsEmpty) { presentDirty = true; return; }
        Rectangle viewport = VideoBounds();
        if (viewport.IsEmpty || Width < 1 || Height < 1) return;
        EnsureBezel(viewport);
        if (!viewport.Contains(e.ClipRectangle) || !HasFrame)
            e.Graphics.DrawImageUnscaled(bezel, 0, 0);
        if (!HasFrame)
        {
            TextRenderer.DrawText(e.Graphics, EmptyMessage, titleFont, viewport, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }
        if (Pixels != null) PaintPixels(e.Graphics, viewport);
        else using (var sampling = new ImageAttributes())
        {
            sampling.SetWrapMode(WrapMode.TileFlipXY);
            e.Graphics.DrawImage(Frame, viewport, 0, 0, Frame.Width, Frame.Height, GraphicsUnit.Pixel, sampling);
        }
        PaintCaptions(e.Graphics, viewport);
        PaintReadingRange(e.Graphics, viewport);
        ReportPaint(e.ClipRectangle);
    }

    private void ReportPaint(Rectangle drawn)
    {
        if (!measureNextPaint || CaptionPainted == null) return;
        measureNextPaint = false;
        foreach (CaptionPlacement item in placements)
            if (item.Measurement != null && drawn.IntersectsWith(item.Body)) CaptionPainted(item.Measurement);
    }

    private void PaintCaptions(Graphics graphics, Rectangle viewport)
    {
        var videoClip = graphics.Save();
        graphics.SetClip(viewport, CombineMode.Intersect);
        PrepareCaptions(graphics, viewport);
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using (var ink = new SolidBrush(Color.White))
        using (var paper = new SolidBrush(Color.FromArgb(253, 7, 18, 9)))
        using (var outline = new Pen(Color.FromArgb(150, 55, 123, 66)))
        {
            foreach (var caption in placements)
            {
                if (!caption.Mask.IsEmpty && caption.Paper.HasValue)
                    using (var matchedPaper = new SolidBrush(Color.FromArgb(unchecked((int)0xff000000) | caption.Paper.Value)))
                        graphics.FillRectangle(matchedPaper, caption.Mask);
                var clip = graphics.Save();
                graphics.SetClip(caption.Bounds, CombineMode.Intersect);
                if (!caption.Stamp.IsEmpty) graphics.ExcludeClip(caption.Stamp);
                if (caption.Paper.HasValue)
                    using (var matchedPaper = new SolidBrush(Color.FromArgb(unchecked((int)0xff000000) | caption.Paper.Value)))
                        graphics.FillRectangle(matchedPaper, caption.Bounds);
                else graphics.FillRectangle(paper, caption.Bounds);
                if (!caption.Anchored)
                    graphics.DrawRectangle(outline, caption.Bounds.Left, caption.Bounds.Top,
                        caption.Bounds.Width - 1, caption.Bounds.Height - 1);
                graphics.SetClip(caption.Body, CombineMode.Intersect);
                Rectangle textBounds = caption.Body;
                textBounds.Y -= caption.Scroll;
                textBounds.Height = Math.Max(textBounds.Height, caption.TextHeight);
                using (var font = new Font(captionFont.FontFamily, caption.FontSize, captionFont.Style, GraphicsUnit.Pixel))
                    graphics.DrawString(caption.Text, font, ink, textBounds);
                graphics.Restore(clip);
                if (caption.TextHeight > caption.Body.Height)
                {
                    int range = caption.TextHeight - caption.Body.Height;
                    int track = caption.Body.Height;
                    int grip = Math.Min(track, Math.Max(5, track * track / caption.TextHeight));
                    int top = caption.Body.Top + (track - grip) * caption.Scroll / range;
                    using (var index = new SolidBrush(Phosphor))
                        graphics.FillRectangle(index, caption.Bounds.Right - 3, top, 2, grip);
                }
            }
        }
        graphics.Restore(videoClip);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        var caption = placements.Find(item => item.Bounds.Contains(e.Location) && item.TextHeight > item.Body.Height);
        if (caption == null) { base.OnMouseWheel(e); return; }
        caption.Scroll = Math.Max(0, Math.Min(caption.TextHeight - caption.Body.Height, caption.Scroll - e.Delta / 4));
        overlayDirty = true;
        Invalidate(caption.Bounds);
    }

    private static Rectangle ToPixels(CaptionBounds bounds, Rectangle viewport)
    {
        return Rectangle.FromLTRB(
            viewport.Left + (int)Math.Round(bounds.x * viewport.Width),
            viewport.Top + (int)Math.Round(bounds.y * viewport.Height),
            viewport.Left + (int)Math.Round((bounds.x + bounds.w) * viewport.Width),
            viewport.Top + (int)Math.Round((bounds.y + bounds.h) * viewport.Height));
    }

    private void PrepareCaptions(Graphics graphics, Rectangle viewport)
    {
        if (layoutSource == captions && layoutViewport == viewport) return;
        layoutSource = captions;
        layoutViewport = viewport;
        var previous = placements.ToArray();
        placements.Clear();
        OverflowCount = 0;
        var room = Rectangle.Inflate(viewport, -2, -2);
        if (room.Width < 28 || room.Height < 28)
        {
            foreach (Caption item in captions)
                if (!String.IsNullOrWhiteSpace(item.text)) OverflowCount++;
            return;
        }
        // Place detected game panels first so captions without reliable bounds cannot cover them.
        var ordered = new List<Caption>(captions);
        ordered.Sort((a, b) => a.anchored == b.anchored ? a.y.CompareTo(b.y) : a.anchored ? -1 : 1);
        foreach (Caption caption in ordered)
        {
            if (String.IsNullOrWhiteSpace(caption.text)) continue;
            Rectangle target = ToPixels(caption, viewport);
            Rectangle stamp = caption.stamp == null ? Rectangle.Empty : Rectangle.Inflate(ToPixels(caption.stamp, viewport), 2, 1);
            Rectangle mask = Rectangle.Empty;
            SizeF natural = graphics.MeasureString(caption.text, captionFont);
            bool oneLine = caption.text.IndexOf('\n') < 0 && natural.Height <= captionFont.GetHeight(graphics) * 1.35f;
            if (caption.anchored)
            {
                target.Intersect(viewport);
                if (oneLine && caption.source_lines == 1 && caption.source != null && natural.Width + 14 <= target.Width)
                {
                    Rectangle line = ToPixels(caption.source, viewport);
                    mask = Rectangle.Intersect(Rectangle.Inflate(line, 3, 3), target);
                    int width = (int)Math.Ceiling(natural.Width) + 12;
                    int height = (int)Math.Ceiling(natural.Height) + 6;
                    target = new Rectangle(Math.Max(target.Left, Math.Min(target.Right - width, line.Left - 4)),
                        Math.Max(target.Top, Math.Min(target.Bottom - height, line.Top - 3)), width, height);
                }
            }
            else
            {
                int width = Math.Min(room.Width, Math.Max(22, Math.Min(
                    (int)Math.Ceiling(natural.Width) + 12, Math.Max(180, Math.Min(target.Width + 12, 480)))));
                int padding = Math.Min(8, Math.Max(3, width / 70));
                int height = (int)Math.Ceiling(graphics.MeasureString(caption.text, captionFont, width - 2 * padding).Height) + 7;
                height = Math.Min(room.Height, Math.Max(12, height));
                int x = Math.Max(room.Left, Math.Min(room.Right - width, target.Left));
                int y = Math.Max(room.Top, Math.Min(room.Bottom - height, target.Top));
                if (!FindPlacement(room, new Rectangle(x, y, width, height), out target))
                {
                    OverflowCount++;
                    continue;
                }
            }
            if (target.Width < 24 || target.Height < 23 ||
                (caption.anchored && placements.Exists(item => item.Bounds.IntersectsWith(target))))
            {
                OverflowCount++;
                continue;
            }
            var body = Rectangle.Inflate(target, -Math.Min(8, Math.Max(3, target.Width / 70)), -3);
            if (!stamp.IsEmpty && stamp.Top > body.Top + body.Height / 2)
                body.Height = Math.Min(body.Height, stamp.Top - body.Top);
            float fontSize = captionFont.Size;
            int textHeight;
            while (true)
            {
                using (var font = new Font(captionFont.FontFamily, fontSize, captionFont.Style, GraphicsUnit.Pixel))
                    textHeight = (int)Math.Ceiling(graphics.MeasureString(caption.text, font, body.Width).Height);
                if (textHeight <= body.Height || fontSize <= 14) break;
                fontSize -= .5f;
            }
            var old = Array.Find(previous, item => item.Text == caption.text && item.Anchored == caption.anchored);
            int scroll = old == null ? 0 : Math.Min(old.Scroll, Math.Max(0, textHeight - body.Height));
            if (textHeight > body.Height) OverflowCount++;
            placements.Add(new CaptionPlacement { Bounds = target, Stamp = stamp, Body = body, Mask = mask, Anchored = caption.anchored, Paper = caption.paper,
                Text = caption.text, TextHeight = textHeight, FontSize = fontSize, Scroll = scroll,
                Measurement = caption.measurement });
        }
    }


    private bool FindPlacement(Rectangle room, Rectangle origin, out Rectangle result)
    {
        result = Rectangle.Empty;
        if (origin.Height > room.Height) return false;
        var rows = new List<int> { origin.Top, room.Top, room.Bottom - origin.Height };
        foreach (var item in placements)
        {
            rows.Add(item.Bounds.Bottom + 3);
            rows.Add(item.Bounds.Top - origin.Height - 3);
        }
        int best = Int32.MaxValue;
        foreach (int y in rows)
        {
            var candidate = new Rectangle(origin.X, y, origin.Width, origin.Height);
            int distance = Math.Abs(y - origin.Top);
            if (distance >= best || !room.Contains(candidate)) continue;
            var separated = Rectangle.Inflate(candidate, 2, 2);
            if (placements.Exists(item => item.Bounds.IntersectsWith(separated))) continue;
            result = candidate;
            best = distance;
        }
        return !result.IsEmpty;
    }


}

public class CaptionBounds
{
    public float x { get; set; }
    public float y { get; set; }
    public float w { get; set; }
    public float h { get; set; }
}

public sealed class Caption : CaptionBounds
{
    public string text { get; set; }
    public bool anchored { get; set; }
    public int? paper { get; set; }
    public CaptionBounds stamp { get; set; }
    public CaptionBounds source { get; set; }
    public int source_lines { get; set; }
    public CaptionMeasurement measurement { get; set; }
}

public sealed class CaptionMeasurement
{
    public int id { get; set; }
    public string source { get; set; }
    public string engine { get; set; }
    public double captured { get; set; }
    public double started { get; set; }
    public double recognized { get; set; }
    public double translating { get; set; }
    public double translated { get; set; }
    public double readback_ms { get; set; }
}

public sealed class WorkerMessage
{
    public string kind { get; set; }
    public int slot { get; set; }
    public long sequence { get; set; }
    public int pixel_width { get; set; }
    public int pixel_height { get; set; }
    public int capture_fps { get; set; }
    public string capture_backend { get; set; }
    public string message { get; set; }
    public int revision { get; set; }
    public Caption[] boxes { get; set; }
    public int skipped { get; set; }
    public int pending { get; set; }
    public int ai_ms { get; set; }
    public int source_width { get; set; }
    public int source_height { get; set; }
    public int total_ms { get; set; }
    public int ocr_ms { get; set; }
    public int translate_ms { get; set; }
}

internal sealed class Studio : AspectRatioWindow
{
    private static readonly Color Ink = Color.FromArgb(184, 221, 188);
    private static readonly Color Muted = Color.FromArgb(117, 165, 125);
    private static readonly Color Canvas = Color.FromArgb(5, 11, 6);
    private static readonly Color Card = Color.FromArgb(11, 24, 13);
    private static readonly Color ControlColor = Color.FromArgb(17, 35, 19);
    private static readonly Color Accent = Color.FromArgb(110, 197, 127);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    [STAThread]
    private static void Main()
    {
        try
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Studio());
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "ゲーム翻訳", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly ConcurrentQueue<WorkerMessage> messages = new ConcurrentQueue<WorkerMessage>();
    private readonly GamePreview preview = new GamePreview();
    private readonly GameListBox games = new GameListBox();
    private readonly Label active = new Label();
    private readonly Label status = new Label();
    private readonly Label captureStatus = new Label();
    private readonly Label levelText = new Label();
    private readonly ToolTip tips = new ToolTip();
    private readonly Label hardwareStatus = new Label();
    private readonly Panel previewHost = new Panel();
    private readonly SetupStatusPanel setupPanel = new SetupStatusPanel();
    private readonly SetupIntroPanel setupIntro = new SetupIntroPanel();
    private bool setupApproved;
    private readonly StartupPanel startupPanel = new StartupPanel();
    private readonly TranslationDrawer drawer = new TranslationDrawer();
    private readonly TranslationDrawer textView = new TranslationDrawer { Dock = DockStyle.Fill };
    private readonly CaptureTab captureTab = new CaptureTab("キャプチャー");
    private readonly CaptureTab textTab = new CaptureTab("訳文のみ");
    private readonly Button selectRange = ToolButton("範囲指定", 70);
    private readonly Button resetRange = ToolButton("全画面に戻す", 88);
    private static readonly CaptionBounds[] NoReadingRanges = new CaptionBounds[0];
    private readonly Dictionary<string, List<CaptionBounds>> readingRanges =
        new Dictionary<string, List<CaptionBounds>>(StringComparer.OrdinalIgnoreCase);
    private readonly DrawerLockButton drawerLock = new DrawerLockButton();
    private readonly DrawerToggleButton drawerToggle = new DrawerToggleButton();
    private readonly TranslationBadge translationBadge = new TranslationBadge();
    private readonly Button displayOverlay = ToolButton("画面", 37);
    private readonly Button displayPanel = ToolButton("パネル", 43);
    private static readonly Caption[] EmptyCaptions = new Caption[0];
    private Caption[] confirmedCaptions = EmptyCaptions;
    private bool panelMode, drawerOpen, translationBusy, translationOnly;
    private readonly HardwareMeter hardware = new HardwareMeter();
    private string translationModel = "auto";
    private DateTime nextHardwareStatus;
    private readonly Button[] frameRates = new Button[2];
    private int captureFps = 60;
    private DateTime frameMeterStart = DateTime.UtcNow;
    private int frameCounter, visibleFps, sourceFps;
    private string captureBackend = String.Empty;
    private int[] previewBackBuffer;
    private MemoryMappedFile previewMemory;
    private MemoryMappedFile gpuMemory;
    private MemoryMappedViewAccessor gpuView;
    private GpuPreview gpu;
    private readonly Stopwatch captureClock = Stopwatch.StartNew();
    private readonly Queue<int> recentMeasurements = new Queue<int>();
    private readonly HashSet<int> measuredCaptions = new HashSet<int>();
    private readonly Dictionary<string, Queue<int>> latencySamples = new Dictionary<string, Queue<int>>();
    private double nextPresent, gpuOpened;
    private int acquired;
    private MemoryMappedViewAccessor previewView;
    private const int SlotBytes = 8 + 1280 * 720 * 4;

    private readonly Button[] presets = new Button[3];
    private static readonly int[] PresetLevels = { 10, 4, 7 };
    private readonly FrequencyMeter meter = new FrequencyMeter();
    private int level = 7;
    private readonly Label lamp = new Label();
    private readonly Button add = MakeButton("+", false);
    private static readonly object AddRow = new object();
    private readonly Panel gameList = new Panel();
    private int hoveredRow = -1;
    private bool reading;
    private bool haveFrame;
    private readonly InstrumentSelector shortText = new InstrumentSelector();
    private static readonly int[] TranslationLimits = { 10, 20, 30 };
    private readonly Button pause;
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private readonly System.Windows.Forms.Timer drawerTimer = new System.Windows.Forms.Timer();
    private readonly System.Windows.Forms.Timer setupTimer = new System.Windows.Forms.Timer();
    private readonly string data = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
    private Process worker;
    private Process setup;
    private DateTime setupStarted;
    private WorkerMessage newestFrame;
    private IntPtr target;
    private int targetPid;
    private int revision;
    private bool ready, paused, failed;
    private DateTime lastCheck, lastFrame;

    internal Studio()
    {
        Text = "ゲーム翻訳";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Canvas;
        ForeColor = Ink;
        Font = new Font("Yu Gothic UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(6), ColumnCount = 2, RowCount = 1 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 211));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.SizeChanged += delegate { root.ColumnStyles[0].Width = root.Width < 960 ? 175 : 211; };
        Controls.Add(root);

        var sidebar = new InstrumentPlate { Dock = DockStyle.Fill, BackColor = Card, Padding = new Padding(5), Margin = new Padding(0, 0, 6, 0), ColumnCount = 1, RowCount = 2 };
        sidebar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(sidebar, 0, 0);
        var gameHeading = LabelFor("ゲーム", 13, true);
        gameHeading.ForeColor = Accent;
        sidebar.Controls.Add(gameHeading, 0, 0);
        games.Dock = DockStyle.Fill;
        games.BackColor = Color.FromArgb(7, 18, 9);
        games.ForeColor = Ink;
        games.BorderStyle = BorderStyle.None;
        games.DrawMode = DrawMode.OwnerDrawFixed;
        games.ItemHeight = 19;
        games.DrawItem += DrawGame;
        games.RemoveHit = RemoveRowAt;
        games.RemoveRequested = RemoveGame;
        games.MouseMove += delegate(object sender, MouseEventArgs e) { SetGameHover(GameRowAt(e.Location)); };
        games.MouseLeave += delegate { SetGameHover(-1); };
        games.KeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.KeyCode == Keys.Delete && games.SelectedItem is string)
            {
                RemoveGame(games.SelectedIndex);
                e.SuppressKeyPress = true;
            }
        };
        gameList.Dock = DockStyle.Fill;
        gameList.Margin = Padding.Empty;
        gameList.Controls.Add(games);
        sidebar.Controls.Add(gameList, 0, 1);
        add.Dock = DockStyle.None;
        add.Size = new Size(23, 19);
        gameList.Controls.Add(add);
        add.BringToFront();
        add.AccessibleName = "ゲームをふやす";
        add.TabStop = true;
        add.Text = "";
        add.BackColor = Color.FromArgb(124, 60, 65);
        add.ForeColor = Color.FromArgb(255, 227, 229);
        add.FlatAppearance.BorderColor = Color.FromArgb(172, 93, 99);
        add.FlatAppearance.MouseOverBackColor = Color.FromArgb(153, 75, 82);
        add.FlatAppearance.MouseDownBackColor = Color.FromArgb(110, 48, 55);
        add.Paint += delegate(object sender, PaintEventArgs e) {
            int x = (add.ClientSize.Width - 1) / 2, y = (add.ClientSize.Height - 1) / 2;
            using (var ink = new SolidBrush(add.ForeColor))
            {
                e.Graphics.FillRectangle(ink, x - 5, y - 1, 11, 3);
                e.Graphics.FillRectangle(ink, x - 1, y - 5, 3, 11);
            }
        };

        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty };
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.Controls.Add(main, 1, 0);

        var top = new InstrumentPlate { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            BackColor = Card, Margin = Padding.Empty, Padding = new Padding(8, 4, 8, 4) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.Controls.Add(top, 0, 0);
        active.Dock = DockStyle.Fill;
        active.AutoEllipsis = true;
        active.TextAlign = ContentAlignment.MiddleCenter;
        top.Controls.Add(active, 1, 0);
        pause = ToolButton("停止", 36);
        pause.Anchor = AnchorStyles.Right;
        var topActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false,
            FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
        topActions.Controls.Add(pause);
        drawerLock.Margin = new Padding(1, 1, 2, 0);
        topActions.Controls.Add(drawerLock);
        drawerToggle.Margin = new Padding(1, 1, 2, 0);
        topActions.Controls.Add(drawerToggle);
        top.Controls.Add(topActions, 2, 0);
        LoadDrawerPreference();
        drawerLock.Click += delegate { ChangeDrawerPreference(); };
        drawerToggle.Click += delegate {
            if (drawerLock.Pinned) return;
            SetDisplayMode(!drawerOpen);
        };

        var tools = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true,
            BackColor = Card, Margin = new Padding(0, 1, 0, 0), Padding = new Padding(9, 3, 9, 0) };
        var items = new FlowLayoutPanel { WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty };
        tools.Controls.Add(items);
        main.Controls.Add(tools, 0, 1);
        var limits = ToolGroup(items);
        var ruleLabel = ToolLabel(limits, "翻訳制限");
        ConfigureSelector(shortText, "翻訳制限の文字数", 52);
        foreach (int value in TranslationLimits) shortText.Items.Add(value);
        string cutoffFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "short-text-limit.txt");
        int limit = 30;
        try {
            int saved;
            if (File.Exists(cutoffFile) && Int32.TryParse(File.ReadAllText(cutoffFile), out saved))
                limit = saved >= 25 ? 30 : saved >= 15 ? 20 : 10;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        shortText.SelectedItem = limit;
        limits.Controls.Add(shortText);
        const string rule = "選んだ文字数以下は翻訳の対象から外します。空白は数えません。";
        tips.SetToolTip(ruleLabel, rule);
        tips.SetToolTip(shortText, rule);
        shortText.SelectedIndexChanged += delegate {
            try { File.WriteAllText(cutoffFile, shortText.SelectedItem.ToString()); }
            catch (IOException error) { status.Text = error.Message; }
            catch (UnauthorizedAccessException error) { status.Text = error.Message; }
            RefreshSettings();
        };
        var frequency = ToolGroup(items);
        var frequencyLabel = ToolLabel(frequency, "読み取り頻度");
        string frequencyFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "capture-level.txt");
        try
        {
            int saved;
            if (File.Exists(frequencyFile) && Int32.TryParse(File.ReadAllText(frequencyFile), out saved))
                level = Math.Max(1, Math.Min(10, saved));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        const string frequencyHelp = "文字を読み直す頻度です。数字が大きいほど、変わった文章を早く読み取ります。";
        tips.SetToolTip(frequencyLabel, frequencyHelp);
        meter.Margin = Padding.Empty;
        meter.Size = new Size(88, 22);
        meter.Level = level;
        frequency.Controls.Add(meter);
        tips.SetToolTip(meter, frequencyHelp);
        meter.LevelChanged += delegate {
            level = meter.Level;
            try { File.WriteAllText(frequencyFile, level.ToString()); }
            catch (IOException error) { status.Text = error.Message; }
            catch (UnauthorizedAccessException error) { status.Text = error.Message; }
            RefreshSettings();
        };
        levelText.Size = new Size(29, 22);
        levelText.ForeColor = Muted;
        levelText.TextAlign = ContentAlignment.MiddleRight;
        levelText.Margin = Padding.Empty;
        frequency.Controls.Add(levelText);
        lamp.Text = "●";
        lamp.Size = new Size(14, 26);
        lamp.Margin = new Padding(1, 0, 0, 0);
        lamp.TextAlign = ContentAlignment.MiddleCenter;
        lamp.AccessibleName = "キャプチャランプ";
        captureStatus.Dock = DockStyle.Fill;
        captureStatus.TextAlign = ContentAlignment.MiddleLeft;
        captureStatus.AutoEllipsis = true;
        var presetGroup = ToolGroup(items);
        ToolLabel(presetGroup, "プリセット");
        string[] presetNames = { "Action", "Novel", "RPG" };
        for (int i = 0; i < presets.Length; i++)
        {
            int preset = PresetLevels[i];
            var button = ToolButton(presetNames[i], i == 2 ? 35 : 42);
            button.Click += delegate { meter.Level = preset; };
            tips.SetToolTip(button, "文字の読み取り頻度を " + preset + " に設定");
            presets[i] = button;
            presetGroup.Controls.Add(button);
        }
        var fpsGroup = ToolGroup(items);
        ToolLabel(fpsGroup, "FPS設定");
        for (int i = 0; i < frameRates.Length; i++)
        {
            int fps = i == 0 ? 30 : 60;
            var button = ToolButton(fps + " FPS", 40);
            button.Click += delegate { if (captureFps != fps) { captureFps = fps; RefreshSettings(); } };
            tips.SetToolTip(button, "キャプチャーの上限を " + fps + " FPS に設定");
            frameRates[i] = button;
            fpsGroup.Controls.Add(button);
        }
        var modelGroup = ToolGroup(items);
        modelGroup.Margin = new Padding(0, 0, 12, 0);
        ToolLabel(modelGroup, "モデル");
        var models = new InstrumentSelector();
        ConfigureSelector(models, "翻訳モデル", 135);
        ConfigureModels(models);
        modelGroup.Controls.Add(models);
        var displayGroup = ToolGroup(items);
        displayGroup.Margin = Padding.Empty;
        ToolLabel(displayGroup, "表示先");
        displayOverlay.Click += delegate { SetDisplayMode(false); };
        displayPanel.Click += delegate { SetDisplayMode(true); };
        tips.SetToolTip(displayOverlay, "確定した訳をキャプチャー上に表示します。");
        tips.SetToolTip(displayPanel, "確定した訳を右側のパネルに表示します。");
        displayGroup.Controls.Add(displayOverlay);
        displayGroup.Controls.Add(displayPanel);
        var tabs = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty,
            Padding = new Padding(4, 0, 0, 0), BackColor = Canvas };
        tabs.AccessibleName = "キャプチャーの表示方法";
        captureTab.Click += delegate { SetCaptureView(false); };
        textTab.Click += delegate { SetCaptureView(true); };
        tabs.Controls.Add(captureTab);
        tabs.Controls.Add(textTab);
        selectRange.Margin = new Padding(10, 3, 3, 0);
        resetRange.Margin = new Padding(0, 3, 0, 0);
        selectRange.Click += delegate {
            preview.SelectRange(!preview.SelectingRange);
            UpdateRangeActions();
        };
        resetRange.Click += delegate { ApplyReadingRanges(new List<CaptionBounds>()); };
        preview.RangeSelected += delegate(CaptionBounds range) {
            var ranges = new List<CaptionBounds>(CurrentReadingRanges()) { range };
            ApplyReadingRanges(ranges);
        };
        preview.RangeRemoved += delegate(int index) {
            var ranges = new List<CaptionBounds>(CurrentReadingRanges());
            ranges.RemoveAt(index);
            ApplyReadingRanges(ranges);
        };
        tips.SetToolTip(selectRange, "ドラッグで範囲を追加し、右クリックで削除できます。完了または Esc で終了します。");
        tips.SetToolTip(resetRange, "すべての指定を解除して、ゲーム画面全体を読み取ります。");
        tabs.Controls.Add(selectRange);
        tabs.Controls.Add(resetRange);
        tabs.SizeChanged += delegate {
            int available = tabs.ClientSize.Width - tabs.Padding.Horizontal;
            bool compact = available < 387;
            int half = Math.Max(1, available / 2 - 3);
            captureTab.Width = textTab.Width = Math.Min(105, half);
            selectRange.Width = Math.Min(70, half);
            resetRange.Width = Math.Min(88, half);
            selectRange.Margin = new Padding(compact ? 0 : 10, 3, 3, 0);
            tabs.SetFlowBreak(textTab, compact);
            main.RowStyles[2].Height = compact ? 51 : 26;
        };
        main.Controls.Add(tabs, 0, 2);
        preview.Margin = Padding.Empty;
        previewHost.Dock = DockStyle.Fill;
        previewHost.Margin = Padding.Empty;
        previewHost.Controls.Add(preview);
        previewHost.Controls.Add(drawer);
        drawer.BringToFront();
        previewHost.Controls.Add(translationBadge);
        translationBadge.BringToFront();
        previewHost.Controls.Add(textView);
        textView.BringToFront();
        preview.CaptionPainted += delegate(CaptionMeasurement measurement) { RecordCaptionPaint(measurement, "画面"); };
        textView.CaptionPainted += delegate(CaptionMeasurement measurement) { RecordCaptionPaint(measurement, "訳文のみ"); };
        drawer.CaptionPainted += delegate(CaptionMeasurement measurement) { RecordCaptionPaint(measurement, "パネル"); };
        previewHost.Controls.Add(setupPanel);
        setupPanel.BringToFront();
        previewHost.Controls.Add(startupPanel);
        previewHost.Controls.Add(setupIntro);
        setupIntro.BeginRequested += delegate { setupApproved = true; StartOrSetup(); };
        setupPanel.RetryRequested += delegate { StartOrSetup(); };
        previewHost.SizeChanged += delegate { UpdateDrawer(); };
        main.Controls.Add(previewHost, 0, 3);
        UpdateCaptureTabs();
        status.Dock = DockStyle.Fill;
        status.ForeColor = Color.FromArgb(125, 189, 135);
        status.Font = new Font("Yu Gothic UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.Padding = new Padding(10, 0, 0, 0);
        status.BackColor = Color.FromArgb(9, 20, 11);
        status.AutoEllipsis = true;
        status.Text = "じゅんびしています…";
        var footerStatus = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1,
            Margin = Padding.Empty, BackColor = status.BackColor };
        footerStatus.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 15));
        footerStatus.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 165));
        footerStatus.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footerStatus.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        hardwareStatus.AutoSize = true;
        hardwareStatus.Dock = DockStyle.Fill;
        hardwareStatus.TextAlign = ContentAlignment.MiddleRight;
        hardwareStatus.Padding = new Padding(4, 0, 6, 0);
        hardwareStatus.ForeColor = Muted;
        tips.SetToolTip(hardwareStatus, "PC全体の使用率。温度は取得できる項目に表示します。");
        footerStatus.Controls.Add(lamp, 0, 0);
        footerStatus.Controls.Add(captureStatus, 1, 0);
        footerStatus.Controls.Add(status, 2, 0);
        footerStatus.Controls.Add(hardwareStatus, 3, 0);
        main.Controls.Add(footerStatus, 0, 4);
        main.SizeChanged += delegate {
            hardwareStatus.Visible = main.ClientSize.Width >= 475;
            main.RowStyles[1].Height = main.ClientSize.Width < items.PreferredSize.Width + tools.Padding.Horizontal ? 46 : 31;
        };
        LoadReadingRanges();
        LoadGames();
        games.SelectedIndexChanged += delegate {
            if (games.SelectedItem == AddRow)
            {
                games.SelectedIndex = selectedGame == null ? -1 : games.Items.IndexOf(selectedGame);
                return;
            }
            string current = games.SelectedItem as string;
            if (current == selectedGame) return;
            selectedGame = current;
            RefreshSelection(); SwitchTarget(IntPtr.Zero); lastCheck = DateTime.MinValue;
        };
        selectedGame = games.SelectedItem as string;
        if (selectedGame == null)
            SetWaiting("左の「＋」からゲームを追加してください");
        add.Click += delegate { AddGame(); };
        pause.Click += delegate {
            paused = !paused;
            pause.Text = paused ? "再開" : "停止";
            SwitchTarget(IntPtr.Zero);
            lastCheck = DateTime.MinValue;
            SetWaiting(paused ? "とまっています" : "ゲームをまっています");
        };
        UpdateGameActions();
        RefreshSelection();
        RefreshSettings();
        Shown += delegate { UpdateGameActions(); UpdateDrawer(); hardware.Start(); StartOrSetup(); };
        timer.Interval = 10;
        timer.Tick += delegate { UpdateStudio(); };
        drawerTimer.Interval = 15;
        drawerTimer.Tick += delegate { UpdateDrawer(); };
        setupTimer.Interval = 150;
        setupTimer.Tick += delegate { UpdateSetup(); };
    }

    private static Label LabelFor(string text, int size, bool heading)
    {
        return new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Yu Gothic UI", 11, heading ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel),
            ForeColor = heading ? Ink : Muted, Margin = Padding.Empty };
    }

    private static Button MakeButton(string text, bool primary)
    {
        var button = new Button { Text = text, Dock = DockStyle.Fill, BackColor = primary ? Accent : ControlColor,
            ForeColor = primary ? Canvas : Ink, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(47, 93, 53);
        return button;
    }

    private static Button ToolButton(string text, int width)
    {
        bool latin = text[0] < 128;
        var font = new Font(latin ? "Segoe UI" : "Yu Gothic UI", latin ? 10 : 11,
            FontStyle.Regular, GraphicsUnit.Pixel);
        var measured = TextRenderer.MeasureText(text, font, new Size(4096, 4096),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        var button = new ToolbarButton { Text = text, BackColor = ControlColor, ForeColor = Ink,
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, Size = new Size(Math.Max(width, measured.Width + 6), 20),
            Margin = new Padding(1, 1, 1, 0), Font = font };
        button.FlatAppearance.BorderColor = Color.FromArgb(47, 93, 53);
        return button;
    }

    private static FlowLayoutPanel ToolGroup(FlowLayoutPanel parent)
    {
        var group = new FlowLayoutPanel { WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 16, 0) };
        parent.Controls.Add(group);
        return group;
    }

    private static Label ToolLabel(FlowLayoutPanel group, string text)
    {
        var label = LabelFor(text, 11, true);
        label.Dock = DockStyle.None;
        label.Size = new Size(TextRenderer.MeasureText(text, label.Font).Width + 4, 22);
        label.ForeColor = Accent;
        label.Margin = new Padding(0, 0, 4, 0);
        group.Controls.Add(label);
        return label;
    }

    private static void ConfigureSelector(InstrumentSelector selector, string name, int width)
    {
        selector.AccessibleName = name;
        selector.BackColor = Canvas;
        selector.ForeColor = Ink;
        selector.FlatStyle = FlatStyle.Flat;
        selector.Width = width;
        selector.Margin = new Padding(0, 1, 0, 0);
    }

    private static readonly string[] ModelKeys = { "auto", "hymt2", "fast" };
    private string ModelFile { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "translation-model.txt"); } }

    private void ConfigureModels(InstrumentSelector choices)
    {
        choices.Items.AddRange(new object[] { "自動（文章はAI）", "Hy-MT2（精度優先）", "高速翻訳" });
        try
        {
            if (File.Exists(ModelFile))
            {
                string saved = File.ReadAllText(ModelFile).Trim();
                if (Array.IndexOf(ModelKeys, saved) >= 0) translationModel = saved;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        choices.SelectedIndex = Array.IndexOf(ModelKeys, translationModel);
        choices.SelectedIndexChanged += delegate {
            if (choices.SelectedIndex < 0) return;
            translationModel = ModelKeys[choices.SelectedIndex];
            try { File.WriteAllText(ModelFile, translationModel); }
            catch (IOException error) { status.Text = error.Message; }
            catch (UnauthorizedAccessException error) { status.Text = error.Message; }
            SendCapture(target, true);
        };
        tips.SetToolTip(choices, "自動では短い項目を高速翻訳し、文章や会話にHy-MT2を使います。");
    }


    private void UpdateGameActions()
    {
        SetGameHover(GameRowAt(games.PointToClient(Cursor.Position)));
        int footer = games.Items.IndexOf(AddRow);
        Rectangle footerBounds = footer >= 0 ? games.GetItemRectangle(footer) : Rectangle.Empty;
        add.Visible = !footerBounds.IsEmpty && games.ClientRectangle.Contains(footerBounds);
        if (add.Visible)
        {
            int width = Math.Min(54, Math.Max(1, footerBounds.Width - 10));
            add.Bounds = new Rectangle(footerBounds.Left + (footerBounds.Width - width) / 2,
                footerBounds.Top + 1, width, footerBounds.Height - 2);
        }
    }

    private int GameRowAt(Point point)
    {
        if (!games.ClientRectangle.Contains(point)) return -1;
        int row = games.IndexFromPoint(point);
        return row >= 0 && row < games.Items.Count && games.Items[row] is string &&
            games.GetItemRectangle(row).Contains(point) ? row : -1;
    }

    private void SetGameHover(int row)
    {
        if (row == hoveredRow) return;
        hoveredRow = row;
        games.Invalidate();
    }

    private Rectangle RemoveBounds(Rectangle row)
    {
        int right = Math.Min(row.Right, games.ClientSize.Width) - 3;
        return new Rectangle(right - 21, row.Top + 1, 21, row.Height - 2);
    }

    private int RemoveRowAt(Point point)
    {
        int row = GameRowAt(point);
        return row >= 0 && row == hoveredRow && RemoveBounds(games.GetItemRectangle(row)).Contains(point) ? row : -1;
    }

    private void DrawGame(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        string name = games.Items[e.Index] as string;
        if (name == null)
        {
            using (var background = new SolidBrush(games.BackColor)) e.Graphics.FillRectangle(background, e.Bounds);
            return;
        }
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (var background = new SolidBrush(selected ? ControlColor : games.BackColor))
            e.Graphics.FillRectangle(background, e.Bounds);
        using (var separator = new Pen(Color.FromArgb(49, 78, 53)))
            e.Graphics.DrawLine(separator, e.Bounds.Left + 5, e.Bounds.Bottom - 1,
                e.Bounds.Right - 6, e.Bounds.Bottom - 1);
        if (selected)
            using (var accent = new SolidBrush(Accent))
                e.Graphics.FillRectangle(accent, e.Bounds.Left, e.Bounds.Top, 1, e.Bounds.Height);
        var bounds = Rectangle.Inflate(e.Bounds, -9, 0);
        if (e.Index == hoveredRow)
        {
            bounds.Width = Math.Max(1, bounds.Width - 24);
            Rectangle button = RemoveBounds(e.Bounds);
            using (var fill = new SolidBrush(Color.FromArgb(68, 35, 38)))
                e.Graphics.FillRectangle(fill, button);
            using (var rim = new Pen(Color.FromArgb(118, 70, 73)))
                e.Graphics.DrawRectangle(rim, button.Left, button.Top, button.Width - 1, button.Height - 1);
            using (var glyph = new Pen(Color.FromArgb(236, 158, 158)))
                e.Graphics.DrawLine(glyph, button.Left + 6, button.Top + button.Height / 2,
                    button.Right - 7, button.Top + button.Height / 2);
        }
        TextRenderer.DrawText(e.Graphics, name, Font, bounds, selected ? Ink : Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        e.DrawFocusRectangle();
    }

    private string RegistryPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "games.txt"); } }
    private string selectedGame;

    private void LoadGames()
    {
        if (File.Exists(RegistryPath))
        {
            foreach (var game in File.ReadAllLines(RegistryPath))
                if (!String.IsNullOrWhiteSpace(game)) games.Items.Add(game);
        }
        if (games.Items.Count > 0) games.SelectedIndex = 0;
        games.Items.Add(AddRow);
    }

    private void SaveGames()
    {
        var entries = new List<string>();
        foreach (object entry in games.Items) if (entry is string) entries.Add((string)entry);
        try { File.WriteAllLines(RegistryPath, entries, Encoding.UTF8); }
        catch (IOException error) { MessageBox.Show(error.Message, "ゲームを保存できません"); }
        catch (UnauthorizedAccessException error) { MessageBox.Show(error.Message, "ゲームを保存できません"); }
    }

    private void AddGame()
    {
        using (var dialog = new OpenFileDialog { Title = "ゲームのファイルをえらぶ", Filter = "ゲームのファイル (*.exe)|*.exe" })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (RegisterGame(Path.GetFileNameWithoutExtension(dialog.FileName))) SaveGames();
        }
    }

    private bool RegisterGame(string name)
    {
        for (int i = 0; i < games.Items.Count; i++)
            if (String.Equals(games.Items[i] as string, name, StringComparison.OrdinalIgnoreCase))
            { games.SelectedIndex = i; return false; }
        int footer = games.Items.IndexOf(AddRow);
        if (footer < 0) footer = games.Items.Add(AddRow);
        games.Items.Insert(footer, name);
        games.SelectedIndex = footer;
        int visibleRows = Math.Max(2, games.ClientSize.Height / games.ItemHeight);
        games.TopIndex = Math.Max(0, footer + 2 - visibleRows);
        UpdateGameActions();
        return true;
    }

    private void RemoveGame(int index)
    {
        if (index < 0 || index >= games.Items.Count || games.Items[index] == AddRow) return;
        bool wasSelected = games.SelectedIndex == index;
        games.Items.RemoveAt(index);
        if (wasSelected) games.SelectedIndex = Math.Min(index, games.Items.IndexOf(AddRow) - 1);
        UpdateGameActions();
        RefreshSelection();
        SaveGames();
    }

    private static string DisplayName(string game)
    {
        return game == "EscapeFromTarkov" ? "Escape from Tarkov" : game;
    }

    private void RefreshSelection()
    {
        string game = games.SelectedItem as string;
        active.Text = DisplayName(game) ?? "ゲームをえらぶ";
        preview.SetReadingRanges(CurrentReadingRanges());
        UpdateRangeActions();
    }

    private string ReadingRangesPath
    {
        get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "translation-regions.json"); }
    }

    private void LoadReadingRanges()
    {
        try
        {
            if (!File.Exists(ReadingRangesPath)) return;
            var serializer = new JavaScriptSerializer();
            var saved = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(ReadingRangesPath));
            if (saved == null) return;
            foreach (var item in saved)
            {
                var entries = item.Value as System.Collections.IList ?? new[] { item.Value };
                var ranges = new List<CaptionBounds>();
                foreach (object entry in entries)
                {
                    if (!(entry is Dictionary<string, object>)) continue;
                    CaptionBounds range = serializer.ConvertToType<CaptionBounds>(entry);
                    if (range.x >= 0 && range.y >= 0 && range.w > 0 && range.h > 0
                        && range.x + range.w <= 1.00001f && range.y + range.h <= 1.00001f)
                        ranges.Add(range);
                }
                if (ranges.Count != 0) readingRanges[item.Key] = ranges;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private IList<CaptionBounds> CurrentReadingRanges()
    {
        List<CaptionBounds> ranges;
        if (selectedGame != null && readingRanges.TryGetValue(selectedGame, out ranges)) return ranges;
        return NoReadingRanges;
    }

    private void ApplyReadingRanges(List<CaptionBounds> ranges)
    {
        if (selectedGame == null || target == IntPtr.Zero) return;
        if (ranges.Count == 0) readingRanges.Remove(selectedGame);
        else readingRanges[selectedGame] = ranges;
        try { File.WriteAllText(ReadingRangesPath, new JavaScriptSerializer().Serialize(readingRanges)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        preview.SetReadingRanges(ranges);
        UpdateRangeActions();
        reading = translationBusy = false;
        confirmedCaptions = EmptyCaptions;
        ApplyCaptionDestination();
        revision++;
        SendCapture(target, true);
    }

    private void UpdateRangeActions()
    {
        bool canSelect = !translationOnly && target != IntPtr.Zero && preview.HasFrame;
        if (selectRange.Enabled != canSelect) selectRange.Enabled = canSelect;
        bool hasRange = canSelect && CurrentReadingRanges().Count != 0;
        if (resetRange.Enabled != hasRange) resetRange.Enabled = hasRange;
        bool highlighted = preview.SelectingRange || hasRange;
        string label = preview.SelectingRange ? "完了" : "範囲指定";
        if (selectRange.Text != label) selectRange.Text = label;
        selectRange.BackColor = highlighted ? Accent : ControlColor;
        selectRange.ForeColor = highlighted ? Canvas : Ink;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape || !preview.SelectingRange) return base.ProcessCmdKey(ref msg, keyData);
        preview.SelectRange(false);
        UpdateRangeActions();
        return true;
    }

    private void RefreshSettings()
    {
        for (int i = 0; i < presets.Length; i++)
        {
            bool selected = level == PresetLevels[i];
            presets[i].BackColor = selected ? Accent : Canvas;
            presets[i].ForeColor = selected ? Canvas : Ink;
        }
        for (int i = 0; i < frameRates.Length; i++)
        {
            bool selected = captureFps == (i == 0 ? 30 : 60);
            frameRates[i].BackColor = selected ? Accent : Canvas;
            frameRates[i].ForeColor = selected ? Canvas : Ink;
        }
        levelText.Text = level + "/10";
        reading = false;
        if (target == IntPtr.Zero) return;
        revision++;
        SendCapture(target, true);
    }

    private string ReadyPython()
    {
        string bundled = Path.Combine(data, "runtime", "python.exe");
        if (File.Exists(bundled)) return bundled;
        string installed = Path.Combine(data, ".venv", "Scripts", "python.exe");
        try
        {
            if (File.Exists(installed) && File.ReadAllText(Path.Combine(data, ".setup-ready")).Trim() == "1")
            {
                var libraries = new[] { "llama.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu-x64.dll", "ggml-vulkan.dll", "libomp.dll" };
                foreach (string library in libraries)
                    if (!File.Exists(Path.Combine(data, "ai", library))) return null;
                return installed;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private void StartOrSetup()
    {
        if (setup != null || worker != null) return;
        string python = ReadyPython();
        if (python != null)
        {
            setupIntro.Hide();
            setupPanel.Hide();
            startupPanel.Play();
            SetWaiting(selectedGame == null ? "左の「＋」からゲームを追加してください" : "ゲームをまっています");
            StartWorker(python);
            return;
        }

        if (!setupApproved && !File.Exists(Path.Combine(data, ".venv", "Scripts", "python.exe")))
        {
            setupIntro.Show();
            setupIntro.BringToFront();
            status.Text = "初回起動";
            return;
        }
        setupIntro.Hide();
        setupPanel.ShowProgress(0, "アプリを動かすための準備を始めています。");
        setupPanel.BringToFront();
        status.Text = "初回セットアップ";
        if (!File.Exists(Path.Combine(data, "ai", "Hy-MT2-1.8B-Q4_K_M.gguf")))
        {
            ShowSetupError("AIモデルが見つかりません。Windows版ZIPをすべて展開してください。");
            return;
        }
        string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Setup.ps1");
        if (!File.Exists(script))
        {
            ShowSetupError("セットアップのファイルが見つかりません。Windows版ZIPをすべて展開してください。");
            return;
        }
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo
        {
            FileName = powershell,
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\" -ShowProgress",
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        try
        {
            setupStarted = DateTime.UtcNow;
            setup = Process.Start(start);
            if (setup == null) throw new InvalidOperationException();
            setupTimer.Start();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ShowSetupError("セットアップを開始できませんでした。ファイルの展開先を確認して再試行してください。");
        }
        catch (InvalidOperationException)
        {
            ShowSetupError("セットアップを開始できませんでした。再試行してください。");
        }
    }

    private void UpdateSetup()
    {
        if (setup == null) return;
        string phase = String.Empty;
        string progress = Path.Combine(data, ".setup-progress");
        try
        {
            if (File.GetLastWriteTimeUtc(progress) >= setupStarted)
                phase = File.ReadAllText(progress).Trim();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        switch (phase)
        {
            case "python": setupPanel.ShowProgress(0, "アプリ専用のPython環境を準備しています。"); break;
            case "libraries": setupPanel.ShowProgress(1, "画面の読み取りと翻訳に必要なライブラリを取得しています。"); break;
            case "inference": setupPanel.ShowProgress(2, "AI翻訳に必要なライブラリを取得・確認しています。"); break;
            case "verify":
            case "complete": setupPanel.ShowProgress(3, "翻訳に必要なファイルがそろっているか確認しています。"); break;
        }
        if (!setup.HasExited) return;
        int exitCode = setup.ExitCode;
        setup.Dispose();
        setup = null;
        setupTimer.Stop();
        if (exitCode == 0 && ReadyPython() != null)
        {
            StartOrSetup();
            return;
        }
        if (phase == "error:model")
            ShowSetupError("AIモデルが見つかりません。Windows版ZIPをすべて展開してください。");
        else if (phase == "error:verify")
            ShowSetupError("ライブラリを読み込めませんでした。READMEにあるVisual C++ランタイムを確認してください。詳細は data\\setup.log にあります。");
        else
            ShowSetupError("準備が完了しませんでした。ネット接続とフォルダーの書き込み権限を確認して再試行してください。詳細は data\\setup.log にあります。");
    }

    private void ShowSetupError(string message)
    {
        status.Text = "セットアップを完了できません";
        setupPanel.ShowError(message);
    }

    private void StartWorker(string python)
    {
        var start = new ProcessStartInfo
        {
            FileName = python,
            Arguments = "-u \"" + Path.Combine(data, "StudioWorker.py") + "\"",
            WorkingDirectory = data, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        string mapping = "Local\\GameTranslate-" + Guid.NewGuid().ToString("N");
        try
        {
            previewMemory = MemoryMappedFile.CreateNew(mapping, SlotBytes * 3);
            previewView = previewMemory.CreateViewAccessor(0, SlotBytes * 3, MemoryMappedFileAccess.Read);
        }
        catch (IOException error) { Fail(error.Message); return; }
        start.EnvironmentVariables["GAME_TRANSLATE_PREVIEW"] = mapping;
        start.EnvironmentVariables["GAME_TRANSLATE_MODEL"] = translationModel;
        try
        {
            gpuMemory = MemoryMappedFile.CreateNew(mapping + "-ocr", GpuPreview.MappingSize);
            gpuView = gpuMemory.CreateViewAccessor();
            gpu = new GpuPreview(gpuView);
            preview.Gpu = gpu;
            start.EnvironmentVariables["GAME_TRANSLATE_OCR"] = mapping + "-ocr";
        }
        catch (IOException) { }
        worker = new Process { StartInfo = start };
        worker.OutputDataReceived += delegate(object sender, DataReceivedEventArgs entry) {
            if (entry.Data == null) return;
            try
            {
                WorkerMessage message = json.Deserialize<WorkerMessage>(entry.Data);
                if (message.kind == "frame") System.Threading.Interlocked.Exchange(ref newestFrame, message);
                else messages.Enqueue(message);
            }
            catch (ArgumentException error) { messages.Enqueue(new WorkerMessage { kind = "error", message = error.Message }); }
            catch (InvalidOperationException error) { messages.Enqueue(new WorkerMessage { kind = "error", message = error.Message }); }
        };
        worker.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs entry) {
            if (entry.Data != null) Debug.WriteLine(entry.Data);
        };
        try
        {
            worker.Start();
            worker.BeginOutputReadLine();
            worker.BeginErrorReadLine();
            timer.Start();
        }
        catch (Exception error) { Fail(error.Message); }
    }

    private void SendCapture(IntPtr hwnd, bool settingsOnly)
    {
        latencySamples.Clear();
        tips.SetToolTip(status, null);
        if (!ready || failed) return;
        try
        {
            worker.StandardInput.WriteLine(new JavaScriptSerializer().Serialize(new
            {
                hwnd = hwnd.ToInt64(), revision = revision,
                capture_level = level, settings_only = settingsOnly,
                capture_fps = captureFps, translation_model = translationModel,
                gpu_capture = gpu != null && gpu.Active,
                skip_chars = (int)shortText.SelectedItem,
                regions = CurrentReadingRanges(),
            }));
            worker.StandardInput.Flush();
        }
        catch (IOException error) { Fail(error.Message); }
        catch (InvalidOperationException error) { Fail(error.Message); }
    }

    private void SwitchTarget(IntPtr hwnd)
    {
        if (target == hwnd) return;
        target = hwnd;
        targetPid = 0;
        if (hwnd != IntPtr.Zero) GetWindowThreadProcessId(hwnd, out targetPid);
        reading = haveFrame = false;
        visibleFps = frameCounter = sourceFps = 0;
        captureBackend = String.Empty;
        frameMeterStart = DateTime.UtcNow;
        acquired = 0;
        nextPresent = gpuOpened = captureClock.Elapsed.TotalSeconds;
        revision++;
        System.Threading.Interlocked.Exchange(ref newestFrame, null);
        previewBackBuffer = null;
        if (gpu != null)
        {
            gpu.Dispose();
        }
        confirmedCaptions = EmptyCaptions;
        translationBusy = false;
        ApplyCaptionDestination();
        preview.SetFrame(null);
        preview.SelectRange(false);
        UpdateRangeActions();
        UpdateDrawer();
        if (gpu != null && hwnd != IntPtr.Zero) gpu.Open(hwnd, preview.Handle);
        lastFrame = DateTime.UtcNow;
        SendCapture(hwnd, false);
        SetWaiting(hwnd == IntPtr.Zero ? "ゲームをまっています" : "ゲーム画面を探しています");
    }

    private bool TargetExists()
    {
        int owner;
        return target != IntPtr.Zero && IsWindow(target) && targetPid != 0 &&
            GetWindowThreadProcessId(target, out owner) != 0 && owner == targetPid;
    }

    private void CaptureEnded()
    {
        SwitchTarget(IntPtr.Zero);
        games.ClearSelected();
        RefreshSelection();
        UpdateGameActions();
        SetWaiting("ゲームを終了しました。一覧からゲームを選んでください");
    }

    private void SetWaiting(string text)
    {
        if (status.Text != text) status.Text = text;
        preview.EmptyMessage = text;
        if (!preview.HasFrame) preview.Invalidate();
    }

    private void FindGame()
    {
        string name = games.SelectedItem as string;
        if (name == null)
            return;
        if (target != IntPtr.Zero && IsWindow(target) && !IsIconic(target)) return;
        var candidates = Process.GetProcessesByName(name);
        IntPtr preferred = IntPtr.Zero;
        int activePid;
        IntPtr foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out activePid);
        try
        {
            foreach (Process candidate in candidates)
            {
                IntPtr hwnd = candidate.Id == activePid ? foreground : candidate.MainWindowHandle;
                if (hwnd == IntPtr.Zero || IsIconic(hwnd)) continue;
                preferred = hwnd;
                if (candidate.Id == activePid) break;
            }
        }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
        SwitchTarget(preferred);
        if (preferred == IntPtr.Zero) SetWaiting("ゲームをひらくか、もとにもどしてください");
    }

    private unsafe bool ReadPreview(WorkerMessage frame)
    {
        if (frame.slot < 0 || frame.slot > 2 || frame.pixel_width < 1 || frame.pixel_width > 1280
            || frame.pixel_height < 1 || frame.pixel_height > 720) return false;
        long offset = (long)frame.slot * SlotBytes;
        if (previewView.ReadInt64(offset) != frame.sequence) return false;
        int count = frame.pixel_width * frame.pixel_height;
        if (previewBackBuffer == null || previewBackBuffer.Length != count)
            previewBackBuffer = new int[count];
        byte* pointer = null;
        previewView.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        try
        {
            var address = new IntPtr(pointer + offset + previewView.PointerOffset + 8);
            Marshal.Copy(address, previewBackBuffer, 0, count);
            if (previewView.ReadInt64(offset) != frame.sequence) return false;
        }
        finally { previewView.SafeMemoryMappedViewHandle.ReleasePointer(); }
        previewBackBuffer = preview.SetPixels(previewBackBuffer, frame.pixel_width, frame.pixel_height);
        return true;
    }

    private void UpdateStudio()
    {
        UpdateGameActions();
        if (target != IntPtr.Zero && !TargetExists()) CaptureEnded();
        UpdateRangeActions();
        UpdateDrawer();
        if (DateTime.UtcNow >= nextHardwareStatus)
        {
            nextHardwareStatus = DateTime.UtcNow.AddSeconds(1);
            hardwareStatus.Text = hardware.Latest;
        }
        bool capturing = !paused && ((haveFrame && (DateTime.UtcNow - lastFrame).TotalSeconds < 2) || reading);
        bool blink = capturing && Environment.TickCount / 330 % 2 == 0;
        var elapsed = DateTime.UtcNow - frameMeterStart;
        if (elapsed.TotalSeconds >= 1)
        {
            visibleFps = (int)Math.Round(frameCounter / elapsed.TotalSeconds);
            if (gpu != null && gpu.Active) sourceFps = (int)Math.Round(acquired / elapsed.TotalSeconds);
            frameCounter = 0;
            acquired = 0;
            frameMeterStart = DateTime.UtcNow;
        }
        string signalText = capturing ? "取得 " + sourceFps + " / 表示 " + visibleFps + " FPS  " +
            (captureBackend == "WGC / GPU" ? "GPU" : captureBackend) : paused ? "停止中" : "待機中";
        if (captureStatus.Text != signalText) captureStatus.Text = signalText;
        lamp.ForeColor = blink ? Color.FromArgb(255, 66, 62) : Color.FromArgb(63, 22, 20);
        WorkerMessage message;
        while (messages.TryDequeue(out message))
        {
            if (message.kind == "ready") { ready = true; continue; }
            if (message.kind == "error") { Fail(message.message); return; }
            if (message.revision != revision) continue;
            if (message.kind == "reading") reading = true;
            else if (message.kind == "translation") ApplyTranslation(message);
            else if (message.kind == "ai_unavailable")
            {
                status.Text = "AI翻訳を開始できません。高速翻訳で続けます。";
            }
            else if (message.kind == "closed")
            {
                if (!TargetExists()) CaptureEnded();
                else
                {
                    SwitchTarget(IntPtr.Zero);
                    lastCheck = DateTime.UtcNow;
                    SetWaiting("ゲームの画面を探し直しています");
                }
            }
            else if (message.kind == "warning")
            { reading = false; status.Text = "もういちど よみとります"; }
        }
        if (worker.HasExited) { Fail("翻訳エンジンが終了しました"); return; }
        if (!ready || paused) return;
        DateTime now = DateTime.UtcNow;
        if (now - lastCheck >= TimeSpan.FromMilliseconds(500))
        {
            lastCheck = now;
            FindGame();
        }
        if (gpu != null && gpu.Active) UpdateGpu(now);
        var frame = System.Threading.Interlocked.Exchange(ref newestFrame, null);
        if (frame != null && frame.revision == revision && (gpu == null || !gpu.Active))
        {
            try
            {
                if (!ReadPreview(frame)) return;
                sourceFps = frame.capture_fps;
                captureBackend = frame.capture_backend;
                if (!translationOnly) frameCounter++;
                if (!haveFrame && confirmedCaptions.Length == 0)
                    status.Text = "ゲームをうつしています";
                haveFrame = true;
                lastFrame = now;
            }
            catch (ArgumentException) { status.Text = "つぎのがめんをまっています"; }
        }
        if (target != IntPtr.Zero && (gpu == null || !gpu.Active || !haveFrame) &&
            now - lastFrame > TimeSpan.FromSeconds(3))
            SetWaiting("ゲームをてまえに。うつらないときはウィンドウモードに。");
    }

    private void ApplyTranslation(WorkerMessage message)
    {
        confirmedCaptions = message.boxes ?? EmptyCaptions;
        translationBusy = message.pending > 0;
        reading = false;
        ApplyCaptionDestination();
        UpdateDrawer();
        if (translationBusy) return;
        if (Array.Exists(confirmedCaptions, caption => caption.measurement != null)) return;
        status.Text = confirmedCaptions.Length == 0
            ? (message.skipped > 0 ? String.Format("翻訳制限で {0} 件スキップ", message.skipped) : "えいごをまっています")
            : String.Format("ぜんぶ {0} ms  ・  よみとり {1} ms  ・  ほんやく {2} ms",
                            message.total_ms, message.ocr_ms, message.translate_ms)
              + (message.ai_ms > 0 ? "  ・  AI訳" : String.Empty)
              + (message.ai_ms > 1 ? " " + message.ai_ms + " ms" : String.Empty)
              + (message.skipped > 0 ? String.Format("  ・  翻訳制限 {0} 件", message.skipped) : String.Empty);
    }

    private void ApplyCaptionDestination()
    {
        preview.Captions = translationBusy || panelMode || translationOnly ? EmptyCaptions : confirmedCaptions;
        bool showInPanel = panelMode && !translationBusy && !translationOnly;
        drawer.UpdateContent(showInPanel ? confirmedCaptions : EmptyCaptions,
            translationBusy ? String.Empty : panelMode ? "訳文を待っています" : "訳文をパネルで読むには「パネル」を選んでください");
        if (translationOnly)
            textView.UpdateContent(translationBusy ? EmptyCaptions : confirmedCaptions,
                translationBusy ? "翻訳中…" : "訳文を待っています");
    }

    private static int Milliseconds(double seconds)
    {
        return (int)Math.Round(Math.Max(0, seconds) * 1000);
    }

    private void RecordCaptionPaint(CaptionMeasurement measurement, string view)
    {
        if (WindowState == FormWindowState.Minimized || setupIntro.Visible || startupPanel.Visible) return;
        double now = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        if (measurement.captured <= 0 || measurement.translated > now || now - measurement.captured > 120
            || !measuredCaptions.Add(measurement.id)) return;
        recentMeasurements.Enqueue(measurement.id);
        if (recentMeasurements.Count > 256) measuredCaptions.Remove(recentMeasurements.Dequeue());
        string source = measurement.source == "wgc" ? "WGC取得" : measurement.source == "cpu" ? "CPU取得" : "読み取り開始";
        string engine = measurement.engine == "cache" ? "再利用" : measurement.engine == "ai" ? "AI翻訳" : "高速翻訳";
        string bucket = source + "・" + engine + "・" + view;
        int total = Milliseconds(now - measurement.captured);
        Queue<int> samples;
        if (!latencySamples.TryGetValue(bucket, out samples))
            latencySamples.Add(bucket, samples = new Queue<int>());
        samples.Enqueue(total);
        if (samples.Count > 120) samples.Dequeue();
        int[] sorted = samples.ToArray();
        Array.Sort(sorted);
        status.Text = String.Format("{0} → 訳文描画 {1} ms  ・  {2}", source, total, engine);
        double ocrBegan = Math.Max(measurement.captured, measurement.started);
        tips.SetToolTip(status, String.Format(
            "{0}\n開始待ち {1} ms　転送・OCR {2} ms（GPU読み戻し {3:0.#} ms）\n確定待ち {4} ms　翻訳 {5} ms　描画待ち {6} ms\n直近 {7} 件　中央値 {8:0.#} ms　95%点 {9} ms\nモニターの走査時間は含みません。",
            bucket, Milliseconds(ocrBegan - measurement.captured), Milliseconds(measurement.recognized - ocrBegan),
            measurement.readback_ms, Milliseconds(measurement.translating - measurement.recognized),
            Milliseconds(measurement.translated - measurement.translating),
            Milliseconds(now - measurement.translated), sorted.Length,
            (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2.0,
            sorted[(int)Math.Ceiling(sorted.Length * .95) - 1]));
    }

    private void UpdateGpu(DateTime now)
    {
        double time = captureClock.Elapsed.TotalSeconds;
        double period = 1.0 / captureFps;
        if (time + .001 >= nextPresent)
        {
            int width, height;
            int status = gpu.Poll(out width, out height);
            if (status < 0)
            {
                SwitchToCpu();
                return;
            }
            if (status > 0)
            {
                nextPresent = Math.Max(nextPresent + period, time - period * .35);
                acquired++;
                if (!haveFrame) this.status.Text = "ゲームをうつしています";
                haveFrame = true;
                lastFrame = now;
                captureBackend = "WGC / GPU";
            }
            if (translationOnly)
            {
                if (status > 0) preview.RememberGpuFrame(width, height);
            }
            else
            {
                int presented = preview.PresentGpu(status > 0 ? width : 0, status > 0 ? height : 0);
                if (presented < 0)
                {
                    SwitchToCpu();
                    return;
                }
                if (presented > 0) frameCounter++;
            }
        }
        // An idle game may stop producing new frames while its last image remains valid.
        if (!haveFrame && time - gpuOpened > 2)
        {
            SwitchToCpu();
            return;
        }
        if (haveFrame) gpu.ReadForOcr(revision);
    }

    private void SwitchToCpu()
    {
        if (!TargetExists()) { CaptureEnded(); return; }
        gpu.Dispose();
        preview.SetFrame(null);
        preview.SelectRange(false);
        UpdateRangeActions();
        haveFrame = false;
        revision++;
        confirmedCaptions = EmptyCaptions;
        translationBusy = false;
        ApplyCaptionDestination();
        System.Threading.Interlocked.Exchange(ref newestFrame, null);
        SendCapture(target, false);
    }

    private string DrawerPreferencePath
    {
        get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "translation-panel.txt"); }
    }

    private void LoadDrawerPreference()
    {
        try
        {
            if (File.Exists(DrawerPreferencePath))
            {
                string[] saved = File.ReadAllLines(DrawerPreferencePath);
                drawerLock.Pinned = saved.Length > 0 && saved[0].Trim() == "pinned";
                panelMode = saved.Length > 1 && saved[1].Trim() == "panel";
                translationOnly = saved.Length > 2 && saved[2].Trim() == "text";
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        drawerOpen = drawerLock.Pinned || panelMode;
        UpdateDrawerButtons();
        ApplyCaptionDestination();
    }

    private void ChangeDrawerPreference()
    {
        drawerLock.Pinned = !drawerLock.Pinned;
        if (drawerLock.Pinned && !drawerOpen)
        {
            SetDisplayMode(true);
            return;
        }
        UpdateDrawerButtons();
        UpdateDrawer();
        SaveDrawerPreference();
    }

    private void SetDisplayMode(bool usePanel)
    {
        panelMode = usePanel;
        drawerOpen = usePanel || drawerLock.Pinned;
        ApplyCaptionDestination();
        UpdateDrawerButtons();
        UpdateDrawer();
        SaveDrawerPreference();
    }

    private void SaveDrawerPreference()
    {
        try { File.WriteAllLines(DrawerPreferencePath, new[] {
            drawerLock.Pinned ? "pinned" : "auto", panelMode ? "panel" : "overlay",
            translationOnly ? "text" : "capture"
        }); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void SetCaptureView(bool textOnly)
    {
        if (translationOnly == textOnly) return;
        translationOnly = textOnly;
        if (textOnly) preview.SelectRange(false);
        UpdateCaptureTabs();
        ApplyCaptionDestination();
        UpdateDrawerButtons();
        UpdateDrawer();
        if (!textOnly) preview.RequestPresent();
        SaveDrawerPreference();
    }

    private void UpdateCaptureTabs()
    {
        captureTab.SetSelected(!translationOnly);
        textTab.SetSelected(translationOnly);
        preview.Visible = !translationOnly;
        textView.Visible = translationOnly;
        UpdateRangeActions();
    }

    private void UpdateDrawerButtons()
    {
        drawerToggle.Open = drawerOpen || drawerLock.Pinned;
        drawerToggle.Enabled = !translationOnly && !drawerLock.Pinned;
        drawerLock.Enabled = !translationOnly;
        displayOverlay.Enabled = displayPanel.Enabled = !translationOnly;
        displayOverlay.BackColor = panelMode ? Canvas : Accent;
        displayOverlay.ForeColor = panelMode ? Ink : Canvas;
        displayPanel.BackColor = panelMode ? Accent : Canvas;
        displayPanel.ForeColor = panelMode ? Canvas : Ink;
        tips.SetToolTip(drawerToggle, drawerToggle.Open ? "右側の訳文パネルを閉じます。" : "右側の訳文パネルを開きます。");
        tips.SetToolTip(drawerLock, drawerLock.Pinned
            ? "訳文パネルを固定しています。押すと閉じられるようになります。"
            : "訳文パネルを開いた状態で固定します。");
    }

    private void UpdateDrawer()
    {
        double time = captureClock.Elapsed.TotalSeconds;
        bool open = !translationOnly && (drawerOpen || drawerLock.Pinned);
        Size area = previewHost.ClientSize;
        drawer.Advance(area, open, time);
        // Keep the GPU swap chain outside the drawer without resizing it on each animation frame.
        int reserved = !translationOnly && (open || drawer.Visible) ? TranslationDrawer.WidthFor(area.Width) : 0;
        var viewportBounds = new Rectangle(0, 0, area.Width - reserved, area.Height);
        if (preview.Bounds != viewportBounds) preview.Bounds = viewportBounds;
        drawerTimer.Enabled = drawer.IsAnimating(open);
        translationBadge.Advance(preview.VideoBounds(), !translationOnly && translationBusy && preview.HasFrame, time);
    }

    private void Fail(string error)
    {
        failed = true;
        timer.Stop();
        confirmedCaptions = EmptyCaptions;
        translationBusy = false;
        ApplyCaptionDestination();
        UpdateDrawer();
        SetWaiting("翻訳を開始できません");
        status.Text = error;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        hardware.Dispose();
        timer.Stop();
        timer.Dispose();
        drawerTimer.Stop();
        drawerTimer.Dispose();
        setupTimer.Stop();
        setupTimer.Dispose();
        if (setup != null) setup.Dispose();
        tips.Dispose();
        if (worker != null)
        {
            try
            {
                if (!worker.HasExited)
                {
                    worker.StandardInput.Close();
                    if (!worker.WaitForExit(1800)) worker.Kill();
                }
            }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            worker.Dispose();
        }
        if (gpu != null) gpu.Dispose();
        if (gpuView != null) gpuView.Dispose();
        if (gpuMemory != null) gpuMemory.Dispose();
        if (previewView != null) previewView.Dispose();
        if (previewMemory != null) previewMemory.Dispose();
        base.OnFormClosed(e);
    }
}

