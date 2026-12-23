using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Buoaaa.Core;

namespace Buoaaa.Automation;

/// <summary>Thin wrappers over Win32: keyboard, mouse, windows, hotkeys.</summary>
public static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public int mouseData; public uint dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit)]
    struct UNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public UNION u; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);

    public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint tid, uint flags);

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);

    public const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    static readonly uint ownPid = (uint)Environment.ProcessId;

    // ---------- windows ----------
    static uint ProcessOf(IntPtr h) { GetWindowThreadProcessId(h, out uint pid); return pid; }

    /// <summary>True when a click at this point would reach the given window or another one of the same app.</summary>
    public static bool Reaches(IntPtr window, int x, int y)
    {
        IntPtr top = GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2);
        return top == window || ProcessOf(top) == ProcessOf(window);
    }

    public static void AddExStyle(IntPtr h, int bits) => SetWindowLong(h, -20, GetWindowLong(h, -20) | bits);
    public static void RemoveExStyle(IntPtr h, int bits) => SetWindowLong(h, -20, GetWindowLong(h, -20) & ~bits);

    public static string Title(IntPtr h)
    {
        var sb = new StringBuilder(400);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool IsOurs(IntPtr h) => ProcessOf(h) == ownPid;

    public static string ProcessName(IntPtr h)
    {
        try { using var p = Process.GetProcessById((int)ProcessOf(h)); return p.ProcessName.ToLowerInvariant(); }
        catch (Exception) { return ""; }
    }

    public static void Focus(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return;
        if (IsIconic(h)) ShowWindow(h, 9);
        if (GetForegroundWindow() == h) return;
        keybd_event(0, 0, 0, UIntPtr.Zero); // lets a background process change the foreground window
        SetForegroundWindow(h);
        for (int i = 0; i < 20 && GetForegroundWindow() != h; i++) Thread.Sleep(10);
    }

    public static List<KeyValuePair<IntPtr, string>> Windows()
    {
        var list = new List<KeyValuePair<IntPtr, string>>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && !IsOurs(h) && (GetWindowLong(h, -20) & WS_EX_TOOLWINDOW) == 0)
            {
                string t = Title(h);
                if (t.Length > 0 && t != "Program Manager") list.Add(new(h, t));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // ---------- mouse ----------
    static void Mouse(uint flags, int data, int x = 0, int y = 0)
    {
        var a = new INPUT[1];
        a[0].u.mi = new MOUSEINPUT { dwFlags = flags, mouseData = data, dx = x, dy = y };
        Send(a);
    }

    /// <summary>Moves through SendInput, so these moves are marked as ours and not mistaken for the user's hand.</summary>
    static void Jump(int x, int y)
    {
        double left = GetSystemMetrics(76), top = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);
        Mouse(0x0001 | 0x8000 | 0x4000, 0, (int)Math.Round((x - left) * 65535 / (w - 1)), (int)Math.Round((y - top) * 65535 / (h - 1)));
    }

    public static void MoveTo(int x, int y)
    {
        GetCursorPos(out var p);
        const int steps = 5;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps; t = 1 - (1 - t) * (1 - t);
            Jump((int)(p.X + (x - p.X) * t), (int)(p.Y + (y - p.Y) * t));
            Thread.Sleep(9);
        }
        SetCursorPos(x, y); // exact, whatever the rounding did
    }

    public static void Click(int x, int y, bool right, int times)
    {
        MoveTo(x, y);
        Thread.Sleep(25);
        for (int i = 0; i < times; i++)
        {
            Mouse(right ? 0x08u : 0x02u, 0); Thread.Sleep(20);
            Mouse(right ? 0x10u : 0x04u, 0); Thread.Sleep(40);
        }
    }

    public static void Drag(int x, int y, int x2, int y2)
    {
        MoveTo(x, y); Thread.Sleep(30);
        Mouse(0x02, 0); Thread.Sleep(60);
        try { MoveTo((x + x2) / 2, (y + y2) / 2); MoveTo(x2, y2); Thread.Sleep(60); }
        finally { Mouse(0x04, 0); }
    }

    public static void Scroll(int notches) => Mouse(0x0800, notches * 120);

    // ---------- keyboard ----------
    static void Send(INPUT[] a)
    {
        if (SendInput((uint)a.Length, a, Marshal.SizeOf<INPUT>()) != a.Length)
            throw new AssistantException("Windows blocked that input. The app may be running as administrator.");
    }

    static INPUT Key(ushort vk, bool up)
    {
        bool ext = vk is >= 0x21 and <= 0x2E or 0x5B or >= 0xAD and <= 0xB3;
        var i = new INPUT { type = 1 };
        i.u.ki.wVk = vk; i.u.ki.dwFlags = (up ? 2u : 0u) | (ext ? 1u : 0u);
        return i;
    }

    public static void Tap(ushort vk) => Send([Key(vk, false), Key(vk, true)]);

    public static void TypeText(string text, CancellationToken ct)
    {
        int n = 0;
        foreach (char c in text.Replace("\r\n", "\n"))
        {
            ct.ThrowIfCancellationRequested();
            if (c == '\n') Tap(0x0D);
            else if (c == '\t') Tap(0x09);
            else
            {
                var d = new INPUT { type = 1 }; d.u.ki.wScan = c; d.u.ki.dwFlags = 4;
                var u = d; u.u.ki.dwFlags = 6;
                Send([d, u]);
            }
            if (++n % 12 == 0) Thread.Sleep(1); // a short breath now and then so slow apps keep up
        }
    }

    /// <summary>Presses a shortcut already checked by <see cref="KeyNames.Normalize"/>.</summary>
    public static void Press(string normalized)
    {
        var codes = normalized.Split('+').Select(p => KeyNames.Codes[p]).ToArray();
        Send([.. codes.Select(c => Key(c, false)), .. codes.Reverse().Select(c => Key(c, true))]);
    }
}

