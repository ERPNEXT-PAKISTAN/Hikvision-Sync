using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HikvisionSync.Core;

public sealed partial class AttendanceQueue
{
    internal async Task<List<(long Id, string Person, string Direction, string Error, string Name)>> UnknownBatchAsync(string site, bool pictures, CancellationToken token)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT id, COALESCE(machine_person,''), COALESCE(machine_direction,''), last_error,
                   COALESCE(unknown_name,'')
            FROM attendance_queue
            WHERE status='blocked' AND COALESCE(checkin_sent,0)=0
              AND last_error LIKE 'No active ERPNext employee has attendance_device_id %'
              AND (unknown_site IS NULL OR unknown_site=$site)
              AND (unknown_name IS NULL OR ($pictures AND picture_data IS NOT NULL AND unknown_image=0))
            ORDER BY updated_at, id LIMIT 20
            """;
        cmd.Parameters.AddWithValue("$pictures",pictures);
        cmd.Parameters.AddWithValue("$site",site);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<(long,string,string,string,string)>();
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return rows;
    }

    internal async Task RecordUnknownAsync(long id, string site, string? name, bool attached, CancellationToken token)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE attendance_queue SET unknown_site=$site, unknown_name=$name, unknown_image=$attached,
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
        IHikvisionClient hik, bool probe, CancellationToken token)
    {
        var config = app.ErpNext;
        var site = config.BaseUrl.Trim().TrimEnd('/');
        if (!probe && (site.Length == 0 || config.MachineUnknownSite != site))
            return "Machine Unkown transfer disabled for this site.";
        var rows = await queue.UnknownBatchAsync(site, app.CaptureEventPictures, token);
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
            var name = row.Name;
            if (name.Length == 0)
            {
                if (!devices.TryGetValue(device.Id,out var sn))
                    devices[device.Id] = sn = (await hik.GetDeviceInfoAsync(device,token)).SerialNumber;
                var stamp = FormatErpTime(e.Timestamp,config.TimeZoneId).Replace('T',' ');
                var key = e.EventSerialNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
                var direction = SynchronizationEngine.GetExplicitLogType(row.Direction) ?? "IN";
                var filters = new List<string[]>();
                if (key.Length > 0) filters.Add(["unique_key","=",key]);
                else
                {
                    filters.Add(["biometric_id","=",e.EmployeeNumber]);
                    filters.Add(["date_and_time","=",stamp]);
                    filters.Add(["log_type","=",direction]);
                    if (sn.Length > 0) filters.Add(["device_serial_no","=",sn]);
                }
                var matches = await UnknownRequestAsync(config,"?limit_page_length=2&filters=" +
                    Uri.EscapeDataString(JsonSerializer.Serialize(filters)) + "&fields=" +
                    Uri.EscapeDataString("[\"name\",\"biometric_id\",\"date_and_time\",\"device_serial_no\"]"),null,token);
                if (matches.GetArrayLength() == 0)
                {
                    var created = await UnknownRequestAsync(config,"",new {
                        biometric_id=e.EmployeeNumber, machine_person_name=row.Person, unique_key=key,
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
                    var hit = matches[0];
                    var other = hit.GetProperty("device_serial_no").ToString();
                    if (matches.GetArrayLength()!=1 || hit.GetProperty("biometric_id").ToString()!=e.EmployeeNumber ||
                        hit.GetProperty("date_and_time").ToString().Split('.')[0]!=stamp ||
                        (other.Length>0 && sn!=other))
                    {
                        await queue.RecordUnknownAsync(row.Id,site,null,false,token);
                        skipped++;
                        continue;
                    }
                    name = hit.GetProperty("name").GetString();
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
