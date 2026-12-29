#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-only
set -eu

cd "$(dirname "$0")"
dotnet build src/DoodleMail.Mcp -c Release

export DOODLEMAIL_DEVELOPER="${DOODLEMAIL_DEVELOPER:-1}"
exec dotnet run --project src/DoodleMail.Desktop -c Release --no-launch-profile -- "$@"
