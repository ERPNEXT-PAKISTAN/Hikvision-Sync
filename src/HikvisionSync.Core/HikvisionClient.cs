using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HikvisionSync.Core;

public sealed class HikvisionClient : IHikvisionClient
{
    private readonly TimeZoneInfo _destinationTimeZone;
    private readonly TimeZoneInfo _sourceTimeZone;
    private readonly int _timeoutSeconds;
    private readonly IHttpClientFactory _httpClientFactory;

    public HikvisionClient(IHttpClientFactory httpClientFactory, TimeZoneInfo destinationTimeZone, int timeoutSeconds = 30,
        TimeZoneInfo? sourceTimeZone = null)
    {
        _httpClientFactory = httpClientFactory;
        _destinationTimeZone = destinationTimeZone;
        _sourceTimeZone = sourceTimeZone ?? TimeZoneInfo.Local;
        _timeoutSeconds = timeoutSeconds;
    }

    public async Task<DeviceInfo> GetDeviceInfoAsync(DeviceConfiguration device, CancellationToken cancellationToken)
    {
        using var http = CreateClient(device);
        var response = await http.GetAsync($"{GetScheme(device.Host)}://{NormalizeHost(device.Host)}/ISAPI/System/deviceInfo", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new HttpRequestException("Authentication failed: check the Hikvision username and password.", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Device returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).", null, response.StatusCode);
        response.EnsureSuccessStatusCode();
        return AttendanceParser.ParseDeviceInfo(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<AttendanceEvent>> GetAttendanceAsync(
        DeviceConfiguration device,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken)
    {
        using var http = CreateClient(device);
        var all = new List<AttendanceEvent>();
        var position = 0;
        const int pageSize = 30;
        var deviceZone = ResolveTimeZone(device.TimeZoneId);
        var localStart = TimeZoneInfo.ConvertTime(start, deviceZone);
        var localEnd = TimeZoneInfo.ConvertTime(end, deviceZone);
        var startOffset = deviceZone.GetUtcOffset(localStart.DateTime);
        var endOffset = deviceZone.GetUtcOffset(localEnd.DateTime);
        var startText = $"{localStart:yyyy-MM-dd'T'HH:mm:ss}{FormatOffset(startOffset)}";
        var endText = $"{localEnd:yyyy-MM-dd'T'HH:mm:ss}{FormatOffset(endOffset)}";

        while (true)
        {
            var payload = new
            {
                AcsEventCond = new
                {
                    searchID = Guid.NewGuid().ToString("N")[..12],
                    searchResultPosition = position,
                    maxResults = pageSize,
                    major = 5,
                    minor = 75,
                    startTime = startText,
                    endTime = endText
                }
            };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(
                $"{GetScheme(device.Host)}://{NormalizeHost(device.Host)}/ISAPI/AccessControl/AcsEvent?format=json",
                content,
                cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var page = AttendanceParser.ParseJson(json, device.Host, deviceZone, _destinationTimeZone);
            all.AddRange(page);
            if (page.Count < pageSize)
                break;
            position += page.Count;
        }
        return all;
    }

    public async Task<byte[]?> GetEventPictureAsync(
        DeviceConfiguration device,
        AttendanceEvent attendance,
        CancellationToken cancellationToken)
    {
        if (attendance.PictureData is { Length: > 0 })
            return attendance.PictureData;
        using var http = CreateClient(device);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(attendance.PictureUrl))
            candidates.Add(attendance.PictureUrl);
        candidates.Add("/ISAPI/Intelligent/analysis/picture");
        candidates.Add("/ISAPI/Streaming/channels/101/picture");

        foreach (var candidate in candidates.Distinct())
        {
            var url = candidate;
            if (url.StartsWith("/"))
                url = $"{GetScheme(device.Host)}://{NormalizeHost(device.Host)}{url}";
            try
            {
                using var response = await http.GetAsync(url, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    continue;
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length > 0)
                    return bytes;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }
        }
        return null;
    }

    private HttpClient CreateClient(DeviceConfiguration device)
    {
        var handler = new DigestAuthenticationHandler(device.Username, device.Password)
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        var client = new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(_timeoutSeconds);
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private static string NormalizeHost(string host) =>
        host.Trim().Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/');

    private static string GetScheme(string host) =>
        host.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "https" : "http";

    private static TimeZoneInfo ResolveTimeZone(string timeZoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
        }
    }

    private static string FormatOffset(TimeSpan offset)
    {
        var sign = offset >= TimeSpan.Zero ? "+" : "-";
        var absolute = offset.Duration();
        return $"{sign}{absolute.Hours:00}:{absolute.Minutes:00}";
    }
}
