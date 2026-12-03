#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

dotnet_cmd=dotnet
if ! command -v dotnet >/dev/null && [[ -x "$HOME/.dotnet/dotnet" ]]; then
    dotnet_cmd="$HOME/.dotnet/dotnet"
fi

export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$PWD/.cache/dotnet}"
export NUGET_PACKAGES="${NUGET_PACKAGES:-$PWD/.cache/nuget}"
export DOTNET_NOLOGO=1

"$dotnet_cmd" publish TrulaAutoPause.csproj -c Release -r win-x64 --self-contained true --disable-build-servers \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableWindowsTargeting=true -p:DebugType=None \
    -o dist
