using System.Net.Http;

namespace HikvisionSync.Core;

public interface IHikvisionClient
{
    Task<DeviceInfo> GetDeviceInfoAsync(DeviceConfiguration device, CancellationToken cancellationToken);
    Task<IReadOnlyList<AttendanceEvent>> GetAttendanceAsync(
        DeviceConfiguration device,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken);
    Task<byte[]?> GetEventPictureAsync(
        DeviceConfiguration device,
        AttendanceEvent attendance,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<AttendanceEvent>> GetAttendanceBySerialAsync(
        DeviceConfiguration device, long serialNumber, CancellationToken cancellationToken);
    Task GetAttendancePagesAsync(DeviceConfiguration device, DateTimeOffset start, DateTimeOffset end,
        Func<IReadOnlyList<AttendanceEvent>, CancellationToken, Task> onPage,
        CancellationToken cancellationToken);
}

public interface IErpNextClient
{
    Task<bool> PingAsync(ErpNextConfiguration configuration, CancellationToken cancellationToken);
    Task<string?> GetEmployeeByAttendanceIdAsync(
        ErpNextConfiguration configuration,
        string attendanceDeviceId,
        CancellationToken cancellationToken);
    Task<EmployeeShiftInfo?> GetEmployeeShiftAsync(
        ErpNextConfiguration configuration,
        string employeeName,
        DateTimeOffset attendanceTime,
        CancellationToken cancellationToken);
    Task<ErpNextSubmissionResult> SubmitEmployeeCheckinAsync(
        ErpNextConfiguration configuration,
        AttendanceEvent attendance,
        string employeeName,
        CancellationToken cancellationToken,
        string? logType = null);
    Task<AttachmentUploadResult> AttachPictureToExistingCheckinAsync(
        ErpNextConfiguration configuration, AttendanceEvent attendance, string employeeName,
        string checkinName, CancellationToken cancellationToken);
}

public interface IAttendanceQueue
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<long> EnqueueAsync(AttendanceEvent attendance, CancellationToken cancellationToken);
    Task<IReadOnlyList<PictureRetry>> GetPictureRetriesAsync(int maxCount, CancellationToken cancellationToken);
    Task<byte[]?> GetPictureDataAsync(long queueId, CancellationToken cancellationToken);
    Task SavePictureAsync(long queueId, byte[] bytes, string mimeType, string fileName, CancellationToken cancellationToken);
    Task MarkPictureAttemptAsync(long queueId, string? error, CancellationToken cancellationToken);
    Task RetryFailedPicturesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<QueuedAttendance>> GetPendingAsync(int maxCount, CancellationToken cancellationToken);
    Task<QueuedAttendance?> GetByIdAsync(long queueId, CancellationToken cancellationToken);
    Task MarkSubmittedAsync(long queueId, CancellationToken cancellationToken);
    Task MarkCheckinAndAttachmentAsync(
        long queueId,
        string? checkinName,
        bool attachmentSent,
        CancellationToken cancellationToken,
        string? attachmentError = null);
    Task MarkFailedAsync(long queueId, string error, CancellationToken cancellationToken);
    Task MarkBlockedAsync(long queueId, string error, CancellationToken cancellationToken);
    Task RetryFailedAsync(CancellationToken cancellationToken);
    Task<int> CountPendingAsync(CancellationToken cancellationToken);
    Task<int> CountBlockedAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AttendanceRecordStatus>> GetRecordStatusesAsync(
        int maxCount,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<QueueFailure>> GetRecentFailuresAsync(int maxCount, CancellationToken cancellationToken);
    Task<DateTimeOffset?> GetDeviceCursorAsync(string deviceId, CancellationToken cancellationToken);
    Task SetDeviceCursorAsync(string deviceId, DateTimeOffset cursor, CancellationToken cancellationToken);
}

public interface ICredentialStore
{
    Task<string> ProtectAsync(string plaintext);
    Task<string> UnprotectAsync(string protectedText);
}

public interface IWindowsStartup
{
    bool IsEnabled();
    void SetEnabled(bool enabled);
}

public sealed record DeviceInfo(string Model, string SerialNumber, string Firmware);
public sealed record QueuedAttendance(long Id, AttendanceEvent Attendance, int AttemptCount,
    string? ERPNextCheckinName = null, bool CheckinSent = false, bool AttachmentSent = false);
public sealed record PictureRetry(long Id, AttendanceEvent Attendance, int AttemptCount);
public sealed record ErpNextSubmissionResult(
    bool Success,
    bool AlreadyExists,
    string? Error,
    string? CheckinName = null);
public sealed record QueueFailure(long Id, string EmployeeNumber, string TimestampUtc,
    string DeviceId, int AttemptCount, string Status, string? Error);
