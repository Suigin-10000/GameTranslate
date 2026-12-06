using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text.RegularExpressions;
using System.Windows.Forms;

internal static class InstrumentSkin
{
    internal static readonly Color Dark = Color.FromArgb(4, 10, 5);
    internal static readonly Color Edge = Color.FromArgb(43, 89, 49);
    internal static readonly Color Phosphor = Color.FromArgb(133, 218, 153);

    internal static GraphicsPath Chamfer(Rectangle box, int corner)
    {
        corner = Math.Min(corner, Math.Min(box.Width, box.Height) / 2);
        var path = new GraphicsPath();
        path.AddPolygon(new[] {
            new Point(box.Left + corner, box.Top), new Point(box.Right - corner, box.Top),
            new Point(box.Right, box.Top + corner), new Point(box.Right, box.Bottom - corner),
            new Point(box.Right - corner, box.Bottom), new Point(box.Left + corner, box.Bottom),
            new Point(box.Left, box.Bottom - corner), new Point(box.Left, box.Top + corner)
        });
        return path;
    }

    internal static void PaintPlate(Graphics g, Rectangle bounds)
    {
        if (bounds.Width < 8 || bounds.Height < 8) return;
        var chassis = Rectangle.Inflate(bounds, -2, -2);
        using (var shape = Chamfer(chassis, 4))
        using (var plate = new LinearGradientBrush(chassis, Color.FromArgb(17, 34, 20),
            Color.FromArgb(6, 14, 8), LinearGradientMode.ForwardDiagonal))
        using (var edge = new Pen(Color.FromArgb(125, Edge)))
        using (var shadow = new SolidBrush(Color.FromArgb(154, 2, 7, 10)))
        {
            g.FillPath(shadow, shape);
            var state = g.Save();
            g.TranslateTransform(-1, -1);
            g.FillPath(plate, shape);
            g.DrawPath(edge, shape);
            g.Restore(state);
        }
        using (var light = new Pen(Color.FromArgb(106, Phosphor)))
        using (var seam = new Pen(Color.FromArgb(76, Edge)))
        {
            g.DrawLine(light, chassis.Left + 11, chassis.Top - 1,
                Math.Min(chassis.Right - 11, chassis.Left + 62), chassis.Top - 1);
            g.DrawLine(seam, chassis.Right - 33, chassis.Bottom - 5,
                chassis.Right - 11, chassis.Bottom - 5);
        }
    }

    internal static Bitmap RenderBezel(Size size, Rectangle glass)
    {
        var bitmap = new Bitmap(size.Width, size.Height);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            var bounds = new Rectangle(Point.Empty, size);
            g.Clear(Dark);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            PaintPlate(g, bounds);
            if (glass.Width < 2 || glass.Height < 2) return bitmap;
            var collar = Rectangle.Inflate(glass, 6, 6);
            using (var shape = Chamfer(collar, 5))
            using (var bevel = new LinearGradientBrush(collar, Color.FromArgb(37, 75, 43), Dark, LinearGradientMode.Vertical))
            using (var edge = new Pen(Edge))
            using (var trace = new Pen(Color.FromArgb(140, Phosphor)))
            {
                g.FillPath(bevel, shape);
                g.DrawPath(edge, shape);
                g.DrawRectangle(trace, Rectangle.Inflate(glass, 2, 2));
            }
            using (var well = new SolidBrush(Color.FromArgb(4, 10, 5)))
                g.FillRectangle(well, glass);
            using (var scan = new Pen(Color.FromArgb(21, Phosphor)))
            {
                for (int y = glass.Top + 2; y < glass.Bottom; y += 5)
                    g.DrawLine(scan, glass.Left, y, glass.Right - 1, y);
            }
        }
        return bitmap;
    }
}

internal sealed class InstrumentPlate : TableLayoutPanel
{
    internal InstrumentPlate()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        InstrumentSkin.PaintPlate(e.Graphics, ClientRectangle);
    }
}

internal sealed class ToolbarButton : Button
{
    private bool hover;

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var bounds = ClientRectangle;
        Color fill = hover && ForeColor.GetBrightness() > BackColor.GetBrightness()
            ? ControlPaint.Light(BackColor, .10f) : BackColor;
        using (var paper = new SolidBrush(fill)) e.Graphics.FillRectangle(paper, bounds);
        using (var edge = new Pen(FlatAppearance.BorderColor))
            e.Graphics.DrawRectangle(edge, 0, 0, bounds.Width - 1, bounds.Height - 1);
        TextRenderer.DrawText(e.Graphics, Text, Font, bounds, ForeColor,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -2, -2), ForeColor, fill);
    }
}

