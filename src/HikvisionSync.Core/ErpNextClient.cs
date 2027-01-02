using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HikvisionSync.Core;

public sealed partial class ErpNextClient : IErpNextClient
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
        string expectedFileName,
        int expectedFileSize,
        CancellationToken cancellationToken, string doctype = "Employee Checkin")
    {
        var filters = JsonSerializer.Serialize(new[] {
            new[] { "attached_to_doctype", "=", doctype },
            new[] { "attached_to_name", "=", checkinName }
        });
        var url = "api/resource/File" +
            "?fields=[\"name\",\"file_name\",\"file_url\",\"is_private\",\"file_size\"]" +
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
                        if (IsExactPrivateFile(file, uploadedFileUrl, expectedFileName, expectedFileSize))
                            return new AttachmentUploadResult(true, null);
                    }
                }
                else
                {
                    foreach (var file in data.EnumerateArray())
                        if (IsExactPrivateFile(file, null, expectedFileName, expectedFileSize))
                            return new AttachmentUploadResult(true, null);
                }
            }
        }
        catch (JsonException)
        {
        }
        return new AttachmentUploadResult(
            false,
            "ERPNext upload returned success but no attached File record was found");
    }

    private static bool IsPrivateFile(JsonElement file) =>
        file.TryGetProperty("is_private", out var isPrivate) &&
        (isPrivate.ValueKind == JsonValueKind.True || isPrivate.ValueKind == JsonValueKind.Number && isPrivate.GetInt32() == 1);

    private static bool IsExactPrivateFile(JsonElement file, string? uploadedFileUrl, string expectedName, int expectedSize)
    {
        if (!IsPrivateFile(file) || !file.TryGetProperty("file_size", out var size) ||
            !size.TryGetInt32(out var actualSize) || actualSize != expectedSize) return false;
        if (!string.IsNullOrWhiteSpace(uploadedFileUrl))
            return file.TryGetProperty("file_url", out var url) && url.GetString() == uploadedFileUrl;
        return file.TryGetProperty("file_name", out var name) && name.GetString() == expectedName;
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
            Uri.EscapeDataString(attendanceDeviceId) + "\"]]&limit_page_length=50";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"ERPNext Employee lookup failed: HTTP {(int)response.StatusCode}: {SummarizeErpNextError(errorBody)}",
                null, response.StatusCode);
        }
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() == 0)
            return null;
        if (data.GetArrayLength() > 1)
            throw new InvalidOperationException(
                $"Multiple active ERPNext employees have attendance_device_id '{attendanceDeviceId}'. Resolve the mapping before syncing.");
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
        var duplicateJson = await duplicateResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!duplicateResponse.IsSuccessStatusCode)
            return new ErpNextSubmissionResult(false, false,
                $"ERPNext existing-checkin lookup failed: HTTP {(int)duplicateResponse.StatusCode}: {SummarizeErpNextError(duplicateJson)}");
        try
        {
            using var duplicateDocument = JsonDocument.Parse(duplicateJson);
            if (duplicateDocument.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
            {
                if (data.GetArrayLength() > 1)
                    return new ErpNextSubmissionResult(false, true,
                        "Multiple ERPNext Employee Checkins match this employee and timestamp; refusing an ambiguous attachment.");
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
        catch (JsonException)
        {
            return new ErpNextSubmissionResult(false, false, "ERPNext returned invalid JSON during existing-checkin lookup.");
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
        {
            var existingName = await FindExistingCheckinNameAsync(configuration, employeeName, erpTime, cancellationToken);
            if (string.IsNullOrWhiteSpace(existingName))
                return new ErpNextSubmissionResult(false, true,
                    "ERPNext rejected a duplicate checkin but the existing document name could not be confirmed.");
            var attachmentResult = await AttachPictureAsync(configuration, existingName, attendance, cancellationToken);
            return attachmentResult.Success
                ? new ErpNextSubmissionResult(true, true, null, existingName)
                : new ErpNextSubmissionResult(false, true, attachmentResult.Error, existingName);
        }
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

    public async Task<AttachmentUploadResult> AttachPictureToExistingCheckinAsync(
        ErpNextConfiguration configuration, AttendanceEvent attendance, string employeeName,
        string checkinName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(checkinName))
            return new AttachmentUploadResult(false, "No confirmed ERPNext Employee Checkin name is stored for this event.");
        var url = $"api/resource/Employee%20Checkin/{Uri.EscapeDataString(checkinName)}?fields=[\"name\",\"employee\",\"time\"]";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            return new AttachmentUploadResult(false,
                $"Could not verify existing Employee Checkin '{checkinName}': HTTP {(int)response.StatusCode}: {SummarizeErpNextError(body)}");
        try
        {
            using var document = JsonDocument.Parse(body);
            var expectedTime = FormatErpTime(attendance.Timestamp, configuration.TimeZoneId).Replace('T', ' ');
            var actualTime = document.RootElement.TryGetProperty("data", out var timeData) &&
                             timeData.TryGetProperty("time", out var timeValue)
                ? timeValue.GetString()?.Replace('T', ' ').Trim()
                : null;
            if (!document.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("name", out var name) || name.GetString() != checkinName ||
                !data.TryGetProperty("employee", out var employee) || employee.GetString() != employeeName ||
                string.IsNullOrWhiteSpace(actualTime) || !DateTime.TryParse(actualTime, out var actualDate) ||
                !DateTime.TryParse(expectedTime, out var expectedDate) || actualDate != expectedDate)
                return new AttachmentUploadResult(false,
                    "Stored ERPNext checkin does not match this event's checkin name, employee and timestamp; refusing to attach.");
        }
        catch (JsonException)
        {
            return new AttachmentUploadResult(false, "ERPNext returned invalid JSON while verifying the existing checkin.");
        }
        return await AttachPictureAsync(configuration, checkinName, attendance, cancellationToken);
    }

    private async Task<string?> FindExistingCheckinNameAsync(
        ErpNextConfiguration configuration, string employeeName, string erpTime, CancellationToken cancellationToken)
    {
        var url = "api/resource/Employee%20Checkin?fields=[\"name\"]&filters=[[\"employee\",\"=\",\"" +
                  Uri.EscapeDataString(employeeName) + "\"],[\"time\",\"=\",\"" +
                  Uri.EscapeDataString(erpTime) + "\"]]";
        using var request = CreateRequest(configuration, HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1) return null;
        return data[0].TryGetProperty("name", out var name) ? name.GetString() : null;
    }

    private async Task<AttachmentUploadResult> AttachPictureAsync(
        ErpNextConfiguration configuration,
        string? checkinName,
        AttendanceEvent attendance,
        CancellationToken cancellationToken, string doctype = "Employee Checkin")
    {
        if (attendance.PictureData is not { Length: > 0 } imageBytes)
            return new AttachmentUploadResult(true, null);
        if (string.IsNullOrWhiteSpace(checkinName))
            return new AttachmentUploadResult(
                false,
                "ERPNext Employee Checkin name was not returned");

        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(doctype), "doctype");
        multipart.Add(new StringContent(checkinName), "docname");
        multipart.Add(new StringContent("1"), "is_private");
        multipart.Add(new StringContent("0"), "is_ignored");

        var mimeType = attendance.PictureMimeType ?? (ImageValidator.Validate(attendance.PictureData, out var detected) ? detected : "image/jpeg");
        var extension = mimeType == "image/png" ? "png" : "jpg";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(imageBytes)).ToLowerInvariant()[..16];
        var deviceTag = new string(attendance.DeviceId.Where(char.IsLetterOrDigit).Take(24).ToArray());
        var fileName = $"hikvision-{deviceTag}-{attendance.Timestamp:yyyyMMdd-HHmmss}-{hash}.{extension}";
        var existingAttachment = await VerifyAttachmentAsync(configuration, checkinName, null,
            fileName, imageBytes.Length, cancellationToken, doctype);
        if (existingAttachment.Success) return existingAttachment;
        if (existingAttachment.Error is not "ERPNext upload returned success but no attached File record was found")
            return existingAttachment;
        var fileContent = new ByteArrayContent(imageBytes);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mimeType);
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
            fileName,
            imageBytes.Length,
            cancellationToken, doctype);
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
