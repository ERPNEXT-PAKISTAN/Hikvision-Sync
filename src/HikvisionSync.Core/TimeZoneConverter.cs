namespace HikvisionSync.Core;

public static class TimeZoneConverter
{
    public static DateTimeOffset ConvertDeviceTime(
        DateTime deviceTime,
        string deviceTimeZoneId,
        string targetTimeZoneId)
    {
        var deviceZone = TimeZoneInfo.FindSystemTimeZoneById(deviceTimeZoneId);
        var targetZone = TimeZoneInfo.FindSystemTimeZoneById(targetTimeZoneId);
        var unspecified = DateTime.SpecifyKind(deviceTime, DateTimeKind.Unspecified);
        var sourceOffset = deviceZone.GetUtcOffset(unspecified);
        var source = new DateTimeOffset(unspecified, sourceOffset);
        return TimeZoneInfo.ConvertTime(source, targetZone);
    }
}
