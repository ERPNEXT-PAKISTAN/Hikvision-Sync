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

    private async Task<AttachmentUploadResult> VerifyAttachmentAsync(
        ErpNextConfiguration configuration,
        string checkinName,
        string? uploadedFileUrl,
        CancellationToken cancellationToken)
    {
        var filters = "[[\"attached_to_doctype\",\"=\",\"Employee Checkin\"]," +
            "[\"attached_to_name\",\"=\",\"" +
            Uri.EscapeDataString(checkinName) + "\"]]";
        var url = "api/resource/File" +
            "?fields=[\"name\",\"file_name\",\"file_url\"]" +
            "&filters=" + Uri.EscapeDataString(filters) +
            "&order_by=creation desc&limit_page_length=20";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            return new AttachmentUploadResult(
                false,
                $"Attachment verification failed: HTTP {(int)response.StatusCode}: " +
                SummarizeErpNextError(body));

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0)
            {
                if (!string.IsNullOrWhiteSpace(uploadedFileUrl))
                {
                    foreach (var file in data.EnumerateArray())
                    {
                        if (file.TryGetProperty("file_url", out var fileUrlElement) &&
                            fileUrlElement.GetString() == uploadedFileUrl)
                            return new AttachmentUploadResult(true, null);
                    }
                }
                return new AttachmentUploadResult(true, null);
            }
        }
        catch (JsonException)
        {
        }
        return new AttachmentUploadResult(
            false,
            "ERPNext upload returned success but no attached File record was found");
    }

    private static string? ParseUploadedFileUrl(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("message", out var message))
            {
                if (message.ValueKind == JsonValueKind.Object &&
                    message.TryGetProperty("file_url", out var fileUrl))
                    return fileUrl.GetString();
                if (message.ValueKind == JsonValueKind.String)
                    return message.GetString();
            }
            if (document.RootElement.TryGetProperty("file_url", out var rootFileUrl))
                return rootFileUrl.GetString();
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static string SummarizeErpNextError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "Empty ERPNext response";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("exception", out var exceptionText))
                return exceptionText.GetString()?.Split('\n')[0] ?? "ERPNext error";
            if (document.RootElement.TryGetProperty("_server_messages", out var messages))
                return messages.ToString();
        }
        catch (JsonException)
        {
        }
        return body.Length > 300 ? body[..300] : body;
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

    public async Task<EmployeeShiftInfo?> GetEmployeeShiftAsync(
        ErpNextConfiguration configuration,
        string employeeName,
        DateTimeOffset attendanceTime,
        CancellationToken cancellationToken)
    {
        if (!configuration.UseErpNextShiftAssignments)
            return null;

        var attendanceDate = FormatErpTime(attendanceTime, configuration.TimeZoneId)[..10];
        var filters = "[[\"employee\",\"=\",\"" + Uri.EscapeDataString(employeeName) + "\"]," +
            "[\"start_date\",\"<=\",\"" + attendanceDate + "\"]," +
            "[\"status\",\"=\",\"Active\"]]";
        var url = "api/resource/Shift%20Assignment" +
            "?fields=[\"name\",\"shift_type\",\"start_date\",\"end_date\"]" +
            "&filters=" + Uri.EscapeDataString(filters) +
            "&limit_page_length=100&order_by=start_date desc";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var assignment in data.EnumerateArray())
        {
            if (assignment.TryGetProperty("end_date", out var endDateElement) &&
                endDateElement.ValueKind == JsonValueKind.String)
            {
                var assignmentEndText = endDateElement.GetString();
                if (!string.IsNullOrWhiteSpace(assignmentEndText) &&
                    DateTime.TryParse(assignmentEndText, out var endDate) &&
                    DateTime.Parse(attendanceDate).Date > endDate.Date)
                    continue;
            }

            if (!assignment.TryGetProperty("shift_type", out var shiftElement))
                continue;
            var shiftName = shiftElement.GetString();
            if (string.IsNullOrWhiteSpace(shiftName))
                continue;

            var escapedName = Uri.EscapeDataString(shiftName);
            var shiftUrl = "api/resource/Shift%20Type/" + escapedName +
                "?fields=[\"name\",\"start_time\",\"end_time\"]";
            using var shiftRequest = CreateRequest(configuration, HttpMethod.Get, shiftUrl);
            using var shiftResponse = await _httpClient.SendAsync(shiftRequest, cancellationToken);
            if (!shiftResponse.IsSuccessStatusCode)
                continue;
            var shiftJson = await shiftResponse.Content.ReadAsStringAsync(cancellationToken);
            using var shiftDocument = JsonDocument.Parse(shiftJson);
            if (!shiftDocument.RootElement.TryGetProperty("data", out var shiftData))
                continue;

            var startText = shiftData.TryGetProperty("start_time", out var startElement)
                ? startElement.GetString()
                : null;
            var endText = shiftData.TryGetProperty("end_time", out var endElement)
                ? endElement.GetString()
                : null;
            if (!TryParseTimeSpan(startText, out var startTime) ||
                !TryParseTimeSpan(endText, out var endTime))
                continue;

            return new EmployeeShiftInfo(
                shiftName,
                startTime,
                endTime,
                endTime <= startTime);
        }
        return null;
    }

    private static bool TryParseTimeSpan(string? value, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (TimeSpan.TryParse(value, out time))
            return true;
        var parts = value.Split(':');
        return parts.Length >= 2 &&
            int.TryParse(parts[0], out var hours) &&
            int.TryParse(parts[1], out var minutes) &&
            hours >= 0 && hours <= 23 && minutes >= 0 && minutes <= 59 &&
            (time = new TimeSpan(hours, minutes, 0)) != default;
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
            $"?fields=[\"name\"]&filters=[[\"employee\",\"=\",\"{Uri.EscapeDataString(employeeName)}\"]," +
            $"[\"time\",\"=\",\"{Uri.EscapeDataString(erpTime)}\"]]";
        using var duplicateRequest = CreateRequest(configuration, HttpMethod.Get, duplicateUrl);
        using var duplicateResponse = await _httpClient.SendAsync(duplicateRequest, cancellationToken);
        if (duplicateResponse.IsSuccessStatusCode)
        {
            var duplicateJson = await duplicateResponse.Content.ReadAsStringAsync(cancellationToken);
            using var duplicateDocument = JsonDocument.Parse(duplicateJson);
            if (duplicateDocument.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
            {
                var checkinName = data[0].TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString()
                    : null;
                var attachmentResult = await AttachPictureAsync(
                    configuration,
                    checkinName,
                    attendance,
                    cancellationToken);
                if (!attachmentResult.Success)
                    return new ErpNextSubmissionResult(
                        false,
                        true,
                        $"Employee Checkin exists but picture attachment failed: {attachmentResult.Error}",
                        checkinName);
                return new ErpNextSubmissionResult(true, true, null, checkinName);
            }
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
        {
            string? checkinName = null;
            try
            {
                using var createdDocument = JsonDocument.Parse(body);
                if (createdDocument.RootElement.TryGetProperty("data", out var createdData) &&
                    createdData.TryGetProperty("name", out var createdName))
                    checkinName = createdName.GetString();
            }
            catch (JsonException)
            {
            }
            var attachmentResult = await AttachPictureAsync(
                configuration,
                checkinName,
                attendance,
                cancellationToken);
            if (!attachmentResult.Success)
                return new ErpNextSubmissionResult(
                    false,
                    false,
                    $"Employee Checkin was created but picture attachment failed: {attachmentResult.Error}",
                    checkinName);
            return new ErpNextSubmissionResult(true, false, null, checkinName);
        }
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

    private async Task<AttachmentUploadResult> AttachPictureAsync(
        ErpNextConfiguration configuration,
        string? checkinName,
        AttendanceEvent attendance,
        CancellationToken cancellationToken)
    {
        if (attendance.PictureData is not { Length: > 0 })
            return new AttachmentUploadResult(true, null);
        if (string.IsNullOrWhiteSpace(checkinName))
            return new AttachmentUploadResult(
                false,
                "ERPNext Employee Checkin name was not returned");

        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent("Employee Checkin"), "doctype");
        multipart.Add(new StringContent(checkinName), "docname");
        multipart.Add(new StringContent("0"), "is_private");
        multipart.Add(new StringContent("0"), "is_ignored");

        var fileName = $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.jpg";
        var fileContent = new ByteArrayContent(attendance.PictureData);
        fileContent.Headers.ContentType =
            new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        multipart.Add(fileContent, "file", fileName);

        var baseUrl = configuration.BaseUrl.TrimEnd('/');
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUrl}/api/method/upload_file")
        {
            Content = multipart
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "token",
            $"{configuration.ApiKey}:{configuration.ApiSecret}");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            return new AttachmentUploadResult(
                false,
                $"HTTP {(int)response.StatusCode}: {SummarizeErpNextError(body)}");

        var fileUrl = ParseUploadedFileUrl(body);
        return await VerifyAttachmentAsync(
            configuration,
            checkinName,
            fileUrl,
            cancellationToken);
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
        DateTime shiftStart;
        DateTime shiftEnd;

        var employeeShift = await GetEmployeeShiftAsync(
            configuration,
            employeeName,
            attendanceOffset,
            cancellationToken);
        if (employeeShift is not null)
        {
            var localDate = attendanceOffset.Date;
            if (employeeShift.IsNightShift)
            {
                var shiftStartDate = localDate;
                if (localDateTime.TimeOfDay < employeeShift.StartTime)
                    shiftStartDate = localDate.AddDays(-1);
                shiftStart = shiftStartDate.Add(employeeShift.StartTime);
                shiftEnd = shiftStartDate.Add(employeeShift.EndTime).AddDays(1);
            }
            else
            {
                shiftStart = localDate.Add(employeeShift.StartTime);
                shiftEnd = localDate.Add(employeeShift.EndTime);
                if (shiftEnd <= shiftStart)
                    shiftEnd = shiftEnd.AddDays(1);
            }
        }
        else
        {
            var fallbackStart = configuration.FallbackShiftStartTime;
            var fallbackEnd = configuration.FallbackShiftEndTime;
            var shiftDate = PunchGrouping.GetShiftDate(attendanceOffset, (int)fallbackStart.TotalHours);
            shiftStart = new DateTime(shiftDate.Year, shiftDate.Month, shiftDate.Day)
                .Add(fallbackStart);
            shiftEnd = new DateTime(shiftDate.Year, shiftDate.Month, shiftDate.Day)
                .Add(fallbackEnd);
            if (shiftEnd <= shiftStart)
                shiftEnd = shiftEnd.AddDays(1);
        }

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
