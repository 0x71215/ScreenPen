using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

// Click-through window over all monitors, hidden when there's no ink.
unsafe class Overlay : NativeWindow, IDisposable
{
    public Action DisplayChanged;

    readonly Queue<Action> queue = new Queue<Action>();
    Rectangle bounds;
    IntPtr dc, dib, oldBitmap;
    Bitmap bitmap;
    Graphics graphics;
    Pen pen;
    PointF last, middle;
    RectangleF dirty;
    bool shown;

    public bool HasInk { get { return bitmap != null; } }

    public Overlay()
    {
        CreateHandle(new CreateParams
        {
            Caption = "ScreenPen overlay",
            Style = Native.WS_POPUP,
            ExStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST
        });
    }

    public void Post(Action action)
    {
        queue.Enqueue(action);
        if (queue.Count == 1) Native.PostMessage(Handle, Native.WM_APP, IntPtr.Zero, IntPtr.Zero);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_APP)
        {
            while (queue.Count > 0) queue.Dequeue()();
            Present();
            return;
        }
        if (m.Msg == Native.WM_DISPLAYCHANGE && DisplayChanged != null) DisplayChanged();
        base.WndProc(ref m);
    }

    public void Begin(Point p, Color color, float width)
    {
        if (!HasInk) CreateSurface();
        if (pen != null) pen.Dispose();
        pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        last = middle = ToSurface(p);
    }

    public void Move(Point p)
    {
        if (pen == null) return;
        var next = ToSurface(p);
        if (next == last) return;

        // curve through the midpoints so fast strokes stay smooth
        var nextMiddle = Lerp(last, next, 0.5f);
        graphics.DrawBezier(pen, middle, Lerp(middle, last, 2 / 3f), Lerp(nextMiddle, last, 2 / 3f), nextMiddle);
        MarkDirty(middle, last, nextMiddle);
        middle = nextMiddle;
        last = next;
    }

    public void End(Point p)
    {
        if (pen == null) return;
        Move(p);
        graphics.DrawLine(pen, middle, last);
        MarkDirty(middle, last);
        pen.Dispose();
        pen = null;
    }

    public void Clear()
    {
        Native.ShowWindow(Handle, 0);
        shown = false;
        dirty = RectangleF.Empty;
        if (!HasInk) return;

        if (pen != null) pen.Dispose();
        graphics.Dispose();
        bitmap.Dispose();
        pen = null;
        bitmap = null;
        Native.SelectObject(dc, oldBitmap);
        Native.DeleteObject(dib);
        Native.DeleteDC(dc);
    }

    public void Dispose()
    {
        Clear();
        DestroyHandle();
    }

    void Present()
    {
        if (!HasInk) return;
        var area = new Rectangle(Point.Empty, bounds.Size);
        if (shown) area.Intersect(Rectangle.Round(dirty));
        dirty = RectangleF.Empty;
        if (area.IsEmpty) return;

        var position = bounds.Location;
        var size = bounds.Size;
        var source = Point.Empty;
        var blend = new Native.BLENDFUNCTION { alpha = 255, format = 1 };
        var rect = new Native.RECT { left = area.Left, top = area.Top, right = area.Right, bottom = area.Bottom };
        var info = new Native.UPDATELAYEREDWINDOWINFO
        {
            cbSize = sizeof(Native.UPDATELAYEREDWINDOWINFO),
            position = &position,
            size = &size,
            hdcSrc = dc,
            source = &source,
            blend = &blend,
            flags = Native.ULW_ALPHA,
            dirty = shown ? &rect : null
        };
        if (!Native.UpdateLayeredWindowIndirect(Handle, &info)) throw new Win32Exception();

        if (shown) return;
        shown = true;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    void CreateSurface()
    {
        bounds = new Rectangle(
            Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
            Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

        var header = new Native.BITMAPINFOHEADER
        {
            size = sizeof(Native.BITMAPINFOHEADER),
            width = bounds.Width,
            height = -bounds.Height,
            planes = 1,
            bitCount = 32
        };
        IntPtr bits;
        dc = Native.CreateCompatibleDC(IntPtr.Zero);
        dib = Native.CreateDIBSection(dc, ref header, 0, out bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) throw new Win32Exception();
        oldBitmap = Native.SelectObject(dc, dib);

        bitmap = new Bitmap(bounds.Width, bounds.Height, bounds.Width * 4, PixelFormat.Format32bppPArgb, bits);
        graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
    }

    void MarkDirty(params PointF[] points)
    {
        float r = pen.Width / 2 + 3;
        foreach (var p in points)
        {
            var box = new RectangleF(p.X - r, p.Y - r, r * 2, r * 2);
            dirty = dirty.IsEmpty ? box : RectangleF.Union(dirty, box);
        }
    }

    PointF ToSurface(Point p)
    {
        return new PointF(p.X - bounds.X, p.Y - bounds.Y);
    }

    static PointF Lerp(PointF a, PointF b, float t)
    {
        return new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }
}
