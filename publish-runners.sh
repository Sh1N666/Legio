#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${ROOT_DIR}/publish"

echo "=== Building standalone self-contained executables for Linux (linux-x64) & Windows (win-x64) ==="

dotnet publish "${ROOT_DIR}/Legio.Runner/Legio.Runner.csproj" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:EnableCompressionInSingleFile=true \
    -p:PublishDocumentationFile=false \
    -p:DebugType=none \
    -o "${OUT_DIR}/linux-x64"

dotnet publish "${ROOT_DIR}/Legio.Runner/Legio.Runner.csproj" \
    -c Release \
    -r win-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:EnableCompressionInSingleFile=true \
    -p:PublishDocumentationFile=false \
    -p:DebugType=none \
    -o "${OUT_DIR}/win-x64"

echo ""
echo "Ready executables:"
echo "  Linux   : ${OUT_DIR}/linux-x64/Legio.Runner"
echo "  Windows : ${OUT_DIR}/win-x64/Legio.Runner.exe"
