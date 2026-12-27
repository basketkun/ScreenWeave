// ScreenWeave.Login.exe - shared helpers for the privileged login helper.
// Compiled with the Windows inbox C# 5 compiler (Framework64\v4.0.30319\csc.exe),
// so this file deliberately avoids newer language features and newer BCL APIs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ScreenWeave.Login {
// Names and paths fixed by .build/login-input/CONTRACT.md (shared constants v1).
internal static class LoginConstants {
    public const string ExeName = "ScreenWeave.Login.exe";
    public const string DesktopExeName = "ScreenWeave.Desktop.exe";
    public const string PipePrefix = "ScreenWeave.LoginInput.v1.";
    public const string ProfileFileName = "identity.v1";
    public const string ProfileDirectoryName = "profile";
    // A desktop reply is at most a few hundred bytes; a longer line is a fault.
    public const int MaxPipeLine = 64 * 1024;
    // Largest single wheel packet accepted from the desktop proxy (matches the
    // AdminReceiver packet validator: -12000..12000).
    public const int MaxWheelPacket = 12000;
    // Exit codes of --host modes (readable by the service / installer).
    public const int ExitOk = 0;
    public const int ExitUsage = 2;
    public const int ExitPrivilege = 3;
    public const int ExitPipe = 4;
    public const int ExitProfile = 5;
    public const int ExitCore = 6;
    public const int ExitFailure = 7;
    public const int ExitServiceOp = 8;

    public static string PipeName(string sid) {
        return PipePrefix + sid;
    }
    // Service -> helper best-effort graceful stop. Signaled before the
    // service terminates a helper that may still hold synthetic keys/buttons,
    // so the injector can release them on the active desktop first.
    public static string StopEventName(string sid) {
        return "Global\\ScreenWeave.Login.Stop." + sid;
    }
    // <ProgramData>\ScreenWeave\Login\<Sid>
    public static string DataDirectory(string sid) {
        return System.IO.Path.Combine(System.IO.Path.Combine(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ScreenWeave"), "Login"), sid);
    }
    // <ProgramData>\ScreenWeave\Login\<Sid>\identity.v1
    public static string IdentityPath(string sid) {
        return System.IO.Path.Combine(DataDirectory(sid), ProfileFileName);
    }
    // <ProgramData>\ScreenWeave\Login\<Sid>\profile
    public static string ProfileDirectory(string sid) {
        return System.IO.Path.Combine(DataDirectory(sid), ProfileDirectoryName);
    }
}

// Minimal JSON reader/writer. The helper's inputs are small single-line objects
// produced by the Rust core (serde_json) or by ScreenWeave.Desktop.exe.
// Values map to: null, bool, string, long, ulong, double,
// Dictionary<string,object> (object) and List<object> (array).
internal static class LoginJson {
    const int MaxDepth = 32;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static Dictionary<string, object> ParseObject(string text) {
        if (text == null) throw new FormatException("missing json");
        int i = 0;
        SkipWs(text, ref i);
        if (i >= text.Length || text[i] != '{') throw new FormatException("object expected");
        object value = ParseValue(text, ref i, 0);
        SkipWs(text, ref i);
        if (i != text.Length) throw new FormatException("trailing data");
        return (Dictionary<string, object>)value;
    }

    static void SkipWs(string s, ref int i) {
        while (i < s.Length) {
            char c = s[i];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++; else break;
        }
    }

    static object ParseValue(string s, ref int i, int depth) {
        if (depth > MaxDepth) throw new FormatException("depth");
        if (i >= s.Length) throw new FormatException("eof");
        char c = s[i];
        if (c == '{') return ParseObjectValue(s, ref i, depth + 1);
        if (c == '[') return ParseArrayValue(s, ref i, depth + 1);
        if (c == '"') return ParseString(s, ref i);
        if (c == 't') { Expect(s, ref i, "true"); return true; }
        if (c == 'f') { Expect(s, ref i, "false"); return false; }
        if (c == 'n') { Expect(s, ref i, "null"); return null; }
        return ParseNumber(s, ref i);
    }

    static void Expect(string s, ref int i, string word) {
        if (i + word.Length > s.Length || string.CompareOrdinal(s, i, word, 0, word.Length) != 0) throw new FormatException("literal");
        i += word.Length;
    }

    static Dictionary<string, object> ParseObjectValue(string s, ref int i, int depth) {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        i++; // {
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == '}') { i++; return map; }
        while (true) {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"') throw new FormatException("key expected");
            string key = ParseString(s, ref i);
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ':') throw new FormatException("colon expected");
            i++;
            SkipWs(s, ref i);
            map[key] = ParseValue(s, ref i, depth);
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("eof in object");
            if (s[i] == ',') { i++; continue; }
            if (s[i] == '}') { i++; return map; }
            throw new FormatException("object separator expected");
        }
    }

