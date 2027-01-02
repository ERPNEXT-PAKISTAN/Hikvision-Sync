namespace HikvisionSync.Core;

public sealed class AppConfiguration
{
    public List<DeviceConfiguration> Devices { get; set; } = [];
    public ErpNextConfiguration ErpNext { get; set; } = new();
    public int SyncIntervalMinutes { get; set; } = 15;
    public int LookbackDays { get; set; } = 3;
    public int ApiTimeoutSeconds { get; set; } = 30;
    public string TimeZoneId { get; set; } = "Asia/Karachi";
    public DateTime? SyncFromDate { get; set; }
    public DateTime? SyncToDate { get; set; }
    public bool UseFirstInLastOut { get; set; } = true;
    public bool CaptureEventPictures { get; set; } = true;
}

public sealed class DeviceConfiguration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string TimeZoneId { get; set; } = "Asia/Karachi";
    public PictureRetrievalMethod PictureRetrievalMethod { get; set; } = PictureRetrievalMethod.Automatic;
    public int SdkPort { get; set; } = 8000;
    public string TrustedHttpsCertificateSha256 { get; set; } = "";
}

public enum PictureRetrievalMethod
{
    Automatic,
    IsapiDirect,
    IsapiSharedSession,
    HcNetSdk,
    Disabled
}

public sealed class ErpNextConfiguration
{
    public string MachineUnknownSite { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public bool UseAutomaticGeolocation { get; set; } = true;
    public string TimeZoneId { get; set; } = "Asia/Karachi";
    public int ShiftStartHour { get; set; } = 6;
    public bool UseErpNextShiftAssignments { get; set; } = true;
    public TimeSpan FallbackShiftStartTime { get; set; } = new(6, 0, 0);
    public TimeSpan FallbackShiftEndTime { get; set; } = new(18, 0, 0);
}

public sealed record AttendanceEvent(
    string DeviceId,
    string EmployeeNumber,
    DateTimeOffset Timestamp,
    string SourceRecordKey,
    string? PictureUrl = null,
    byte[]? PictureData = null,
    long? EventSerialNumber = null,
    string? EmployeeName = null,
    string? VerificationMode = null,
    int? MajorEventCode = null,
    int? MinorEventCode = null,
    int? DoorNumber = null,
    int? PicturesNumber = null,
    string? PictureMimeType = null,
    string? PictureFileName = null,
    string? AttendanceStatus = null,
    DateTimeOffset? DeviceTimestamp = null);

public sealed record SyncResult(int Retrieved, int Queued, int Submitted, int Failed, int PictureFailures = 0);

public static class ExceptionSummary
{
    public static string Describe(Exception exception)
    {
        var parts = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            parts.Add($"{current.GetType().Name}: {current.Message}");
        return string.Join(" -> ", parts);
    }
}

public sealed record SyncProgress(
    string Side,
    string Target,
    string State,
    int Current,
    int Total,
    string? Detail = null);

public sealed record EmployeeShiftInfo(
    string ShiftName,
    TimeSpan StartTime,
    TimeSpan EndTime,
    bool IsNightShift);

public sealed record AttendanceRecordStatus(
    long Id,
    string EmployeeNumber,
    string TimestampUtc,
    string DeviceId,
    string QueueStatus,
    bool PictureReceived,
    bool CheckinSent,
    bool AttachmentSent,
    string? ERPNextCheckinName,
    string? Error,
    string PictureStatus = "Not Requested",
    string? PictureError = null,
    string AttachmentStatus = "Not Required",
    string? AttachmentError = null, string UnknownTransfer = "", string MachinePerson = "", string Serial = "", bool UnknownImage = false);

public sealed record AttachmentUploadResult(bool Success, string? Error);
