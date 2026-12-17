# Windows Acceptance Checklist

## Before testing

- [ ] Install the generated installer on a clean Windows 11 x64 VM.
- [ ] Confirm no separate .NET runtime is required.
- [ ] Confirm the portable archive extracts and starts.

## Application

- [ ] Start Menu shortcut works.
- [ ] Optional Desktop shortcut works.
- [ ] Closing the window keeps the tray/background service running.
- [ ] Start with Windows can be enabled and disabled.
- [ ] Settings and SQLite history survive restart and upgrade.

## Credentials

- [ ] Device credentials can be entered and tested.
- [ ] ERPNext API key/secret can be entered and tested.
- [ ] Credentials cannot be read as plaintext from `configuration.json`.
- [ ] DPAPI encryption/decryption succeeds for the Windows user.

## Integration

- [ ] Automatic device detection finds a reachable Hikvision device.
- [ ] Multiple devices synchronize independently.
- [ ] Attendance pagination retrieves all records in range.
- [ ] Hikvision Digest authentication succeeds.
- [ ] An employee is resolved through `Employee.attendance_device_id`.
- [ ] Employee Checkin `IN`/`OUT` records are created once.
- [ ] Duplicate retry does not create duplicate checkins.
- [ ] Offline ERPNext failure leaves records pending and retries.
- [ ] Device and ERPNext timeout failures are reported.
- [ ] Timezone conversion matches ERPNext/site settings.

## Installer

- [ ] Upgrade preserves configuration and SQLite history.
- [ ] Uninstaller removes the application.
- [ ] Optional startup registration is removed on uninstall.

## Real-device evidence to record

Record model, firmware, network protocol, employee number, submitted Employee Checkin name,
timestamp, and test outcome for every real-device acceptance run.
