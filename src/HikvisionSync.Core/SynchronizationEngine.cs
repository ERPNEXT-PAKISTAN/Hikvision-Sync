using System.Collections.Concurrent;

namespace HikvisionSync.Core;

public sealed class SynchronizationEngine
{
    private readonly IHikvisionClient _hikvision;
    private readonly IErpNextClient _erpNext;
    private readonly IAttendanceQueue _queue;

    public SynchronizationEngine(IHikvisionClient hikvision, IErpNextClient erpNext, IAttendanceQueue queue)
    {
        _hikvision = hikvision;
        _erpNext = erpNext;
        _queue = queue;
    }

    public async Task<SyncResult> SynchronizeAsync(
        AppConfiguration configuration,
        CancellationToken cancellationToken,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        IProgress<SyncProgress>? progress = null)
    {
        await _queue.InitializeAsync(cancellationToken);
        var retrieved = 0;
        var queued = 0;

        var start = from ?? DateTimeOffset.UtcNow.AddDays(-configuration.LookbackDays);
        var end = to ?? DateTimeOffset.UtcNow;

        foreach (var device in configuration.Devices.Where(x => x.Enabled))
        {
            var deviceStart = start;
            if (from is null)
            {
                var cursor = await _queue.GetDeviceCursorAsync(device.Host, cancellationToken);
                if (cursor.HasValue)
                    // Re-read the most recent minute so temporary picture failures can recover
                    // from a fresh event URL. Queue source keys prevent duplicate checkins.
                    deviceStart = cursor.Value.AddMinutes(-1);
            }

            progress?.Report(new SyncProgress("Hikvision", device.Host, "Receiving",
                0, 0, "Connecting to device"));
            try
            {
                var events = await _hikvision.GetAttendanceAsync(device, deviceStart, end, cancellationToken);
                retrieved += events.Count;
                progress?.Report(new SyncProgress("Hikvision", device.Host, "Received",
                    events.Count, events.Count, $"{events.Count} attendance event(s) received"));
                foreach (var attendance in events)
                {
                    var queueId = await _queue.EnqueueAsync(attendance, cancellationToken);
                    queued++;
                    if (configuration.CaptureEventPictures && attendance.PictureData is { Length: > 0 } embedded &&
                        ImageValidator.Validate(embedded, out var embeddedMime))
                    {
                        var embeddedExtension = embeddedMime == "image/png" ? "png" : "jpg";
                        await _queue.SavePictureAsync(queueId, embedded, embeddedMime,
                            $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.{embeddedExtension}", cancellationToken);
                    }
                    else if (configuration.CaptureEventPictures)
                    {
                        if (string.IsNullOrWhiteSpace(attendance.PictureUrl)) continue;
                        try
                        {
                            var picture = await _hikvision.GetEventPictureAsync(device, attendance, cancellationToken);
                            if (picture is not null && ImageValidator.Validate(picture, out var mimeType))
                            {
                                var extension = mimeType == "image/png" ? "png" : "jpg";
                                await _queue.SavePictureAsync(queueId, picture, mimeType,
                                    $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.{extension}", cancellationToken);
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception exception)
                        {
                            await _queue.MarkPictureAttemptAsync(queueId, exception.Message, cancellationToken);
                        }
                    }
                }
                if (from is null && events.Count > 0)
                {
                    var latest = events.Max(x => x.Timestamp);
                    await _queue.SetDeviceCursorAsync(device.Host, latest, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                progress?.Report(new SyncProgress("Hikvision", device.Host, "Failed",
                    0, 0, exception.Message));
            }
        }

        if (configuration.CaptureEventPictures)
        {
            foreach (var retry in await _queue.GetPictureRetriesAsync(200, cancellationToken))
            {
                var device = configuration.Devices.FirstOrDefault(x => x.Enabled &&
                    string.Equals(x.Host, retry.Attendance.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (device is null) continue;
                try
                {
                    var retryStart = retry.Attendance.Timestamp.AddSeconds(-2);
                    var retryEnd = retry.Attendance.Timestamp.AddSeconds(2);
                    var candidates = await _hikvision.GetAttendanceAsync(device, retryStart, retryEnd, cancellationToken);
                    var matchingEvents = candidates.Where(candidate =>
                        candidate.EmployeeNumber == retry.Attendance.EmployeeNumber &&
                        (retry.Attendance.EventSerialNumber is null || candidate.EventSerialNumber == retry.Attendance.EventSerialNumber) &&
                        Math.Abs((candidate.Timestamp - retry.Attendance.Timestamp).TotalSeconds) <= 2).ToArray();
                    if (matchingEvents.Length != 1 || string.IsNullOrWhiteSpace(matchingEvents[0].PictureUrl))
                    {
                        await _queue.MarkPictureAttemptAsync(retry.Id,
                            matchingEvents.Length > 1
                                ? "More than one device event matched the original photo recovery key; refusing an ambiguous picture."
                                : "The original event or its picture URL is no longer available on the device.", cancellationToken);
                        continue;
                    }
                    var exact = matchingEvents[0];
                    var picture = await _hikvision.GetEventPictureAsync(device, exact, cancellationToken);
                    if (picture is null || !ImageValidator.Validate(picture, out var mimeType))
                    {
                        await _queue.MarkPictureAttemptAsync(retry.Id,
                            "The device did not return a valid picture for the original event.", cancellationToken);
                        continue;
                    }
                    var extension = mimeType == "image/png" ? "png" : "jpg";
                    await _queue.SavePictureAsync(retry.Id, picture, mimeType,
                        $"hikvision-{retry.Attendance.Timestamp:yyyyMMdd-HHmmss}.{extension}", cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    await _queue.MarkPictureAttemptAsync(retry.Id, exception.Message, cancellationToken);
                }
            }
        }

        if (configuration.ErpNext.UseAutomaticGeolocation)
        {
            using var geoHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var geolocation = await new GeolocationService(geoHttp).ResolveAsync(
                configuration.ErpNext.Latitude,
                configuration.ErpNext.Longitude,
                cancellationToken);
            configuration.ErpNext.Latitude = geolocation.Latitude;
            configuration.ErpNext.Longitude = geolocation.Longitude;
            progress?.Report(new SyncProgress("ERPNext", configuration.ErpNext.BaseUrl,
                "Geolocation", 1, 1,
                $"{geolocation.Source}: {geolocation.Latitude}, {geolocation.Longitude}"));
        }

        var submitted = 0;
        var failed = 0;
        var pending = await _queue.GetPendingAsync(500, cancellationToken);
        progress?.Report(new SyncProgress("ERPNext", configuration.ErpNext.BaseUrl, "Sending",
            0, pending.Count, $"{pending.Count} queued event(s)"));
        var sentIndex = 0;
        foreach (var item in pending)
        {
            sentIndex++;
            progress?.Report(new SyncProgress("ERPNext", item.Attendance.EmployeeNumber, "Sending",
                sentIndex, pending.Count, $"Employee {item.Attendance.EmployeeNumber}"));
            try
            {
                var employee = await _erpNext.GetEmployeeByAttendanceIdAsync(
                    configuration.ErpNext,
                    item.Attendance.EmployeeNumber,
                    cancellationToken);
                if (employee is null)
                {
                    await _queue.MarkBlockedAsync(item.Id,
                        $"No active ERPNext employee has attendance_device_id '{item.Attendance.EmployeeNumber}'",
                        cancellationToken);
                    failed++;
                    progress?.Report(new SyncProgress("ERPNext", item.Attendance.EmployeeNumber,
                        "Failed", sentIndex, pending.Count,
                        $"No active Employee with attendance_device_id {item.Attendance.EmployeeNumber}"));
                    continue;
                }

                var result = await _erpNext.SubmitEmployeeCheckinAsync(
                    configuration.ErpNext,
                    item.Attendance,
                    employee,
                    cancellationToken,
                    GetExplicitLogType(item.Attendance.AttendanceStatus) ??
                    (configuration.UseFirstInLastOut ? null : "IN"));
                if (result.Success)
                {
                    await _queue.MarkSubmittedAsync(item.Id, cancellationToken);
                    await _queue.MarkCheckinAndAttachmentAsync(
                        item.Id,
                        result.CheckinName,
                        item.Attendance.PictureData is { Length: > 0 },
                        cancellationToken);
                    progress?.Report(new SyncProgress("ERPNext", item.Attendance.EmployeeNumber,
                        "Sent", sentIndex, pending.Count,
                        result.AlreadyExists ? "ERPNext already contained this checkin" : "Employee Checkin submitted"));
                }
                else
                {
                    await _queue.MarkCheckinAndAttachmentAsync(
                        item.Id,
                        result.CheckinName,
                        false,
                        cancellationToken,
                        result.CheckinName is null ? null : result.Error);
                    if (!string.IsNullOrWhiteSpace(result.CheckinName))
                        await _queue.MarkSubmittedAsync(item.Id, cancellationToken);
                    else if (IsPermanentFailure(result.Error))
                        await _queue.MarkBlockedAsync(item.Id, result.Error ?? "ERPNext submission failed", cancellationToken);
                    else
                        await _queue.MarkFailedAsync(item.Id, result.Error ?? "ERPNext submission failed", cancellationToken);
                    failed++;
                    progress?.Report(new SyncProgress("ERPNext", item.Attendance.EmployeeNumber,
                        "Failed", sentIndex, pending.Count, result.Error));
                    continue;
                }
                submitted++;
            }
            catch (Exception exception)
            {
                if (IsPermanentFailure(exception.Message))
                    await _queue.MarkBlockedAsync(item.Id, exception.Message, cancellationToken);
                else
                    await _queue.MarkFailedAsync(item.Id, exception.Message, cancellationToken);
                failed++;
                progress?.Report(new SyncProgress("ERPNext", item.Attendance.EmployeeNumber,
                    "Failed", sentIndex, pending.Count, exception.Message));
            }
        }

        return new SyncResult(retrieved, queued, submitted, failed);
    }

    private static bool IsPermanentFailure(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;
        var text = error.ToLowerInvariant();
        return text.Contains("no active employee")
            || text.Contains("attendance_device_id")
            || text.Contains("inactive")
            || text.Contains("not found")
            || text.Contains("latitude and longitude")
            || text.Contains("outside the configured")
            || text.Contains("validation")
            || text.Contains("permission");
    }

    private static string? GetExplicitLogType(string? attendanceStatus) => attendanceStatus?.Trim() switch
    {
        "checkIn" => "IN",
        "checkOut" => "OUT",
        _ => null
    };

}
