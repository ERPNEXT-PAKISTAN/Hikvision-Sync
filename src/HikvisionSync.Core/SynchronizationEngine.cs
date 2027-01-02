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
        var pictureFailures = 0;

        async Task RecordPictureFailureAsync(long id, string error, CancellationToken token)
        {
            pictureFailures++;
            await _queue.MarkPictureAttemptAsync(id, error, token);
        }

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
                DateTimeOffset? latest = null;
                await _hikvision.GetAttendancePagesAsync(device, deviceStart, end, async (events, token) =>
                {
                    retrieved += events.Count;
                    var pageQueueIds = new List<(long Id, AttendanceEvent Event)>();
                    foreach (var attendance in events)
                    {
                        var queueId = await _queue.EnqueueAsync(attendance, token);
                        queued++;
                        pageQueueIds.Add((queueId, attendance));
                        if (latest is null || attendance.Timestamp > latest) latest = attendance.Timestamp;
                    }
                    // Persist a complete page before any photo I/O so attendance is never held behind image failures.
                    progress?.Report(new SyncProgress("Hikvision", device.Host, "Received", retrieved, 0,
                        $"{retrieved} attendance event(s) received; downloading this page's event pictures"));
                    if (!configuration.CaptureEventPictures || device.PictureRetrievalMethod == PictureRetrievalMethod.Disabled) return;
                    foreach (var (queueId, attendance) in pageQueueIds)
                    {
                        if (attendance.PictureData is { Length: > 0 } embedded && ImageValidator.Validate(embedded, out var embeddedMime))
                        {
                            var extension = embeddedMime == "image/png" ? "png" : "jpg";
                            await _queue.SavePictureAsync(queueId, embedded, embeddedMime,
                                $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.{extension}", token);
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(attendance.PictureUrl)) continue;
                        try
                        {
                            var picture = await _hikvision.GetEventPictureAsync(device, attendance, token);
                            if (picture is not null && ImageValidator.Validate(picture, out var mimeType))
                                await _queue.SavePictureAsync(queueId, picture, mimeType,
                                    $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.{(mimeType == "image/png" ? "png" : "jpg")}", token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception exception)
                        {
                            if (exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } && attendance.EventSerialNumber is { } serial)
                            {
                                try
                                {
                                    var refreshed = await _hikvision.GetAttendanceBySerialAsync(device, serial, token);
                                    var match = refreshed.Where(candidate => candidate.EventSerialNumber == serial &&
                                        candidate.EmployeeNumber == attendance.EmployeeNumber &&
                                        candidate.Timestamp == attendance.Timestamp).ToArray();
                                    if (match.Length == 1 && !string.IsNullOrWhiteSpace(match[0].PictureUrl))
                                    {
                                        var refreshedPicture = await _hikvision.GetEventPictureAsync(device, match[0], token);
                                        if (refreshedPicture is not null && ImageValidator.Validate(refreshedPicture, out var refreshedMime))
                                            await _queue.SavePictureAsync(queueId, refreshedPicture, refreshedMime,
                                                $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.{(refreshedMime == "image/png" ? "png" : "jpg")}", token);
                                        else await RecordPictureFailureAsync(queueId, "Refreshed event returned no valid image.", token);
                                        continue;
                                    }
                                    exception = new HttpRequestException(match.Length == 0
                                        ? $"Picture URL returned 404 and serial {serial} refresh did not return the same employee and timestamp."
                                        : $"Picture URL returned 404 and serial {serial} refresh was ambiguous.", exception);
                                }
                                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                                catch (Exception refreshError) { exception = new HttpRequestException($"Picture URL returned 404; exact serial refresh failed: {refreshError.Message}", exception); }
                            }
                            await RecordPictureFailureAsync(queueId, ExceptionSummary.Describe(exception), token);
                        }
                    }
                }, cancellationToken);
                if (from is null && latest.HasValue)
                {
                    await _queue.SetDeviceCursorAsync(device.Host, latest.Value, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                progress?.Report(new SyncProgress("Hikvision", device.Host, "Failed",
                    0, 0, exception.Message));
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

        if (configuration.CaptureEventPictures)
        {
            // This bounded retry pass runs after ERPNext attendance submission.
            foreach (var retry in await _queue.GetPictureRetriesAsync(30, cancellationToken))
            {
                var device = configuration.Devices.FirstOrDefault(x => x.Enabled &&
                    x.PictureRetrievalMethod is not (PictureRetrievalMethod.Disabled or PictureRetrievalMethod.HcNetSdk) &&
                    string.Equals(x.Host, retry.Attendance.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (device is null) continue;
                try
                {
                    var retryStart = retry.Attendance.Timestamp.AddSeconds(-2);
                    var retryEnd = retry.Attendance.Timestamp.AddSeconds(2);
                    var candidates = retry.Attendance.EventSerialNumber is { } serial
                        ? await _hikvision.GetAttendanceBySerialAsync(device, serial, cancellationToken)
                        : await _hikvision.GetAttendanceAsync(device, retryStart, retryEnd, cancellationToken);
                    var matchingEvents = candidates.Where(candidate =>
                        candidate.EmployeeNumber == retry.Attendance.EmployeeNumber &&
                        (retry.Attendance.EventSerialNumber is null || candidate.EventSerialNumber == retry.Attendance.EventSerialNumber) &&
                        Math.Abs((candidate.Timestamp - retry.Attendance.Timestamp).TotalSeconds) <= 2).ToArray();
                    if (matchingEvents.Length != 1 || string.IsNullOrWhiteSpace(matchingEvents[0].PictureUrl))
                    {
                        await RecordPictureFailureAsync(retry.Id,
                            matchingEvents.Length > 1
                                ? "More than one device event matched the original photo recovery key; refusing an ambiguous picture."
                                : "The original event or its picture URL is no longer available on the device.", cancellationToken);
                        continue;
                    }
                    var picture = await _hikvision.GetEventPictureAsync(device, matchingEvents[0], cancellationToken);
                    if (picture is null || !ImageValidator.Validate(picture, out var mimeType))
                    {
                        await RecordPictureFailureAsync(retry.Id,
                            "The device did not return a valid picture for the original event.", cancellationToken);
                        continue;
                    }
                    await _queue.SavePictureAsync(retry.Id, picture, mimeType,
                        $"hikvision-{retry.Attendance.Timestamp:yyyyMMdd-HHmmss}.{(mimeType == "image/png" ? "png" : "jpg")}", cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    await RecordPictureFailureAsync(retry.Id, ExceptionSummary.Describe(exception), cancellationToken);
                }
            }
        }

        return new SyncResult(retrieved, queued, submitted, failed, pictureFailures);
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

    internal static string? GetExplicitLogType(string? attendanceStatus) => attendanceStatus?.Trim() switch
    {
        "checkIn" => "IN",
        "checkOut" => "OUT",
        _ => null
    };

}
