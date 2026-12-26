"""Run the Windows pointer route against an isolated desktop with a virtual clock."""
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


if __name__ == "__main__":
    main()