/// <summary>Notices when the user moves the mouse while the assistant is working, so it can wait its turn.</summary>
public sealed class UserActivity : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct HOOK { public Native.POINT pt; public uint data, flags, time; public IntPtr extra; }
    delegate IntPtr Proc(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, Proc cb, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public uint t; public Native.POINT p; }
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);

    readonly Proc callback; readonly uint thread; // the field keeps the callback alive
    Native.POINT from; long started, moved;

    public UserActivity()
    {
        callback = OnMouse;
        var ready = new TaskCompletionSource<uint>();
        new Thread(() =>
        {
            // Its own thread, so a busy window can never make the mouse feel slow.
            IntPtr hook = SetWindowsHookEx(14, callback, GetModuleHandle(null), 0);
            ready.SetResult(GetCurrentThreadId());
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "Mouse watch" }.Start();
        thread = ready.Task.Result;
    }

    IntPtr OnMouse(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var e = Marshal.PtrToStructure<HOOK>(l);
            if ((e.flags & 1) == 0) // a real hand, not software
            {
                long now = Environment.TickCount64;
                if (now - Volatile.Read(ref moved) > 400 && now - started > 400) { started = now; from = e.pt; }
                if (Math.Abs(e.pt.X - from.X) + Math.Abs(e.pt.Y - from.Y) > 24) Volatile.Write(ref moved, now);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    public bool Moving => Environment.TickCount64 - Volatile.Read(ref moved) < 1200;

    /// <summary>Waits until the user has left the mouse alone for a moment.</summary>
    public void WaitForUser(Action paused, CancellationToken ct)
    {
        if (!Moving) return;
        paused();
        while (Moving) if (ct.WaitHandle.WaitOne(60)) ct.ThrowIfCancellationRequested();
    }

    public void Dispose() => PostThreadMessage(thread, 0x0012, IntPtr.Zero, IntPtr.Zero);
}
