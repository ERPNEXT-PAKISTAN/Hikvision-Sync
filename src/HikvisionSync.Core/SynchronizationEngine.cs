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
        DateTimeOffset? to = null)
    {
        await _queue.InitializeAsync(cancellationToken);
        var retrieved = 0;
        var queued = 0;

        var start = from ?? DateTimeOffset.UtcNow.AddDays(-configuration.LookbackDays);
        var end = to ?? DateTimeOffset.UtcNow;

        foreach (var device in configuration.Devices.Where(x => x.Enabled))
        {
            try
            {
                var events = await _hikvision.GetAttendanceAsync(device, start, end, cancellationToken);
                retrieved += events.Count;
                foreach (var attendance in events)
                    queued += await _queue.EnqueueAsync(attendance, cancellationToken) > 0 ? 1 : 0;
            }
            catch (Exception)
            {
            }
        }

        var submitted = 0;
        var failed = 0;
        foreach (var item in await _queue.GetPendingAsync(500, cancellationToken))
        {
            try
            {
                var employee = await _erpNext.GetEmployeeByAttendanceIdAsync(
                    configuration.ErpNext,
                    item.Attendance.EmployeeNumber,
                    cancellationToken);
                if (employee is null)
                {
                    await _queue.MarkFailedAsync(item.Id,
                        $"No active ERPNext employee has attendance_device_id '{item.Attendance.EmployeeNumber}'",
                        cancellationToken);
                    failed++;
                    continue;
                }

                var result = await _erpNext.SubmitEmployeeCheckinAsync(
                    configuration.ErpNext,
                    item.Attendance,
                    employee,
                    cancellationToken);
                if (result.Success)
                    await _queue.MarkSubmittedAsync(item.Id, cancellationToken);
                else
                {
                    await _queue.MarkFailedAsync(item.Id, result.Error ?? "ERPNext submission failed", cancellationToken);
                    failed++;
                    continue;
                }
                submitted++;
            }
            catch (Exception exception)
            {
                await _queue.MarkFailedAsync(item.Id, exception.Message, cancellationToken);
                failed++;
            }
        }

        return new SyncResult(retrieved, queued, submitted, failed);
    }
}
