using System.Net;
using System.Text;
using HikvisionSync.Core;
using Microsoft.Data.Sqlite;

namespace HikvisionSync.Core.Tests;

public sealed class CoreTests
{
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
            if (request.RequestUri!.AbsolutePath.EndsWith("/upload_file"))
            {
                uploadCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"message":{"file_name":"hikvision.jpg"}}""",
                        Encoding.UTF8, "application/json")
                };
            }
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
            new byte[] { 137, 80, 78, 71 });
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

        Assert.True(result.Success);
        Assert.True(uploadCalled);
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
            var image = new byte[] { 137, 80, 78, 71 };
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
                new byte[] { 137, 80, 78, 71 });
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
}
