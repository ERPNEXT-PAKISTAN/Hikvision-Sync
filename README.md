# Hikvision Sync Manager

Version **2.10.0** supports historical photo and Machine Unkown name recovery.

- **New punches** — enable picture capture under Schedule and Apply. Track live progress in Status → Currently Processing.
- **One old punch** — Status → Overview → Blocked or Missing images, select a row and click Retry Selected Image + Attach.
- **Date range** — Recover by date → set both dates in ERPNext local time → Download old events and sync. This imports missing punches too. Keep sync running to finish queued uploads.
- **Review** — use Older / Newer to browse all pages. Verified images includes private attachments to either Employee Checkin or Machine Unkown. Original photos must still exist on the device.
- **Machine Unkown** — enable the optional transfer below. Write permission is needed to fill blank names and serials on existing documents. HR processing flags are preserved.

Windows application for syncing Hikvision attendance records directly to ERPNext
`Employee Checkin` records. Employees are identified automatically using ERPNext
`Employee.attendance_device_id`.

## Download for Windows 10 / 11 x64

No GitHub account or password is required.

| Download | Use |
|---|---|
| [HikvisionSyncManager-Setup.exe](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest/download/HikvisionSyncManager-Setup.exe) | Recommended installed version |
| [HikvisionSyncManager-Portable-win-x64.zip](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest/download/HikvisionSyncManager-Portable-win-x64.zip) | Portable version |
| [SHA256SUMS.txt](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest/download/SHA256SUMS.txt) | SHA-256 checksum |
| [SHA256SUMS.csv](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest/download/SHA256SUMS.csv) | SHA-256 checksum spreadsheet |
| [All Releases](https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync/releases/latest) | View every available file |

### Windows installation

1. Download `HikvisionSyncManager-Setup.exe`.
2. On Windows, right-click the downloaded file.
3. Select **Run as administrator**.
4. Follow the setup wizard.
5. Open **Hikvision Sync Manager** from the Start Menu.

### Updating to a new version

Download the newer `HikvisionSyncManager-Setup.exe` and run it. The installer upgrades in place:
the same application ID is used, so existing configuration and SQLite attendance history are
preserved in Windows LocalAppData.

Uninstall/reinstall is also safe, but an upgrade is the recommended method. Keep the existing
SQLite database and configuration directory unless you intentionally want a clean installation.

### Download historical attendance

Open **Schedule**, select **Manual backfill from date** and **Manual backfill to date**, then click
**Download old events and sync**. This retrieves and submits events for the selected dates. It is
not limited to the automatic 3-day lookback.

The From/To dates are used only by the button. They do not replace or stop normal synchronization.
Automatic sync continues from the latest timestamp already read from each Hikvision device and
retrieves new events through the current time. A saved To date does not affect the next day.
The SQLite queue keeps failed attendance events until ERPNext accepts them or they are corrected.

Temporary ERPNext/network failures retry automatically up to 10 attempts. Permanent validation
failures, missing or inactive employees and geolocation/shift failures are marked **Blocked**.
Blocked events do not repeat automatically. Fix the ERPNext employee or configuration, then use
**Retry Failed / Blocked Events** on the Status page.

The installer installs all required application and .NET runtime files. It does not require
Python, Node.js, Git, Visual Studio, a database server or a separate .NET installation.

### Portable Windows version

1. Download `HikvisionSyncManager-Portable-win-x64.zip`.
2. Extract the ZIP to a folder such as `Documents\HikvisionSyncManager`.
3. Open the extracted folder.
4. Run `HikvisionSyncManager.exe`.

Portable mode does not require installation. Windows startup registration and DPAPI credential
storage are still handled by Windows, and application settings remain in LocalAppData.

## Configure the application

### Application preview

![Hikvision Sync Manager Status page](assets/status-page.png)

Application icon:

![Hikvision Sync Manager icon](assets/app-icon.svg)

Open **Devices** in the application:

1. Enter the Hikvision device IP address or host.
2. Enter the Hikvision ISAPI username.
3. Enter the Hikvision password.
4. Click **Test and Save Device**.

For event images, leave **Event picture retrieval** on **Automatic (shared ISAPI session)**.
This keeps event search and event-picture requests on the same authenticated HTTP client. **ISAPI direct**
is available for comparison. The **Test Event Picture** button searches recent events, displays the exact
picture URL and event serial, attempts the image request, and verifies/ previews returned image bytes.
When an image URL returns HTTP 404, the app checks the exact path over HTTPS with normal certificate
validation. If it still fails and a serial is available, the app asks the device for that serial again
and only retries if employee number, serial and timestamp still identify the same event.