    static List<object> ParseArrayValue(string s, ref int i, int depth) {
        var list = new List<object>();
        i++; // [
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == ']') { i++; return list; }
        while (true) {
            SkipWs(s, ref i);
            list.Add(ParseValue(s, ref i, depth));
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("eof in array");
            if (s[i] == ',') { i++; continue; }
            if (s[i] == ']') { i++; return list; }
            throw new FormatException("array separator expected");
        }
    }

    static string ParseString(string s, ref int i) {
        var sb = new StringBuilder();
        i++; // opening quote
        while (true) {
            if (i >= s.Length) throw new FormatException("eof in string");
            char c = s[i++];
            if (c == '"') return sb.ToString();
            if (c < 0x20) throw new FormatException("control character in string");
            if (c != '\\') { sb.Append(c); continue; }
            if (i >= s.Length) throw new FormatException("eof in escape");
            char e = s[i++];
            switch (e) {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u': {
                    if (i + 4 > s.Length) throw new FormatException("short unicode escape");
                    int code;
                    if (!int.TryParse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, Inv, out code)) throw new FormatException("bad unicode escape");
                    sb.Append((char)code);
                    i += 4;
                    break;
                }
                default: throw new FormatException("bad escape");
            }
        }
    }

    static object ParseNumber(string s, ref int i) {
        int start = i;
        if (i < s.Length && s[i] == '-') i++;
        int digits = 0;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits++; }
        if (digits == 0) throw new FormatException("number expected");
        bool fraction = false;
        if (i < s.Length && s[i] == '.') {
            fraction = true; i++;
            int f = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; f++; }
            if (f == 0) throw new FormatException("bad fraction");
        }
        if (i < s.Length && (s[i] == 'e' || s[i] == 'E')) {
            fraction = true; i++;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
            int e = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; e++; }
            if (e == 0) throw new FormatException("bad exponent");
        }
        string token = s.Substring(start, i - start);
        if (!fraction) {
            long l;
            if (long.TryParse(token, NumberStyles.AllowLeadingSign, Inv, out l)) return l;
            ulong u;
            if (ulong.TryParse(token, NumberStyles.None, Inv, out u)) return u;
        }
        double d;
        if (!double.TryParse(token, NumberStyles.Float, Inv, out d) || double.IsNaN(d) || double.IsInfinity(d)) throw new FormatException("bad number");
        return d;
    }

    // ---- typed accessors (never throw on missing or mistyped fields) ----
    public static bool Has(Dictionary<string, object> o, string key) {
        object v;
        return o != null && o.TryGetValue(key, out v);
    }
    public static string Str(Dictionary<string, object> o, string key) {
        object v;
        if (o != null && o.TryGetValue(key, out v)) {
            string s = v as string;
            if (s != null) return s;
        }
        return "";
    }
    public static bool Bool(Dictionary<string, object> o, string key) {
        object v;
        if (o != null && o.TryGetValue(key, out v) && v is bool) return (bool)v;
        return false;
    }
    public static bool TryBool(Dictionary<string, object> o, string key, out bool value) {
        object v;
        if (o != null && o.TryGetValue(key, out v) && v is bool) { value = (bool)v; return true; }
        value = false;
        return false;
    }
    public static bool TryDouble(Dictionary<string, object> o, string key, out double value) {
        value = 0;
        object v;
        if (o == null || !o.TryGetValue(key, out v) || v == null) return false;
        if (v is double) { value = (double)v; return !double.IsNaN(value) && !double.IsInfinity(value); }
        if (v is long) { value = (long)v; return true; }
        if (v is ulong) { value = (ulong)v; return true; }
        return false;
    }
    public static double Num(Dictionary<string, object> o, string key) {
        double d;
        return TryDouble(o, key, out d) ? d : double.NaN;
    }
    public static bool TryLong(Dictionary<string, object> o, string key, out long value) {
        value = 0;
        object v;
        if (o == null || !o.TryGetValue(key, out v) || v == null) return false;
        if (v is long) { value = (long)v; return true; }
        if (v is ulong) { ulong u = (ulong)v; if (u > (ulong)long.MaxValue) return false; value = (long)u; return true; }
        if (v is double) {
            double d = (double)v;
            if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d) || d < -9007199254740992.0 || d > 9007199254740992.0) return false;
            value = (long)d; return true;
        }
        return false;
    }
    public static bool TryInt(Dictionary<string, object> o, string key, out int value) {
        value = 0;
        long l;
        if (!TryLong(o, key, out l) || l < int.MinValue || l > int.MaxValue) return false;
        value = (int)l;
        return true;
    }
    public static bool TryULong(Dictionary<string, object> o, string key, out ulong value) {
        value = 0;
        object v;
        if (o == null || !o.TryGetValue(key, out v) || v == null) return false;
        if (v is ulong) { value = (ulong)v; return true; }
        if (v is long) { long l = (long)v; if (l < 0) return false; value = (ulong)l; return true; }
        if (v is double) {
            double d = (double)v;
            if (double.IsNaN(d) || double.IsInfinity(d) || d < 0 || d != Math.Truncate(d) || d > 9007199254740992.0) return false;
            value = (ulong)d; return true;
        }
        return false;
    }
    public static bool HasError(Dictionary<string, object> o) {
        object v;
        return o != null && o.TryGetValue("error", out v) && v is string && ((string)v).Length != 0;
    }

    // ---- writer helpers ----
    public static string Quote(string s) {
        var sb = new StringBuilder((s == null ? 0 : s.Length) + 2);
        AppendString(sb, s);
        return sb.ToString();
    }
    public static void AppendString(StringBuilder sb, string s) {
        sb.Append('"');
        if (s != null) {
            foreach (char c in s) {
                switch (c) {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4", Inv));
                        else sb.Append(c);
                        break;
                }
            }
        }
        sb.Append('"');
    }
    public static string Number(double d) {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "0";
        if (d == Math.Truncate(d) && d >= -9007199254740992.0 && d <= 9007199254740992.0) return ((long)d).ToString(Inv);
        return d.ToString("R", Inv);
    }
    public static string ULong(ulong v) {
        return v.ToString(Inv);
    }
    public static string Long(long v) {
        return v.ToString(Inv);
    }

    // ---- self-test (pure computation, no OS resources) ----
    internal static bool SelfTest() {
        var o = ParseObject("{\"op\":\"enter\",\"token\":18446744073709551615,\"x\":12.5,\"y\":-34,\"down\":true,\"s\":\"a\\\"b\\\\c\\n\\u4e2d\\ud83d\\ude00\",\"a\":[1,2.5,null,false]}");
        if (Str(o, "op") != "enter") return false;
        if (Bool(o, "down") != true) return false;
        double x; if (!TryDouble(o, "x", out x) || x != 12.5) return false;
        if (Num(o, "missing") == Num(o, "missing")) return false; // NaN
        ulong token; if (!TryULong(o, "token", out token) || token != ulong.MaxValue) return false;
        int vk; if (!TryInt(o, "y", out vk) || vk != -34) return false;
        if (Str(o, "s") != "a\"b\\c\n\u4e2d\U0001f600") return false;
        var a = o["a"] as List<object>;
        if (a == null || a.Count != 4 || !(a[0] is long) || !(a[1] is double) || a[2] != null || !(a[3] is bool)) return false;
        if (TryInt(o, "x", out vk)) return false; // 12.5 is not an integer
        if (TryInt(o, "down", out vk)) return false;
        if (HasError(o)) return false;
        foreach (string bad in new[] { "", "{", "{\"a\":}", "{\"a\":1,}", "[1]", "{} x", "{\"a\":tru}", "{\"a\":1e}", "{\"a\":\"x\n\"}", "{\"a\":01x}" }) {
            bool rejected = false;
            try { ParseObject(bad); } catch (FormatException) { rejected = true; }
            if (!rejected) return false;
        }
        // Depth guard against pathological nesting.
        string deep = new string('[', 100) + new string(']', 100);
        bool deepRejected = false;
        try { ParseObject("{\"a\":" + deep + "}"); } catch (FormatException) { deepRejected = true; }
        if (!deepRejected) return false;
        string q = Quote("A\"B\\C\n\t\u0001\u4e2d");
        if (q != "\"A\\\"B\\\\C\\n\\t\\u0001\u4e2d\"") return false;
        var round = ParseObject("{\"s\":" + q + "}");
        if (Str(round, "s") != "A\"B\\C\n\t\u0001\u4e2d") return false;
        if (Number(12.0) != "12" || Number(0.5) != "0.5" || Number(-3.25) != "-3.25") return false;
        if (Number(double.NaN) != "0") return false;
        if (ULong(ulong.MaxValue) != "18446744073709551615") return false;
        return true;
    }
}

