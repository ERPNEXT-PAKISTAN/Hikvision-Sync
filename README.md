# Hikvision Sync Manager

<p>
  <a href="https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest">
    <img alt="Download installer without login" src="https://img.shields.io/badge/Download-Installer%20No%20Login-16A34A?style=for-the-badge&logo=windows&logoColor=white">
  </a>
  <a href="https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/actions/workflows/windows-build.yml">
    <img alt="View Windows build" src="https://img.shields.io/badge/View-Windows%20Build-2563EB?style=for-the-badge&logo=github&logoColor=white">
  </a>
</p>

C# / Windows Forms application that reads Hikvision ISAPI attendance events and creates ERPNext
`Employee Checkin` records. Employee identity is resolved automatically using ERPNext
`Employee.attendance_device_id`.

## Download

[![Download installer without login](https://img.shields.io/badge/Download-Installer%20No%20Login-16A34A?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest)

[![Download Windows build](https://img.shields.io/badge/Download-Windows%20Build-2563EB?style=for-the-badge&logo=github&logoColor=white)](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/actions/workflows/windows-build.yml)

**No sign-in is required for Release downloads.** Open the green **Download Installer No Login**
button and select `HikvisionSyncManager-Setup.exe`.

The latest GitHub Release contains:

- `HikvisionSyncManager-Setup.exe`
- `HikvisionSyncManager-Portable-win-x64.zip`
- SHA-256 checksum files

GitHub Actions artifacts require a GitHub sign-in. Tagged builds also publish the same files to
the public Releases page, where no account or password is required.

## Workspace layout

- `src/HikvisionSync.Core` — platform-independent device, ERPNext, SQLite, queue and sync logic
- `src/HikvisionSync.Windows` — Windows Forms GUI, DPAPI credentials and Windows startup
- `tests/HikvisionSync.Core.Tests` — Ubuntu-compatible tests
- `tests/HikvisionSync.Windows.Tests` — Windows-only tests
- `installer/HikvisionSyncManager.iss` — Inno Setup installer
- `scripts/build-linux.sh` — Ubuntu build/test/publish script
- `scripts/build-windows.ps1` — Windows build/publish script
- `.github/workflows/windows-build.yml` — Windows CI build and packaging

## Run or build on Ubuntu

Ubuntu can run all platform-independent core tests and cross-build or cross-publish the Windows
application. The Windows Forms GUI cannot be opened directly on Ubuntu.

### 1. Install prerequisites

The official `.NET 10 SDK` is already sufficient. Git and `zip` are required for source download
and portable archive creation:

```bash
sudo apt-get update
sudo apt-get install -y git zip
```

Install the official .NET 10 SDK for the current user:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 10.0 --install-dir "$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"
dotnet --version
```

To keep `dotnet` available in future terminals, add this to `~/.bashrc`:

```bash
export PATH="$HOME/.dotnet:$PATH"
```

### 2. Download the source

```bash
git clone https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync.git
cd Hikvision-Sync
```

### 3. Run tests and cross-publish

From the repository root:

```bash
chmod +x scripts/build-linux.sh
./scripts/build-linux.sh
```

The script:

- restores the solution;
- runs the Ubuntu-compatible core tests;
- cross-builds the Windows Forms application;
- publishes a self-contained `win-x64` application;
- creates `outputs/HikvisionSyncManager-Portable-win-x64.zip`.

Expected portable executable:

```text
outputs/windows-x64/HikvisionSyncManager.exe
```

This Windows executable cannot run as a Linux application. Copy it or the ZIP to Windows 11 x64.

You can run each operation separately:

```bash
dotnet test tests/HikvisionSync.Core.Tests/HikvisionSync.Core.Tests.csproj -c Release
dotnet publish src/HikvisionSync.Windows/HikvisionSync.Windows.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true \
  -o outputs/windows-x64
```

## Download or install on Windows 11 x64

GitHub Actions produces `HikvisionSyncManager-Setup.exe` and
`HikvisionSyncManager-Portable-win-x64.zip`. GitHub Actions artifacts expire after the retention
period; download the latest successful workflow artifact promptly.

### Option A: Browser download

1. Open [the GitHub Actions page](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/actions/workflows/windows-build.yml).
2. Sign in to GitHub.
3. Open the latest run marked **Success**.
4. Under **Artifacts**, download `HikvisionSyncManager-win-x64`.
5. Extract the downloaded ZIP.
6. Use `HikvisionSyncManager-Setup.exe` for installed mode or
   `HikvisionSyncManager-Portable-win-x64.zip` for portable mode.

If no build has run recently, open the workflow page and select **Run workflow**.

### Option B: GitHub CLI download

Install GitHub CLI and authenticate on Windows:

```powershell
winget install --id GitHub.cli
gh auth login
```

Download the latest successful artifact:

```powershell
mkdir "$env:USERPROFILE\Downloads\HikvisionSyncManager" -Force
cd "$env:USERPROFILE\Downloads\HikvisionSyncManager"

gh run download `
  --repo ERPNEXT-PAKISTAN/Hikvision-Sync `
  --branch main `
  --name HikvisionSyncManager-win-x64
```

To trigger a new Windows build and download it:

```powershell
gh workflow run windows-build.yml `
  --repo ERPNEXT-PAKISTAN/Hikvision-Sync `
  --ref main

gh run watch --repo ERPNEXT-PAKISTAN/Hikvision-Sync
gh run download --repo ERPNEXT-PAKISTAN/Hikvision-Sync --name HikvisionSyncManager-win-x64
```

GitHub CLI does not expose a ZIP containing the files until Actions finishes the workflow.

### Installed mode

In PowerShell, run the downloaded installer:

```powershell
.\HikvisionSyncManager-Setup.exe
```

The installer:

- installs the x64 application and its runtime dependencies;
- creates Start Menu and optional Desktop shortcuts;
- offers optional automatic startup;
- preserves the data under LocalAppData, including SQLite history and configuration;
- supports uninstallation and upgrades.

No separate .NET runtime, database server, Python, Node.js or PowerShell dependency is required.

## Portable mode

Extract `HikvisionSyncManager-Portable-win-x64.zip` on Windows 11 x64, open the extracted folder
in PowerShell, and run:

```powershell
.\HikvisionSyncManager.exe
```

Limitations:

- the portable build does not register Windows startup unless the GUI applies it;
- credentials are protected using Windows DPAPI and are tied to the current Windows user;
- portable settings and SQLite history remain in the Windows LocalAppData directory.

## Copy-paste PowerShell installation on Windows 10 or 11

Windows 10 or Windows 11 must be 64-bit (`x64`). GitHub login is required because the installer is
distributed as a GitHub Actions artifact.

### 1. Install GitHub CLI

Open **PowerShell** and run:

```powershell
winget install --id GitHub.cli -e --source winget
```

Close and reopen PowerShell, then verify:

```powershell
gh --version
```

### 2. Sign in to GitHub

```powershell
gh auth login --hostname github.com --git-protocol https --web
```

A browser window will open. Sign in and enter the code shown by the terminal when prompted.
Then verify authentication:

```powershell
gh auth status
```

### 3. Download the latest successful build

```powershell
$Destination = "$env:USERPROFILE\Downloads\HikvisionSyncManager"
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

Set-Location $Destination

$RunId = gh run list `
  --repo ERPNEXT-PAKISTAN/Hikvision-Sync `
  --workflow windows-build.yml `
  --branch main `
  --status success `
  --limit 1 `
  --json databaseId `
  --jq ".[0].databaseId"

gh run download $RunId `
  --repo ERPNEXT-PAKISTAN/Hikvision-Sync `
  --name HikvisionSyncManager-win-x64 `
  --dir "$Destination"
```

If no build exists, start one from GitHub or run:

```powershell
gh workflow run windows-build.yml `
  --repo ERPNEXT-PAKISTAN/Hikvision-Sync `
  --ref main

gh run watch --repo ERPNEXT-PAKISTAN/Hikvision-Sync
```

Wait until the workflow is marked **completed / success**, then repeat the download command.

### 4A. Install with the installer

```powershell
$Installer = Get-ChildItem -Path $Destination -Filter "HikvisionSyncManager-Setup.exe" -Recurse |
  Select-Object -First 1

if (-not $Installer) {
  throw "HikvisionSyncManager-Setup.exe was not found."
}

Start-Process -FilePath $Installer.FullName -Wait
```

Follow the setup wizard. The application does not require a separate .NET installation.

To start it later:

```powershell
Start-Menu search: "Hikvision Sync Manager"
```

### 4B. Run the portable version

If the artifact contains `HikvisionSyncManager-Portable-win-x64.zip`:

```powershell
$PortableZip = Get-ChildItem -Path $Destination `
  -Filter "HikvisionSyncManager-Portable-win-x64.zip" `
  -Recurse |
  Select-Object -First 1

$PortableFolder = "$env:USERPROFILE\Downloads\HikvisionSyncManager-Portable"
Remove-Item -Recurse -Force $PortableFolder -ErrorAction SilentlyContinue
Expand-Archive -LiteralPath $PortableZip.FullName -DestinationPath $PortableFolder -Force
Start-Process -FilePath "$PortableFolder\HikvisionSyncManager.exe"
```

You may instead right-click the ZIP and select **Extract All**, then run
`HikvisionSyncManager.exe`.

## Configuration

Use the GUI to configure:

1. ERPNext base URL, API Key and API Secret.
2. One or more Hikvision host/IP addresses, usernames and passwords.
3. Sync interval and lookback window.

No CSV employee mapping or custom ERPNext DocType is used. The app queries Employee records
whose `attendance_device_id` equals the Hikvision `employeeNoString`.

## Security notes

- never commit real credentials;
- ERPNext API credentials and device passwords are DPAPI-protected when stored;
- Hikvision TLS certificates are not verified for compatibility with common local devices;
- use HTTPS/isolated network controls where the device or ERPNext deployment requires them.

## Known Windows-only checks

GUI interaction, Windows startup recovery, DPAPI with a real Windows profile, Task/Scheduler
registration, native SQLite loading, installer install/uninstall and real device communication
must be completed on Windows.
