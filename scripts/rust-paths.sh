#!/bin/bash
# Apply to the app and dependencies without overriding target linker flags.
set -euo pipefail
compiler="$1"
shift
# macOS removes DYLD_* when the wrapper's system shell starts. Resolve
# rust-objcopy's LLVM from this compiler's own toolchain for release builds.
if [[ "$OSTYPE" == darwin* && -n "${RUSTUP_HOME:-}" && -n "${RUSTUP_TOOLCHAIN:-}" ]]; then
  lib="$RUSTUP_HOME/toolchains/$RUSTUP_TOOLCHAIN/lib"
  if [[ -f "$lib/libLLVM.dylib" ]]; then
    export DYLD_LIBRARY_PATH="$lib${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
  fi
fi
exec "$compiler" "$@" --remap-path-prefix="$HOME=/build/user" --remap-path-prefix="${SW_ROOT:?}/=screenweave/"