// HID keyboard usage -> Windows virtual key, identical to KeyMap.ToVk in
// Windows/Keys.cs (itself generated by scripts/generate_keys.py). The pipe
// agent path carries virtual keys already; only --console core events carry
// HID usages and are translated here. HID 88 (keypad Enter) maps to the
// pseudo virtual key 0x10D, which LoginInjector sends as extended VK_RETURN,
// exactly like Windows/AdminReceiver.cs KeyPacket.
internal static class LoginKeyMap {
    public static readonly Dictionary<int, int> HidToVk = new Dictionary<int, int> {
        {4,65}, {5,66}, {6,67}, {7,68}, {8,69}, {9,70}, {10,71}, {11,72}, {12,73}, {13,74}, {14,75}, {15,76}, {16,77}, {17,78}, {18,79}, {19,80},
        {20,81}, {21,82}, {22,83}, {23,84}, {24,85}, {25,86}, {26,87}, {27,88}, {28,89}, {29,90},
        {30,49}, {31,50}, {32,51}, {33,52}, {34,53}, {35,54}, {36,55}, {37,56}, {38,57}, {39,48},
        {40,13}, {41,27}, {42,8}, {43,9}, {44,32}, {45,189}, {46,187}, {47,219}, {48,221}, {49,220}, {51,186}, {52,222}, {53,192}, {54,188}, {55,190}, {56,191}, {57,20},
        {58,112}, {59,113}, {60,114}, {61,115}, {62,116}, {63,117}, {64,118}, {65,119}, {66,120}, {67,121}, {68,122}, {69,123}, {70,44}, {71,145}, {72,19}, {73,45},
        {74,36}, {75,33}, {76,46}, {77,35}, {78,34}, {79,39}, {80,37}, {81,40}, {82,38}, {83,144}, {84,111}, {85,106}, {86,109}, {87,107}, {88,269},
        {89,97}, {90,98}, {91,99}, {92,100}, {93,101}, {94,102}, {95,103}, {96,104}, {97,105}, {98,96}, {99,110}, {100,226}, {101,93},
        {104,124}, {105,125}, {106,126}, {107,127}, {108,128}, {109,129}, {110,130}, {111,131}, {127,173}, {128,175}, {129,174},
        {224,162}, {225,160}, {226,164}, {227,91}, {228,163}, {229,161}, {230,165}, {231,92}
    };
    public static bool TryVk(int usage, out int vk) {
        return HidToVk.TryGetValue(usage, out vk);
    }
    internal static bool SelfTest() {
        int vk;
        if (!TryVk(4, out vk) || vk != 65) return false;       // A
        if (!TryVk(40, out vk) || vk != 13) return false;      // Enter
        if (!TryVk(88, out vk) || vk != 0x10d) return false;   // keypad Enter pseudo-VK
        if (!TryVk(224, out vk) || vk != 162) return false;    // LeftControl
        if (!TryVk(227, out vk) || vk != 91) return false;     // Left GUI -> Left Win
        if (!TryVk(231, out vk) || vk != 92) return false;     // Right GUI -> Right Win
        if (TryVk(0, out vk) || TryVk(3, out vk) || TryVk(300, out vk)) return false;
        if (HidToVk.Count != 116) return false; // same 116 entries as KeyMap.ToVk
        return true;
    }
}

