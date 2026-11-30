using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal class AspectRatioWindow : Form
{
    private const int WmSizing = 0x0214, WmGetMinMaxInfo = 0x0024;
    private const int LeftEdge = 1, RightEdge = 2, TopEdge = 3, TopLeftEdge = 4;
    private const int TopRightEdge = 5, BottomEdge = 6, BottomLeftEdge = 7, BottomRightEdge = 8;
    private const int AspectWidth = 16, AspectHeight = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X, Y;

        internal NativePoint(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        internal NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    internal AspectRatioWindow()
    {
        AutoScaleMode = AutoScaleMode.None;
        MinimumSize = new Size(368, 207);
        Size = new Size(1280, 720);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmSizing && message.LParam != IntPtr.Zero)
        {
            var native = (WindowRect)Marshal.PtrToStructure(message.LParam, typeof(WindowRect));
            var proposed = Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
            var constrained = ConstrainSizing(proposed, message.WParam.ToInt32(), MinimumSize);
            native.Left = constrained.Left;
            native.Top = constrained.Top;
            native.Right = constrained.Right;
            native.Bottom = constrained.Bottom;
            Marshal.StructureToPtr(native, message.LParam, false);
            message.Result = new IntPtr(1);
            return;
        }
        base.WndProc(ref message);
        if (message.Msg == WmGetMinMaxInfo && message.LParam != IntPtr.Zero)
        {
            var monitor = Screen.FromHandle(message.HWnd);
            var fitted = FitWorkingArea(monitor.WorkingArea);
            var info = (MinMaxInfo)Marshal.PtrToStructure(message.LParam, typeof(MinMaxInfo));
            info.MaxSize = new NativePoint(fitted.Width, fitted.Height);
            info.MaxPosition = new NativePoint(fitted.X - monitor.Bounds.X, fitted.Y - monitor.Bounds.Y);
            Marshal.StructureToPtr(info, message.LParam, false);
        }
    }

    internal static Rectangle ConstrainSizing(Rectangle proposed, int edge, Size minimum)
    {
        if (edge < LeftEdge || edge > BottomRightEdge) return proposed;
        bool vertical = edge == TopEdge || edge == BottomEdge;
        bool horizontal = edge == LeftEdge || edge == RightEdge;
        int minWidth = Math.Max(minimum.Width,
            (int)Math.Ceiling((double)minimum.Height * AspectWidth / AspectHeight));
        double width;
        if (vertical) width = (double)proposed.Height * AspectWidth / AspectHeight;
        else if (horizontal) width = proposed.Width;
        else
        {
            // Project corner drags onto the aspect ratio using both mouse axes.
            width = (proposed.Width * (double)AspectWidth + proposed.Height * (double)AspectHeight) *
                AspectWidth / (AspectWidth * AspectWidth + AspectHeight * AspectHeight);
        }
        int w = Math.Max(minWidth, (int)Math.Round(width));
        int h = (int)Math.Round((double)w * AspectHeight / AspectWidth);
        bool left = edge == LeftEdge || edge == TopLeftEdge || edge == BottomLeftEdge;
        bool top = edge == TopEdge || edge == TopLeftEdge || edge == TopRightEdge;
        int x = left ? proposed.Right - w : vertical ? proposed.Left + (proposed.Width - w) / 2 : proposed.Left;
        int y = top ? proposed.Bottom - h : horizontal ? proposed.Top + (proposed.Height - h) / 2 : proposed.Top;
        return new Rectangle(x, y, w, h);
    }

    internal static Rectangle FitWorkingArea(Rectangle area)
    {
        int units = Math.Min(area.Width / AspectWidth, area.Height / AspectHeight);
        int width = units * AspectWidth;
        int height = units * AspectHeight;
        return new Rectangle(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2,
            width, height);
    }
}