If a picture still fails, attendance is queued and submitted independently. Status reports **Pending Retry**
for the image and **Waiting for Image** for its ERPNext attachment. **Retry Failed Images** only retries
image retrieval and cannot create another Employee Checkin. To retry one row, select it in **Status → Overview**
and choose **Retry Selected Image + Attach**. This action requires an existing confirmed checkin, rechecks
the event identity, verifies the ERPNext checkin's employee and time, then attaches the image to that record.
It never creates a checkin. **Test Event Picture** also uses the selected Status row to select its saved
device automatically and shows that row's full picture URL. HTTPS uses normal certificate validation.
If the camera has a self-signed certificate or a certificate issued to another hostname, open **Devices**,
click **Read + Trust HTTPS Certificate**, verify the displayed certificate fingerprint against the camera,
and confirm. The application then accepts only that exact pinned certificate for this saved device. The
trust prompt displays its validity dates and warns if they are expired. A changed pin or revoked/invalid
certificate is still rejected with a clear reason; all other devices use normal certificate validation.
HCNetSDK selection is visible for diagnostics, but this build does not bundle Hikvision's proprietary
runtime; use ISAPI unless you separately install a compatible official SDK runtime.

Connection status appears at the bottom of the window:

- **CONNECTED AND SAVED** — the device responded and the credentials were saved.
- **NOT SAVED** — the host, username or password could not be verified.
- **NOT CONNECTED** — the host was not reachable or returned an authentication/device error.

Open **ERPNext** and enter:

- ERPNext base URL
- ERPNext API Key
- ERPNext API Secret
- ERPNext timezone, for Pakistan use `Asia/Karachi`
- Hikvision device timezone, for Pakistan use `Asia/Karachi`
- Latitude used for employee checkins
- Longitude used for employee checkins

The application normally gets coordinates automatically from `https://ipinfo.io/json` once per
sync, matching the reference ERPNext integration behavior. If lookup fails, it uses the configured
latitude/longitude, then the default coordinates `31.312872, 74.2220218`.

Click **Test ERPNext connection**, then **Save configuration**.

Configure the synchronization interval on the **Schedule** page. Employees do not require CSV
mapping: the app looks up ERPNext Employee records where `attendance_device_id` matches the
Hikvision employee number.

On the **Schedule** page, enable **Alternate IN / OUT by shift period, including punches after midnight**.
The app then:

- sends the first punch for an employee/date as `IN`;
- sends the second punch as `OUT`;
- sends the third punch as `IN`;
- sends the fourth punch as `OUT`;
- continues alternating on the same date.

An overnight punch is assigned to the shift date, not its calendar date after midnight. A shift
starts at the configured **Shift start hour** (default `06:00`). For example:

- `21-Dec-2026 20:00` belongs to shift date `21-Dec-2026`
- `22-Dec-2026 01:00` also belongs to shift date `21-Dec-2026`
- `22-Dec-2026 08:00` belongs to the new shift date `22-Dec-2026`

ERPNext Shift Assignment and Shift Type are the preferred source for start/end times. Configure
fallback shift start and end values on the **Schedule** page for employees or sites without an
ERPNext shift assignment. Night shifts are automatically kept on the previous shift date when a
punch occurs after midnight.

### Hikvision event pictures

Enable **Capture and attach the Hikvision event picture** on the **Schedule** page. For Hikvision
events that provide a picture URL or valid embedded picture data, the app uses that exact event
reference and stores validated JPEG or PNG bytes in the SQLite queue. Picture URLs are resolved
against the configured device and must point to that same host. The URL is kept intact, including
device suffixes such as `@WEB...`. Camera snapshot endpoints are never used as attendance image
fallbacks. Redirects are disabled for device requests. Standard HTTPS validation remains enabled unless
the user explicitly pins that device's certificate. Image responses are limited to 10 MB and 20 megapixels, checked against the
declared MIME type, and fully decoded as JPEG or PNG before they are queued. ERPNext receives the
matching image MIME type and extension as a private File attached to the matching Employee Checkin.
A picture download error does not stop the attendance event from queuing.

Attendance is written to SQLite before picture retrieval. Failed image downloads are retried
separately with increasing delays, up to 10 attempts. Each retry queries the original event's narrow
time range and checks employee number, serial number when available, and timestamp before using its
refreshed picture URL. A recovered image is attached to the existing Employee Checkin. **Retry
Failed Images** resets the image retry limit. If the picture was overwritten or is no longer
available from the device, retries stop and status shows the last error. Events without an image
still synchronize attendance.

The picture request itself also retries HTTP 429, 502, 503, and 504 responses up to three times,
honoring the device's `Retry-After` header when present. This handles brief device overload; a
persistent 503 remains visible as an image failure and requires checking the device's event-picture
service and storage.

Version 2.7.3 explicitly requests event picture URLs from Hikvision with `picEnable=true`. Version 2.7.2 keeps the historical sync button available while an automatic sync is running and explains when it can start. Version 2.7.1 added separate Status sections for the live processing steps and blocked attendance events. Version 2.7.0 added columns through SQLite `ALTER TABLE` migrations. Existing queue records,
configuration, and v2.6.0 event source keys remain intact. Picture bytes stay in SQLite after upload.
The exact device timestamp (including its UTC offset) is retained alongside the UTC queue timestamp.