// Accumulates core scroll deltas (dx, dy; same units as the desktop receiver)
// into whole 120-unit wheel detents. deltas are clamped per event to [-100,100]
// so a single bad value cannot produce an unbounded wheel burst.
internal sealed class LoginWheel {
    double horizontalRemainder, verticalRemainder;
    public void Reset() { horizontalRemainder = 0; verticalRemainder = 0; }
    public int TakeHorizontal(double delta) { return Take(ref horizontalRemainder, delta); }
    public int TakeVertical(double delta) { return Take(ref verticalRemainder, delta); }
    static int Take(ref double remainder, double delta) {
        if (double.IsNaN(delta) || double.IsInfinity(delta) || delta == 0) return 0;
        if (delta > 100) delta = 100; else if (delta < -100) delta = -100;
        remainder += delta * 120.0;
        double whole = Math.Truncate(remainder / 120.0) * 120.0;
        if (whole > LoginConstants.MaxWheelPacket) whole = LoginConstants.MaxWheelPacket;
        if (whole < -LoginConstants.MaxWheelPacket) whole = -LoginConstants.MaxWheelPacket;
        int n = (int)whole;
        remainder -= n;
        if (Math.Abs(remainder) < 1e-8) remainder = 0;
        return n;
    }
    internal static bool SelfTest() {
        var w = new LoginWheel();
        if (w.TakeVertical(0.4) != 0) return false;       // 48 units accumulated
        if (w.TakeVertical(0.6) != 120) return false;     // 120 total -> one detent
        if (w.TakeVertical(-0.5) != 0) return false;      // remainder 0
        if (w.TakeVertical(-0.5) != -120) return false;   // -120 -> one detent back
        if (w.TakeVertical(1e9) != 12000) return false;   // clamped to +100 -> 12000
        w.Reset();
        if (w.TakeHorizontal(0.25) != 0) return false;    // 30
        if (w.TakeHorizontal(0.75) != 120) return false;  // 120
        if (w.TakeHorizontal(double.NaN) != 0) return false;
        if (w.TakeHorizontal(0.5) != 0 || w.TakeHorizontal(0.5) != 120) return false;
        return true;
    }
}
}
