"""Run the Windows pointer route against an isolated desktop with a virtual clock.

Also compiles the login-input proxy and native routing against an in-process
named-pipe fake helper and a fake core. Nothing here opens a desktop, injects
input, touches the real ScreenWeave.LoginInput pipe or launches a service.
"""
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def section(file, start, end="\n    }\n"):
    code = (ROOT / "Windows" / (file + ".cs")).read_text(encoding="utf-8")
    first = code.index("    " + start)
    last = code.index(end, first)
    if end.startswith("\n"):
        last += len(end)
    return code[first:last]


def main():
    # Compile the actual dispatch functions against deterministic stand-ins.
    # Keep the production field names, so an incompatible change fails the build.
    parts = [
        section("AdminReceiver", "enum ActionKind", "    readonly record struct Packet"),
        section("PointerLanding", "static bool At(", "    static bool Ours("),
        section("PointerLanding", "static bool LandedAlready"),
        section("AdminSession", "InputResult? ForwardAdmin", "    void EndPairedPointer"),
        section("Input", "void PhysicalInput"),
        section("PointerLanding", "bool VerifiedMove"),
        section("PointerLanding", "void ReceiveMotion"),
        section("PointerContinuity", "enum InputResult", "    internal static bool ContinuitySelfTest"),
    ]
    body = "\n".join(parts).replace("Environment.TickCount64", "GetTickCount64()")
    assert all(x not in body for x in ["DllImport", "Process.Start", "SendInput("])
    source = "using System;\nusing System.Threading;\nnamespace ScreenWeave;\nsealed partial class Input {\n" + body + "\n}\n"
    # Exercise the real lock / desktop ordering without touching an OS session.
    # Do not run the UI dispatcher until after the first entry is possible.
    session = "\n".join([
        "sealed class SessionGate {",
        section("DesktopGuard", "enum Phase", "    internal static bool SelfTest"),
        "}",
        "static class LocalSessionStatus {",
        section("DesktopGuard", "internal static bool? Decode"),
        "}",
        "sealed partial class SessionFixture {",
        section("DesktopGuard", "readonly SessionGate", "    void AuditSession"),
        section("DesktopGuard", "bool CheckDesktop"),
        section("Input", "void ApplyRoutes"),
        "}",
        "static class Json {",
        section("Engine", "internal static string S(", "    internal static IEnumerable<JsonObject> A("),
        "}",
    ])
    assert not any(x in session for x in ["DllImport", "Process.Start", "SendInput("])
    source = "using System.Text.Json.Nodes;\n" + source + session
    project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
      <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
      <NuGetAudit>false</NuGetAudit><Nullable>enable</Nullable>
      <NoWarn>0414</NoWarn>
    </PropertyGroup></Project>"""
    with tempfile.TemporaryDirectory(prefix="screenweave-activation-") as temporary:
        work = Path(temporary)
        (work / "Test.csproj").write_text(project, encoding="utf-8")
        (work / "Production.cs").write_text(source, encoding="utf-8")
        (work / "Activation.cs").write_bytes((ROOT / "tests/input-win/Activation.cs").read_bytes())
        subprocess.run(["dotnet", "run", "--configuration", "Release", "--project", "Test.csproj"],
                       cwd=work, check=True, timeout=90)
    login()


def login():
    # The login fixture links the unmodified LoginProxy, SharedKeyboard and
    # KeyMap. Only Input.Native/LoginNative/LoginInput/LoginReject/PollToken
    # and SyncLoginReady are extracted; everything around them is a stub.
    methods = section("Input", "internal void Native(", "    void InstallHooks(")
    sync = section("DesktopGuard", "void SyncLoginReady(")
    json = section("Engine", "internal static string S(", "    internal static IEnumerable<JsonObject> A(")
    assert all(x not in methods + sync + json for x in ["DllImport", "Process.Start", "SendInput("])
    production = (
        "using System;\nusing System.Collections.Generic;\nusing System.Text.Json;\nusing System.Text.Json.Nodes;\n"
        "namespace ScreenWeave;\nstatic class Json {\n" + json + "\n}\n"
        "sealed partial class Input {\n" + methods + "\n" + sync + "\n}\n"
    )
    project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
      <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
      <NuGetAudit>false</NuGetAudit><Nullable>enable</Nullable>
      <NoWarn>0414;8600;8601;8602;8603;8604;8618;8619;8625</NoWarn>
      <DefineConstants>LOGIN_FIXTURE</DefineConstants>
    </PropertyGroup></Project>"""
    with tempfile.TemporaryDirectory(prefix="screenweave-login-") as temporary:
        work = Path(temporary)
        (work / "LoginTest.csproj").write_text(project, encoding="utf-8")
        (work / "Production.cs").write_text(production, encoding="utf-8")
        for name in ["LoginProxy.cs", "SharedKeyboard.cs", "Keys.cs"]:
            (work / name).write_bytes((ROOT / "Windows" / name).read_bytes())
        (work / "Activation.cs").write_bytes((ROOT / "tests/input-win/Activation.cs").read_bytes())
        subprocess.run(["dotnet", "run", "--configuration", "Release", "--project", "LoginTest.csproj"],
                       cwd=work, check=True, timeout=180)


if __name__ == "__main__":
    main()
