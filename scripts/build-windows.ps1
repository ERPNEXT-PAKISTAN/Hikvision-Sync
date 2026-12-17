$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

dotnet --version
dotnet restore .\HikvisionSyncManager.slnx
dotnet test .\tests\HikvisionSync.Core.Tests\HikvisionSync.Core.Tests.csproj -c Release
dotnet test .\tests\HikvisionSync.Windows.Tests\HikvisionSync.Windows.Tests.csproj -c Release
dotnet publish .\src\HikvisionSync.Windows\HikvisionSync.Windows.csproj -c Release -r win-x64 `
  --self-contained true "-p:EnableWindowsTargeting=true" -o .\outputs\windows-x64

New-Item -ItemType Directory -Force .\outputs | Out-Null
Compress-Archive -Path .\outputs\windows-x64\* `
  -DestinationPath .\outputs\HikvisionSyncManager-Portable-win-x64.zip -Force
