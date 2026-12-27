// ScreenWeave.Login.exe - privileged login-screen keyboard/mouse helper (host modes).
// Entry point (Main) and assembly attributes live in LoginSetup.cs; this file
// exposes LoginHost.Run for `--host --agent <Sid>` and `--host --console <Sid>`
// plus LoginHost.Check for self-tests. Compiled for the .NET Framework 4.x inbox
// CLR with the C# 5 compiler shipped in Framework64\v4.0.30319.
//
//   --host --agent <Sid>    Runs in the active console session as SYSTEM. Does
//                           not host a core or open a LAN port. Serves the
//                           ScreenWeave.LoginInput.v1.<Sid> pipe for the user's
//                           ScreenWeave.Desktop.exe and injects on the current
//                           input desktop (Default or Winlogon).
//   --host --console <Sid>  Runs in the active console session as SYSTEM when
//                           nobody is logged in: hosts its own core from the
//                           synced profile, feeds it display/identity data and
//                           injects the login-mode native events directly.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using ScreenWeave.Login;

namespace ScreenWeave {
public static class LoginHost {
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint TOKEN_QUERY = 0x0008;
    const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;

    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFileAttributesW(string path);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessDPIAware();

    // Rust core exports (screenweave.dll next to this executable).
    [DllImport("screenweave.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sw_call(ulong handle, IntPtr request);
    [DllImport("screenweave.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sw_wait(ulong handle, uint milliseconds);
    [DllImport("screenweave.dll", CallingConvention = CallingConvention.Cdecl)] static extern void sw_free(IntPtr memory);

    // ---- entry point used by LoginSetup.cs ----
    public static int Run(string[] args) {
        try {
            if (args == null || args.Length != 3 || args[0] != "--host") return LoginConstants.ExitUsage;
            string mode = args[1];
            if (mode != "--agent" && mode != "--console") return LoginConstants.ExitUsage;
            string sid;
            if (!TrySid(args[2], out sid)) return LoginConstants.ExitUsage;
            // Per-monitor-v2 DPI awareness before any display query or injection:
            // coordinates are physical pixels on every monitor.
            SetDpiAwareness();
            if (!IsLocalSystem()) return LoginConstants.ExitPrivilege;
            uint active = WTSGetActiveConsoleSessionId();
            int session;
            using (Process self = Process.GetCurrentProcess()) session = self.SessionId;
            if (session <= 0 || active == 0xFFFFFFFF || (uint)session != active) return LoginConstants.ExitPrivilege;
            if (mode == "--agent") return RunAgent(sid);
            return RunConsole(sid);
        } catch (Exception) {
            return LoginConstants.ExitFailure;
        }
    }

    static void SetDpiAwareness() {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); return; }
        catch (EntryPointNotFoundException) { } catch (DllNotFoundException) { }
        try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { } catch (DllNotFoundException) { }
    }

    static bool TrySid(string text, out string canonical) {
        canonical = null;
        if (string.IsNullOrEmpty(text) || text.Length > 200) return false;
        try {
            var sid = new SecurityIdentifier(text);
            canonical = sid.Value;
        } catch (ArgumentException) { return false; } catch (System.Security.SecurityException) { return false; }
        if (canonical == null || !canonical.StartsWith("S-", StringComparison.Ordinal)) return false;
        foreach (char c in canonical) {
            if (!((c >= '0' && c <= '9') || c == '-' || c == 'S')) return false;
        }
        return true;
    }

    static bool IsLocalSystem() {
        try {
            using (WindowsIdentity who = WindowsIdentity.GetCurrent()) {
                return who.IsSystem && who.User != null && who.User.IsWellKnown(WellKnownSidType.LocalSystemSid);
            }
        } catch (Exception) { return false; }
    }

    // =====================================================================
    // --host --agent <Sid>: named pipe server + injection
    // =====================================================================
    static int RunAgent(string sid) {
        LoginInjector injector = new LoginInjector();
        WatchStop(injector, sid);
        try {
            string pipeName = LoginConstants.PipeName(sid);
            int retries = 0;
            NamedPipeServerStream server = null;
            while (true) {
                if (server == null) {
                    try {
                        server = CreatePipe(pipeName, sid);
                        retries = 0;
                    } catch (IOException) {
                        // Another instance may still be exiting; retry briefly.
                        retries++;
                        if (retries > 40) return LoginConstants.ExitPipe;
                        Thread.Sleep(250);
                        continue;
                    } catch (UnauthorizedAccessException) {
                        return LoginConstants.ExitPipe;
                    }
                }
                try {
                    server.WaitForConnection();
                } catch (IOException) {
                    try { server.Dispose(); } catch (Exception) { }
                    server = null;
                    Thread.Sleep(50);
                    continue;
                }
                try {
                    if (VerifyClient(server, sid)) ServePipe(server, injector);
                } catch (IOException) {
                    // Client vanished mid-request/mid-reply: drop it, release held
                    // input and wait for a fresh connection.
                } catch (ObjectDisposedException) {
                } finally {
                    // Pipe disconnect must never leave a synthetic key/button down.
                    try { injector.ReleaseAll(); } catch (Exception) { }
                    try { if (server.IsConnected) server.Disconnect(); } catch (Exception) { }
                    try { server.Dispose(); } catch (Exception) { }
                    server = null;
                }
            }
        } finally {
            try { injector.Dispose(); } catch (Exception) { }
        }
    }

    // Protected DACL: SYSTEM and Administrators full control; the configured
    // user only read/write on this one pipe (PipeAccessRights.ReadWrite =
    // FILE_GENERIC_READ|FILE_GENERIC_WRITE minus FILE_CREATE_PIPE_INSTANCE, so
    // the user cannot create a competing server instance of the same name).
    // Equivalently in SDDL: D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x12019b;;;<Sid>).
    static PipeSecurity PipeAcl(string sid) {
        PipeSecurity security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        SecurityIdentifier user = new SecurityIdentifier(sid);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    static NamedPipeServerStream CreatePipe(string name, string sid) {
        return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 65536, 65536, PipeAcl(sid));
    }

    // The pipe client must be the configured user's own ScreenWeave.Desktop.exe,
    // installed under that user's %LOCALAPPDATA%\Programs\, running in this same
    // interactive session. GetNamedPipeClientProcessId is filled by the kernel.
    static bool VerifyClient(NamedPipeServerStream server, string sid) {
        try {
            uint pid;
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out pid) || pid == 0) return false;
            uint session;
            if (!ProcessIdToSessionId(pid, out session) || session == 0) return false;
            using (Process self = Process.GetCurrentProcess()) {
                if (session != (uint)self.SessionId) return false;
            }
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return false;
            try {
                IntPtr token;
                if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return false;
                try {
                    using (WindowsIdentity who = new WindowsIdentity(token)) {
                        SecurityIdentifier user = who.User;
                        if (user == null || !string.Equals(user.Value, sid, StringComparison.OrdinalIgnoreCase)) return false;
                    }
                } finally { CloseHandle(token); }
                string image = ProcessImage(process);
                if (image == null) return false;
                string profile = ProfilePath(sid);
                if (!AllowedImage(image, profile)) return false;
                // The image itself must not be a reparse point (junction/symlink).
                uint attrs = GetFileAttributesW(image);
                if (attrs == 0xFFFFFFFFu) return false;
                if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) return false;
                // Neither may any directory from the desktop's Programs or
                // Program Files root down to the image be a reparse point.
                if (!PlainImageDirectory(image, profile)) return false;
                return true;
            } finally { CloseHandle(process); }
        } catch (Exception) { return false; }
    }

