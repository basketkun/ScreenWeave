#!/bin/bash
# A release must have a persistent identity. Compare with a trusted previous
# installation in both directions before accepting it as an in-place update.
set -euo pipefail
[[ $# == 1 || $# == 2 ]] || { echo "usage: $0 candidate.app [previous.app]" >&2; exit 2; }
requirement() {
  local app="$1" rule details
  codesign --verify --strict --deep "$app" || return 1
  [[ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$app/Contents/Info.plist")" == local.screenweave.mac ]] || return 1
  rule=$(codesign -d -r- "$app" 2>&1 | sed -nE 's/^#? ?designated => //p')
  # Consume all output before matching. grep -q can close the pipe early,
  # making a valid codesign invocation fail with SIGPIPE under pipefail.
  details=$(codesign -dv --verbose=4 "$app" 2>&1) || return 1
  if [[ -z "$rule" || "$rule" == *cdhash* ]] || ! grep -q '^Authority=' <<<"$details"; then
    echo "缺少稳定的代码签名。此版本只能用于隔离测试，不能作为保留授权的更新。" >&2
    return 1
  fi
  printf '%s\n' "$rule"
}
new_rule=$(requirement "$1")
if [[ $# == 2 ]]; then
  old_rule=$(requirement "$2")
  codesign --verify --strict -R="$old_rule" "$1"
  codesign --verify --strict -R="$new_rule" "$2"
fi
