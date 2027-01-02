using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HikvisionSync.Core;

public sealed partial class AttendanceQueue
{
    internal async Task<List<(long Id, string Person, string Direction, string Error, string Name)>> UnknownBatchAsync(string site, bool pictures, CancellationToken token, long? selected)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT id, COALESCE(machine_person,''), COALESCE(machine_direction,''), last_error,
                   COALESCE(unknown_name,'')
            FROM attendance_queue
            WHERE ($selected IS NULL OR id=$selected) AND status='blocked' AND COALESCE(checkin_sent,0)=0
              AND last_error LIKE 'No active ERPNext employee has attendance_device_id %'
              AND (unknown_site IS NULL OR unknown_site=$site)
              AND ($selected IS NOT NULL OR (unknown_attempt IS NULL AND
                   (COALESCE(machine_person,'')='' OR event_serial_number IS NULL)) OR unknown_name IS NULL OR unknown_refresh='needed' OR ($pictures AND picture_data IS NOT NULL AND unknown_image=0))
            ORDER BY unknown_attempt IS NULL DESC, unknown_attempt, unknown_refresh='needed' DESC, updated_at, id LIMIT 20
            """;
        cmd.Parameters.AddWithValue("$selected",(object?)selected ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pictures",pictures);
        cmd.Parameters.AddWithValue("$site",site);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<(long,string,string,string,string)>();
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return rows;
    }

    internal async Task BeginUnknownAttemptAsync(long id, CancellationToken token)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE attendance_queue SET unknown_attempt=$now WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(token);
    }

    internal async Task SaveRecoveredFieldsAsync(long id, AttendanceEvent found, CancellationToken token)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE attendance_queue SET machine_person=COALESCE(NULLIF($person,''),machine_person),
              machine_direction=COALESCE($direction,machine_direction),
              event_serial_number=COALESCE(event_serial_number,$serial),
              picture_url=COALESCE($url,picture_url),unknown_refresh='needed'
            WHERE id=$id AND status='blocked'
            """;
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$person",(object?)found.EmployeeName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$direction",(object?)found.AttendanceStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$serial",(object?)found.EventSerialNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$url",(object?)found.PictureUrl ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    internal async Task RecordUnknownAsync(long id, string site, string? name, bool attached, CancellationToken token)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE attendance_queue SET unknown_site=$site, unknown_name=$name, unknown_image=MAX(COALESCE(unknown_image,0),$attached),
              unknown_refresh=CASE WHEN $name IS NULL THEN 'skipped' ELSE NULL END,
              updated_at=$now WHERE id=$id AND status='blocked'
            """;
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$site",site);
        cmd.Parameters.AddWithValue("$name",(object?)name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$attached",attached);
        cmd.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(token);
    }
}

public sealed partial class ErpNextClient
{
    private const string UnknownType = "Machine Unkown";
    private const string UnknownPath = "api/resource/Machine%20Unkown";

    private async Task<JsonElement> UnknownRequestAsync(ErpNextConfiguration config, string query,
        object? payload, CancellationToken token)
    {
        using var request = CreateRequest(config, payload == null ? HttpMethod.Get : HttpMethod.Post,
            UnknownPath + query, payload == null ? null : JsonContent.Create(payload));
        using var response = await _httpClient.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return json.RootElement.GetProperty("data").Clone();
    }

    public async Task<string> SendUnknownAsync(AppConfiguration app, AttendanceQueue queue,
        IHikvisionClient hik, bool probe, CancellationToken token, long? selected = null)
    {
        var config = app.ErpNext;
        var site = config.BaseUrl.Trim().TrimEnd('/');
        if (!probe && (site.Length == 0 || config.MachineUnknownSite != site))
            return "Machine Unkown transfer disabled for this site.";
        var rows = await queue.UnknownBatchAsync(site, app.CaptureEventPictures, token, selected);
        if (!probe && rows.Count == 0) return "No missing employees awaiting transfer.";
        var check = await UnknownRequestAsync(config, "?limit_page_length=1&fields=" +
            Uri.EscapeDataString("[\"name\",\"unique_key\",\"biometric_id\",\"date_and_time\"]"), null, token);
        if (check.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Unexpected DocType response.");
        if (probe) return "Machine Unkown is readable. Create access is checked on transfer.";
        var devices = new Dictionary<Guid,string>();
        var sent = 0;
        var skipped = 0;
        foreach (var row in rows)
        {
            await queue.BeginUnknownAttemptAsync(row.Id,token);
            var item = await queue.GetByIdAsync(row.Id, token);
            if (item == null || item.CheckinSent) continue;
            var e = item.Attendance;
            var device = app.Devices.FirstOrDefault(x => x.Enabled && x.Host == e.DeviceId);
            if (device == null || (row.Name.Length == 0 &&
                await GetEmployeeByAttendanceIdAsync(config,e.EmployeeNumber,token) != null))
            {
                await queue.RecordUnknownAsync(row.Id,site,row.Name.Length == 0 ? null : row.Name,false,token);
                skipped++;
                continue;
            }
            var person = row.Person;
            var directionText = row.Direction;
            if (selected.HasValue || string.IsNullOrWhiteSpace(person) || e.EventSerialNumber == null)
            {
                var candidates = e.EventSerialNumber is long serial
                    ? await hik.GetAttendanceBySerialAsync(device,serial,token)
                    : await hik.GetAttendanceAsync(device,e.Timestamp.AddSeconds(-1),e.Timestamp.AddSeconds(1),token);
                var exact = candidates.Where(x => x.EmployeeNumber == e.EmployeeNumber && x.Timestamp == e.Timestamp &&
                    (e.EventSerialNumber == null || e.EventSerialNumber == x.EventSerialNumber)).ToArray();
                if (exact.Length == 1)
                {
                    var found = exact[0];
                    if (!string.IsNullOrWhiteSpace(found.EmployeeName)) person = found.EmployeeName;
                    directionText = found.AttendanceStatus ?? directionText;
                    await queue.SaveRecoveredFieldsAsync(item.Id,found,token);
                    e = e with { EventSerialNumber = found.EventSerialNumber };
                    if (app.CaptureEventPictures && e.PictureData == null && device.PictureRetrievalMethod != PictureRetrievalMethod.Disabled)
                    {
                        try
                        {
                            var bytes = await hik.GetEventPictureAsync(device,found,token);
                            if (bytes != null && ImageValidator.Validate(bytes,out var mime))
                            {
                                await queue.SavePictureAsync(row.Id,bytes,mime,
                                    $"hikvision-{found.Timestamp:yyyyMMdd-HHmmss}.{(mime=="image/png"?"png":"jpg")}",token);
                                e = e with { PictureData=bytes, PictureMimeType=mime };
                            }
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            await queue.MarkPictureAttemptAsync(row.Id,ex.Message,token);
                        }
                    }
                }
                else if (selected.HasValue && e.PictureData == null)
                    throw new InvalidOperationException("No unique original device event found for this employee and time.");
            }
            var name = row.Name;
            {
                if (!devices.TryGetValue(device.Id,out var sn))
                    devices[device.Id] = sn = (await hik.GetDeviceInfoAsync(device,token)).SerialNumber;
                var stamp = FormatErpTime(e.Timestamp,config.TimeZoneId).Replace('T',' ');
                var key = e.EventSerialNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
                var direction = SynchronizationEngine.GetExplicitLogType(directionText) ?? "IN";
                async Task<JsonElement> FindAsync(params string[][] filters) =>
                    await UnknownRequestAsync(config,"?limit_page_length=2&filters=" +
                        Uri.EscapeDataString(JsonSerializer.Serialize(filters)) + "&fields=" +
                        Uri.EscapeDataString(JsonSerializer.Serialize(new[] { "name","biometric_id","date_and_time",
                            "device_serial_no","machine_code","machine_person_name","unique_key","machine_name" })),null,token);

                var matches = name.Length > 0 ? await FindAsync(new[] {"name","=",name}) :
                    key.Length > 0 ? await FindAsync(new[] {"unique_key","=",key}) : default;
                // Older rows were created before event serials were stored. Recover their existing document.
                if (name.Length == 0 && (key.Length == 0 || matches.GetArrayLength() == 0))
                    matches = await FindAsync(["biometric_id","=",e.EmployeeNumber],
                        ["date_and_time","=",stamp],["device_serial_no","=",sn]);
                if (matches.GetArrayLength() == 0 && name.Length == 0)
                {
                    var created = await UnknownRequestAsync(config,"",new {
                        biometric_id=e.EmployeeNumber, machine_person_name=person, unique_key=key,
                        log_type=direction, date=stamp[..10], time=stamp[11..], date_and_time=stamp,
                        machine_code=device.Host, machine_name=device.Name, device_serial_no=sn,
                        latitude=config.Latitude?.ToString(CultureInfo.InvariantCulture) ?? "",
                        longitude=config.Longitude?.ToString(CultureInfo.InvariantCulture) ?? "",
                        processed=0, error_message=row.Error
                    },token);
                    name = created.GetProperty("name").GetString();
                }
                else
                {
                    if (matches.GetArrayLength() == 0)
                        throw new InvalidOperationException("Previously linked Machine Unkown is unavailable: " + name);
                    var hit = matches[0];
                    string Field(string field) => hit.TryGetProperty(field,out var value) ? value.ToString().Trim() : "";
                    var savedKey = Field("unique_key");
                    var other = hit.GetProperty("device_serial_no").ToString();
                    if (matches.GetArrayLength()!=1 || hit.GetProperty("biometric_id").ToString()!=e.EmployeeNumber ||
                        hit.GetProperty("date_and_time").ToString().Split('.')[0]!=stamp ||
                        (other.Length>0 && sn!=other) || (savedKey.Length>0 && key.Length>0 && savedKey!=key) ||
                        (other.Length==0 && Field("machine_code")!=device.Host))
                    {
                        await queue.RecordUnknownAsync(row.Id,site,string.IsNullOrEmpty(name) ? null : name,false,token);
                        skipped++;
                        continue;
                    }
                    name = hit.GetProperty("name").GetString();
                    var blanks = new Dictionary<string,string>();
                    void Fill(string field,string value)
                    {
                        if (Field(field).Length == 0 && !string.IsNullOrWhiteSpace(value)) blanks[field] = value;
                    }
                    Fill("machine_person_name",person);
                    Fill("unique_key",key);
                    Fill("machine_code",device.Host);
                    Fill("machine_name",device.Name);
                    Fill("device_serial_no",sn);
                    if (blanks.Count > 0 && !string.IsNullOrWhiteSpace(name))
                    {
                        using var update = CreateRequest(config,HttpMethod.Put,
                            UnknownPath + "/" + Uri.EscapeDataString(name),JsonContent.Create(blanks));
                        using var response = await _httpClient.SendAsync(update,token);
                        response.EnsureSuccessStatusCode();
                    }
                }
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Missing Machine Unkown document name.");
                await queue.RecordUnknownAsync(row.Id,site,name,false,token);
            }
            if (app.CaptureEventPictures && e.PictureData is {Length: >0})
            {
                var result = await AttachPictureAsync(config,name,e,token,UnknownType);
                if (!result.Success) throw new InvalidOperationException(result.Error);
                await queue.RecordUnknownAsync(row.Id,site,name,true,token);
            }
            sent++;
        }
        return $"Machine Unkown: {sent} saved or already present, {skipped} skipped. Original events remain blocked.";
    }
}
