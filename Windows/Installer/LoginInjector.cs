// Input injection for the privileged login helper. Everything here runs on one
// dedicated thread which owns no windows and installs no hooks, so it is free
// to follow the active input desktop with OpenInputDesktop + SetThreadDesktop:
// Winlogon while the logon UI / lock screen owns the screen, Default after the
// user logs in. Packets mirror Windows/AdminReceiver.cs (KeyPacket,
// ButtonPacket, WheelPacket, absolute coordinates) plus legacy fallbacks the
// logon desktop may need when SendInput is not honoured.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ScreenWeave.Login {
internal sealed class LoginInjector : IDisposable {
    const uint DF_ALLOWOTHERACCOUNTHOOK = 0x0001;
    const uint DESKTOP_READOBJECTS = 0x0001, DESKTOP_WRITEOBJECTS = 0x0080, DESKTOP_SWITCHDESKTOP = 0x0100;
    const uint GENERIC_ALL = 0x10000000;
    const int UOI_NAME = 2;
    // Same marker as AdminReceiver so synthetic events stay identifiable.
    internal const ulong Signature = 0x535745415645;
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040,
        MOUSEEVENTF_XDOWN = 0x0080, MOUSEEVENTF_XUP = 0x0100, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000,
        MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_SCANCODE = 0x0008;
    const int WaitLimit = 5000;

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int x, y; public uint data, flags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort vk, scan; public uint flags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)] struct NativeInput { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MouseInput mouse; [FieldOffset(8)] public KeyInput key; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int which);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetUserObjectInformationW(IntPtr handle, int index, StringBuilder name, int length, out int needed);
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int cbSize; public NativeRect monitor, work; public uint flags; }
    delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr lp);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public UIntPtr wParam; public IntPtr lParam; public uint time; public int x, y; public uint lPrivate; }

    enum CommandKind { Enter, Move, Key, Button, Wheel, ReleaseAll, Alive, Stop }
    sealed class Command {
        public CommandKind Kind;
        public double X, Y;
        public int A;
        public bool Down, Horizontal, Result;
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
    }

    readonly object gate = new object();
    readonly Queue<Command> queue = new Queue<Command>();
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly Thread thread;
    volatile bool stopping;

    // Injection-thread-only state.
    IntPtr desktopHandle = IntPtr.Zero;
    IntPtr deskWindow = IntPtr.Zero;
    string desktopName = "";
    bool haveDesktop;
    NativeRect primaryMonitor;
    List<NativeRect> monitors = new List<NativeRect>();
    int monitorsAt;
    readonly HashSet<int> heldKeys = new HashSet<int>();
    readonly HashSet<int> heldButtons = new HashSet<int>();

    public LoginInjector() {
        thread = new Thread(Loop);
        thread.IsBackground = true;
        thread.Name = "ScreenWeave login input";
        thread.Start();
    }

    // ---- public, thread-safe API (each call blocks until the input thread replies) ----
    public bool Enter(double x, double y) {
        Command c = new Command(); c.Kind = CommandKind.Enter; c.X = x; c.Y = y; return Submit(c);
    }
    public bool Move(double x, double y) {
        Command c = new Command(); c.Kind = CommandKind.Move; c.X = x; c.Y = y; return Submit(c);
    }
    public bool Key(int vk, bool down) {
        Command c = new Command(); c.Kind = CommandKind.Key; c.A = vk; c.Down = down; return Submit(c);
    }
    public bool Button(int code, bool down) {
        Command c = new Command(); c.Kind = CommandKind.Button; c.A = code; c.Down = down; return Submit(c);
    }
    public bool Wheel(int n, bool horizontal) {
        Command c = new Command(); c.Kind = CommandKind.Wheel; c.A = n; c.Horizontal = horizontal; return Submit(c);
    }
    public bool ReleaseAll() {
        Command c = new Command(); c.Kind = CommandKind.ReleaseAll; return Submit(c);
    }
    public bool Alive() {
        Command c = new Command(); c.Kind = CommandKind.Alive; return Submit(c);
    }

    bool Submit(Command c) {
        if (stopping || !thread.IsAlive) return false;
        lock (gate) { queue.Enqueue(c); }
        wake.Set();
        if (!c.Done.WaitOne(WaitLimit)) return false;
        return c.Result;
    }

    public void Stop() {
        if (!thread.IsAlive) return;
        if (!stopping) {
            Command c = new Command(); c.Kind = CommandKind.Stop;
            lock (gate) { queue.Enqueue(c); }
            stopping = true;
            wake.Set();
            c.Done.WaitOne(3000);
        }
        thread.Join(3000);
    }
    public void Dispose() {
        Stop();
        try { wake.Close(); } catch (ObjectDisposedException) { }
    }

    // ---- injection thread ----
    void Loop() {
        try {
            while (true) {
                Command c = null;
                lock (gate) { if (queue.Count > 0) c = queue.Dequeue(); }
                if (c == null) {
                    if (stopping) break;
                    if (wake.WaitOne(200)) continue;
                    // Idle: follow desktop switches promptly so held input is
                    // released on the old desktop and the next command is fast.
                    try { EnsureDesktop(); } catch (Exception) { ClearTracking(); }
                    continue;
                }
                try {
                    switch (c.Kind) {
                        case CommandKind.Enter: c.Result = DoEnter(c.X, c.Y); break;
                        case CommandKind.Move: c.Result = DoMove(c.X, c.Y); break;
                        case CommandKind.Key: c.Result = DoKey(c.A, c.Down); break;
                        case CommandKind.Button: c.Result = DoButton(c.A, c.Down); break;
                        case CommandKind.Wheel: c.Result = DoWheel(c.A, c.Horizontal); break;
                        case CommandKind.ReleaseAll: c.Result = DoReleaseAll(); break;
                        case CommandKind.Alive: c.Result = DoAlive(); break;
                        case CommandKind.Stop: c.Result = true; break;
                    }
                } catch (Exception) {
                    c.Result = false;
                    try { EmitReleaseAll(); } catch (Exception) { ClearTracking(); }
                }
                c.Done.Set();
                if (c.Kind == CommandKind.Stop) break;
            }
        } finally {
            // Never leave a synthetic key or button held when the helper leaves.
            try { if (haveDesktop) EmitReleaseAll(); } catch (Exception) { ClearTracking(); }
            if (deskWindow != IntPtr.Zero) {
                try { DestroyWindow(deskWindow); } catch (Exception) { }
                deskWindow = IntPtr.Zero;
            }
            if (desktopHandle != IntPtr.Zero) {
                try { CloseDesktop(desktopHandle); } catch (Exception) { }
                desktopHandle = IntPtr.Zero;
            }
            haveDesktop = false;
            desktopName = "";
        }
    }

    static string DesktopNameOf(IntPtr h) {
        var sb = new StringBuilder(128);
        int needed;
        if (!GetUserObjectInformationW(h, UOI_NAME, sb, sb.Capacity * 2, out needed)) return null;
        return sb.ToString();
    }

    string ReadInputDesktopName() {
        IntPtr h = OpenInputDesktop(DF_ALLOWOTHERACCOUNTHOOK, false, DESKTOP_READOBJECTS);
        if (h == IntPtr.Zero) return null;
        try { return DesktopNameOf(h); } finally { CloseDesktop(h); }
    }

    // Attach the injection thread to the desktop that currently receives input.
    // On a desktop change any still-held synthetic keys/buttons are released on
    // the old desktop first and the tracking state is cleared.
    bool EnsureDesktop() {
        string name = ReadInputDesktopName();
        if (name == null) { ClearTracking(); return false; }
        if (haveDesktop && string.Equals(name, desktopName, StringComparison.OrdinalIgnoreCase)) return true;
        if (haveDesktop) EmitReleaseAll();
        if (deskWindow != IntPtr.Zero) { try { DestroyWindow(deskWindow); } catch (Exception) { } deskWindow = IntPtr.Zero; }
        // Same access mask Input Leap uses for its logon-desktop threads.
        IntPtr h = OpenInputDesktop(DF_ALLOWOTHERACCOUNTHOOK, false, 0x4000000B);
        if (h == IntPtr.Zero) h = OpenInputDesktop(DF_ALLOWOTHERACCOUNTHOOK, false, GENERIC_ALL);
        if (h == IntPtr.Zero) { ClearTracking(); return false; }
        // Make sure the handle really is the input desktop we just observed.
        string opened = DesktopNameOf(h);
        if (opened == null || !string.Equals(opened, name, StringComparison.OrdinalIgnoreCase)) { CloseDesktop(h); ClearTracking(); return false; }
        if (!SetThreadDesktop(h)) { CloseDesktop(h); ClearTracking(); return false; }
        if (desktopHandle != IntPtr.Zero) CloseDesktop(desktopHandle);
        desktopHandle = h;
        desktopName = opened;
        haveDesktop = true;
        RefreshMonitors();
        // Match the proven Input Leap/Deskflow desk-thread setup: create a
        // message queue and a tiny window on the newly attached desktop.
        try {
            MSG msg; PeekMessageW(out msg, IntPtr.Zero, 0, 0, 0);
            deskWindow = CreateWindowExW(0x000000A0u, "STATIC", "ScreenWeaveLogin", 0x80000000u, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        } catch (Exception) { deskWindow = IntPtr.Zero; }
        ClearTracking();
        return true;
    }

    void ClearTracking() { heldKeys.Clear(); heldButtons.Clear(); }

    void RefreshMonitors() {
        int now = Environment.TickCount;
        if (monitors.Count > 0 && unchecked((uint)(now - monitorsAt)) < 5000) return;
        var list = new List<NativeRect>();
        NativeRect primary = new NativeRect();
        MonitorProc proc = delegate(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data) {
            MonitorInfo info = new MonitorInfo(); info.cbSize = Marshal.SizeOf(typeof(MonitorInfo));
            if (GetMonitorInfoW(monitor, ref info)) {
                list.Add(info.monitor);
                if ((info.flags & 1u) != 0) primary = info.monitor;
            }
            return true;
        };
        try { EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero); } catch (Exception) { }
        if (list.Count > 0) { monitors = list; primaryMonitor = primary; monitorsAt = now; }
    }

    // The Windows lock/sign-in UI is shown only on the primary display. If
    // the paired Mac is physically adjacent to another Windows panel, map the
    // pointer from that panel proportionally onto the primary sign-in panel.
    Point MapToPrimary(double x, double y) {
        RefreshMonitors();
        int ix = ClampInt(x), iy = ClampInt(y);
        NativeRect p = primaryMonitor;
        if (p.right <= p.left || p.bottom <= p.top) {
            int pw = GetSystemMetrics(0), ph = GetSystemMetrics(1);
            p = new NativeRect { left = 0, top = 0, right = pw, bottom = ph };
        }
        if (ix >= p.left && ix < p.right && iy >= p.top && iy < p.bottom) return new Point { X = ix, Y = iy };
        NativeRect src = new NativeRect();
        bool found = false;
        for (int i = 0; i < monitors.Count; i++) {
            NativeRect r = monitors[i];
            if (ix >= r.left && ix < r.right && iy >= r.top && iy < r.bottom) { src = r; found = true; break; }
        }
        if (!found) {
            src = new NativeRect { left = GetSystemMetrics(76), top = GetSystemMetrics(77), right = GetSystemMetrics(76) + GetSystemMetrics(78), bottom = GetSystemMetrics(77) + GetSystemMetrics(79) };
        }
        int sw = Math.Max(1, src.right - src.left), sh = Math.Max(1, src.bottom - src.top);
        int pw2 = Math.Max(1, p.right - p.left), ph2 = Math.Max(1, p.bottom - p.top);
        int mx = p.left + (int)Math.Round((double)(ix - src.left) * (pw2 - 1) / sw);
        int my = p.top + (int)Math.Round((double)(iy - src.top) * (ph2 - 1) / sh);
        return new Point { X = Math.Max(p.left, Math.Min(p.right - 1, mx)), Y = Math.Max(p.top, Math.Min(p.bottom - 1, my)) };
    }
    static int ClampInt(double v) {
        if (v <= int.MinValue) return int.MinValue;
        if (v >= int.MaxValue) return int.MaxValue;
        return (int)Math.Round(v);
    }

    // ---- packet builders (copied from Windows/AdminReceiver.cs) ----
    static bool IsExtendedVk(int vk) {
        return vk == 0x10d || vk == 91 || vk == 92 || vk == 93 || vk == 111 || vk == 144 || vk == 163 || vk == 165
            || vk == 44 || vk == 45 || vk == 46 || (vk >= 33 && vk <= 40);
    }
    static bool IsModifierVk(int vk) {
        return vk == 0x10 || vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C || (vk >= 0xA0 && vk <= 0xA5);
    }
    internal static bool ValidVk(int vk) { return (vk >= 1 && vk <= 254) || vk == 0x10d; }

    static NativeInput KeyPacket(int vk, bool down) {
        int key = vk == 0x10d ? 13 : vk;
        bool ext = IsExtendedVk(vk);
        ushort scan = (ushort)MapVirtualKeyW((uint)key, 0);
        uint flags = (down ? 0u : KEYEVENTF_KEYUP) | (ext ? KEYEVENTF_EXTENDEDKEY : 0u);
        if (scan != 0 && key < 166) { flags |= KEYEVENTF_SCANCODE; key = 0; }
        var p = new NativeInput();
        p.type = 1;
        p.key = new KeyInput();
        p.key.vk = (ushort)key;
        p.key.scan = scan;
        p.key.flags = flags;
        p.key.extra = new UIntPtr(Signature);
        return p;
    }
    static NativeInput ButtonPacket(int code, bool down) {
        uint f;
        if (code == 1) f = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
        else if (code == 2) f = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
        else if (code == 3) f = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
        else f = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
        var p = new NativeInput();
        p.type = 0;
        p.mouse = new MouseInput();
        p.mouse.flags = f;
        p.mouse.data = (uint)Math.Max(0, code - 3);
        p.mouse.extra = new UIntPtr(Signature);
        return p;
    }
    static NativeInput WheelPacket(int n, uint flag) {
        var p = new NativeInput();
        p.type = 0;
        p.mouse = new MouseInput();
        p.mouse.flags = flag;
        p.mouse.data = unchecked((uint)n);
        p.mouse.extra = new UIntPtr(Signature);
        return p;
    }

    // ---- coordinate helpers (nonzero virtual-screen origin aware) ----
    static bool Finite(double v) { return !double.IsNaN(v) && !double.IsInfinity(v); }
    static bool At(Point p, double x, double y) { return Math.Abs(p.X - x) <= 1.0 && Math.Abs(p.Y - y) <= 1.0; }
    static bool VirtualMetrics(out int ox, out int oy, out int cw, out int ch) {
        ox = GetSystemMetrics(76); oy = GetSystemMetrics(77); cw = GetSystemMetrics(78); ch = GetSystemMetrics(79);
        return cw >= 2 && ch >= 2;
    }
    internal static int Normalize(double value, int origin, int size) {
        double n = (value - origin + 0.5) * 65536.0 / size;
        if (n < 0) n = 0; else if (n > 65535) n = 65535;
        return (int)Math.Round(n);
    }
    static int ClampRound(double value, int origin, int size) {
        if (value < origin) value = origin; else if (value > origin + size - 1) value = origin + size - 1;
        return (int)Math.Round(value);
    }
    static bool SendOne(NativeInput input) {
        return SendInput(1, new NativeInput[] { input }, Marshal.SizeOf(typeof(NativeInput))) == 1;
    }

    // Primary absolute move: SendInput MOVE|ABSOLUTE|VIRTUALDESK. Coordinates
    // are normalized to 0..65535 against the virtual screen rectangle from
    // GetSystemMetrics(76..79), which already includes negative origins.
    static bool SendAbsolute(double x, double y) {
        int ox, oy, cw, ch;
        if (!VirtualMetrics(out ox, out oy, out cw, out ch)) return false;
        var p = new NativeInput();
        p.type = 0;
        p.mouse = new MouseInput();
        p.mouse.x = Normalize(x, ox, cw);
        p.mouse.y = Normalize(y, oy, ch);
        p.mouse.flags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        p.mouse.extra = new UIntPtr(Signature);
        return SendOne(p);
    }
    // Fallback 1 (legacy API, same normalized virtual-desktop coordinates).
    static bool LegacyAbsolute(double x, double y) {
        int ox, oy, cw, ch;
        if (!VirtualMetrics(out ox, out oy, out cw, out ch)) return false;
        uint nx = (uint)Normalize(x, ox, cw), ny = (uint)Normalize(y, oy, ch);
        mouse_event(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny, 0, new UIntPtr(Signature));
        return true;
    }
    // Fallback 2 (pixel coordinates in the virtual-screen rectangle).
    static bool SetAbsolute(double x, double y) {
        int ox, oy, cw, ch;
        if (!VirtualMetrics(out ox, out oy, out cw, out ch)) return false;
        return SetCursorPos(ClampRound(x, ox, cw), ClampRound(y, oy, ch));
    }
    static bool QuickAt(double x, double y) {
        Point p;
        return GetCursorPos(out p) && At(p, x, y);
    }
    // Read back the landing point; tolerates the one-pixel rounding of the
    // normalized absolute coordinate space. Up to three samples like the desktop
    // receiver's verified landing.
    static bool LandsAt(double x, double y) {
        for (int i = 0; i < 3; i++) {
            if (i != 0) Thread.Sleep(i == 1 ? 1 : 8);
            Point p;
            if (!GetCursorPos(out p)) return false;
            if (At(p, x, y)) return true;
        }
        return false;
    }

    // ---- operations ----
    bool DoEnter(double x, double y) {
        if (!Finite(x) || !Finite(y)) { ClearTracking(); return false; }
        if (!EnsureDesktop()) { ClearTracking(); return false; }
        if (heldKeys.Count > 0 || heldButtons.Count > 0) EmitReleaseAll();
        Point p = MapToPrimary(x, y);
        if (string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase)) {
            // The Windows 11 lock screen (LockApp) lives on Default and
            // accepts SetCursorPos for motion; SendInput absolute is ignored.
            if (SetCursorPos(p.X, p.Y) && LandsAt(p.X, p.Y)) {
                return true;
            }
            LegacyAbsolute(p.X, p.Y);
            return true;
        }
        // Secure Winlogon desktops reject GetCursorPos/SetCursorPos for
        // injected processes but accept legacy mouse_event/keybd_event, as
        // Input Leap/Deskflow do. Do not require a forbidden read-back.
        LegacyAbsolute(p.X, p.Y);
        return true;
    }
    bool DoMove(double x, double y) {
        if (!Finite(x) || !Finite(y)) return false;
        if (!EnsureDesktop()) return false;
        Point p = MapToPrimary(x, y);
        if (string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase)) {
            if (SetCursorPos(p.X, p.Y) && QuickAt(p.X, p.Y)) return true;
            LegacyAbsolute(p.X, p.Y);
            return true;
        }
        LegacyAbsolute(p.X, p.Y);
        return true;
    }
    bool DoKey(int vk, bool down) {
        if (!ValidVk(vk)) return false;
        if (!EnsureDesktop()) { ClearTracking(); return false; }
        if (!down) {
            if (!heldKeys.Contains(vk)) return true; // already up / released on desktop switch
            bool ok = EmitKey(vk, false);
            heldKeys.Remove(vk);
            if (!ok) { ClearTracking(); return false; }
            return true;
        }
        // Auto-repeat: a further key-down for an already held key is forwarded.
        bool send = EmitKey(vk, true);
        if (!send) { ClearTracking(); return false; }
        heldKeys.Add(vk);
        return true;
    }
    bool DoButton(int code, bool down) {
        if (code < 1 || code > 5) return false;
        if (!EnsureDesktop()) { ClearTracking(); return false; }
        if (down) {
            if (!heldButtons.Add(code)) return true;
            bool ok = EmitButton(code, true);
            if (!ok) { ClearTracking(); return false; }
            return true;
        }
        if (!heldButtons.Remove(code)) return true;
        bool upOk = EmitButton(code, false);
        if (!upOk) { ClearTracking(); return false; }
        return true;
    }
    bool DoWheel(int n, bool horizontal) {
        if (n == 0) return true;
        if (n < -LoginConstants.MaxWheelPacket || n > LoginConstants.MaxWheelPacket) return false;
        if (!EnsureDesktop()) { ClearTracking(); return false; }
        while (n != 0) {
            int chunk = n;
            if (chunk > LoginConstants.MaxWheelPacket) chunk = LoginConstants.MaxWheelPacket;
            else if (chunk < -LoginConstants.MaxWheelPacket) chunk = -LoginConstants.MaxWheelPacket;
            if (!EmitWheel(chunk, horizontal)) { ClearTracking(); return false; }
            n -= chunk;
        }
        return true;
    }
    bool DoReleaseAll() {
        // Releases are best effort on whatever desktop is active; the tracking
        // state is always cleared so a stale key can never stay recorded.
        EnsureDesktop();
        EmitReleaseAll();
        return true;
    }
    bool DoAlive() {
        return EnsureDesktop();
    }

    // SendInput first; only when it reports failure (returns 0) fall back to the
    // legacy keybd_event / mouse_event APIs for that one packet.
    bool EmitKey(int vk, bool down) {
        int key = vk == 0x10d ? 13 : vk;
        uint flags = (down ? 0u : KEYEVENTF_KEYUP) | (IsExtendedVk(vk) ? KEYEVENTF_EXTENDEDKEY : 0u);
        byte scan = (byte)(MapVirtualKeyW((uint)key, 0) & 0xFF);
        // Input Leap/Deskflow use the legacy keyboard path on logon desktops;
        // SendInput can report success while the secure UI ignores it.
        keybd_event((byte)key, scan, flags, new UIntPtr(Signature));
        return true;
    }
    bool EmitButton(int code, bool down) {
        uint f;
        uint data = 0;
        if (code == 1) f = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
        else if (code == 2) f = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
        else if (code == 3) f = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
        else if (code == 4) { f = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 1; }
        else { f = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = 2; }
        mouse_event(f, 0, 0, data, new UIntPtr(Signature));
        return true;
    }
    bool EmitWheel(int n, bool horizontal) {
        uint flag = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
        mouse_event(flag, 0, 0, unchecked((uint)n), new UIntPtr(Signature));
        return true;
    }

    // Release every synthetic button and key still down. Normal keys go up
    // before modifiers, so shortcuts cannot be left with a stuck modifier.
    bool EmitReleaseAll() {
        bool ok = true;
        if (heldButtons.Count > 0) {
            int[] bs = new int[heldButtons.Count];
            heldButtons.CopyTo(bs);
            heldButtons.Clear();
            foreach (int code in bs) if (!EmitButton(code, false)) ok = false;
        }
        if (heldKeys.Count > 0) {
            var normal = new List<int>();
            var modifiers = new List<int>();
            foreach (int vk in heldKeys) { if (IsModifierVk(vk)) modifiers.Add(vk); else normal.Add(vk); }
            heldKeys.Clear();
            normal.Sort();
            modifiers.Sort();
            foreach (int vk in normal) if (!EmitKey(vk, false)) ok = false;
            foreach (int vk in modifiers) if (!EmitKey(vk, false)) ok = false;
        }
        return ok;
    }

    // ---- pure self-test: packet encodings and coordinate math, no input sent ----
    internal static bool SelfTest() {
        if (Marshal.SizeOf(typeof(NativeInput)) != 40) return false;
        if (Marshal.SizeOf(typeof(MouseInput)) != 32 && IntPtr.Size == 8) return false;
        if (Marshal.SizeOf(typeof(KeyInput)) != 24 && IntPtr.Size == 8) return false;
        NativeInput down = KeyPacket(65, true);
        if (down.type != 1 || down.key.vk != 0 || down.key.scan == 0 || down.key.flags != KEYEVENTF_SCANCODE) return false;
        if ((ulong)down.key.extra != Signature) return false;
        NativeInput up = KeyPacket(65, false);
        if (up.key.flags != (KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP)) return false;
        // Pseudo-VK 0x10D (keypad Enter) is sent as extended VK_RETURN via scancode.
        NativeInput padEnter = KeyPacket(0x10d, true);
        if (padEnter.key.vk != 0 || padEnter.key.scan != (ushort)MapVirtualKeyW(13, 0) || padEnter.key.flags != (KEYEVENTF_SCANCODE | KEYEVENTF_EXTENDEDKEY)) return false;
        // Win key (91) is extended.
        NativeInput win = KeyPacket(91, true);
        if ((win.key.flags & KEYEVENTF_EXTENDEDKEY) == 0) return false;
        // A key without a scancode keeps its virtual key (e.g. VK_PACKET-like values).
        NativeInput noScan = KeyPacket(231, true);
        if (noScan.key.vk != 231 || (noScan.key.flags & KEYEVENTF_SCANCODE) != 0 || noScan.key.scan != 0) return false;
        NativeInput b1 = ButtonPacket(1, true); if (b1.type != 0 || b1.mouse.flags != MOUSEEVENTF_LEFTDOWN || b1.mouse.data != 0) return false;
        if (ButtonPacket(1, false).mouse.flags != MOUSEEVENTF_LEFTUP) return false;
        if (ButtonPacket(2, true).mouse.flags != MOUSEEVENTF_RIGHTDOWN || ButtonPacket(2, false).mouse.flags != MOUSEEVENTF_RIGHTUP) return false;
        if (ButtonPacket(3, true).mouse.flags != MOUSEEVENTF_MIDDLEDOWN || ButtonPacket(3, false).mouse.flags != MOUSEEVENTF_MIDDLEUP) return false;
        NativeInput b4 = ButtonPacket(4, true); if (b4.mouse.flags != MOUSEEVENTF_XDOWN || b4.mouse.data != 1) return false;
        NativeInput b5 = ButtonPacket(5, false); if (b5.mouse.flags != MOUSEEVENTF_XUP || b5.mouse.data != 2) return false;
        if ((ulong)b5.mouse.extra != Signature) return false;
        NativeInput w = WheelPacket(-120, MOUSEEVENTF_WHEEL);
        if (w.type != 0 || w.mouse.flags != MOUSEEVENTF_WHEEL || w.mouse.data != unchecked((uint)-120)) return false;
        // Normalization with negative virtual-screen origin and a wide dual-monitor desktop.
        int ox = -1920, cw = 3840;
        if (Normalize(ox, ox, cw) != 9) return false;            // 0.5 * 65536 / 3840 = 8.53 -> 9
        if (Normalize(ox + cw - 1, ox, cw) != 65527) return false; // pixel-center rounding, same as AdminReceiver
        if (Normalize(ox - 5000, ox, cw) != 0) return false;
        if (Normalize(ox + cw + 5000, ox, cw) != 65535) return false;
        int mid = Normalize(-1 + 0.5, ox, cw);                    // pixel -1 center (between -1920 and 1919)
        if (mid < 32700 || mid > 32836) return false;
        if (!(Normalize(0, ox, cw) > Normalize(-1, ox, cw))) return false;
        if (ClampRound(-5000, ox, cw) != ox || ClampRound(5000, ox, cw) != ox + cw - 1 || ClampRound(-1919.6, ox, cw) != -1920) return false;
        Point p = new Point(); p.X = 12; p.Y = 34;
        if (!At(p, 12.6, 34.4) || !At(p, 11.0, 35.0) || At(p, 13.01, 34.0) || At(p, 12.0, 32.99)) return false;
        if (!ValidVk(65) || !ValidVk(0x10d) || ValidVk(0) || ValidVk(255) || ValidVk(-1) || ValidVk(0x10e)) return false;
        if (!IsModifierVk(0xA2) || !IsModifierVk(0x5B) || !IsModifierVk(0x11) || IsModifierVk(65)) return false;
        if (Finite(double.NaN) || Finite(double.PositiveInfinity) || !Finite(-3.5)) return false;
        return true;
    }
}
}
