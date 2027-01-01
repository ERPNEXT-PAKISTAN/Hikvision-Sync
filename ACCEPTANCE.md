# Windows Acceptance Checklist

## Version 2.8.7 temporary HTTP response recovery

- [ ] Verify a temporary HTTP 503 from the device picture URL retries and succeeds when the device recovers.
- [ ] Verify a persistent HTTP 503 is recorded as an image retrieval failure and does not block attendance sync.
- [ ] Verify the app honors a device `Retry-After` header, with a bounded delay.

## Version 2.8.0 event picture checks

- [ ] Confirm the DS-K1T341AMF returns `pictureURL`, `picturesNumber`, and `serialNo` for a captured event.
- [ ] Confirm the complete event URL, including any `@WEB` suffix, downloads using the configured device account.
- [ ] Confirm an event without a picture still synchronizes attendance.
- [ ] Confirm XML, HTML, truncated, unsupported, and oversized responses are rejected.
- [ ] Confirm JPEG and PNG uploads keep their matching MIME type and file extension.
- [ ] Confirm ERPNext stores the File as private and links it to the exact Employee Checkin.
- [ ] Confirm temporary image failure does not block attendance submission.
- [ ] Confirm normal certificate validation remains enabled for HTTPS devices.
- [ ] Confirm **Retry Failed Images** rechecks the original event and does not submit another Employee Checkin.
- [ ] Confirm **Preview Event Image** only previews locally stored, validated event bytes.
- [ ] Confirm event search and image GET reuse one device HTTP client/session.
- [ ] Confirm pages are queued before pictures are downloaded and later pages do not delay attendance submission.
- [ ] Confirm HTTP 404 performs a serial-number refresh, then validates serial, employee and timestamp before retry.
- [ ] Confirm HTTP 404 checks the exact image path over HTTPS with normal certificate validation.
- [ ] Confirm picture failure appears as **Pending Retry** and attachment as **Waiting for Image**.
- [ ] Confirm `checkin_sent` is false when ERPNext did not return a confirmed Employee Checkin name.
- [ ] Confirm **Test Event Picture** shows serial, timestamp, URL, result, size/dimensions and validated preview.
- [ ] Confirm the optional SDK path reports a missing vendor runtime without stopping ISAPI operation.
- [ ] Confirm image TLS errors include the inner certificate/handshake reason and the sync summary counts picture retries separately from ERPNext failures.
- [ ] Confirm **Retry Selected Image + Attach** re-fetches only the selected event and attaches only to the verified existing ERPNext checkin.
- [ ] Confirm a mismatched employee, timestamp or checkin name prevents attachment and no new checkin is created.
- [ ] Confirm **Test Event Picture** uses the selected Status event's saved device without requiring device selection on another tab.
- [ ] Confirm a user-approved certificate pin accepts only the exact Hikvision certificate for its device, including an expired self-signed certificate, and leaves other device TLS validation unchanged.
- [ ] Confirm pin rejection identifies a missing/mismatched pin or hard certificate-chain failure in the test result.

Automated tests cover parsing, shared client reuse, image validation, queue status and SQLite recovery. They do not replace device and ERPNext checks. No real-device image download or production ERPNext attachment was run for this update.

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