    static string ProcessImage(IntPtr process) {
        StringBuilder sb = new StringBuilder(1024);
        uint size = (uint)sb.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, sb, ref size)) return null;
        if (size == 0 || size >= (uint)sb.Capacity) return null;
        return sb.ToString(0, (int)size);
    }

    // <profile>\AppData\Local\Programs for the configured user (the helper runs
    // as SYSTEM, so the user's profile path comes from the ProfileList registry).
    internal static string ProfilePath(string sid) {
        try {
            using (RegistryKey key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid)) {
                if (key == null) return null;
                string path = key.GetValue("ProfileImagePath") as string;
                if (string.IsNullOrWhiteSpace(path)) return null;
                if (!Path.IsPathRooted(path)) return null;
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            }
        } catch (Exception) { return null; }
    }

    // image must be exactly "<profile>\AppData\Local\Programs\...\ScreenWeave.Desktop.exe"
    // or a ScreenWeave.Desktop.exe below Program Files, matching what the
    // elevated installer accepts as the requesting desktop.
    internal static bool AllowedImage(string image, string profile) {
        if (string.IsNullOrEmpty(image) || string.IsNullOrEmpty(profile)) return false;
        string full;
        var roots = new List<string>();
        try {
            full = Path.GetFullPath(image);
            string profileFull = Path.GetFullPath(profile);
            if (!Path.IsPathRooted(profileFull)) return false;
            roots.Add(Path.Combine(Path.Combine(Path.Combine(profileFull, "AppData"), "Local"), "Programs"));
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf)) roots.Add(pf);
            string pf64 = Environment.GetEnvironmentVariable("ProgramW6432");
            if (!string.IsNullOrEmpty(pf64)) roots.Add(pf64);
        } catch (Exception) { return false; }
        if (!string.Equals(Path.GetFileName(full), LoginConstants.DesktopExeName, StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (string candidate in roots) {
            string root;
            try { root = Path.GetFullPath(candidate); } catch (Exception) { continue; }
            string dir = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static bool PlainImageDirectory(string image, string profile) {
        try {
            string full = Path.GetFullPath(image);
            string profileFull = Path.GetFullPath(profile);
            var roots = new List<string>();
            roots.Add(Path.Combine(Path.Combine(Path.Combine(profileFull, "AppData"), "Local"), "Programs"));
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf)) roots.Add(Path.GetFullPath(pf));
            string pf64 = Environment.GetEnvironmentVariable("ProgramW6432");
            if (!string.IsNullOrEmpty(pf64)) roots.Add(Path.GetFullPath(pf64));
            foreach (string candidate in roots) {
                string dir = candidate.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;
                string cur = Path.GetDirectoryName(full);
                string root = candidate.TrimEnd(Path.DirectorySeparatorChar);
                while (!string.IsNullOrEmpty(cur)) {
                    uint a = GetFileAttributesW(cur);
                    if (a == 0xFFFFFFFFu || (a & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                        || (a & FILE_ATTRIBUTE_DIRECTORY) == 0) return false;
                    if (string.Equals(cur.TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase)) return true;
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) return false;
                    cur = parent;
                }
            }
        } catch (Exception) { }
        return false;
    }

    static readonly byte[] ReplyOk = Encoding.UTF8.GetBytes("{\"ok\":true}\n");
    static readonly byte[] ReplyFail = Encoding.UTF8.GetBytes("{\"ok\":false}\n");

    // One UTF-8 JSON request per line; exactly one {"ok":...} line back.
    static void ServePipe(NamedPipeServerStream pipe, LoginInjector injector) {
        byte[] buffer = new byte[4096];
        MemoryStream line = new MemoryStream();
        while (true) {
            int n;
            try { n = pipe.Read(buffer, 0, buffer.Length); }
            catch (IOException) { break; }
            if (n <= 0) break;
            for (int i = 0; i < n; i++) {
                byte b = buffer[i];
                if (b == (byte)'\n') {
                    byte[] raw = line.ToArray();
                    line.SetLength(0);
                    string text = Encoding.UTF8.GetString(raw);
                    if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                    text = text.TrimEnd('\r');
                    byte[] reply = HandleLine(text, injector) ? ReplyOk : ReplyFail;
                    pipe.Write(reply, 0, reply.Length);
                    pipe.Flush();
                } else {
                    line.WriteByte(b);
                    if (line.Length > LoginConstants.MaxPipeLine) {
                        // Oversized request: refuse once and drop the connection.
                        pipe.Write(ReplyFail, 0, ReplyFail.Length);
                        pipe.Flush();
                        return;
                    }
                }
            }
        }
    }

    // Returns the reply for one protocol line. Never throws.
    internal static bool HandleLine(string text, LoginInjector injector) {
        try {
            Dictionary<string, object> m = LoginJson.ParseObject(text);
            if (m == null || injector == null) return false;
            string op = LoginJson.Str(m, "op");
            if (op == "enter") {
                double x, y;
                ulong token;
                if (!LoginJson.TryDouble(m, "x", out x) || !LoginJson.TryDouble(m, "y", out y)) return false;
                if (!LoginJson.TryULong(m, "token", out token)) return false;
                return injector.Enter(x, y);
            }
            if (op == "move") {
                double x, y;
                if (!LoginJson.TryDouble(m, "x", out x) || !LoginJson.TryDouble(m, "y", out y)) return false;
                return injector.Move(x, y);
            }
            if (op == "key") {
                int vk; bool down;
                if (!LoginJson.TryInt(m, "vk", out vk) || !LoginJson.TryBool(m, "down", out down)) return false;
                return injector.Key(vk, down);
            }
            if (op == "button") {
                int code; bool down;
                if (!LoginJson.TryInt(m, "code", out code) || !LoginJson.TryBool(m, "down", out down)) return false;
                return injector.Button(code, down);
            }
            if (op == "wheel") {
                int steps; bool horizontal;
                if (!LoginJson.TryInt(m, "n", out steps)) return false;
                LoginJson.TryBool(m, "horizontal", out horizontal);
                return injector.Wheel(steps, horizontal);
            }
            if (op == "release") return injector.ReleaseAll();
            if (op == "alive") return injector.Alive();
            return false;
        } catch (Exception) { return false; }
    }

    // =====================================================================
    // --host --console <Sid>: own core + direct injection
    // =====================================================================
    static int RunConsole(string sid) {
        string identityPath = LoginConstants.IdentityPath(sid);
        string profileDir = LoginConstants.ProfileDirectory(sid);
        string identity;
        try {
            if (!File.Exists(identityPath)) return LoginConstants.ExitProfile;
            identity = File.ReadAllText(identityPath, Encoding.UTF8).Trim().TrimStart('\uFEFF');
        } catch (Exception) { return LoginConstants.ExitProfile; }
        if (identity.Length == 0) return LoginConstants.ExitProfile;
        try { Directory.CreateDirectory(profileDir); } catch (Exception) { return LoginConstants.ExitProfile; }

        string displays;
        try { displays = LoginDisplays.ToJson(LoginDisplays.Read()); }
        catch (Exception) { return LoginConstants.ExitFailure; }

        Dictionary<string, object> opened;
        try {
            opened = CoreCall(0, OpenRequest(identity, profileDir, Environment.MachineName, displays));
        } catch (DllNotFoundException) { return LoginConstants.ExitCore; }
        catch (EntryPointNotFoundException) { return LoginConstants.ExitCore; }
        catch (BadImageFormatException) { return LoginConstants.ExitCore; }
        if (opened == null || LoginJson.HasError(opened)) return LoginConstants.ExitCore;
        ulong handle;
        if (!LoginJson.TryULong(opened, "handle", out handle) || handle == 0) return LoginConstants.ExitCore;

        // Arm the login receiver: policy, native path ready, then "locked" so the
        // core enters receiver mode and advertises login_input to the Mac.
        if (!CoreOk(handle, "{\"op\":\"windows_login\",\"enabled\":true}")) return LoginConstants.ExitCore;
        if (!CoreOk(handle, "{\"op\":\"windows_login_ready\",\"enabled\":true}")) return LoginConstants.ExitCore;
        if (!CoreOk(handle, "{\"op\":\"windows_session\",\"locked\":true}")) return LoginConstants.ExitCore;

        LoginInjector injector = new LoginInjector();
        WatchStop(injector, sid);
        LoginWheel wheel = new LoginWheel();
        Stopwatch clock = Stopwatch.StartNew();
        ulong accepted = 0;
        bool hasAccepted = false;
        int quickEmpty = 0;
        try {
            while (true) {
                long started = clock.ElapsedMilliseconds;
                IntPtr rawEvent = sw_wait(handle, 10000);
                long spent = clock.ElapsedMilliseconds - started;
                if (rawEvent == IntPtr.Zero) {
                    // A live engine waits the full timeout; an instantly empty
                    // result repeatedly means the handle is gone.
                    if (spent < 100) { quickEmpty++; if (quickEmpty >= 50) break; } else quickEmpty = 0;
                    continue;
                }
                quickEmpty = 0;
                string json = TakeCoreString(rawEvent);
                if (string.IsNullOrEmpty(json)) continue;
                Dictionary<string, object> msg;
                try { msg = LoginJson.ParseObject(json); } catch (FormatException) { continue; }
                string kind = LoginJson.Str(msg, "kind");
                if (kind == "native_enter") {
                    ulong token;
                    if (!LoginJson.TryULong(msg, "token", out token)) continue;
                    if (hasAccepted) { hasAccepted = false; accepted = 0; wheel.Reset(); injector.ReleaseAll(); }
                    bool ok = injector.Enter(LoginJson.Num(msg, "x"), LoginJson.Num(msg, "y"));
                    if (ok) {
                        Dictionary<string, object> confirmed = CoreCall(handle, "{\"op\":\"native_confirm\",\"token\":" + LoginJson.ULong(token) + "}");
                        if (confirmed != null && LoginJson.Bool(confirmed, "ok")) {
                            accepted = token;
                            hasAccepted = true;
                        } else {
                            // The core already withdrew the route (timeout or policy).
                            wheel.Reset();
                            injector.ReleaseAll();
                        }
                    } else {
                        CoreCall(handle, "{\"op\":\"native_reject\",\"token\":" + LoginJson.ULong(token) + "}");
                    }
                } else if (kind == "native_poll") {
                    ulong token;
                    if (hasAccepted && LoginJson.TryULong(msg, "token", out token) && token == accepted) {
                        if (injector.Alive()) {
                            CoreCall(handle, "{\"op\":\"native_alive\",\"token\":" + LoginJson.ULong(token) + "}");
                        }
                    }
                } else if (kind == "motion") {
                    // Accepted motion follows the remote pointer. A warp motion
                    // (never produced in login mode, but part of the desktop
                    // receiver's contract) repositions the cursor without needing
                    // an accepted route first.
                    bool warp = LoginJson.Bool(msg, "warp");
                    if (hasAccepted || warp) {
                        if (!injector.Move(LoginJson.Num(msg, "x"), LoginJson.Num(msg, "y")) && hasAccepted) {
                            Reject(handle, injector, wheel, ref accepted, ref hasAccepted);
                        }
                    }
                } else if (kind == "input") {
                    if (hasAccepted) ApplyInput(handle, msg, injector, wheel, ref accepted, ref hasAccepted);
                } else if (kind == "release") {
                    hasAccepted = false;
                    accepted = 0;
                    wheel.Reset();
                    injector.ReleaseAll();
                }
                // changed / progress / identify / clipboard / transfer / ... are ignored.
            }
        } finally {
            try { injector.ReleaseAll(); } catch (Exception) { }
            try { injector.Dispose(); } catch (Exception) { }
            try { CoreCall(handle, "{\"op\":\"close\"}"); } catch (Exception) { }
        }
        return LoginConstants.ExitOk;
    }

    // The service signals this event before ending a helper. Wake the
    // injector thread so it releases every synthetic key/button on the
    // current desktop instead of relying on a process kill for cleanup.
    static void WatchStop(LoginInjector injector, string sid) {
        try {
            var stop = EventWaitHandle.OpenExisting(LoginConstants.StopEventName(sid));
            var thread = new Thread(delegate() {
                try { stop.WaitOne(); } catch (Exception) { }
                try { injector.Stop(); } catch (Exception) { }
            });
            thread.IsBackground = true;
            thread.Name = "ScreenWeave login stop";
            thread.Start();
        } catch (Exception) { }
    }

    // The core `open` request for --console: the synced profile directory is
    // both the state dir and the (empty, unused) inbox dir; the helper is the
    // login host and never enables the ordinary receiver or LAN-facing files.
    internal static string OpenRequest(string identity, string profileDir, string machineName, string displaysJson) {
        StringBuilder open = new StringBuilder();
        open.Append("{\"op\":\"open\"");
        open.Append(",\"dir\":").Append(LoginJson.Quote(profileDir));
        open.Append(",\"inbox\":").Append(LoginJson.Quote(profileDir));
        open.Append(",\"identity\":").Append(LoginJson.Quote(identity));
        open.Append(",\"os\":\"Windows\"");
        open.Append(",\"name\":").Append(LoginJson.Quote(machineName));
        open.Append(",\"addr\":\"\"");
        open.Append(",\"discover\":true");
        open.Append(",\"file_inbox\":false");
        open.Append(",\"receiver_ready\":false");
        open.Append(",\"displays\":").Append(displaysJson);
        open.Append(",\"login_host\":true}");
        return open.ToString();
    }

    // Core input event: key uses HID keyboard usages (converted to virtual keys
    // here; login events have adapt=false so the left-Command rule never
    // applies), button is 1..5, scroll carries fractional dx/dy accumulated
    // into 120-unit wheel detents.
    static void ApplyInput(ulong handle, Dictionary<string, object> msg, LoginInjector injector, LoginWheel wheel, ref ulong accepted, ref bool hasAccepted) {
        string action = LoginJson.Str(msg, "action");
        if (action == "key") {
            int usage, vk; bool down;
            if (!LoginJson.TryInt(msg, "code", out usage)) return;
            if (!LoginKeyMap.TryVk(usage, out vk)) return;
            if (!LoginJson.TryBool(msg, "down", out down)) return;
            if (!injector.Key(vk, down)) Reject(handle, injector, wheel, ref accepted, ref hasAccepted);
        } else if (action == "button") {
            int code; bool down;
            if (!LoginJson.TryInt(msg, "code", out code) || !LoginJson.TryBool(msg, "down", out down)) return;
            if (code < 1 || code > 5) return;
            if (!injector.Button(code, down)) Reject(handle, injector, wheel, ref accepted, ref hasAccepted);
        } else if (action == "scroll") {
            double dx = LoginJson.Num(msg, "dx"), dy = LoginJson.Num(msg, "dy");
            int horizontal = wheel.TakeHorizontal(dx);
            bool ok = true;
            if (horizontal != 0) ok = injector.Wheel(horizontal, true);
            if (ok) {
                int vertical = wheel.TakeVertical(dy);
                if (vertical != 0) ok = injector.Wheel(vertical, false);
            }
            if (!ok) Reject(handle, injector, wheel, ref accepted, ref hasAccepted);
        }
    }

    // Withdraw the accepted route after an injection failure: release everything
    // and tell the core to drop native ownership of the current token.
    static void Reject(ulong handle, LoginInjector injector, LoginWheel wheel, ref ulong accepted, ref bool hasAccepted) {
        ulong token = accepted;
        bool had = hasAccepted;
        hasAccepted = false;
        accepted = 0;
        wheel.Reset();
        try { injector.ReleaseAll(); } catch (Exception) { }
        if (had) {
            try { CoreCall(handle, "{\"op\":\"native_reject\",\"token\":" + LoginJson.ULong(token) + "}"); } catch (Exception) { }
        }
    }

    static bool CoreOk(ulong handle, string request) {
        Dictionary<string, object> reply = CoreCall(handle, request);
        return reply != null && !LoginJson.HasError(reply);
    }

    static string Utf8FromNative(IntPtr p) {
        if (p == IntPtr.Zero) return null;
        int length = 0;
        while (Marshal.ReadByte(p, length) != 0) {
            length++;
            if (length > 64 * 1024 * 1024) throw new InvalidOperationException("oversized core reply");
        }
        byte[] data = new byte[length];
        if (length > 0) Marshal.Copy(p, data, 0, length);
        return Encoding.UTF8.GetString(data);
    }
    static string TakeCoreString(IntPtr p) {
        if (p == IntPtr.Zero) return null;
        try { return Utf8FromNative(p); } finally { sw_free(p); }
    }
    static string CoreCallRaw(ulong handle, string request) {
        byte[] utf8 = Encoding.UTF8.GetBytes(request);
        IntPtr memory = Marshal.AllocHGlobal(utf8.Length + 1);
        try {
            if (utf8.Length > 0) Marshal.Copy(utf8, 0, memory, utf8.Length);
            Marshal.WriteByte(memory, utf8.Length, 0);
            return TakeCoreString(sw_call(handle, memory));
        } finally { Marshal.FreeHGlobal(memory); }
    }
    static Dictionary<string, object> CoreCall(ulong handle, string request) {
        string raw = CoreCallRaw(handle, request);
        if (raw == null) return null;
        try { return LoginJson.ParseObject(raw); } catch (FormatException) { return null; }
    }

    // =====================================================================
    // Self-tests (also reachable as `ScreenWeave.Login.exe --check-host`).
    // No real input is injected, no service/task/registry entry is touched.
    // Returns 0 on success, or the number of the first failing group.
    // =====================================================================
    public static int Check() {
        try {
            // Diagnostic --check-host must use the same physical-pixel display
            // context as production Run() so its display dump can be compared.
            SetDpiAwareness();
            if (!LoginJson.SelfTest()) return 11;
            if (!LoginKeyMap.SelfTest()) return 12;
            if (!LoginWheel.SelfTest()) return 13;
            if (!LoginDisplays.SelfTest()) return 14;
            if (!DisplayEnumSelfTest()) return 18;
            if (!OpenRequestSelfTest()) return 20;
            if (!LoginInjector.SelfTest()) return 15;
            if (!ClientRuleSelfTest()) return 16;
            int identity = IdentityApiSelfTest();
            if (identity != 0) return 200 + identity; // 200 + identity-api self-test stage
            int pipe = PipeSelfTest();
            if (pipe != 0) return 100 + pipe; // 100 + self-test stage
            return 0;
        } catch (Exception ex) {
            // Optional diagnostics for developers: set SW_LOGIN_CHECK_LOG to a file path.
            try {
                string log = Environment.GetEnvironmentVariable("SW_LOGIN_CHECK_LOG");
                if (!string.IsNullOrEmpty(log)) File.WriteAllText(log, ex.ToString());
            } catch (Exception) { }
            return 19;
        }
    }

    // Read-only enumeration smoke test: the live display list must serialize with
    // exactly the contract's 13 fields per screen and round-trip through the parser.
    // With SW_LOGIN_CHECK_LOG set, the enumerated JSON is left next to the log path.
    static bool DisplayEnumSelfTest() {
        string json = null;
        try {
            List<LoginDisplays.Screen> screens = LoginDisplays.Read();
            json = LoginDisplays.ToJson(screens);
            string log = Environment.GetEnvironmentVariable("SW_LOGIN_CHECK_LOG");
            if (!string.IsNullOrEmpty(log)) {
                try { File.WriteAllText(log + ".displays.json", json, new UTF8Encoding(false)); } catch (Exception) { }
            }
            if (json.Length < 2 || json[0] != '[' || json[json.Length - 1] != ']') return false;
            Dictionary<string, object> wrapped = LoginJson.ParseObject("{\"d\":" + json + "}");
            List<object> arr = wrapped["d"] as List<object>;
            if (arr == null || arr.Count != screens.Count) return false;
            string[] keys = new string[] { "id", "name", "x", "y", "w", "h", "pixels_w", "pixels_h", "scale", "rotation", "primary", "mirrors", "ambiguous" };
            foreach (object item in arr) {
                Dictionary<string, object> d = item as Dictionary<string, object>;
                if (d == null || d.Count != keys.Length) return false;
                foreach (string key in keys) if (!d.ContainsKey(key)) return false;
                if (!(d["id"] is string) || ((string)d["id"]).Length == 0) return false;
                if (!(d["name"] is string) || !(d["mirrors"] is List<object>)) return false;
                double scale;
                if (!LoginJson.TryDouble(d, "scale", out scale) || scale <= 0) return false;
            }
            return true;
        } catch (Exception ex) {
            try {
                string log = Environment.GetEnvironmentVariable("SW_LOGIN_CHECK_LOG");
                if (!string.IsNullOrEmpty(log)) File.WriteAllText(log + ".displays-error.txt", ex.ToString() + "\n" + (json ?? ""));
            } catch (Exception) { }
            return false;
        }
    }

    // The --console `open` request must be valid JSON with exactly the contract fields.
    static bool OpenRequestSelfTest() {
        string displaysJson;
        try { displaysJson = LoginDisplays.ToJson(LoginDisplays.Read()); } catch (Exception) { return false; }
        string identity = "SW1-\"quoted\"-\u4e2d\n-end";
        string dir = @"C:\ProgramData\ScreenWeave\Login\S-1-5-21-1-2-3-1001\profile";
        Dictionary<string, object> o;
        try { o = LoginJson.ParseObject(OpenRequest(identity, dir, "PC-\"01", displaysJson)); } catch (FormatException) { return false; }
        if (o.Count != 12) return false;
        if (LoginJson.Str(o, "op") != "open") return false;
        if (LoginJson.Str(o, "dir") != dir || LoginJson.Str(o, "inbox") != dir) return false;
        if (LoginJson.Str(o, "identity") != identity) return false;
        if (LoginJson.Str(o, "os") != "Windows") return false;
        if (LoginJson.Str(o, "name") != "PC-\"01") return false;
        if (LoginJson.Str(o, "addr") != "") return false;
        if (!LoginJson.Bool(o, "discover") || !LoginJson.Bool(o, "login_host")) return false;
        if (LoginJson.Has(o, "file_inbox") && (o["file_inbox"] == null || (bool)o["file_inbox"])) return false;
        if (LoginJson.Has(o, "receiver_ready") && (o["receiver_ready"] == null || (bool)o["receiver_ready"])) return false;
        if (!LoginJson.Has(o, "file_inbox") || !LoginJson.Has(o, "receiver_ready")) return false;
        if (!(o["displays"] is List<object>)) return false;
        return true;
    }

    static bool ClientRuleSelfTest() {
        string alice = @"C:\Profiles\Alice";
        if (!AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\ScreenWeave\app\ScreenWeave.Desktop.exe", alice)) return false;
        if (!AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\ScreenWeave-Test-0.3.5.30\ScreenWeave.Desktop.exe", @"C:\Profiles\Alice\")) return false;
        if (!AllowedImage(@"c:\profiles\alice\appdata\local\programs\ScreenWeave\screenweave.desktop.exe", alice)) return false;
        if (AllowedImage(@"C:\Profiles\Alice\AppData\Local\ProgramsEvil\ScreenWeave.Desktop.exe", alice)) return false;
        if (AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\..\Temp\ScreenWeave.Desktop.exe", alice)) return false;
        if (AllowedImage(@"C:\Profiles\Bob\AppData\Local\Programs\ScreenWeave\app\ScreenWeave.Desktop.exe", alice)) return false;
        if (AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\ScreenWeave\app\ScreenWeave.Login.exe", alice)) return false;
        if (AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\ScreenWeave\app\ScreenWeave.Desktop.exe.bak", alice)) return false;
        if (AllowedImage("", alice) || AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\ScreenWeave.Desktop.exe", "")) return false;
        if (AllowedImage(@"C:\Profiles\Alice\AppData\Local\Programs\ScreenWeave.Desktop.exe", @"relative\path")) return false;
        string sid;
        if (!TrySid("S-1-5-21-1111111111-2222222222-3333333333-1001", out sid) || sid != "S-1-5-21-1111111111-2222222222-3333333333-1001") return false;
        foreach (string bad in new[] { "", "S-1-5-21-../x", "..\\..\\x", "S-1-5-21-1;D", "administrator", "S-1-5-21-1 " }) {
            string tmp;
            if (TrySid(bad, out tmp)) return false;
        }
        // HandleLine rejects malformed, unknown or mistyped requests. A null
        // injector is never touched on these paths (no real input in Check()).
        if (HandleLine("not json", null) || HandleLine("{\"op\":\"nope\"}", null) || HandleLine("{}", null)) return false;
        if (HandleLine("{\"op\":\"key\",\"vk\":\"65\",\"down\":true}", null)) return false;
        if (HandleLine("{\"op\":\"key\",\"vk\":65}", null)) return false;
        if (HandleLine("{\"op\":\"button\",\"code\":\"x\",\"down\":true}", null)) return false;
        if (HandleLine("{\"op\":\"wheel\"}", null)) return false;
        if (HandleLine("{\"op\":\"enter\",\"x\":1.0,\"y\":2.0}", null)) return false;
        if (HandleLine("", null) || HandleLine(null, null)) return false;
        return true;
    }

    // Exercises the client-verification P/Invokes against this very process
    // (self): OpenProcess + OpenProcessToken + WindowsIdentity(token).User,
    // QueryFullProcessImageNameW, ProfileList lookup and file attributes. The
    // build-time exe lives in %TEMP%, so it must NOT pass the Programs rule.
    static int IdentityApiSelfTest() {
        try {
            string user;
            using (WindowsIdentity who = WindowsIdentity.GetCurrent()) {
                if (who.User == null) return 1;
                user = who.User.Value;
            }
            uint pid, session;
            using (Process me = Process.GetCurrentProcess()) { pid = (uint)me.Id; session = (uint)me.SessionId; }
            uint mapped;
            // (SSH/automation runs this check in session 0; Run() enforces an interactive session.)
            if (!ProcessIdToSessionId(pid, out mapped) || mapped != session) return 2;
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return 3;
            try {
                IntPtr token;
                if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return 4;
                try {
                    using (WindowsIdentity who = new WindowsIdentity(token)) {
                        if (who.User == null || !string.Equals(who.User.Value, user, StringComparison.OrdinalIgnoreCase)) return 5;
                    }
                } finally { CloseHandle(token); }
                string image = ProcessImage(process);
                if (string.IsNullOrEmpty(image) || !File.Exists(image)) return 6;
                string profile = ProfilePath(user);
                if (string.IsNullOrEmpty(profile) || !Directory.Exists(profile)) return 7;
                if (AllowedImage(image, profile)) return 8; // %TEMP% is not %LOCALAPPDATA%\Programs
                uint attrs = GetFileAttributesW(image);
                if (attrs == 0xFFFFFFFFu || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) return 9;
            } finally { CloseHandle(process); }
            return 0;
        } catch (Exception ex) {
            try {
                string log = Environment.GetEnvironmentVariable("SW_LOGIN_CHECK_LOG");
                if (!string.IsNullOrEmpty(log)) File.WriteAllText(log + ".identity-error.txt", ex.ToString());
            } catch (Exception) { }
            return 90;
        }
    }

    // Creates a uniquely named pipe with the same protected DACL as the agent
    // pipe, connects a client, and exchanges one request/response line. Only a
    // rejected (unknown) request is used, so nothing is injected.
    static int PipeSelfTest() {
        string user;
        using (WindowsIdentity who = WindowsIdentity.GetCurrent()) {
            if (who.User == null) return 1;
            user = who.User.Value;
        }
        string name = "ScreenWeave.LoginSelfTest." + Guid.NewGuid().ToString("N");
        using (NamedPipeServerStream server = CreatePipe(name, user)) {
            // The DACL must contain exactly SYSTEM, Administrators and the user.
            PipeSecurity acl = server.GetAccessControl();
            var seen = new Dictionary<string, PipeAccessRights>(StringComparer.OrdinalIgnoreCase);
            foreach (PipeAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
                if (rule.AccessControlType != AccessControlType.Allow) return 2;
                seen[rule.IdentityReference.Value] = rule.PipeAccessRights;
            }
            if (seen.Count != 3) return 3;
            if (!seen.ContainsKey("S-1-5-18") || !seen.ContainsKey("S-1-5-32-544") || !seen.ContainsKey(user)) return 4;
            if ((seen[user] & PipeAccessRights.ReadData) == 0 || (seen[user] & PipeAccessRights.WriteData) == 0) return 5;
            if ((seen[user] & PipeAccessRights.CreateNewInstance) != 0) return 6;

            byte[] received = null;
            Exception error = null;
            Thread client = new Thread(delegate() {
                try {
                    using (NamedPipeClientStream c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification)) {
                        c.Connect(4000);
                        byte[] req = Encoding.UTF8.GetBytes("{\"op\":\"__self_test__\"}\n");
                        c.Write(req, 0, req.Length);
                        c.Flush();
                        byte[] buf = new byte[64];
                        int total = 0;
                        Stopwatch sw = Stopwatch.StartNew();
                        while (total < 13 && sw.ElapsedMilliseconds < 4000) {
                            int n = c.Read(buf, total, buf.Length - total);
                            if (n <= 0) break;
                            total += n;
                        }
                        byte[] got = new byte[total];
                        Array.Copy(buf, 0, got, 0, total);
                        received = got;
                    }
                } catch (Exception ex) { error = ex; }
            });
            client.IsBackground = true;
            // The production pipe is synchronous; wait for the connection on a
            // helper thread so this check can bound the wait.
            Exception waitError = null;
            ManualResetEvent connected = new ManualResetEvent(false);
            Thread waiter = new Thread(delegate() {
                try { server.WaitForConnection(); } catch (Exception ex) { waitError = ex; }
                connected.Set();
            });
            waiter.IsBackground = true;
            client.Start();
            waiter.Start();
            if (!connected.WaitOne(5000)) return 7;
            if (waitError != null || !server.IsConnected) return 8;
            // Kernel-reported client pid must be this test process itself.
            uint clientPid;
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out clientPid)) return 14;
            using (Process me = Process.GetCurrentProcess()) {
                if (clientPid != (uint)me.Id) return 15;
            }
            byte[] rbuf = new byte[256];
            int rn = server.Read(rbuf, 0, rbuf.Length);
            if (rn <= 0) return 9;
            string text = Encoding.UTF8.GetString(rbuf, 0, rn);
            if (!text.EndsWith("\n", StringComparison.Ordinal)) return 10;
            bool reply = HandleLine(text.TrimEnd('\r', '\n'), null);
            byte[] outBytes = (reply ? ReplyOk : ReplyFail);
            server.Write(outBytes, 0, outBytes.Length);
            server.Flush();
            if (!client.Join(5000)) return 11;
            if (error != null || received == null) return 12;
            if (Encoding.UTF8.GetString(received) != "{\"ok\":false}\n") return 13;
            return 0;
        }
    }
}
}
