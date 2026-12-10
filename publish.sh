#!/bin/sh
set -eu

root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)

usage() {
    echo "Usage: sh publish.sh [linux | macos | all | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | win-arm64]" >&2
    exit 2
}

[ "$#" -le 1 ] || usage
if [ "$#" -eq 0 ]; then
    case "$(uname -s)" in
        Linux)  set -- linux ;;
        Darwin) set -- macos ;;
        *) usage ;;
    esac
fi

case "$1" in
    linux) set -- linux-x64 linux-arm64 ;;
    macos) set -- osx-x64 osx-arm64 ;;
    all)   set -- linux-x64 linux-arm64 osx-x64 osx-arm64 ;;
    linux-x64|linux-arm64|osx-x64|osx-arm64|win-arm64) ;;
    *) usage ;;
esac

for rid do
    dotnet publish "$root/SimpleChat/SimpleChat.csproj" -c Release -r "$rid" \
        --self-contained true -p:PublishTrimmed=true -o "$root/artifacts/publish/$rid"
done
