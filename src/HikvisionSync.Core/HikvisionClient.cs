using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HikvisionSync.Core;

public sealed class HikvisionClient : IHikvisionClient
{
    private readonly TimeZoneInfo _destinationTimeZone;
    private readonly TimeZoneInfo _sourceTimeZone;
    private readonly int _timeoutSeconds;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Func<DeviceConfiguration, HttpMessageHandler>? _handlerFactory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, HttpClient> _sessions = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _certificateRejections = new();

    public HikvisionClient(IHttpClientFactory httpClientFactory, TimeZoneInfo destinationTimeZone, int timeoutSeconds = 30,
        TimeZoneInfo? sourceTimeZone = null,
        Func<DeviceConfiguration, HttpMessageHandler>? handlerFactory = null)
    {
        _httpClientFactory = httpClientFactory;
        _destinationTimeZone = destinationTimeZone;
        _sourceTimeZone = sourceTimeZone ?? TimeZoneInfo.Local;
        _timeoutSeconds = timeoutSeconds;
        _handlerFactory = handlerFactory;
    }

    public async Task<DeviceInfo> GetDeviceInfoAsync(DeviceConfiguration device, CancellationToken cancellationToken)
    {
        var http = GetSession(device);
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
        var all = new List<AttendanceEvent>();
        await GetAttendancePagesAsync(device, start, end, (page, _) => { all.AddRange(page); return Task.CompletedTask; }, cancellationToken);
        return all;
    }

