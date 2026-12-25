#!/bin/bash
# Source only in the build shell. No machine-wide PATH changes.
SW_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export SW_ROOT
export RUSTC_WRAPPER="$SW_ROOT/scripts/rust-paths.sh"
# rustc's path remapping does not reach C sources compiled by cc-rs.
# Pass mappings to Apple Clang as well, including assembly debug records.
if [[ "$OSTYPE" == darwin* ]]; then
  # A source archive may be unpacked under a folder with spaces.
  printf -v sw_prefix_flags '%q ' "-ffile-prefix-map=$HOME=/build/user" \
    "-fdebug-prefix-map=$HOME=/build/user" "-fdebug-prefix-map=$SW_ROOT=screenweave"
  export CC_SHELL_ESCAPED_FLAGS=1
  if [[ "${CFLAGS_aarch64_apple_darwin:-}" != *"$sw_prefix_flags"* ]]; then
    export CFLAGS_aarch64_apple_darwin="${CFLAGS_aarch64_apple_darwin:-} $sw_prefix_flags"
  fi
  unset sw_prefix_flags
fi
export PATH="$SW_ROOT/.build/toolchain/mingw/bin:$PATH"
export CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_LINKER="x86_64-w64-mingw32-clang"
export CC_x86_64_pc_windows_gnullvm=x86_64-w64-mingw32-clang
export AR_x86_64_pc_windows_gnullvm=x86_64-w64-mingw32-ar
export ANDROID_NDK_HOME="${ANDROID_NDK_HOME:-$SW_ROOT/.build/toolchain/android-ndk-r27d}"
NDK_BIN="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/darwin-x86_64/bin"
export CC_aarch64_linux_android="$NDK_BIN/aarch64-linux-android24-clang"
export AR_aarch64_linux_android="$NDK_BIN/llvm-ar"
export CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER="$CC_aarch64_linux_android"

export CC_armv7_linux_androideabi="$NDK_BIN/armv7a-linux-androideabi24-clang"
export AR_armv7_linux_androideabi="$NDK_BIN/llvm-ar"
export CARGO_TARGET_ARMV7_LINUX_ANDROIDEABI_LINKER="$CC_armv7_linux_androideabi"
