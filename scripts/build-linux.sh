#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export PATH="$HOME/.dotnet:$PATH"
cd "$ROOT"

dotnet --version
dotnet restore HikvisionSyncManager.slnx
dotnet test tests/HikvisionSync.Core.Tests/HikvisionSync.Core.Tests.csproj -c Release
dotnet build src/HikvisionSync.Windows/HikvisionSync.Windows.csproj -c Release -r win-x64 \
  -p:EnableWindowsTargeting=true
dotnet publish src/HikvisionSync.Windows/HikvisionSync.Windows.csproj -c Release -r win-x64 \
  --self-contained true -p:EnableWindowsTargeting=true -o "$ROOT/outputs/windows-x64"

mkdir -p "$ROOT/outputs"
rm -f "$ROOT/outputs/HikvisionSyncManager-Portable-win-x64.zip"
(
  cd "$ROOT/outputs/windows-x64"
  zip -q -r ../HikvisionSyncManager-Portable-win-x64.zip .
)

echo "Portable: $ROOT/outputs/HikvisionSyncManager-Portable-win-x64.zip"
