using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    [STAThread]
    static void Main()
    {
        bool first, restart;
        Mutex mutex;
        try { mutex = new Mutex(true, "ScreenPen", out first); }
        catch (UnauthorizedAccessException) { return; } // already running as admin

        using (mutex)
        {
            if (!first) return;
            using (var app = new PenApp())
            {
                Application.Run(app);
                restart = app.RestartAsAdmin;
            }
        }

        if (!restart) return;
        try { Process.Start(new ProcessStartInfo(Application.ExecutablePath) { Verb = "runas" }); }
        catch (Win32Exception) { Main(); } // UAC declined
    }
}

class PenApp : ApplicationContext
{
    enum State { Idle, Pressed, Drawing, Erased }

    const int DragDistance = 5;
    static readonly IntPtr ReplayTag = new IntPtr(0x50454E);

    readonly Overlay overlay = new Overlay();
    readonly List<Point> points = new List<Point>();
    readonly Native.HookProc mouseProc, keyProc;
    readonly NotifyIcon tray;

    IntPtr mouseHook, keyHook;
    State state;
    Color color;
    float width;
    bool spaceHeld, paused;

    public bool RestartAsAdmin { get; private set; }

    public PenApp()
    {
        overlay.DisplayChanged = Erase;
        mouseProc = MouseHook;
        keyProc = KeyHook;
        mouseHook = SetHook(Native.WH_MOUSE_LL, mouseProc);

        tray = new NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "ScreenPen\nCtrl+drag: draw\nCtrl+Space: erase",
            ContextMenu = MakeMenu(),
            Visible = true
        };
    }

    protected override void Dispose(bool disposing)
    {
        Native.UnhookWindowsHookEx(mouseHook);
        Native.UnhookWindowsHookEx(keyHook);
        tray.Dispose();
        overlay.Dispose();
        base.Dispose(disposing);
    }

    IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
            if (info.extraInfo != ReplayTag && HandleMouse((int)wParam, new Point(info.x, info.y)))
                return new IntPtr(1);
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    bool HandleMouse(int msg, Point p)
    {
        if (msg == Native.WM_LBUTTONDOWN)
        {
            if (state == State.Drawing) overlay.Post(() => overlay.End(p));
            state = State.Idle;
            if (paused || !OnlyCtrl()) return false;

            state = State.Pressed;
            points.Clear();
            points.Add(p);
            return true;
        }

        if (msg == Native.WM_MOUSEMOVE)
        {
            if (state == State.Drawing)
            {
                overlay.Post(() => overlay.Move(p));
            }
            else if (state == State.Pressed)
            {
                points.Add(p);
                if (Math.Abs(p.X - points[0].X) >= DragDistance || Math.Abs(p.Y - points[0].Y) >= DragDistance)
                {
                    state = State.Drawing;
                    StartStroke(points.ToArray());
                }
            }
            return false;
        }

        if (msg == Native.WM_LBUTTONUP && state != State.Idle)
        {
            if (state == State.Drawing) overlay.Post(() => overlay.End(p));
            // has to run off the hook thread or the click lags
            if (state == State.Pressed) ThreadPool.QueueUserWorkItem(_ => ReplayClick());
            state = State.Idle;
            return true;
        }
        return false;
    }

    void StartStroke(Point[] start)
    {
        overlay.Post(() =>
        {
            overlay.Begin(start[0], color, width * Native.ScaleAt(start[0]));
            foreach (var p in start) overlay.Move(p);
            UpdateKeyHook();
        });
    }

    static void ReplayClick()
    {
        bool swapped = Native.GetSystemMetrics(Native.SM_SWAPBUTTON) != 0;
        bool ctrl = Native.KeyDown(Keys.ControlKey);

        if (!ctrl) Native.keybd_event((byte)Keys.ControlKey, 0, 0, ReplayTag);
        Native.mouse_event(swapped ? 0x08u : 0x02u, 0, 0, 0, ReplayTag);
        Native.mouse_event(swapped ? 0x10u : 0x04u, 0, 0, 0, ReplayTag);
        if (!ctrl) Native.keybd_event((byte)Keys.ControlKey, 0, Native.KEYEVENTF_KEYUP, ReplayTag);
    }

    IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && Marshal.ReadInt32(lParam) == (int)Keys.Space && HandleSpace((int)wParam))
            return new IntPtr(1);
        return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    bool HandleSpace(int msg)
    {
        if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
        {
            if (spaceHeld) return true;
            if (!overlay.HasInk || !OnlyCtrl()) return false;
            spaceHeld = true;
            overlay.Post(Erase);
            return true;
        }

        if (!spaceHeld) return false;
        spaceHeld = false;
        overlay.Post(UpdateKeyHook);
        return true;
    }

    // only listen to the keyboard while there's something to erase
    void UpdateKeyHook()
    {
        bool needed = overlay.HasInk || spaceHeld;
        if (needed && keyHook == IntPtr.Zero)
        {
            keyHook = SetHook(Native.WH_KEYBOARD_LL, keyProc);
        }
        else if (!needed)
        {
            Native.UnhookWindowsHookEx(keyHook);
            keyHook = IntPtr.Zero;
        }
    }

    void Erase()
    {
        if (state == State.Drawing) state = State.Erased;
        overlay.Clear();
        UpdateKeyHook();
    }

    ContextMenu MakeMenu()
    {
        var colors = new MenuItem("Pen color");
        AddColor(colors, "Red", "#FF2D2D");
        AddColor(colors, "Yellow", "#FFD600");
        AddColor(colors, "Green", "#00C853");
        AddColor(colors, "Blue", "#1E88FF");
        AddColor(colors, "Purple", "#9C27E0");
        AddColor(colors, "Black", "#000000");
        AddColor(colors, "White", "#FFFFFF");
        colors.MenuItems[0].PerformClick();

        var widths = new MenuItem("Pen thickness");
        AddWidth(widths, "Thin", 2);
        AddWidth(widths, "Normal", 4);
        AddWidth(widths, "Thick", 7);
        AddWidth(widths, "Extra thick", 12);
        widths.MenuItems[1].PerformClick();

        var pause = new MenuItem("Pause drawing");
        pause.Click += (s, e) =>
        {
            pause.Checked = paused = !paused;
            if (paused) Erase();
        };

        var admin = new MenuItem("Restart as admin", (s, e) => { RestartAsAdmin = true; ExitThread(); });
        admin.Visible = !IsAdmin();

        return new ContextMenu(new[]
        {
            new MenuItem("Erase (Ctrl+Space)", (s, e) => Erase()),
            colors, widths, pause,
            new MenuItem("-"),
            admin,
            new MenuItem("Quit", (s, e) => ExitThread())
        });
    }

    void AddColor(MenuItem menu, string name, string hex)
    {
        AddChoice(menu, name, () => color = ColorTranslator.FromHtml(hex));
    }

    void AddWidth(MenuItem menu, string name, float value)
    {
        AddChoice(menu, name, () => width = value);
    }

    static void AddChoice(MenuItem menu, string name, Action pick)
    {
        var item = new MenuItem(name) { RadioCheck = true };
        item.Click += (s, e) =>
        {
            pick();
            foreach (MenuItem other in menu.MenuItems) other.Checked = other == item;
        };
        menu.MenuItems.Add(item);
    }

    static Icon MakeIcon()
    {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        using (var pen = new Pen(Color.FromArgb(255, 45, 45), 5))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.DrawArc(pen, 4, 6, 24, 20, -50, 335);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    static bool IsAdmin()
    {
        using (var user = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static bool OnlyCtrl()
    {
        return Native.KeyDown(Keys.ControlKey) && !Native.KeyDown(Keys.ShiftKey) && !Native.KeyDown(Keys.Menu)
            && !Native.KeyDown(Keys.LWin) && !Native.KeyDown(Keys.RWin);
    }

    static IntPtr SetHook(int type, Native.HookProc proc)
    {
        var hook = Native.SetWindowsHookEx(type, proc, Native.GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero) throw new Win32Exception();
        return hook;
    }
}