    public async Task GetAttendancePagesAsync(DeviceConfiguration device, DateTimeOffset start, DateTimeOffset end,
        Func<IReadOnlyList<AttendanceEvent>, CancellationToken, Task> onPage, CancellationToken cancellationToken)
    {
        var http = GetSession(device);
        var position = 0;
        const int pageSize = 30;
        var searchId = Guid.NewGuid().ToString("N");
        var totalMatches = int.MaxValue;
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
                    searchID = searchId,
                    searchResultPosition = position,
                    maxResults = pageSize,
                    major = 5,
                    minor = 75,
                    picEnable = true,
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
            using var pageDocument = JsonDocument.Parse(json);
            if (pageDocument.RootElement.TryGetProperty("AcsEvent", out var pageRoot) &&
                pageRoot.TryGetProperty("totalMatches", out var total) && total.TryGetInt32(out var count))
                totalMatches = count;
            var page = AttendanceParser.ParseJson(json, device.Host, deviceZone, _destinationTimeZone);
            if (page.Count > 0)
                await onPage(page, cancellationToken);
            if (page.Count == 0 || position + page.Count >= totalMatches || page.Count < pageSize)
                break;
            position += page.Count;
        }
    }

    public async Task<IReadOnlyList<AttendanceEvent>> GetAttendanceBySerialAsync(
        DeviceConfiguration device, long serialNumber, CancellationToken cancellationToken)
    {
        var http = GetSession(device);
        var payload = new { AcsEventCond = new { searchID = Guid.NewGuid().ToString("N"), searchResultPosition = 0,
            maxResults = 30, major = 5, minor = 75, picEnable = true, beginSerialNo = serialNumber, endSerialNo = serialNumber } };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"{GetScheme(device.Host)}://{NormalizeHost(device.Host)}/ISAPI/AccessControl/AcsEvent?format=json", content, cancellationToken);
        response.EnsureSuccessStatusCode();
        return AttendanceParser.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken), device.Host,
            ResolveTimeZone(device.TimeZoneId), _destinationTimeZone);
    }

    public async Task<byte[]?> GetEventPictureAsync(
        DeviceConfiguration device,
        AttendanceEvent attendance,
        CancellationToken cancellationToken)
    {
        if (attendance.PictureData is { Length: > 0 } embedded)
        {
            if (ImageValidator.Validate(embedded, out _)) return embedded;
            throw new InvalidDataException("Embedded Hikvision event picture is not a complete supported image.");
        }
        if (string.IsNullOrWhiteSpace(attendance.PictureUrl)) return null;
        if (device.PictureRetrievalMethod == PictureRetrievalMethod.HcNetSdk)
            throw new NotSupportedException("HCNetSDK picture retrieval needs the official HCNetSDK runtime; no vendor DLL is shipped with this application.");
        if (device.PictureRetrievalMethod == PictureRetrievalMethod.Disabled) return null;
        using var directClient = device.PictureRetrievalMethod == PictureRetrievalMethod.IsapiDirect
            ? CreateClient(device) : null;
        var http = directClient ?? GetSession(device);
        var baseUri = new Uri($"{GetScheme(device.Host)}://{NormalizeHost(device.Host)}/");
        if (!Uri.TryCreate(baseUri, attendance.PictureUrl, out var pictureUri) ||
            !string.Equals(pictureUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            (pictureUri.Scheme != baseUri.Scheme && !(baseUri.Scheme == Uri.UriSchemeHttps && pictureUri.Scheme == Uri.UriSchemeHttp)))
            throw new HttpRequestException("The Hikvision picture URL does not belong to the configured device.");
        if (baseUri.Scheme == Uri.UriSchemeHttps && pictureUri.Scheme == Uri.UriSchemeHttp)
            pictureUri = new UriBuilder(pictureUri) { Scheme = Uri.UriSchemeHttps, Port = baseUri.IsDefaultPort ? -1 : baseUri.Port }.Uri;
        if (pictureUri.Port != baseUri.Port)
            throw new HttpRequestException("The Hikvision picture URL does not use the configured device port.");
        async Task<HttpResponseMessage> GetPictureResponseAsync(Uri uri)
        {
            for (var attempt = 0; ; attempt++)
            {
                _certificateRejections.TryRemove(device.Id, out _);
                HttpResponseMessage response;
                try { response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
                catch (HttpRequestException exception) when (_certificateRejections.TryRemove(device.Id, out var reason))
                {
                    throw new HttpRequestException($"HTTPS certificate rejected for {uri.Authority}: {reason}", exception, exception.StatusCode);
                }

                // Hikvision can briefly return 503 while its event-picture service is busy.
                // Retry only transient overload/rate-limit responses, and keep the attempts bounded.
                if (attempt >= 3 || response.StatusCode is not (HttpStatusCode.ServiceUnavailable or
                        HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or (HttpStatusCode)429))
                    return response;

                var delay = GetPictureRetryDelay(response, attempt);
                response.Dispose();
                await Task.Delay(delay, cancellationToken);
            }
        }

        var response = await GetPictureResponseAsync(pictureUri);
        // Some devices advertise a plain HTTP picture URL while serving the same event image only
        // through their HTTPS web session. Retry the exact path on HTTPS with normal TLS validation.
        if (response.StatusCode == HttpStatusCode.NotFound && pictureUri.Scheme == Uri.UriSchemeHttp)
        {
            response.Dispose();
            var secureUri = new UriBuilder(pictureUri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
            response = await GetPictureResponseAsync(secureUri);
        }
        using (response)
        {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Hikvision event picture returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).", null, response.StatusCode);
        if (response.Content.Headers.ContentLength is > ImageValidator.MaximumBytes)
            throw new HttpRequestException("Hikvision event picture exceeds the 10 MB image limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > ImageValidator.MaximumBytes)
                throw new HttpRequestException("Hikvision event picture exceeds the 10 MB image limit.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        if (!ImageValidator.Validate(bytes, out var actualMime))
            throw new InvalidDataException("Hikvision returned data that is not a complete supported JPEG or PNG image.");
        var declared = response.Content.Headers.ContentType?.MediaType;
        if (declared is not null && !string.Equals(declared, actualMime, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Hikvision picture content type '{declared}' does not match {actualMime} data.");
        return bytes;
        }
    }

    private static TimeSpan GetPictureRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        var requestedDelay = retryAfter?.Delta ?? (retryAfter?.Date is { } retryDate
            ? retryDate - DateTimeOffset.UtcNow
            : TimeSpan.FromSeconds(1 << attempt));
        return TimeSpan.FromSeconds(Math.Clamp(requestedDelay.TotalSeconds, 0.25, 10));
    }

    private HttpClient CreateClient(DeviceConfiguration device)
    {
        var handler = _handlerFactory?.Invoke(device) ?? new DigestAuthenticationHandler(device.Username, device.Password)
        { AllowAutoRedirect = false, UseCookies = true, CookieContainer = new CookieContainer() };
        if (handler is HttpClientHandler clientHandler)
            clientHandler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
            {
                var reason = HikvisionCertificateTrust.GetDevicePinRejectionReason(certificate, chain, errors,
                    device.TrustedHttpsCertificateSha256, DateTime.UtcNow);
                if (reason is null)
                {
                    _certificateRejections.TryRemove(device.Id, out var ignoredRejection);
                    return true;
                }
                _certificateRejections[device.Id] = reason;
                return false;
            };
        // Some terminals return 404 for stored JPEGs unless Accept-Encoding is advertised.
        if (handler is HttpClientHandler transport)
            transport.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        var client = new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(_timeoutSeconds);
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    private HttpClient GetSession(DeviceConfiguration device) => _sessions.GetOrAdd(device.Id, _ => CreateClient(device));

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
