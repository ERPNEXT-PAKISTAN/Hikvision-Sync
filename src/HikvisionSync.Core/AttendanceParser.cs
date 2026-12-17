using System.Globalization;
using System.Xml.Linq;
using System.Text.Json;

namespace HikvisionSync.Core;

public static class AttendanceParser
{
    public static IReadOnlyList<AttendanceEvent> ParseJson(
        string json,
        string deviceId,
        TimeZoneInfo sourceTimeZone,
        TimeZoneInfo destinationTimeZone)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("AcsEvent", out var acs) ||
            !acs.TryGetProperty("InfoList", out var list))
        {
            return [];
        }

        var results = new List<AttendanceEvent>();
        foreach (var item in list.EnumerateArray())
        {
            var employee = item.TryGetProperty("employeeNoString", out var employeeElement)
                ? employeeElement.GetString()
                : null;
            var timeText = item.TryGetProperty("time", out var timeElement)
                ? timeElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(employee) || string.IsNullOrWhiteSpace(timeText))
                continue;

            if (!TryParseDeviceTime(timeText, out var localTime))
                continue;

            var sourceTime = new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified),
                sourceTimeZone.GetUtcOffset(localTime));
            var utc = sourceTime.ToUniversalTime();
            var destination = TimeZoneInfo.ConvertTime(utc, destinationTimeZone);

            var key = $"{employee}|{destination:yyyy-MM-dd'T'HH:mm:ss}|{deviceId}";
            results.Add(new AttendanceEvent(deviceId, employee, destination, key));
        }
        return results;
    }

    public static bool TryParseDeviceTime(string value, out DateTime dateTime) =>
        DateTime.TryParseExact(value[..Math.Min(value.Length, 19)], "yyyy-MM-dd'T'HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dateTime);

    public static DeviceInfo ParseDeviceInfo(string xml)
    {
        var root = XDocument.Parse(xml).Root;
        string Value(string name) => root?.Descendants().FirstOrDefault(x =>
            x.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        return new DeviceInfo(Value("model"), Value("serialNumber"), Value("firmwareVersion"));
    }
}
