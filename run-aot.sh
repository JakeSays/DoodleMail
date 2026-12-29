#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-only
set -eu

cd "$(dirname "$0")"
case "$(uname -s)" in
    MINGW*|MSYS*) runtime=win-x64; app=DoodleMail.Desktop.exe ;;
    Linux)        runtime=linux-x64; app=DoodleMail.Desktop ;;
    *) echo "Native AOT builds require Git Bash on Windows or Bash on Linux." >&2; exit 1 ;;
esac

output="artifacts/local/$runtime"
if [[ ${ScoutCopilot:-} == [Ff][Aa][Ll][Ss][Ee] ]]; then
    output="artifacts/local/NoCopilot/$runtime"
fi
dotnet publish src/DoodleMail.Desktop -c Release -r "$runtime" \
    -p:PublishProfile=NativeAot -o "$output"

# Assistants can keep the bridge running after Doodle Mail exits. Publish
# beside it and rename into place instead of overwriting a running executable.
staging="$output/.mcp"
dotnet publish src/DoodleMail.Mcp -c Release -r "$runtime" \
    -p:PublishAot=true --self-contained true -o "$staging"
mv -f "$staging"/* "$output/"
rmdir "$staging"

# Match the dotnet run launch profile unless explicitly overridden.
export DOODLEMAIL_DEVELOPER="${DOODLEMAIL_DEVELOPER:-1}"
exec "$output/$app" "$@"