internal sealed class DrawerLockButton : Button
{
    private bool pinned;
    internal bool Pinned
    {
        get { return pinned; }
        set
        {
            pinned = value;
            AccessibleName = pinned ? "訳文パネルの固定を解除" : "訳文パネルを固定";
            Invalidate();
        }
    }

    internal DrawerLockButton()
    {
        Size = new Size(29, 20);
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        Pinned = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Color fill = pinned ? Color.FromArgb(105, 186, 120) : Color.FromArgb(15, 34, 20);
        Color ink = pinned ? InstrumentSkin.Dark : InstrumentSkin.Phosphor;
        int x = Width / 2, y = Height / 2;
        using (var brush = new SolidBrush(fill)) e.Graphics.FillRectangle(brush, ClientRectangle);
        using (var edge = new Pen(InstrumentSkin.Edge)) e.Graphics.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var glyph = new Pen(ink, 1.25f))
        {
            e.Graphics.DrawRectangle(glyph, x - 4, y, 8, 5);
            if (pinned)
            {
                e.Graphics.DrawArc(glyph, x - 3, y - 5, 6, 7, 180, 180);
                e.Graphics.DrawLine(glyph, x - 3, y - 2, x - 3, y);
                e.Graphics.DrawLine(glyph, x + 3, y - 2, x + 3, y);
            }
            else
            {
                e.Graphics.DrawArc(glyph, x - 2, y - 6, 6, 6, 180, 180);
                e.Graphics.DrawLine(glyph, x - 2, y - 3, x - 2, y);
            }
            e.Graphics.DrawLine(glyph, x, y + 2, x, y + 3);
        }
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2), ink, fill);
    }
}

internal sealed class DrawerToggleButton : Button
{
    private bool open;
    internal bool Open
    {
        get { return open; }
        set
        {
            if (open == value) return;
            open = value;
            AccessibleName = open ? "訳文パネルを閉じる" : "訳文パネルを開く";
            Invalidate();
        }
    }

    internal DrawerToggleButton()
    {
        Size = new Size(28, 20);
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        AccessibleName = "訳文パネルを開く";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Color ink = Enabled ? InstrumentSkin.Phosphor : InstrumentSkin.Edge;
        Color fill = open ? Color.FromArgb(30, 65, 38) : Color.FromArgb(15, 34, 20);
        int x = Width / 2, y = Height / 2;
        using (var brush = new SolidBrush(fill)) e.Graphics.FillRectangle(brush, ClientRectangle);
        using (var edge = new Pen(InstrumentSkin.Edge)) e.Graphics.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
        using (var mark = new SolidBrush(ink))
        {
            int direction = open ? 1 : -1;
            e.Graphics.FillPolygon(mark, new[] { new Point(x + 5 * direction, y), new Point(x - 2 * direction, y - 4),
                new Point(x - 2 * direction, y + 4) });
            e.Graphics.FillRectangle(mark, x - 6 * direction, y - 4, 1, 9);
        }
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2), ink, fill);
    }
}

internal sealed class TranslationBadge : Control
{
    private int segment = -1;
    private readonly Font badgeFont = new Font("Yu Gothic UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);

    internal TranslationBadge()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        Size = new Size(78, 22);
        TabStop = false;
        AccessibleName = "翻訳中";
        Visible = false;
    }

