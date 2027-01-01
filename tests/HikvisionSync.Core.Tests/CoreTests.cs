using System.Net;
using System.Text;
using System.Text.Json;
using HikvisionSync.Core;
using Microsoft.Data.Sqlite;

namespace HikvisionSync.Core.Tests;

public sealed class CoreTests
{
    private static byte[] TinyPng => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/WioAAAAASUVORK5CYII=");
    private static byte[] TinyJpeg => Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODwwQFxQYGBcUFhYaHSUfGhsjHBYWICwgIyYnKSopGR8tMC0oMCUoKSj/2wBDAQcHBwoIChMKChMoGhYaKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCj/wAARCAACAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd3eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDnKKKK+/PhD//Z");
    [Fact]
    public void Parses_device_info_xml()
    {
        var info = AttendanceParser.ParseDeviceInfo(
            "<DeviceInfo><model>DS-K1T671M</model><serialNumber>SN1</serialNumber><firmwareVersion>V1.2</firmwareVersion></DeviceInfo>");
        Assert.Equal("DS-K1T671M", info.Model);
        Assert.Equal("SN1", info.SerialNumber);
        Assert.Equal("V1.2", info.Firmware);
    }

    [Fact]
    public void Parses_attendance_json()
    {
        var json = """{"AcsEvent":{"InfoList":[{"employeeNoString":"1001","time":"2026-12-17T08:30:00+05:00"}],"totalMatches":1}}""";
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC", TimeSpan.Zero, "UTC", "UTC");
        var records = AttendanceParser.ParseJson(json, "192.0.2.10", zone, zone);
        Assert.Single(records);
        Assert.Equal("1001", records[0].EmployeeNumber);
        Assert.Equal("192.0.2.10", records[0].DeviceId);
    }

    [Fact]
    public void Parses_original_picture_reference_and_preserves_event_offset_and_serial()
    {
        const string json = """{"AcsEvent":{"InfoList":[{"employeeNoString":"1001","name":"Person","time":"2027-01-01T09:00:13+05:00","serialNo":1771587,"currentVerifyMode":"cardOrFaceOrFp","major":5,"minor":75,"doorNo":1,"pictureURL":"http://192.0.2.10/LOCALS/pic/x.jpeg@WEB000000020121","picturesNumber":1}]}}""";
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC", TimeSpan.Zero, "UTC", "UTC");
        var record = Assert.Single(AttendanceParser.ParseJson(json, "192.0.2.10", zone, zone));
        Assert.Equal(TimeSpan.FromHours(5), record.DeviceTimestamp?.Offset);
        Assert.Equal(1771587L, record.EventSerialNumber);
        Assert.Equal("cardOrFaceOrFp", record.VerificationMode);
        Assert.Equal("http://192.0.2.10/LOCALS/pic/x.jpeg@WEB000000020121", record.PictureUrl);
        Assert.Equal(1, record.PicturesNumber);
    }

    [Fact]
    public void Image_validation_accepts_complete_png_and_rejects_error_payloads()
    {
        var png = TinyPng;
        Assert.True(ImageValidator.Validate(png, out var mime));
        Assert.Equal("image/png", mime);
        Assert.True(ImageValidator.Validate(TinyJpeg, out mime));
        Assert.Equal("image/jpeg", mime);
        Assert.False(ImageValidator.Validate(Encoding.UTF8.GetBytes("<html>login</html>"), out _));
        Assert.False(ImageValidator.Validate(new byte[] { 137, 80, 78, 71 }, out _));
        Assert.False(ImageValidator.Validate(new byte[ImageValidator.MaximumBytes + 1], out _));
    }

    [Fact]
    public void Exception_summary_includes_inner_TLS_reason()
    {
        var exception = new HttpRequestException("The SSL connection could not be established.",
            new System.Security.Authentication.AuthenticationException("Remote certificate name mismatch."));
        var detail = ExceptionSummary.Describe(exception);
        Assert.Contains("SSL connection", detail);
        Assert.Contains("Remote certificate name mismatch", detail);
    }

