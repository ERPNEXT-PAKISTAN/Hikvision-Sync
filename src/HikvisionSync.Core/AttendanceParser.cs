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

            if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces, out var timestamp))
                continue;
            // Timestamp without an offset is interpreted in the configured device zone.
            if (!HasExplicitOffset(timeText))
                timestamp = new DateTimeOffset(DateTime.SpecifyKind(timestamp.DateTime, DateTimeKind.Unspecified),
                    sourceTimeZone.GetUtcOffset(timestamp.DateTime));
            var destination = TimeZoneInfo.ConvertTime(timestamp, destinationTimeZone);
            var serial = GetLong(item, "serialNo");
            // Keep the established key format so upgrades match queue rows created by 2.6.0.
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
                pictureData,
                serial,
                GetFirstString(item, "name"),
                GetFirstString(item, "currentVerifyMode"),
                GetInt(item, "major"),
                GetInt(item, "minor"),
                GetInt(item, "doorNo"),
                GetInt(item, "picturesNumber"),
                pictureData is null ? null : DetectMimeType(pictureData),
                pictureData is null ? null : DetectMimeType(pictureData) == "image/png" ? "attendance.png" : "attendance.jpg",
                GetFirstString(item, "attendanceStatus"),
                timestamp));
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
                try
                {
                    var encoded = value.GetString() ?? "";
                    if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        encoded = encoded[(encoded.IndexOf(',') + 1)..];
                    var decoded = Convert.FromBase64String(encoded);
                    if (ImageValidator.Validate(decoded, out _)) return decoded;
                }
                catch (FormatException) { }
            }
        }
        return null;
    }

    public static bool TryParseDeviceTime(string value, out DateTime dateTime) =>
        DateTime.TryParseExact(value[..Math.Min(value.Length, 19)], "yyyy-MM-dd'T'HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dateTime);

    private static bool HasExplicitOffset(string value) =>
        value.EndsWith('Z') || value.Length > 19 && (value[^6] == '+' || value[^6] == '-');

    private static long? GetLong(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;

    private static int? GetInt(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static string DetectMimeType(byte[] bytes) => ImageValidator.Validate(bytes, out var type) ? type : "application/octet-stream";

    public static DeviceInfo ParseDeviceInfo(string xml)
    {
        var root = XDocument.Parse(xml).Root;
        string Value(string name) => root?.Descendants().FirstOrDefault(x =>
            x.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        return new DeviceInfo(Value("model"), Value("serialNumber"), Value("firmwareVersion"));
    }
}
