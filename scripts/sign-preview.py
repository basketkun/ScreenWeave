"""Sign the public preview index after packaging, using an offline P-256 key."""
import argparse
import hashlib
import json
from pathlib import Path
import plistlib
import re
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def value(path, pattern):
    return re.search(pattern, (ROOT / path).read_text(encoding="utf-8"))[1]


def artifacts(folder):
    android = int(value("Android/app/build.gradle.kts", r"versionCode = (\d+)"))
    win = int(value("Windows/ScreenWeave.Desktop.csproj", r"<FileVersion>\d+\.\d+\.\d+\.(\d+)<"))
    mac = int(plistlib.loads((ROOT / "macOS/Info.plist").read_bytes())["CFBundleVersion"])
    files = []
    for name, build in [("ScreenWeave-Android-arm64.apk", android),
                        ("ScreenWeave-Android-TV.apk", android),
                        ("ScreenWeave-Setup.exe", win),
                        ("ScreenWeave-Windows-x64.zip", win),
                        ("ScreenWeave-Source.zip", mac)]:
        path = folder / name
        size = path.stat().st_size
        if not path.is_file() or path.is_symlink() or not 1_000_000 <= size <= 200_000_000:
            raise ValueError(f"Invalid file {name}")
        h = hashlib.sha256()
        with path.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                h.update(chunk)
        files.append(dict(name=name, size=size, sha256=h.hexdigest(), build=build))
    return files


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("tag")
    cli.add_argument("notes")
    cli.add_argument("--key", required=True, type=Path)
    cli.add_argument("--assets", type=Path, default=ROOT / "dist")
    args = cli.parse_args()
    version = value("core/Cargo.toml", r'(?m)^version = "([0-9.]+)"$')
    if not re.fullmatch(r"v" + re.escape(version) + r"-preview\.[1-9]\d*", args.tag) or len(args.tag) > 48:
        cli.error("Expected a numbered preview tag matching the project version")
    if not args.notes.strip() or len(args.notes) > 180 or not args.notes.isprintable():
        cli.error("Supply a short, single-line description")
    key = args.key.expanduser().resolve(strict=True)
    if key.is_relative_to(ROOT) or not key.is_file() or key.stat().st_mode & 0o077:
        cli.error("Use a private signing key outside the source tree with mode 0600")
    pub = subprocess.check_output(["openssl", "ec", "-in", str(key), "-pubout", "-outform", "DER"])
    expected = value("core/src/updates.rs", r'const KEY: &str = "([a-f0-9]+)";')
    if pub[-65:].hex() != expected:
        cli.error("Signer does not match the release key pinned in the clients")
    data = dict(tag=args.tag, notes=args.notes, files=artifacts(args.assets))
    payload = json.dumps(data, ensure_ascii=False, separators=(",", ":"))
    sig = subprocess.check_output(["openssl", "dgst", "-sha256", "-sign", str(key)],
                                  input=payload.encode("utf-8"))
    path = ROOT / "updates/preview.json"
    path.parent.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=path.parent) as tmp:
        public = Path(tmp) / "public"
        signature = Path(tmp) / "signature"
        signature.write_bytes(sig)
        subprocess.run(["openssl", "pkey", "-pubin", "-inform", "DER", "-out", str(public)],
                       input=pub, check=True)
        subprocess.run(["openssl", "dgst", "-sha256", "-verify", str(public), "-signature", str(signature)],
                       input=payload.encode("utf-8"), check=True)
        staged = Path(tmp) / "index"
        staged.write_text(json.dumps(dict(payload=payload, signature=sig.hex()),
                                     ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        staged.replace(path)
    print("Signed and verified", args.tag, len(data["files"]), "assets")


if __name__ == "__main__":
    main()
