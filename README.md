# Hikvision Sync Manager

C# / Windows Forms application that reads Hikvision ISAPI attendance events and creates ERPNext
`Employee Checkin` records. Employee identity is resolved automatically using ERPNext
`Employee.attendance_device_id`.

## Workspace layout

- `src/HikvisionSync.Core` — platform-independent device, ERPNext, SQLite, queue and sync logic
- `src/HikvisionSync.Windows` — Windows Forms GUI, DPAPI credentials and Windows startup
- `tests/HikvisionSync.Core.Tests` — Ubuntu-compatible tests
- `tests/HikvisionSync.Windows.Tests` — Windows-only tests
- `installer/HikvisionSyncManager.iss` — Inno Setup installer
- `scripts/build-linux.sh` — Ubuntu build/test/publish script
- `scripts/build-windows.ps1` — Windows build/publish script
- `.github/workflows/windows-build.yml` — Windows CI build and packaging

## Ubuntu development

The repository does not include Python, Node.js, Electron or Docker dependencies.
Install the official SDK through the included script or `~/.dotnet/dotnet-install.sh`.

```bash
./scripts/build-linux.sh
```

The script requires `dotnet` 10.0 and `zip`. It runs core tests and cross-publishes the
self-contained `win-x64` application to `outputs/windows-x64`.

## Windows installation

GitHub Actions produces `HikvisionSyncManager-Setup.exe`. The installer:

- installs the x64 application and its runtime dependencies;
- creates Start Menu and optional Desktop shortcuts;
- offers optional automatic startup;
- preserves the data under LocalAppData, including SQLite history and configuration;
- supports uninstallation and upgrades.

No separate .NET runtime, database server, Python, Node.js or PowerShell dependency is required.

## Portable mode

Extract `HikvisionSyncManager-Portable-win-x64.zip` and run `HikvisionSyncManager.exe`.

Limitations:

- the portable build does not register Windows startup unless the GUI applies it;
- credentials are protected using Windows DPAPI and are tied to the current Windows user;
- portable settings and SQLite history remain in the Windows LocalAppData directory.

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
