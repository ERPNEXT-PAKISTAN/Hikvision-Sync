using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HikvisionSync.Core;

public sealed class ErpNextClient : IErpNextClient
{
    private readonly HttpClient _httpClient;
    private readonly int _timeoutSeconds;

    public ErpNextClient(HttpClient httpClient, int timeoutSeconds = 30)
    {
        _httpClient = httpClient;
        _timeoutSeconds = timeoutSeconds;
        _httpClient.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
    }

    public async Task<bool> PingAsync(ErpNextConfiguration configuration, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(configuration, HttpMethod.Get,
            "api/method/frappe.auth.get_logged_user");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task<string?> GetEmployeeByAttendanceIdAsync(
        ErpNextConfiguration configuration,
        string attendanceDeviceId,
        CancellationToken cancellationToken)
    {
        var url = "api/resource/Employee" +
            "?fields=[\"name\",\"status\"]&filters=[[\"attendance_device_id\",\"=\",\"" +
            Uri.EscapeDataString(attendanceDeviceId) + "\"]]&limit_page_length=1";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() == 0)
            return null;
        var employee = data[0];
        if (employee.TryGetProperty("status", out var status) &&
            !(status.GetString() ?? "").Equals("Active", StringComparison.OrdinalIgnoreCase))
            return null;
        return employee.TryGetProperty("name", out var name) ? name.GetString() : null;
    }

    public async Task<ErpNextSubmissionResult> SubmitEmployeeCheckinAsync(
        ErpNextConfiguration configuration,
        AttendanceEvent attendance,
        string employeeName,
        CancellationToken cancellationToken,
        string? logType = null)
    {
        var erpTime = FormatErpTime(attendance.Timestamp, configuration.TimeZoneId);
        var duplicateUrl = $"api/resource/Employee%20Checkin" +
            $"?filters=[[\"employee\",\"=\",\"{Uri.EscapeDataString(employeeName)}\"]," +
            $"[\"time\",\"=\",\"{Uri.EscapeDataString(erpTime)}\"]]";
        using var duplicateRequest = CreateRequest(configuration, HttpMethod.Get, duplicateUrl);
        using var duplicateResponse = await _httpClient.SendAsync(duplicateRequest, cancellationToken);
        if (duplicateResponse.IsSuccessStatusCode)
        {
            var duplicateJson = await duplicateResponse.Content.ReadAsStringAsync(cancellationToken);
            using var duplicateDocument = JsonDocument.Parse(duplicateJson);
            if (duplicateDocument.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
                return new ErpNextSubmissionResult(true, true, null);
        }

        var payload = new
        {
            employee = employeeName,
            time = erpTime,
            log_type = logType ?? await GetLogTypeAsync(attendance, employeeName, configuration, cancellationToken),
            device_id = attendance.DeviceId,
            latitude = configuration.Latitude,
            longitude = configuration.Longitude
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var request = CreateRequest(configuration, HttpMethod.Post, "api/resource/Employee%20Checkin", content);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode)
            return new ErpNextSubmissionResult(true, false, null);
        if ((int)response.StatusCode == 409 || body.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
            return new ErpNextSubmissionResult(true, true, null);
        var detail = "ERPNext validation or submission failed";
        if (body.Contains("Latitude and longitude values are required", StringComparison.OrdinalIgnoreCase))
            detail = "ERPNext requires latitude and longitude. Enter them on the ERPNext page.";
        else if (body.Contains("distance", StringComparison.OrdinalIgnoreCase))
            detail = "Employee checkin is outside the configured shift location.";
        else
        {
            try
            {
                using var errorDocument = JsonDocument.Parse(body);
                if (errorDocument.RootElement.TryGetProperty("exception", out var exceptionText))
                    detail = exceptionText.GetString()?.Split('\n')[0] ?? detail;
            }
            catch (JsonException)
            {
                detail = body.Length > 180 ? body[..180] : body;
            }
        }
        return new ErpNextSubmissionResult(false, false,
            $"HTTP {(int)response.StatusCode}: {detail}");
    }

    private async Task<string> GetLogTypeAsync(
        AttendanceEvent attendance,
        string employeeName,
        ErpNextConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var localTimestamp = FormatErpTime(attendance.Timestamp, configuration.TimeZoneId);
        if (!DateTime.TryParse(localTimestamp, out var localDateTime))
            return "IN";
        var attendanceOffset = new DateTimeOffset(localDateTime,
            TimeZoneInfo.FindSystemTimeZoneById(configuration.TimeZoneId)
                .GetUtcOffset(localDateTime));
        var shiftDate = PunchGrouping.GetShiftDate(attendanceOffset, configuration.ShiftStartHour);
        var shiftStart = new DateTime(shiftDate.Year, shiftDate.Month, shiftDate.Day,
            configuration.ShiftStartHour, 0, 0);
        var shiftEnd = shiftStart.AddHours(24);

        var url = $"api/resource/Employee%20Checkin" +
            $"?fields=[\"time\",\"log_type\"]&filters=[[\"employee\",\"=\",\"{Uri.EscapeDataString(employeeName)}\"]," +
            $"[\"time\",\">=\",\"{shiftStart:yyyy-MM-dd'T'HH:mm:ss}\"]," +
            $"[\"time\",\"<\",\"{shiftEnd:yyyy-MM-dd'T'HH:mm:ss}\"]]&order_by=time desc&limit_page_length=1";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return "IN";
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
            return "IN";
        if (data.GetArrayLength() == 0)
            return "IN";
        var last = data[0];
        var lastLogType = last.TryGetProperty("log_type", out var logType)
            ? logType.GetString()
            : null;
        return lastLogType?.Equals("IN", StringComparison.OrdinalIgnoreCase) == true
            ? "OUT"
            : lastLogType?.Equals("OUT", StringComparison.OrdinalIgnoreCase) == true
                ? "IN"
                : PunchGrouping.GetAlternatingLogType(data.GetArrayLength());
    }

    private static string FormatErpTime(DateTimeOffset timestamp, string timeZoneId)
    {
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            var local = TimeZoneInfo.ConvertTime(timestamp, zone);
            return local.ToString("yyyy-MM-dd'T'HH:mm:ss");
        }
        catch
        {
            var fallback = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
            var local = TimeZoneInfo.ConvertTime(timestamp, fallback);
            return local.ToString("yyyy-MM-dd'T'HH:mm:ss");
        }
    }

    private static HttpRequestMessage CreateRequest(
        ErpNextConfiguration configuration,
        HttpMethod method,
        string relativeUrl,
        HttpContent? content = null)
    {
        var baseUrl = configuration.BaseUrl.TrimEnd('/');
        var request = new HttpRequestMessage(method, $"{baseUrl}/{relativeUrl}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "token",
            $"{configuration.ApiKey}:{configuration.ApiSecret}");
        if (content is not null)
            request.Content = content;
        return request;
    }
}
