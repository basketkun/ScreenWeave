// Display enumeration for the --console login host. This is a headless port of
// Windows/Displays.cs + Windows/MonitorIdentity.cs (no WPF): same JSON field
// names, same ordering and the same stable EDID-derived IDs, so the core's
// layout written by the user's desktop still matches at the logon screen.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ScreenWeave.Login {
internal static class LoginDisplays {
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfo {
        public int cb; public Rect rect, work; public int flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string name;
    }
    [StructLayout(LayoutKind.Sequential)] struct Luid { public uint low; public int high; }
    [StructLayout(LayoutKind.Sequential)] struct Source { public Luid adapter; public uint id, mode, flags; }
    [StructLayout(LayoutKind.Sequential)] struct Target { public Luid adapter; public uint id, mode, tech, rotation, scaling, numerator, denominator, scan; public int available; public uint flags; }
    [StructLayout(LayoutKind.Sequential)] struct DisplayPath { public Source source; public Target target; public uint flags; }
    [StructLayout(LayoutKind.Explicit, Size = 64)] struct Mode { [FieldOffset(0)] public uint type; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public uint type, size; public Luid adapter; public uint id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceName { public Header h; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string gdi; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TargetName {
        public Header h; public uint flags, tech; public ushort maker, product; public uint connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string path;
    }
    delegate bool EnumProc(IntPtr h, IntPtr dc, ref Rect r, IntPtr user);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, EnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h, ref MonitorInfo info);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr h, int type, out uint x, out uint y);
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayPath[] path, ref uint modes, [Out] Mode[] mode, IntPtr topology);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int DeviceSource(ref SourceName request);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int DeviceTarget(ref TargetName request);

    // setupapi: monitor device path -> EDID, identical to MonitorIdentity.cs.
    [StructLayout(LayoutKind.Sequential)] struct InterfaceInfo { public uint size; public Guid guid; public uint flags; public UIntPtr reserved; }
    [StructLayout(LayoutKind.Sequential)] struct DeviceInfo { public uint size; public Guid guid; public uint devInst; public UIntPtr reserved; }
    [DllImport("setupapi.dll")] static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr cls, IntPtr owner);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiOpenDeviceInterfaceW(IntPtr set, string path, uint flags, ref InterfaceInfo info);
    [DllImport("setupapi.dll")] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceInfo i, IntPtr detail, uint size, out uint needed, ref DeviceInfo dev);
    [DllImport("setupapi.dll")] static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref DeviceInfo d, uint scope, uint profile, uint key, uint access);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    sealed class Panel {
        public readonly string Id, Name, Serial;
        public readonly int Rotation;
        public Panel(string id, string name, int rotation, string serial) { Id = id; Name = name; Rotation = rotation; Serial = serial; }
    }

    internal sealed class Screen {
        public string id, name;
        public int x, y, w, h, pixels_w, pixels_h, rotation;
        public double scale;
        public bool primary, ambiguous;
        public string[] mirrors;
    }

    // Same digest as MonitorIdentity.Digest: uppercase SHA-256 hex, first 24 chars.
    internal static string Digest(string value) {
        using (var sha = SHA256.Create()) {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
            var sb = new StringBuilder(24);
            for (int i = 0; i < 12; i++) sb.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    internal static string FromPath(string path) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == new IntPtr(-1)) return null;
        try {
            var info = new InterfaceInfo();
            info.size = (uint)Marshal.SizeOf(typeof(InterfaceInfo));
            var dev = new DeviceInfo();
            dev.size = (uint)Marshal.SizeOf(typeof(DeviceInfo));
            if (!SetupDiOpenDeviceInterfaceW(set, path, 0, ref info)) return null;
            uint needed;
            // A zero-length detail buffer returns the associated device info.
            SetupDiGetDeviceInterfaceDetailW(set, ref info, IntPtr.Zero, 0, out needed, ref dev);
            if (needed == 0 || dev.devInst == 0) return null;
            IntPtr rawKey = SetupDiOpenDevRegKey(set, ref dev, 1, 0, 1, 1);
            using (var handle = new SafeRegistryHandle(rawKey, true)) {
                if (handle.IsInvalid) return null;
                using (var key = RegistryKey.FromHandle(handle)) {
                    byte[] b = key.GetValue("EDID") as byte[];
                    return b != null ? FromEdid(b) : null;
                }
            }
        } catch (Exception ex) {
            if (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException || ex is ArgumentException) return null;
            throw;
        } finally {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    internal static string FromEdid(byte[] b) {
        if (b == null || b.Length < 128) return null;
        byte[] magic = new byte[] { 0, 255, 255, 255, 255, 255, 255, 0 };
        for (int i = 0; i < 8; i++) if (b[i] != magic[i]) return null;
        int sum = 0;
        for (int i = 0; i < 128; i++) sum += b[i];
        if ((sum & 255) != 0) return null;
        // b[8..12) is the little-endian manufacturer/product code shown as hex.
        var model = new StringBuilder(8);
        for (int i = 8; i < 12; i++) model.Append(b[i].ToString("X2", CultureInfo.InvariantCulture));
        string modelText = model.ToString();
        for (int n = 54; n <= 108; n += 18) {
            if (b[n] != 0 || b[n + 1] != 0 || b[n + 2] != 0 || b[n + 3] != 0xff) continue;
            string s = Encoding.ASCII.GetString(b, n + 5, 13).Trim('\0', ' ', '\t', '\r', '\n');
            if (s.Length < 3) continue;
            bool printable = true, anyNonZero = false;
            foreach (char c in s) {
                if (c < 32 || c > 126) { printable = false; break; }
                if (c != '0') anyNonZero = true;
            }
            if (printable && anyNonZero && s != "UNKNOWN") return Digest("edid-" + modelText + "-" + s);
        }
        uint number = (uint)(b[12] | (b[13] << 8) | (b[14] << 16) | (b[15] << 24));
        if (number == 0 || number == uint.MaxValue) return null;
        return Digest("edid-" + modelText + "-" + number.ToString(CultureInfo.InvariantCulture));
    }

    static Dictionary<string, List<Panel>> Paths() {
        var groups = new Dictionary<string, List<Panel>>(StringComparer.OrdinalIgnoreCase);
        const uint active = 2;
        for (int tries = 0; tries < 3; tries++) {
            uint n, k;
            if (GetDisplayConfigBufferSizes(active, out n, out k) != 0 || n == 0 || n > 128 || k > 512) break;
            var paths = new DisplayPath[n];
            var modes = new Mode[k];
            int status = QueryDisplayConfig(active, ref n, paths, ref k, modes, IntPtr.Zero);
            if (status == 122) continue;
            if (status != 0) break;
            for (int pi = 0; pi < (int)n; pi++) {
                DisplayPath path = paths[pi];
                var s = new SourceName();
                s.h.type = 1; s.h.size = (uint)Marshal.SizeOf(typeof(SourceName)); s.h.id = path.source.id; s.h.adapter = path.source.adapter;
                var t = new TargetName();
                t.h.type = 2; t.h.size = (uint)Marshal.SizeOf(typeof(TargetName)); t.h.id = path.target.id; t.h.adapter = path.target.adapter;
                if (DeviceSource(ref s) != 0 || DeviceTarget(ref t) != 0) continue;
                string gdi = s.gdi ?? "";
                string id = string.IsNullOrEmpty(t.path) ? gdi : t.path;
                string name = string.IsNullOrWhiteSpace(t.friendly) ? gdi : t.friendly;
                int rot = (int)path.target.rotation - 1;
                if (rot < 0) rot = 0; else if (rot > 3) rot = 3;
                List<Panel> g;
                if (!groups.TryGetValue(gdi, out g)) { g = new List<Panel>(); groups[gdi] = g; }
                g.Add(new Panel(id, name, rot * 90, FromPath(t.path)));
            }
            break;
        }
        return groups;
    }

    static int CountSerial(Dictionary<string, List<Panel>> groups, string serial) {
        int count = 0;
        foreach (var g in groups.Values) foreach (var item in g) if (item.Serial == serial) count++;
        return count;
    }
    static int CountName(Dictionary<string, List<Panel>> groups, string name) {
        int count = 0;
        foreach (var g in groups.Values) foreach (var item in g) if (item.Name == name) count++;
        return count;
    }

    internal static List<Screen> Read() {
        Dictionary<string, List<Panel>> groups;
        try { groups = Paths(); } catch (Exception ex) {
            if (!(ex is DllNotFoundException || ex is EntryPointNotFoundException)) throw;
            groups = new Dictionary<string, List<Panel>>(StringComparer.OrdinalIgnoreCase);
        }
        var list = new List<Screen>();
        EnumProc callback = delegate(IntPtr h, IntPtr dc, ref Rect bounds, IntPtr tag) {
            var info = new MonitorInfo();
            info.cb = Marshal.SizeOf(typeof(MonitorInfo));
            if (!GetMonitorInfo(h, ref info)) return true;
            string monName = info.name ?? "";
            List<Panel> group;
            if (!groups.TryGetValue(monName, out group)) group = new List<Panel>();
            Panel p = group.Count > 0 ? group[0] : new Panel(monName, "显示器 " + (list.Count + 1).ToString(CultureInfo.InvariantCulture), 0, null);
            bool stable = p.Serial != null && CountSerial(groups, p.Serial) == 1;
            string id = stable ? p.Serial : Digest(p.Id);
            bool duplicate = false;
            foreach (var item in list) if (item.id == id) { duplicate = true; break; }
            if (duplicate) { id = Digest(p.Id + "-" + monName); stable = false; }
            Rect r = info.rect;
            double scale = 1;
            try {
                uint dpi, dummy;
                if (GetDpiForMonitor(h, 0, out dpi, out dummy) == 0 && dpi > 0) scale = dpi / 96.0;
            } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
            var screen = new Screen();
            screen.id = id;
            screen.name = p.Name;
            screen.x = r.L; screen.y = r.T; screen.w = r.R - r.L; screen.h = r.B - r.T;
            screen.pixels_w = screen.w; screen.pixels_h = screen.h;
            screen.scale = scale; screen.rotation = p.Rotation;
            screen.primary = (info.flags & 1) != 0;
            screen.mirrors = group.Skip(1).Select(delegate(Panel t) { return t.Name; }).ToArray();
            screen.ambiguous = group.Count == 0 || (!stable && CountName(groups, p.Name) > 1);
            list.Add(screen);
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return list.OrderByDescending(delegate(Screen d) { return d.primary; })
            .ThenBy(delegate(Screen d) { return d.x; }).ThenBy(delegate(Screen d) { return d.y; }).ToList();
    }

    // Array of: id,name,x,y,w,h,pixels_w,pixels_h,scale,rotation,primary,mirrors,ambiguous
    internal static string ToJson(List<Screen> list) {
        var sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < list.Count; i++) {
            if (i > 0) sb.Append(',');
            Screen d = list[i];
            sb.Append("{\"id\":").Append(LoginJson.Quote(d.id));
            sb.Append(",\"name\":").Append(LoginJson.Quote(d.name));
            sb.Append(",\"x\":").Append(d.x.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"y\":").Append(d.y.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"w\":").Append(d.w.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"h\":").Append(d.h.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"pixels_w\":").Append(d.pixels_w.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"pixels_h\":").Append(d.pixels_h.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"scale\":").Append(LoginJson.Number(d.scale));
            sb.Append(",\"rotation\":").Append(d.rotation.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"primary\":").Append(d.primary ? "true" : "false");
            sb.Append(",\"mirrors\":[");
            if (d.mirrors != null) {
                for (int m = 0; m < d.mirrors.Length; m++) {
                    if (m > 0) sb.Append(',');
                    sb.Append(LoginJson.Quote(d.mirrors[m]));
                }
            }
            sb.Append("],\"ambiguous\":").Append(d.ambiguous ? "true" : "false").Append('}');
        }
        sb.Append(']');
        return sb.ToString();
    }

    // Pure EDID logic check (same cases as MonitorIdentity.SelfTest). No devices touched.
    internal static bool SelfTest() {
        var sample = new byte[128];
        for (int i = 1; i < 7; i++) sample[i] = 255;
        Seal(sample);
        if (FromEdid(sample) != null) return false;
        sample[12] = 34; Seal(sample);
        string first = FromEdid(sample);
        sample[12] = 35; Seal(sample);
        string second = FromEdid(sample);
        sample[0] = 8;
        if (first == null || second == null || first == second || FromEdid(sample) != null) return false;
        sample[0] = 0; sample[12] = 34; Seal(sample);
        // Serial-number descriptor wins over the numeric code.
        byte[] serialText = Encoding.ASCII.GetBytes("ABC123XYZ\0\0\0\0");
        sample[54] = 0; sample[55] = 0; sample[56] = 0; sample[57] = 0xff; sample[58] = 0;
        Array.Copy(serialText, 0, sample, 59, 13);
        Seal(sample);
        string withSerial = FromEdid(sample);
        if (withSerial == null || withSerial == first) return false;
        if (withSerial.Length != 24) return false;
        // Corrupt checksum is rejected.
        sample[70] ^= 1;
        if (FromEdid(sample) != null) return false;
        // ToJson shape: escapes names and keeps the contract's field order.
        var probe = new List<Screen>();
        var s = new Screen();
        s.id = "ABCDEF0123456789ABCDEF01"; s.name = "显示器 \"A\"\n"; s.x = -1920; s.y = 0; s.w = 1920; s.h = 1080; s.pixels_w = 1920; s.pixels_h = 1080;
        s.scale = 1.5; s.rotation = 90; s.primary = true; s.mirrors = new string[] { "B" }; s.ambiguous = false;
        probe.Add(s);
        string json = ToJson(probe);
        string expected = "[{\"id\":\"ABCDEF0123456789ABCDEF01\",\"name\":\"显示器 \\\"A\\\"\\n\",\"x\":-1920,\"y\":0,\"w\":1920,\"h\":1080,\"pixels_w\":1920,\"pixels_h\":1080,\"scale\":1.5,\"rotation\":90,\"primary\":true,\"mirrors\":[\"B\"],\"ambiguous\":false}]";
        if (json != expected) return false;
        if (Digest("edid-abcdef-123") != Digest("edid-abcdef-123") || Digest("a").Length != 24 || Digest("a") == Digest("b")) return false;
        return true;
    }
    static void Seal(byte[] sample) {
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += sample[i];
        sample[127] = unchecked((byte)(-sum));
    }
}
}
