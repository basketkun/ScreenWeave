#!/bin/bash
# Optional helper for a developer-owned Windows SSH build host.
# Only the project sources and binaries below are staged in the user's temporary folder.
set -euo pipefail
cd "$(dirname "$0")/.."
host="${SW_WINDOWS_HOST:?Set SW_WINDOWS_HOST to your own SSH host alias}"
remote="${SW_REMOTE_DIR:-AppData/Local/Temp/ScreenWeave-build}"
[[ "$remote" =~ ^[a-zA-Z0-9_./-]+$ && "$remote" != *..* ]] || exit 2
kind="${1:-Windows}"
[[ "$kind" == Windows || "$kind" == Android ]] || exit 2
out="${SW_OUT:-dist}"
mkdir -p .build "$out"
if [[ "$kind" == Windows ]];then
  cp "${CARGO_TARGET_DIR:-target}/x86_64-pc-windows-gnullvm/release/screenweave.dll" Windows/screenweave.dll
else
  mkdir -p Android/app/src/main/jniLibs/arm64-v8a
  cp "${CARGO_TARGET_DIR:-target}/aarch64-linux-android/release/libscreenweave.so" Android/app/src/main/jniLibs/arm64-v8a/
  # Android Gradle Plugin may not find the NDK on a packaging-only host.
  strip="${ANDROID_NDK_HOME:-$PWD/.build/toolchain/android-ndk-r27d}/toolchains/llvm/prebuilt/darwin-x86_64/bin/llvm-strip"
  if [[ -x "$strip" ]]; then "$strip" --strip-unneeded Android/app/src/main/jniLibs/arm64-v8a/libscreenweave.so; fi
fi
COPYFILE_DISABLE=1 tar -czf ".build/$kind-src.tgz" --exclude='.DS_Store' --exclude='*/bin' --exclude='*/obj' --exclude='*/build' --exclude='*/.gradle' --exclude='local.properties' "$kind" "scripts/build-$kind.ps1" docs/THIRD-PARTY-LICENSES.txt
ssh -o BatchMode=yes "$host" "powershell.exe -NoProfile -NonInteractive -Command \"New-Item -ItemType Directory -Path '$remote' -Force | Out-Null\""
scp -q ".build/$kind-src.tgz" "$host:$remote/$kind-src.tgz"
ssh -o BatchMode=yes "$host" "cmd /d /c \"cd /d $remote && tar -xzf $kind-src.tgz && powershell.exe -ExecutionPolicy Bypass -NoProfile -NonInteractive -File scripts/build-$kind.ps1\""
if [[ "$kind" == Windows ]];then
  scp -q "$host:$remote/ScreenWeave-Windows-x64.zip" "$out/"
  scp -q "$host:$remote/ScreenWeave-Setup.exe" "$out/"
else
  scp -q "$host:$remote/ScreenWeave-Android-arm64.apk" "$out/"
fi