The Status page lists every attendance event with:

- Image received — whether a picture was obtained from the Hikvision device
- ERPNext checkin — whether the Employee Checkin was sent
- Image sent — whether the ERPNext File attachment was uploaded
- ERPNext name — the created or existing Employee Checkin
- State and issue — queue status or the exact failure reason
- Picture status and last picture error — recovery progress for failed downloads

The app verifies ERPNext attachment status after upload by checking the matching ERPNext File record
attached to the Employee Checkin and confirming it is private. **Image sent** is shown only after
ERPNext confirms the attachment exists.

Automated tests and a successful device event response do not establish successful image download
from every firmware. Real-device retrieval, private attachment behavior on the target ERPNext site,
and Windows installer behavior must be checked using [ACCEPTANCE.md](ACCEPTANCE.md).

For the next punch, ERPNext is queried for the current shift window. The last Employee Checkin
determines the next log type:

- Last `IN` → next punch is `OUT`
- Last `OUT` → next punch is `IN`
- No checkin in the shift window → first punch is `IN`

The setting is saved in the Schedule page and applies to all devices and employees.

## Ubuntu development and build

Ubuntu can run core tests and cross-build the Windows application. The Windows Forms interface
cannot run directly on Ubuntu.

### Ubuntu prerequisites

```bash
sudo apt-get update
sudo apt-get install -y git zip

curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 10.0 --install-dir "$HOME/.dotnet"

export PATH="$HOME/.dotnet:$PATH"
dotnet --version
```

### Download source

```bash
git clone https://github.com/ERPNEXT-PAKISTAN/Hikvision-Sync.git
cd Hikvision-Sync
```

### Build, test and create portable Windows ZIP

```bash
chmod +x scripts/build-linux.sh
./scripts/build-linux.sh
```

This runs the platform-independent tests, cross-builds Windows x64 and creates:

```text
outputs/windows-x64/HikvisionSyncManager.exe
outputs/HikvisionSyncManager-Portable-win-x64.zip
```

Copy the Windows ZIP or installer to a Windows 10/11 computer. Do not try to run the Windows
`.exe` inside Ubuntu.

For only the core test suite:

```bash
export PATH="$HOME/.dotnet:$PATH"
dotnet test tests/HikvisionSync.Core.Tests/HikvisionSync.Core.Tests.csproj -c Release
```

For only the Windows publish:

```bash
export PATH="$HOME/.dotnet:$PATH"
dotnet publish src/HikvisionSync.Windows/HikvisionSync.Windows.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true \
  -o outputs/windows-x64
```

## Project layout

- `src/HikvisionSync.Core` — device communication, ERPNext API, queue, SQLite and sync logic
- `src/HikvisionSync.Windows` — Windows Forms GUI, DPAPI and Windows startup
- `tests/HikvisionSync.Core.Tests` — Ubuntu-compatible tests
- `tests/HikvisionSync.Windows.Tests` — Windows-only tests
- `installer/HikvisionSyncManager.iss` — Inno Setup installer
- `scripts/build-linux.sh` — Ubuntu build and portable package script
- `scripts/build-windows.ps1` — Windows build script
- `.github/workflows/windows-build.yml` — Windows build and release workflow

## Security and limitations

- Device passwords and ERPNext API secrets are DPAPI-protected on Windows.
- Hikvision credentials and ERPNext credentials are not stored in GitHub or CI.
- Closing the window leaves the application running in the system tray.
- Real Hikvision hardware, Windows DPAPI, interactive GUI and installer behavior require manual
  Windows verification.
- The Windows acceptance checklist is available in [ACCEPTANCE.md](ACCEPTANCE.md).


## Optional blocked event transfer

On ERPNext, tick **Send blocked events for missing employees to Machine Unkown** and save.
The switch defaults to off and is tied to the saved site URL. Under **Status → Blocked**,
use **Test Machine Unkown** to check read access. The site needs the existing custom
DocType spelled exactly as shown, with read and create permission and private File access
for pictures. A missing or inaccessible DocType pauses this transfer only.

Each sync or **Send Blocked Events (20)** processes up to 20 queued missing-employee
events. Other errors stay local. A matching active employee skips transfer. Use the usual
blocked-event retry after correcting the employee mapping. Transferred rows stay blocked
locally and show the document name. Photos are attached privately when capture is on
and the original image is available. The app leaves processed=0 for HR review.
Explicit checkOut gives OUT, otherwise IN. Older queued rows may lack a person name
or direction. Serial numbers are checked before insert, with biometric ID, date/time,
direction and device serial as fallback. Enforce uniqueness on the server for concurrent clients.