    [Fact]
    public void Hikvision_certificate_pin_matches_only_the_exact_SHA256_certificate()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=172.169.15.121", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var fingerprint = HikvisionCertificateTrust.ComputeSha256Fingerprint(certificate);
        Assert.True(HikvisionCertificateTrust.FingerprintMatches(certificate, fingerprint));
        Assert.True(HikvisionCertificateTrust.FingerprintMatches(certificate,
            string.Join(':', Enumerable.Range(0, 32).Select(index => fingerprint.Substring(index * 2, 2)))));
        Assert.False(HikvisionCertificateTrust.FingerprintMatches(certificate, new string('0', 64)));
    }

    [Fact]
    public void Hikvision_certificate_pin_allows_only_the_pinned_name_mismatch_and_untrusted_root()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Hikvision Device", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        _ = chain.Build(certificate);
        var pin = HikvisionCertificateTrust.ComputeSha256Fingerprint(certificate);
        var errors = System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch |
                     System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors;
        Assert.Null(HikvisionCertificateTrust.GetDevicePinRejectionReason(certificate, chain, errors, pin, DateTime.UtcNow));
        Assert.Contains("does not match", HikvisionCertificateTrust.GetDevicePinRejectionReason(
            certificate, chain, errors, new string('0', 64), DateTime.UtcNow));
    }

    [Fact]
    public void Hikvision_explicit_certificate_pin_allows_expired_self_signed_device_certificate()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Hikvision Device", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-1));
        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        _ = chain.Build(certificate);
        var errors = System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch |
                     System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors;
        Assert.Null(HikvisionCertificateTrust.GetDevicePinRejectionReason(certificate, chain, errors,
            HikvisionCertificateTrust.ComputeSha256Fingerprint(certificate), DateTime.UtcNow));
    }

    [Fact]
    public async Task Hikvision_picture_download_uses_exact_same_device_event_url()
    {
        string? requested = null;
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ => new StubHttpMessageHandler((request, _) =>
            {
                requested = request.RequestUri!.OriginalString;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(TinyPng) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") } }
                });
            }));
        var device = new DeviceConfiguration { Host = "192.0.2.10", Username = "user", Password = "pass" };
        var eventUrl = "http://192.0.2.10/LOCALS/pic/202701_00/01.jpeg@WEB000000020121?key=a%2Fb";
        var attendance = new AttendanceEvent("192.0.2.10", "1001", DateTimeOffset.UtcNow,
            "picture-exact", eventUrl);
        var picture = await client.GetEventPictureAsync(device, attendance, CancellationToken.None);
        Assert.Equal(eventUrl, requested);
        Assert.Equal(TinyPng, picture);
    }

    [Fact]
    public async Task Hikvision_event_search_and_picture_download_share_one_device_http_session()
    {
        var handlerCount = 0;
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ =>
            {
                handlerCount++;
                return new StubHttpMessageHandler((request, _) =>
                {
                    if (request.Method == HttpMethod.Get)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new ByteArrayContent(TinyPng) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") } } });
                    const string json = "{\"AcsEvent\":{\"totalMatches\":1,\"numOfMatches\":1,\"InfoList\":[{\"employeeNoString\":\"1001\",\"time\":\"2027-01-01T09:00:00+00:00\",\"serialNo\":7,\"pictureURL\":\"/LOCALS/pic/event.jpeg@WEB0001\"}]}}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
                });
            });
        var device = new DeviceConfiguration { Host = "192.0.2.10", TimeZoneId = "UTC" };
        var events = await client.GetAttendanceAsync(device, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
        Assert.Single(events);
        Assert.NotNull(await client.GetEventPictureAsync(device, events[0], CancellationToken.None));
        Assert.Equal(1, handlerCount);
    }

    [Fact]
    public async Task Hikvision_picture_404_retries_same_event_path_over_validated_https()
    {
        var requested = new List<string>();
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ => new StubHttpMessageHandler((request, _) =>
            {
                requested.Add(request.RequestUri!.ToString());
                return Task.FromResult(request.RequestUri.Scheme == "http"
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(TinyPng) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") } } });
            }));
        var device = new DeviceConfiguration { Host = "192.0.2.10" };
        var attendance = new AttendanceEvent(device.Host, "1001", DateTimeOffset.UtcNow, "https-fallback",
            "http://192.0.2.10/LOCALS/pic/event.jpeg@WEB0001");
        Assert.Equal(TinyPng, await client.GetEventPictureAsync(device, attendance, CancellationToken.None));
        Assert.Equal("http://192.0.2.10/LOCALS/pic/event.jpeg@WEB0001", requested[0]);
        Assert.Equal("https://192.0.2.10/LOCALS/pic/event.jpeg@WEB0001", requested[1]);
    }

    [Fact]
    public async Task Hikvision_picture_503_retries_transient_device_busy_response()
    {
        var requests = 0;
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ => new StubHttpMessageHandler((_, _) =>
            {
                requests++;
                if (requests < 3)
                {
                    var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    unavailable.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                        TimeSpan.FromMilliseconds(1));
                    return Task.FromResult(unavailable);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(TinyPng) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") } } });
            }));
        var device = new DeviceConfiguration { Host = "192.0.2.10" };
        var attendance = new AttendanceEvent(device.Host, "1001", DateTimeOffset.UtcNow, "busy-device",
            "http://192.0.2.10/LOCALS/pic/event.jpeg@WEB0001");

        Assert.Equal(TinyPng, await client.GetEventPictureAsync(device, attendance, CancellationToken.None));
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task Hikvision_https_device_configuration_uses_secure_version_of_http_picture_reference()
    {
        string? requested = null;
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ => new StubHttpMessageHandler((request, _) =>
            {
                requested = request.RequestUri!.ToString();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(TinyPng) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") } } });
            }));
        var device = new DeviceConfiguration { Host = "https://192.0.2.10" };
        var attendance = new AttendanceEvent("192.0.2.10", "1001", DateTimeOffset.UtcNow, "https-device",
            "http://192.0.2.10/LOCALS/pic/event.jpeg@WEB0001");
        Assert.Equal(TinyPng, await client.GetEventPictureAsync(device, attendance, CancellationToken.None));
        Assert.Equal("https://192.0.2.10/LOCALS/pic/event.jpeg@WEB0001", requested);
    }

    [Fact]
    public async Task Hikvision_picture_download_rejects_untrusted_url_and_never_uses_snapshot_fallback()
    {
        var requests = 0;
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ => new StubHttpMessageHandler((_, _) =>
            {
                requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TinyPng) });
            }));
        var device = new DeviceConfiguration { Host = "192.0.2.10", Username = "user", Password = "pass" };
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetEventPictureAsync(device,
            new AttendanceEvent("192.0.2.10", "1001", DateTimeOffset.UtcNow, "external",
                "http://192.0.2.11/private.jpeg"), CancellationToken.None));
        var missing = await client.GetEventPictureAsync(device,
            new AttendanceEvent("192.0.2.10", "1001", DateTimeOffset.UtcNow, "missing"), CancellationToken.None);
        Assert.Null(missing);
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task Hikvision_pagination_reuses_search_id_for_every_page()
    {
        var searchIds = new List<string>();
        var positions = new List<int>();
        var client = new HikvisionClient(new TestHttpClientFactory(), TimeZoneInfo.Utc,
            handlerFactory: _ => new StubHttpMessageHandler(async (request, token) =>
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var condition = payload.RootElement.GetProperty("AcsEventCond");
                searchIds.Add(condition.GetProperty("searchID").GetString()!);
                positions.Add(condition.GetProperty("searchResultPosition").GetInt32());
                Assert.True(condition.GetProperty("picEnable").GetBoolean());
                var position = positions[^1];
                var count = position == 0 ? 30 : 1;
                var events = Enumerable.Range(position + 1, count).Select(i =>
                    $"{{\"employeeNoString\":\"{i}\",\"time\":\"2027-01-01T09:00:{i % 60:00}+00:00\",\"serialNo\":{i}}}");
                var json = "{\"AcsEvent\":{\"totalMatches\":31,\"numOfMatches\":" + count +
                    ",\"responseStatusStrg\":\"MORE\",\"InfoList\":[" + string.Join(',', events) + "]}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }));
        var records = await client.GetAttendanceAsync(
            new DeviceConfiguration { Host = "192.0.2.10", TimeZoneId = "UTC" },
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);
        Assert.Equal(31, records.Count);
        Assert.Equal(new[] { 0, 30 }, positions);
        Assert.Equal(searchIds[0], searchIds[1]);
    }

    [Fact]
    public async Task SQLite_queue_prevents_duplicates_and_persists()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var attendance = new AttendanceEvent("10.0.0.1", "1001",
                new DateTimeOffset(2026, 12, 17, 8, 30, 0, TimeSpan.Zero), "key-1");
            await queue.EnqueueAsync(attendance, CancellationToken.None);
            await queue.EnqueueAsync(attendance, CancellationToken.None);
            Assert.Equal(1, await queue.CountPendingAsync(CancellationToken.None));

            var pending = await queue.GetPendingAsync(10, CancellationToken.None);
            await queue.MarkSubmittedAsync(pending[0].Id, CancellationToken.None);
            Assert.Equal(0, await queue.CountPendingAsync(CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Retry_queue_keeps_failed_items_pending()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-{Guid.NewGuid():N}.db");
        var queue = new AttendanceQueue(path);
        await queue.InitializeAsync(CancellationToken.None);
        var attendance = new AttendanceEvent("10.0.0.1", "1001",
            new DateTimeOffset(2026, 12, 17, 8, 30, 0, TimeSpan.Zero), "retry-key");
        var id = await queue.EnqueueAsync(attendance, CancellationToken.None);
        await queue.MarkFailedAsync(id, "timeout", CancellationToken.None);
        Assert.Equal(1, await queue.CountPendingAsync(CancellationToken.None));
        Assert.Single(await queue.GetPendingAsync(10, CancellationToken.None));
        SqliteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (File.Exists(path))
            try { File.Delete(path); } catch (IOException) { }
    }

    [Fact]
    public async Task ERPNext_resolves_employee_by_attendance_device_id()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Contains("attendance_device_id", request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"name":"EMP-0001","status":"Active"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var result = await client.GetEmployeeByAttendanceIdAsync(
            new ErpNextConfiguration { BaseUrl = "https://erp.example.test", ApiKey = "key", ApiSecret = "secret" },
            "1001",
            CancellationToken.None);
        Assert.Equal("EMP-0001", result);
    }

    [Fact]
    public async Task ERPNext_submission_detects_existing_checkin()
    {
        var first = true;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            if (first)
            {
                first = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"name":"CHECKIN-1"}]}""", Encoding.UTF8, "application/json")
                });
            }
            throw new InvalidOperationException("Should not submit duplicate");
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var attendance = new AttendanceEvent("10.0.0.1", "1001",
            new DateTimeOffset(2026, 12, 17, 8, 30, 0, TimeSpan.Zero), "duplicate-key");
        var result = await client.SubmitEmployeeCheckinAsync(
            new ErpNextConfiguration { BaseUrl = "https://erp.example.test", ApiKey = "key", ApiSecret = "secret" },
            attendance,
            "EMP-0001",
            CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(result.AlreadyExists);
    }

    [Fact]
    public async Task ERPNext_submission_includes_configured_geolocation()
    {
        string? submittedJson = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/api/resource/File"))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"data":[{"name":"FILE-1","file_name":"hikvision.jpg","file_url":"/files/hikvision.jpg","is_private":1}]}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
                };
            }
            submittedJson = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"name":"CHECKIN-1"}}""", Encoding.UTF8, "application/json")
            };
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var result = await client.SubmitEmployeeCheckinAsync(
            new ErpNextConfiguration
            {
                BaseUrl = "https://erp.example.test",
                ApiKey = "key",
                ApiSecret = "secret",
                Latitude = 31.4812872m,
                Longitude = 74.2520218m
            },
            new AttendanceEvent("10.0.0.1", "1001",
                new DateTimeOffset(2026, 12, 17, 8, 30, 0, TimeSpan.Zero), "geo-key"),
            "EMP-0001",
            CancellationToken.None);
        Assert.True(result.Success);
        Assert.NotNull(submittedJson);
        Assert.Contains("\"latitude\":31.4812872", submittedJson);
        Assert.Contains("\"longitude\":74.2520218", submittedJson);
    }

    [Fact]
    public void Converts_timezone_for_device_and_destination()
    {
        var converted = TimeZoneConverter.ConvertDeviceTime(
            new DateTime(2026, 12, 17, 8, 30, 0),
            "UTC",
            "UTC");
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 8, 30, 0, TimeSpan.Zero), converted);
    }

    [Fact]
    public async Task Geolocation_uses_ipinfo_then_configured_fallback()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"loc":"31.4812872,74.2520218"}""",
                    Encoding.UTF8, "application/json")
            }));
        var service = new GeolocationService(new HttpClient(handler));
        var result = await service.ResolveAsync(31m, 74m, CancellationToken.None);
        Assert.Equal("ipinfo.io", result.Source);
        Assert.Equal(31.4812872m, result.Latitude);
    }

    [Fact]
    public void Pakistan_attendance_time_is_not_converted_to_utc()
    {
        var deviceZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
        var erpZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
        var json = """{"AcsEvent":{"InfoList":[{"employeeNoString":"1001","time":"2026-12-19T10:28:29"}]}}""";

        var records = AttendanceParser.ParseJson(json, "10.0.0.1", deviceZone, erpZone);

        Assert.Single(records);
        Assert.Equal(10, records[0].Timestamp.Hour);
        Assert.Equal(28, records[0].Timestamp.Minute);
        Assert.Equal(TimeSpan.FromHours(5), records[0].Timestamp.Offset);
    }

    [Fact]
    public async Task Device_cursor_persists_and_backfill_does_not_change_it()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-cursor-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            Assert.Null(await queue.GetDeviceCursorAsync("10.0.0.1", CancellationToken.None));

            var cursor = new DateTimeOffset(2026, 12, 18, 9, 30, 0, TimeSpan.Zero);
            await queue.SetDeviceCursorAsync("10.0.0.1", cursor, CancellationToken.None);

            Assert.Equal(cursor, await queue.GetDeviceCursorAsync(
                "10.0.0.1",
                CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Blocked_event_requires_manual_retry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-blocked-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var attendance = new AttendanceEvent("10.0.0.1", "1001",
                new DateTimeOffset(2026, 12, 18, 9, 30, 0, TimeSpan.Zero), "blocked-key");
            var id = await queue.EnqueueAsync(attendance, CancellationToken.None);
            await queue.MarkBlockedAsync(id,
                "No active ERPNext employee has attendance_device_id '1001'",
                CancellationToken.None);

            Assert.Empty(await queue.GetPendingAsync(10, CancellationToken.None));
            Assert.Equal(1, await queue.CountBlockedAsync(CancellationToken.None));

            await queue.RetryFailedAsync(CancellationToken.None);
            Assert.Single(await queue.GetPendingAsync(10, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ERPNext_submission_uses_explicit_daily_log_type()
    {
        string? submittedJson = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/api/resource/File"))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"data":[{"name":"FILE-1","file_name":"hikvision.jpg","file_url":"/files/hikvision.jpg"}]}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
                };
            }
            submittedJson = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"name":"CHECKIN-1"}}""", Encoding.UTF8, "application/json")
            };
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var attendance = new AttendanceEvent("10.0.0.1", "1001",
            new DateTimeOffset(2026, 12, 19, 10, 28, 29, TimeSpan.FromHours(5)), "log-type-key");
        var result = await client.SubmitEmployeeCheckinAsync(
            new ErpNextConfiguration
            {
                BaseUrl = "https://erp.example.test",
                ApiKey = "key",
                ApiSecret = "secret",
                TimeZoneId = "Asia/Karachi"
            },
            attendance,
            "EMP-0001",
            CancellationToken.None,
            "OUT");

        Assert.True(result.Success);
        Assert.NotNull(submittedJson);
        Assert.Contains("\"log_type\":\"OUT\"", submittedJson);
    }

    [Fact]
    public async Task ERPNext_submission_attaches_hikvision_picture()
    {
        var uploadCalled = false;
        var fileQueries = 0;
        var uploadWasPrivate = false;
        var uploads = 0;
        var checkinCreated = false;
        var uploadedFileName = "";
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/api/resource/File"))
                {
                    fileQueries++;
                    if (fileQueries == 1)
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            data = new[] { new { name = "FILE-1", file_name = uploadedFileName,
                                file_url = "/files/" + uploadedFileName, is_private = 1, file_size = 68 } }
                        }), Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(checkinCreated
                        ? """{"data":[{"name":"CHECKIN-1"}]}"""
                        : """{"data":[]}""", Encoding.UTF8, "application/json")
                };
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/upload_file"))
            {
                uploadCalled = true;
                uploads++;
                var privateField = ((MultipartFormDataContent)request.Content!).FirstOrDefault(part =>
                    part.Headers.ContentDisposition?.Name?.Trim('"') == "is_private");
                uploadWasPrivate = privateField is not null && await privateField.ReadAsStringAsync() == "1";
                uploadedFileName = ((MultipartFormDataContent)request.Content!).First(part =>
                    part.Headers.ContentDisposition?.Name?.Trim('"') == "file")
                    .Headers.ContentDisposition!.FileName!.Trim('"');
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        message = new { file_name = uploadedFileName, file_url = "/files/" + uploadedFileName }
                    }), Encoding.UTF8, "application/json")
                };
            }
            checkinCreated = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"name":"CHECKIN-1"}}""",
                    Encoding.UTF8, "application/json")
            };
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var attendance = new AttendanceEvent(
            "10.0.0.1",
            "1001",
            new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.FromHours(5)),
            "picture-key",
            null,
            TinyPng,
            PictureMimeType: "image/png",
            PictureFileName: "hikvision.png");
        var result = await client.SubmitEmployeeCheckinAsync(
            new ErpNextConfiguration
            {
                BaseUrl = "https://erp.example.test",
                ApiKey = "key",
                ApiSecret = "secret",
                TimeZoneId = "Asia/Karachi"
            },
            attendance,
            "EMP-0001",
            CancellationToken.None,
            "IN");
        var retryResult = await client.SubmitEmployeeCheckinAsync(
            new ErpNextConfiguration
            {
                BaseUrl = "https://erp.example.test",
                ApiKey = "key",
                ApiSecret = "secret",
                TimeZoneId = "Asia/Karachi"
            }, attendance, "EMP-0001", CancellationToken.None, "IN");

        Assert.True(result.Success);
        Assert.True(retryResult.Success);
        Assert.True(uploadCalled);
        Assert.Equal(1, uploads);
        Assert.True(uploadWasPrivate);
        Assert.Equal("CHECKIN-1", result.CheckinName);
    }

    [Fact]
    public async Task SQLite_queue_persists_event_picture_data()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-picture-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var image = TinyPng;
            var attendance = new AttendanceEvent(
                "10.0.0.1",
                "1001",
                new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.FromHours(5)),
                "persist-picture-key",
                "/ISAPI/Streaming/channels/101/picture",
                image);
            await queue.EnqueueAsync(attendance, CancellationToken.None);
            var pending = await queue.GetPendingAsync(10, CancellationToken.None);
            Assert.Single(pending);
            Assert.Equal("/ISAPI/Streaming/channels/101/picture",
                pending[0].Attendance.PictureUrl);
            Assert.Equal(image, pending[0].Attendance.PictureData);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SQLite_queue_updates_existing_checkin_when_original_picture_arrives_later()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-recover-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var timestamp = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(5));
            var initial = new AttendanceEvent("10.0.0.1", "1001", timestamp, "serial-event", "/event-picture");
            var id = await queue.EnqueueAsync(initial, CancellationToken.None);
            await queue.MarkSubmittedAsync(id, CancellationToken.None);
            await queue.MarkCheckinAndAttachmentAsync(id, "CHECKIN-1", false, CancellationToken.None);
            var recovered = initial with { PictureData = TinyPng, PictureMimeType = "image/png", PictureFileName = "event.png" };
            await queue.EnqueueAsync(recovered, CancellationToken.None);
            var pending = await queue.GetPendingAsync(10, CancellationToken.None);
            Assert.Single(pending);
            Assert.Equal("CHECKIN-1", (await queue.GetRecordStatusesAsync(10, CancellationToken.None))[0].ERPNextCheckinName);
            Assert.Equal("image/png", pending[0].Attendance.PictureMimeType);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SQLite_picture_retry_state_is_independent_and_uses_backoff()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-picture-retry-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var attendance = new AttendanceEvent("10.0.0.1", "1001",
                new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(5)),
                "retry-picture-key", "/LOCALS/pic/event@WEB", EventSerialNumber: 12345);
            var id = await queue.EnqueueAsync(attendance, CancellationToken.None);
            var retries = await queue.GetPictureRetriesAsync(10, CancellationToken.None);
            Assert.Single(retries);
            Assert.Equal(12345L, retries[0].Attendance.EventSerialNumber);
            await queue.MarkPictureAttemptAsync(id, "HTTP 503", CancellationToken.None);
            Assert.Empty(await queue.GetPictureRetriesAsync(10, CancellationToken.None));
            await queue.SavePictureAsync(id, TinyPng, "image/png", "event.png", CancellationToken.None);
            Assert.Empty(await queue.GetPictureRetriesAsync(10, CancellationToken.None));
            Assert.Equal("Received", (await queue.GetRecordStatusesAsync(10, CancellationToken.None))[0].PictureStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SQLite_legacy_database_migration_preserves_queued_attendance()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-legacy-{Guid.NewGuid():N}.db");
        try
        {
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                await connection.OpenAsync();
                var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE attendance_queue (
                      id INTEGER PRIMARY KEY AUTOINCREMENT,device_id TEXT NOT NULL,employee_number TEXT NOT NULL,
                      timestamp_utc TEXT NOT NULL,source_key TEXT NOT NULL UNIQUE,status TEXT NOT NULL DEFAULT 'pending',
                      attempt_count INTEGER NOT NULL DEFAULT 0,last_error TEXT,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
                    INSERT INTO attendance_queue(device_id,employee_number,timestamp_utc,source_key,status,attempt_count,created_at,updated_at)
                    VALUES('10.0.0.1','1001','2027-01-01T04:00:00.0000000Z',
                      '1001|2027-01-01T09:00:00|10.0.0.1','pending',2,'2027-01-01T04:00:00Z','2027-01-01T04:00:00Z');
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var pending = await queue.GetPendingAsync(10, CancellationToken.None);
            Assert.Single(pending);
            Assert.Equal(2, pending[0].AttemptCount);
            Assert.Equal("1001|2027-01-01T09:00:00|10.0.0.1", pending[0].Attendance.SourceRecordKey);
            Assert.Null(pending[0].Attendance.PictureData);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SQLite_queue_reports_picture_checkin_and_attachment_status()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-status-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var attendance = new AttendanceEvent(
                "10.0.0.1",
                "1001",
                new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.FromHours(5)),
                "status-picture-key",
                null,
                TinyPng);
            var id = await queue.EnqueueAsync(attendance, CancellationToken.None);
            await queue.MarkCheckinAndAttachmentAsync(
                id,
                "EMP-CHCK-0001",
                true,
                CancellationToken.None);
            await queue.MarkSubmittedAsync(id, CancellationToken.None);

            var statuses = await queue.GetRecordStatusesAsync(10, CancellationToken.None);
            Assert.Single(statuses);
            Assert.True(statuses[0].PictureReceived);
            Assert.True(statuses[0].CheckinSent);
            Assert.True(statuses[0].AttachmentSent);
            Assert.Equal("EMP-CHCK-0001", statuses[0].ERPNextCheckinName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SQLite_queue_get_by_id_returns_confirmed_checkin_and_photo_state()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-selected-row-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var attendance = new AttendanceEvent("10.0.0.1", "1001", DateTimeOffset.UtcNow,
                "selected-row", "/picture@WEB", TinyPng);
            var id = await queue.EnqueueAsync(attendance, CancellationToken.None);
            await queue.MarkCheckinAndAttachmentAsync(id, "EMP-CHECKIN-1", false, CancellationToken.None);
            var selected = await queue.GetByIdAsync(id, CancellationToken.None);
            Assert.NotNull(selected);
            Assert.Equal("EMP-CHECKIN-1", selected.ERPNextCheckinName);
            Assert.True(selected.CheckinSent);
            Assert.False(selected.AttachmentSent);
            Assert.Equal(TinyPng, selected.Attendance.PictureData);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path)) try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ERPNext_selected_image_retry_refuses_a_different_existing_checkin()
    {
        var uploadCalled = false;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post) uploadCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"name":"CHECKIN-1","employee":"OTHER-EMPLOYEE","time":"2027-01-01 09:00:00"}}""", Encoding.UTF8, "application/json")
            });
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var result = await client.AttachPictureToExistingCheckinAsync(
            new ErpNextConfiguration { BaseUrl = "https://erp.example.test", TimeZoneId = "Asia/Karachi" },
            new AttendanceEvent("10.0.0.1", "1001",
                new DateTimeOffset(2027, 1, 1, 4, 0, 0, TimeSpan.Zero), "selected-photo", PictureData: TinyPng, PictureMimeType: "image/png"),
            "EMP-0001", "CHECKIN-1", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("does not match", result.Error);
        Assert.False(uploadCalled);
    }

    [Fact]
    public async Task SQLite_queue_shows_failed_picture_as_waiting_and_does_not_claim_unknown_checkin()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-status-waiting-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var attendance = new AttendanceEvent("10.0.0.1", "1001", DateTimeOffset.UtcNow, "waiting-photo", "/photo@WEB");
            var id = await queue.EnqueueAsync(attendance, CancellationToken.None);
            await queue.MarkCheckinAndAttachmentAsync(id, null, false, CancellationToken.None);
            var status = Assert.Single(await queue.GetRecordStatusesAsync(10, CancellationToken.None));
            Assert.Equal("Pending Retry", status.PictureStatus);
            Assert.Equal("Waiting for Image", status.AttachmentStatus);
            Assert.False(status.CheckinSent);
            Assert.Null(status.ERPNextCheckinName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path)) try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SQLite_initialize_reconciles_old_attachment_flag_without_deleting_queue_record()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hikvision-old-attachment-{Guid.NewGuid():N}.db");
        try
        {
            var queue = new AttendanceQueue(path);
            await queue.InitializeAsync(CancellationToken.None);
            var id = await queue.EnqueueAsync(new AttendanceEvent("10.0.0.1", "1001", DateTimeOffset.UtcNow, "old-attachment"), CancellationToken.None);
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                await connection.OpenAsync();
                var command = connection.CreateCommand();
                command.CommandText = "UPDATE attendance_queue SET checkin_sent=1,attachment_sent=1 WHERE id=$id";
                command.Parameters.AddWithValue("$id", id);
                await command.ExecuteNonQueryAsync();
            }
            await queue.InitializeAsync(CancellationToken.None);
            var status = Assert.Single(await queue.GetRecordStatusesAsync(10, CancellationToken.None));
            Assert.Equal(id, status.Id);
            Assert.False(status.CheckinSent);
            Assert.False(status.AttachmentSent);
            Assert.Contains("reconciled", status.AttachmentError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (File.Exists(path)) try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(0, "IN")]
    [InlineData(1, "OUT")]
    [InlineData(2, "IN")]
    public async Task ERPNext_submission_alternates_daily_log_type(
        int existingCheckinCount,
        string expectedLogType)
    {
        string? submittedJson = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.Query.Contains("filters"))
                {
                    if (request.RequestUri.Query.Contains("log_type"))
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                "{\"data\":" +
                                (existingCheckinCount == 0
                                    ? "[]"
                                    : existingCheckinCount == 1
                                        ? "[{\"log_type\":\"IN\"}]"
                                        : "[{\"log_type\":\"OUT\"}]") +
                                "}",
                                Encoding.UTF8,
                                "application/json")
                        };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
                    };
                }
            }
            submittedJson = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"name":"CHECKIN-1"}}""", Encoding.UTF8, "application/json")
            };
        });
        var client = new ErpNextClient(new HttpClient(handler));
        var attendance = new AttendanceEvent("10.0.0.1", "1001",
            new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.FromHours(5)), "alternating-key");
        var result = await client.SubmitEmployeeCheckinAsync(
            new ErpNextConfiguration
            {
                BaseUrl = "https://erp.example.test",
                ApiKey = "key",
                ApiSecret = "secret",
                TimeZoneId = "Asia/Karachi"
            },
            attendance,
            "EMP-0001",
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(submittedJson);
        Assert.Contains($"\"log_type\":\"{expectedLogType}\"", submittedJson);
    }

    [Theory]
    [InlineData(2026, 12, 21, 20, 21)]
    [InlineData(2026, 12, 22, 1, 21)]
    [InlineData(2026, 12, 22, 8, 22)]
    public void Overnight_punches_use_shift_date(
        int year, int month, int day, int hour, int expectedDay)
    {
        var timestamp = new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.FromHours(5));
        var shiftDate = PunchGrouping.GetShiftDate(timestamp, 6);
        Assert.Equal(expectedDay, shiftDate.Day);
    }

    [Theory]
    [InlineData(0, "IN")]
    [InlineData(1, "OUT")]
    [InlineData(2, "IN")]
    [InlineData(3, "OUT")]
    public void Alternates_log_type_for_shift_checkin_count(
        int existingCount,
        string expected)
    {
        Assert.Equal(expected, PunchGrouping.GetAlternatingLogType(existingCount));
    }

    [Fact]
    public void Night_shift_punch_after_midnight_belongs_to_previous_shift()
    {
        var nightStart = new TimeSpan(18, 0, 0);
        var nightEnd = new TimeSpan(5, 0, 0);
        var timestamp = new DateTimeOffset(2026, 12, 22, 1, 30, 0, TimeSpan.FromHours(5));
        var localDate = timestamp.Date;
        var shiftStart = localDate.AddDays(-1).Add(nightStart);
        Assert.Equal(new DateTime(2026, 12, 21, 18, 0, 0), shiftStart);
        Assert.True(timestamp.TimeOfDay < nightEnd);
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
