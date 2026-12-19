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
                    deviceStart = cursor.Value;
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
                    queued += await _queue.EnqueueAsync(attendance, cancellationToken) > 0 ? 1 : 0;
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
        var itemsToProcess = pending;
        if (configuration.UseFirstInLastOut)
        {
            var filtered = new List<QueuedAttendance>();
            foreach (var group in pending
                .GroupBy(x => (x.Attendance.EmployeeNumber,
                    x.Attendance.Timestamp.ToString("yyyy-MM-dd")))
                .OrderBy(x => x.Key.EmployeeNumber)
                .ThenBy(x => x.Key.Item2))
            {
                var ordered = group.OrderBy(x => x.Attendance.Timestamp).ToArray();
                if (ordered.Length == 1)
                {
                    filtered.Add(ordered[0]);
                }
                else
                {
                    filtered.Add(ordered[0]);
                    for (var i = 1; i < ordered.Length - 1; i++)
                        await _queue.MarkSubmittedAsync(ordered[i].Id, cancellationToken);
                    filtered.Add(ordered[^1]);
                }
            }
            itemsToProcess = filtered;
        }

        foreach (var item in itemsToProcess)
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
                    GetLogType(configuration, pending, item));
                if (result.Success)
                {
                    await _queue.MarkSubmittedAsync(item.Id, cancellationToken);
                    progress?.Report(new SyncProgress("ERPNext", item.Attendance.EmployeeNumber,
                        "Sent", sentIndex, pending.Count,
                        result.AlreadyExists ? "ERPNext already contained this checkin" : "Employee Checkin submitted"));
                }
                else
                {
                    if (IsPermanentFailure(result.Error))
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

    private static string GetLogType(
        AppConfiguration configuration,
        IReadOnlyList<QueuedAttendance> pending,
        QueuedAttendance item)
    {
        if (!configuration.UseFirstInLastOut)
            return "IN";
        var date = item.Attendance.Timestamp.ToString("yyyy-MM-dd");
        var group = pending
            .Where(x => x.Attendance.EmployeeNumber == item.Attendance.EmployeeNumber &&
                        x.Attendance.Timestamp.ToString("yyyy-MM-dd") == date)
            .OrderBy(x => x.Attendance.Timestamp)
            .ToArray();
        if (group.Length == 1)
            return "IN";
        return group[0].Id == item.Id
            ? "IN"
            : group[^1].Id == item.Id
                ? "OUT"
                : "IN";
    }
}