    internal void Advance(Rectangle frame, bool translating, double time)
    {
        bool valid = translating && frame.Width >= Width + 12 && frame.Height >= Height + 12;
        if (!valid)
        {
            if (Visible) Visible = false;
            return;
        }
        Location = new Point(frame.Left + 7, frame.Top + 7);
        if (!Visible) Visible = true;
        int next = (int)(time * 12) % 12;
        if (next == segment) return;
        segment = next;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.FromArgb(8, 21, 11));
        using (var edge = new Pen(InstrumentSkin.Edge))
            e.Graphics.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
        TextRenderer.DrawText(e.Graphics, "翻訳中", badgeFont, new Rectangle(7, 0, 45, Height),
            Color.FromArgb(216, 239, 220), TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var ring = new Pen(InstrumentSkin.Edge, 1.5f))
        using (var arc = new Pen(InstrumentSkin.Phosphor, 1.5f))
        {
            var bounds = new Rectangle(54, 6, 10, 10);
            e.Graphics.DrawEllipse(ring, bounds);
            e.Graphics.DrawArc(arc, bounds, segment * 30, 235);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) badgeFont.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class SetupIntroPanel : Panel
{
    private const string Heading = "ゲーム翻訳へようこそ";
    private const string Guide = "ゲーム画面の英語を読み取り、日本語に訳します。訳文は映像の上や、訳文だけの画面で読めます。\n\n最初に必要なファイルを取得します。準備後は、読み取りもAI翻訳もこのPCの中だけで行います。";
    private const TextFormatFlags CopyFlags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
    internal event EventHandler BeginRequested;
    private readonly Button start = new Button();
    private readonly Font title = new Font("Yu Gothic UI", 21, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font body = new Font("Yu Gothic UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
    private readonly Font smallButton = new Font("Yu Gothic UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);

    internal SetupIntroPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Dock = DockStyle.Fill;
        BackColor = InstrumentSkin.Dark;
        ForeColor = InstrumentSkin.Phosphor;
        AccessibleName = "ゲーム翻訳の使い方";
        AccessibleDescription = Guide;
        AutoScroll = true;
        start.Text = "セットアップを始める";
        start.Font = body;
        start.Size = new Size(172, 32);
        start.FlatStyle = FlatStyle.Flat;
        start.FlatAppearance.BorderColor = InstrumentSkin.Edge;
        start.BackColor = Color.FromArgb(25, 55, 33);
        start.ForeColor = ForeColor;
        start.Click += delegate { if (BeginRequested != null) BeginRequested(this, EventArgs.Empty); };
        Controls.Add(start);
        Visible = false;
    }

    private Size MeasureCard(int width)
    {
        var available = new Size(Math.Max(1, width - 32), 500);
        int copyHeight = TextRenderer.MeasureText(Heading, title, available, CopyFlags).Height
            + TextRenderer.MeasureText(Guide, body, available, CopyFlags).Height;
        return new Size(width, Math.Max(190, 91 + copyHeight));
    }

    private Size CardSize()
    {
        int width = Math.Max(1, Math.Min(530, Width - 16));
        Size size = MeasureCard(width);
        return size.Height + 8 <= Height ? size : MeasureCard(Math.Max(1, width - SystemInformation.VerticalScrollBarWidth));
    }

    private Rectangle Card(Size size)
    {
        return new Rectangle((ClientSize.Width - size.Width) / 2,
            Math.Max(4, (Height - size.Height) / 2) + AutoScrollPosition.Y, size.Width, size.Height);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Size size = CardSize();
        AutoScrollMinSize = size.Height + 8 > Height ? new Size(0, size.Height + 8) : Size.Empty;
        Rectangle card = Card(size);
        start.SetBounds(card.Left + 16, card.Bottom - 44, Math.Max(1, Math.Min(172, card.Width - 32)), 32);
        start.Font = start.Width < 150 ? smallButton : body;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Rectangle card = Card(CardSize());
        if (card.Width < 40) return;
        using (var path = InstrumentSkin.Chamfer(card, 6))
        using (var fill = new SolidBrush(Color.FromArgb(12, 28, 17)))
        using (var edge = new Pen(InstrumentSkin.Edge))
        {
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(edge, path);
        }
        int textWidth = card.Width - 32;
        int headingHeight = TextRenderer.MeasureText(Heading, title, new Size(textWidth, 500), CopyFlags).Height;
        TextRenderer.DrawText(e.Graphics, Heading, title,
            new Rectangle(card.Left + 16, card.Top + 12, textWidth, headingHeight), ForeColor, CopyFlags);
        int bodyTop = card.Top + 22 + headingHeight;
        TextRenderer.DrawText(e.Graphics, Guide, body,
            new Rectangle(card.Left + 16, bodyTop, textWidth, card.Bottom - bodyTop - 52), ForeColor, CopyFlags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { title.Dispose(); body.Dispose(); smallButton.Dispose(); }
        base.Dispose(disposing);
    }
}

internal sealed class SetupStatusPanel : Panel
{
    private static readonly string[] Steps = { "Python環境", "読み取り・翻訳", "AI実行ライブラリ", "動作確認" };
    private readonly Button retry = new Button();
    private readonly Font title = new Font("Yu Gothic UI", 21, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font body = new Font("Yu Gothic UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
    private int step;
    private string detail = String.Empty;
    private bool hasError;
    private readonly Timer animation = new Timer { Interval = 32 };
    private readonly Stopwatch stageMotion = Stopwatch.StartNew();
    internal event EventHandler RetryRequested;

    internal SetupStatusPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Dock = DockStyle.Fill;
        BackColor = InstrumentSkin.Dark;
        ForeColor = InstrumentSkin.Phosphor;
        AccessibleName = "初回セットアップ";
        retry.Text = "再試行";
        retry.Font = body;
        retry.Size = new Size(92, 28);
        retry.FlatStyle = FlatStyle.Flat;
        retry.FlatAppearance.BorderColor = InstrumentSkin.Edge;
        retry.BackColor = Color.FromArgb(25, 55, 33);
        retry.ForeColor = ForeColor;
        retry.Click += delegate { if (RetryRequested != null) RetryRequested(this, EventArgs.Empty); };
        retry.Visible = false;
        Controls.Add(retry);
        animation.Tick += delegate {
            Rectangle box = StatusBounds();
            Invalidate(new Rectangle(box.Left + 16, box.Top + 53, Math.Max(1, box.Width - 32), 14));
        };
        Visible = false;
    }

    internal void ShowProgress(int currentStep, string message)
    {
        Apply(currentStep, message, false);
    }

    internal void ShowError(string message)
    {
        Apply(step, message, true);
    }

    private void Apply(int currentStep, string message, bool error)
    {
        if (Visible && step == currentStep && detail == message && hasError == error) return;
        if (!Visible || step != currentStep || hasError) stageMotion.Restart();
        step = currentStep;
        detail = message;
        hasError = error;
        AccessibleDescription = message;
        PositionRetry();
        retry.Visible = error;
        Visible = true;
        animation.Enabled = !error && Visible;
        Invalidate();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (animation != null) animation.Enabled = Visible && !hasError;
    }

    private Rectangle StatusBounds()
    {
        int width = Math.Min(490, Math.Max(1, ClientSize.Width - 24));
        int height = hasError ? 208 : 174;
        return new Rectangle((ClientSize.Width - width) / 2, Math.Max(5, (ClientSize.Height - height) / 2),
                             width, height);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (retry == null) return;
        PositionRetry();
    }

    private void PositionRetry()
    {
        Rectangle box = StatusBounds();
        retry.Location = new Point(box.Left + 18, box.Top + 160);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Rectangle box = StatusBounds();
        if (box.Width < 40) return;
        var graphics = e.Graphics;
        using (var rim = new Pen(InstrumentSkin.Edge))
        using (var surface = new SolidBrush(Color.FromArgb(9, 20, 12)))
        {
            graphics.FillRectangle(surface, box);
            graphics.DrawRectangle(rim, box.Left, box.Top, box.Width - 1, box.Height - 1);
        }
        int width = box.Width - 36;
        TextRenderer.DrawText(graphics, "初回セットアップ", title,
            new Rectangle(box.Left + 18, box.Top + 14, width, 30), ForeColor,
            TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);

        int unit = Math.Max(1, (width - 12) / Steps.Length);
        for (int i = 0; i < Steps.Length; i++)
        {
            int x = box.Left + 18 + i * (unit + 4);
            Color accent = i == step ? ForeColor : i < step ? InstrumentSkin.Edge : Color.FromArgb(39, 57, 43);
            var bar = new Rectangle(x, box.Top + 57, unit, 3);
            using (var fill = new SolidBrush(i == step && !hasError ? InstrumentSkin.Edge : accent))
                graphics.FillRectangle(fill, bar);
            if (i == step && !hasError)
            {
                double elapsed = stageMotion.Elapsed.TotalSeconds;
                int widthOfLight = Math.Max(2, unit / 3);
                int start = bar.Left + (int)((unit + widthOfLight) * (elapsed % 1.1 / 1.1)) - widthOfLight;
                var light = Rectangle.Intersect(bar, new Rectangle(start, bar.Top, widthOfLight, bar.Height));
                if (!light.IsEmpty)
                    using (var brush = new SolidBrush(ForeColor)) graphics.FillRectangle(brush, light);
                double flash = Math.Max(0, 1 - elapsed / .19);
                if (flash > 0)
                    using (var brush = new SolidBrush(Color.FromArgb((int)(140 * flash), ForeColor)))
                        graphics.FillRectangle(brush, Rectangle.Inflate(bar, 0, 1));
            }
            Color stepInk = i == step ? ForeColor : Color.FromArgb(119, 156, 123);
            TextRenderer.DrawText(graphics, Steps[i], body,
                new Rectangle(x, box.Top + 65, unit, 23), stepInk,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
        TextRenderer.DrawText(graphics, detail, body,
            new Rectangle(box.Left + 18, box.Top + 96, width, 64),
            hasError ? Color.FromArgb(255, 153, 157) : Color.FromArgb(214, 234, 217),
            TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            animation.Dispose();
            title.Dispose();
            body.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class CaptureTab : Button
{
    internal bool Selected { get; private set; }

    internal CaptureTab(string text)
    {
        Text = text;
        AccessibleRole = AccessibleRole.PageTab;
        FlatStyle = FlatStyle.Flat;
        Size = new Size(105, 25);
        Margin = new Padding(0, 0, 3, 0);
        Cursor = Cursors.Hand;
    }

    internal void SetSelected(bool selected)
    {
        Selected = selected;
        AccessibleDescription = selected ? "選択中" : String.Empty;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var rect = new Rectangle(0, 1, Width - 1, Height - 1);
        Color fill = Selected ? Color.FromArgb(22, 47, 28) : Color.FromArgb(10, 22, 13);
        Color ink = Selected ? InstrumentSkin.Phosphor : Color.FromArgb(141, 173, 145);
        using (var path = InstrumentSkin.Chamfer(rect, 4))
        using (var brush = new SolidBrush(fill))
        using (var edge = new Pen(InstrumentSkin.Edge))
        {
            e.Graphics.FillPath(brush, path);
            e.Graphics.DrawPath(edge, path);
            if (Selected)
            {
                using (var line = new Pen(ink)) e.Graphics.DrawLine(line, 5, 1, Width - 6, 1);
                e.Graphics.FillRectangle(brush, 1, Height - 2, Width - 2, 2);
            }
        }
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -4, -4), ink, fill);
    }
}

internal sealed class StartupPanel : Panel
{
    private readonly Stopwatch clock = new Stopwatch();
    private readonly Timer animation = new Timer { Interval = 16 };
    private readonly Font labelFont = new Font("Yu Gothic UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);

    internal StartupPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Dock = DockStyle.Fill;
        BackColor = InstrumentSkin.Dark;
        Visible = false;
        animation.Tick += delegate {
            if (clock.ElapsedMilliseconds >= 500)
            {
                Hide();
                animation.Stop();
            }
            else Invalidate();
        };
    }

    internal void Play()
    {
        clock.Restart();
        BringToFront();
        Show();
        animation.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int width = Math.Min(326, ClientSize.Width - 28);
        if (width < 32) return;
        int x = (ClientSize.Width - width) / 2, y = ClientSize.Height / 2;
        double elapsed = clock.Elapsed.TotalSeconds;
        int lit = (int)Math.Min(4, elapsed / .10);
        using (var edge = new Pen(InstrumentSkin.Edge))
        using (var line = new Pen(InstrumentSkin.Phosphor))
        {
            e.Graphics.DrawLine(edge, x, y, x + width, y);
            e.Graphics.DrawLine(line, x, y, x + (int)(width * Math.Min(1, elapsed / .39)), y);
        }
        for (int index = 0; index < 4; index++)
            using (var light = new SolidBrush(index < lit ? InstrumentSkin.Phosphor : InstrumentSkin.Edge))
                e.Graphics.FillRectangle(light, x + index * 10, y + 12, 5, 5);
        TextRenderer.DrawText(e.Graphics, "起動中", labelFont, new Rectangle(x, y - 31, width, 25),
            InstrumentSkin.Phosphor, TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            animation.Dispose();
            labelFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class TranslationDrawer : Panel
{
    private sealed class CaptionBody : RichTextBox
    {
        internal Action Painted;

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg == 0x000F && Visible && Painted != null) Painted();
        }
    }

    private readonly Label heading = new Label();
    private readonly CaptionBody body = new CaptionBody();
    private readonly System.Collections.Generic.List<Tuple<int, CaptionMeasurement>> paintMarkers =
        new System.Collections.Generic.List<Tuple<int, CaptionMeasurement>>();
    internal event Action<CaptionMeasurement> CaptionPainted;
    private Caption[] displayed;
    private string displayedEmpty;
    private string text = String.Empty;
    private double slide, lastTick;
    internal int EntryCount { get; private set; }

    internal TranslationDrawer()
    {
        BackColor = InstrumentSkin.Edge;
        Padding = new Padding(1);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = InstrumentSkin.Dark, ColumnCount = 1, RowCount = 2 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        heading.Dock = DockStyle.Fill;
        heading.Padding = new Padding(10, 0, 0, 0);
        heading.TextAlign = ContentAlignment.MiddleLeft;
        heading.ForeColor = InstrumentSkin.Phosphor;
        heading.Text = "訳文";
        body.Dock = DockStyle.Fill;
        body.ReadOnly = true;
        body.DetectUrls = false;
        body.BackColor = InstrumentSkin.Dark;
        body.ForeColor = Color.FromArgb(220, 236, 222);
        body.Font = new Font("Yu Gothic UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        body.BorderStyle = BorderStyle.None;
        body.Margin = new Padding(9, 3, 8, 6);
        body.AccessibleName = "画面の訳文";
        body.Text = "訳文を待っています";
        body.Painted = ReportPaint;
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(body, 0, 1);
        Controls.Add(layout);
        Visible = false;
    }

    internal void UpdateContent(Caption[] captions, string emptyMessage)
    {
        if (displayed == captions && displayedEmpty == emptyMessage) return;
        displayed = captions;
        displayedEmpty = emptyMessage;
        var entries = new System.Collections.Generic.List<string>();
        paintMarkers.Clear();
        int start = 0;
        foreach (Caption caption in captions)
        {
            if (String.IsNullOrWhiteSpace(caption.text)) continue;
            string lines = caption.text.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
            lines = Regex.Replace(lines, @"\n(?:[^\S\n]*\n)+", "\n\n");
            entries.Add(lines.Replace("\n", Environment.NewLine));
            if (caption.measurement != null) paintMarkers.Add(Tuple.Create(start, caption.measurement));
            // Rich Edit counts each paragraph separator as one character.
            start += lines.Length + 2;
        }
        EntryCount = entries.Count;
        heading.Text = EntryCount == 0 ? "訳文" : "訳文  " + EntryCount + "件";
        string next = EntryCount == 0 ? emptyMessage : String.Join(Environment.NewLine + Environment.NewLine, entries);
        if (next == text)
        {
            if (paintMarkers.Count != 0) body.Invalidate();
            return;
        }
        text = next;
        body.Text = next;
    }

    private void ReportPaint()
    {
        if (CaptionPainted == null || paintMarkers.Count == 0) return;
        foreach (var marker in paintMarkers)
        {
            Point origin = body.GetPositionFromCharIndex(marker.Item1);
            if (body.ClientRectangle.Contains(origin) &&
                body.GetCharIndexFromPosition(origin) == marker.Item1)
                CaptionPainted(marker.Item2);
        }
    }

    internal static int WidthFor(int available)
    {
        return Math.Min(455, Math.Min(available, Math.Max(170, (int)(available * .48))));
    }

    internal bool IsAnimating(bool open) { return open ? slide < 1 : slide > 0; }

    internal void Advance(Size area, bool open, double time)
    {
        double step = Math.Min(.05, Math.Max(0, time - lastTick)) / .19;
        lastTick = time;
        slide = open ? Math.Min(1, slide + step) : Math.Max(0, slide - step);
        if (!SystemInformation.IsMenuAnimationEnabled) slide = open ? 1 : 0;
        if (slide <= 0 || area.Width < 2 || area.Height < 2) { Visible = false; return; }
        int width = WidthFor(area.Width);
        double eased = slide * slide * (3 - 2 * slide);
        var target = new Rectangle(area.Width - (int)Math.Ceiling(eased * width), 0, width, area.Height);
        if (Bounds != target) Bounds = target;
        Visible = true;
    }
}

internal sealed class GameListBox : ListBox
{
    internal Func<Point, int> RemoveHit;
    internal Action<int> RemoveRequested;
    private int pressed = -1;

    protected override void WndProc(ref Message message)
    {
        if (RemoveHit != null && (message.Msg == 0x0201 || message.Msg == 0x0202))
        {
            long value = message.LParam.ToInt64();
            int hit = RemoveHit(new Point(unchecked((short)value), unchecked((short)(value >> 16))));
            if (message.Msg == 0x0201 && hit >= 0)
            {
                pressed = hit;
                Capture = true;
                return;
            }
            if (message.Msg == 0x0202 && pressed >= 0)
            {
                int requested = pressed;
                pressed = -1;
                Capture = false;
                if (requested == hit && RemoveRequested != null) RemoveRequested(requested);
                return;
            }
        }
        if (message.Msg == 0x0215) pressed = -1;
        base.WndProc(ref message);
    }
}

internal sealed class InstrumentSelector : Button
{
    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return InstrumentSkin.Dark; } }
        public override Color MenuBorder { get { return InstrumentSkin.Edge; } }
        public override Color MenuItemBorder { get { return InstrumentSkin.Edge; } }
        public override Color MenuItemSelected { get { return Color.FromArgb(30, 65, 38); } }
        public override Color MenuItemSelectedGradientBegin { get { return MenuItemSelected; } }
        public override Color MenuItemSelectedGradientEnd { get { return MenuItemSelected; } }
    }

    internal readonly System.Collections.Generic.List<object> Items = new System.Collections.Generic.List<object>();
    internal event EventHandler SelectedIndexChanged;
    private int selected = -1;
    private bool hovered;
    private ToolStripDropDownMenu menu;

    internal InstrumentSelector()
    {
        AccessibleRole = AccessibleRole.ComboBox;
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        Size = new Size(100, 21);
    }

    internal int SelectedIndex
    {
        get { return selected; }
        set
        {
            if (value < -1 || value >= Items.Count || value == selected) return;
            selected = value;
            Text = selected < 0 ? String.Empty : Convert.ToString(Items[selected]);
            AccessibleDescription = Text;
            Invalidate();
            if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
        }
    }

    internal object SelectedItem
    {
        get { return selected < 0 ? null : Items[selected]; }
        set { SelectedIndex = Items.IndexOf(value); }
    }

    internal bool DroppedDown
    {
        get { return menu != null && menu.Visible; }
        set
        {
            if (value && !DroppedDown) ShowOptions();
            else if (!value && DroppedDown) menu.Close();
        }
    }

    private void ShowOptions()
    {
        if (Items.Count == 0) return;
        if (menu != null) menu.Dispose();
        menu = new ToolStripDropDownMenu
        {
            ShowImageMargin = false, ShowCheckMargin = false, BackColor = InstrumentSkin.Dark,
            ForeColor = ForeColor, Padding = new Padding(1), Renderer = new ToolStripProfessionalRenderer(new MenuColors())
        };
        for (int i = 0; i < Items.Count; i++)
        {
            int index = i;
            var option = new ToolStripMenuItem(Convert.ToString(Items[i])) {
                Font = Font, ForeColor = ForeColor, AutoSize = false, Size = new Size(Width - 2, 20),
                BackColor = i == selected ? Color.FromArgb(24, 52, 31) : InstrumentSkin.Dark
            };
            option.Click += delegate { SelectedIndex = index; };
            menu.Items.Add(option);
        }
        menu.Closed += delegate { Invalidate(); };
        menu.Show(this, new Point(0, Height), ToolStripDropDownDirection.BelowRight);
        if (selected >= 0) menu.Items[selected].Select();
        Invalidate();
    }

    protected override void OnClick(EventArgs e) { base.OnClick(e); DroppedDown = !DroppedDown; }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
    protected override bool IsInputKey(Keys key)
    {
        Keys code = key & Keys.KeyCode;
        return code == Keys.Up || code == Keys.Down || code == Keys.F4 || base.IsInputKey(key);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.F4 || (e.Alt && e.KeyCode == Keys.Down))
            DroppedDown = !DroppedDown;
        else if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)
            SelectedIndex = Math.Max(0, Math.Min(Items.Count - 1, selected + (e.KeyCode == Keys.Down ? 1 : -1)));
        else return;
        e.SuppressKeyPress = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && menu != null) menu.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        var bounds = ClientRectangle;
        if (bounds.Width < 20 || bounds.Height < 12) return;
        bool active = hovered || DroppedDown || Focused;
        using (var background = new SolidBrush(BackColor))
        using (var button = new SolidBrush(active ? Color.FromArgb(30, 65, 38) : Color.FromArgb(18, 39, 23)))
        using (var edge = new Pen(active ? InstrumentSkin.Phosphor : InstrumentSkin.Edge))
        using (var arrow = new Pen(active ? InstrumentSkin.Phosphor : ForeColor, 1.35f))
        {
            graphics.FillRectangle(background, bounds);
            int split = bounds.Right - 18;
            graphics.FillRectangle(button, split, 1, 17, bounds.Height - 2);
            graphics.DrawRectangle(edge, 0, 0, bounds.Width - 1, bounds.Height - 1);
            graphics.DrawLine(edge, split, 2, split, bounds.Height - 3);
            int y = bounds.Height / 2;
            graphics.DrawLines(arrow, new[] { new Point(split + 5, y - 1),
                new Point(split + 8, y + 2), new Point(split + 11, y - 1) });
            TextRenderer.DrawText(graphics, Text, Font, new Rectangle(5, 0, split - 8, bounds.Height), ForeColor,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }
}


internal sealed class FrequencyMeter : Control
{
    internal const int Maximum = 10;
    private const int Slant = 6, BandHeight = 8;
    private int level = 1, hover;
    internal event EventHandler LevelChanged;

    internal FrequencyMeter()
    {
        AccessibleName = "読み取り頻度";
        AccessibleDescription = "1 / 10";
        AccessibleRole = AccessibleRole.Slider;
        Cursor = Cursors.Hand;
        Size = new Size(174, 25);
        TabStop = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
    }

    internal int Level
    {
        get { return level; }
        set
        {
            int clamped = Math.Max(1, Math.Min(Maximum, value));
            if (level == clamped) return;
            level = clamped;
            AccessibleDescription = level + " / " + Maximum;
            Invalidate();
            if (LevelChanged != null) LevelChanged(this, EventArgs.Empty);
        }
    }

    private int TopRail { get { return (Height - BandHeight) / 2; } }
    private float Step { get { return (Width - 1f - Slant) / Maximum; } }

    private int LevelAt(Point point)
    {
        float fraction = Math.Max(0f, Math.Min(1f, (point.Y - TopRail) / (float)BandHeight));
        return Math.Max(1, Math.Min(Maximum, 1 + (int)((point.X - Slant * (1 - fraction)) / Step)));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next = LevelAt(e.Location);
        if (hover != next) { hover = next; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = 0; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { Focus(); Level = LevelAt(e.Location); }
    }

    protected override bool IsInputKey(Keys key)
    {
        return key == Keys.Left || key == Keys.Right || key == Keys.Home || key == Keys.End || base.IsInputKey(key);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Left: Level--; break;
            case Keys.Right: Level++; break;
            case Keys.Home: Level = 1; break;
            case Keys.End: Level = Maximum; break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int top = TopRail, bottom = top + BandHeight;
        float length = Step * Maximum;
        float filled = Step * level;
        if (length <= 0 || top < 0) return;
        var strip = new Rectangle(0, top, Width, BandHeight);
        var outline = new[] { new PointF(Slant, top), new PointF(length + Slant, top),
            new PointF(length, bottom), new PointF(0, bottom) };
        var lit = new[] { new PointF(Slant, top), new PointF(filled + Slant, top),
            new PointF(filled, bottom), new PointF(0, bottom) };
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var off = new LinearGradientBrush(strip, Color.FromArgb(22, 48, 27), InstrumentSkin.Dark, LinearGradientMode.Vertical))
        using (var on = new LinearGradientBrush(strip, Color.FromArgb(101, 193, 115), Color.FromArgb(48, 125, 68), LinearGradientMode.Vertical))
        using (var rim = new Pen(Focused ? InstrumentSkin.Phosphor : Color.FromArgb(66, 114, 75)))
        using (var divider = new Pen(Color.FromArgb(14, 35, 19)))
        using (var highlight = new Pen(InstrumentSkin.Phosphor))
        {
            e.Graphics.FillPolygon(off, outline);
            e.Graphics.FillPolygon(on, lit);
            e.Graphics.DrawPolygon(rim, outline);
            for (int i = 1; i < Maximum; i++)
            {
                float x = Step * i;
                e.Graphics.DrawLine(i == hover ? highlight : divider, x + Slant, top, x, bottom);
            }
        }
    }
}
