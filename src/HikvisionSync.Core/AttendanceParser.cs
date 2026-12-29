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
            var pictureUrl = GetFirstString(item,
                "pictureURL", "pictureUrl", "picUrl", "capturePictureURL");
            var pictureData = GetFirstBytes(item,
                "pictureData", "picData", "imageData", "picture");
            results.Add(new AttendanceEvent(
                deviceId,
                employee,
                destination,
                key,
                pictureUrl,
                pictureData));
        }
        return results;
    }

    private static string? GetFirstString(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private static byte[]? GetFirstBytes(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (!item.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.String)
            {
                try { return Convert.FromBase64String(value.GetString() ?? ""); }
                catch (FormatException) { }
            }
        }
        return null;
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
