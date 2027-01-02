using Microsoft.Data.Sqlite;

namespace HikvisionSync.Core;

public sealed partial class AttendanceQueue : IAttendanceQueue
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AttendanceQueue(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS attendance_queue (
                  id INTEGER PRIMARY KEY AUTOINCREMENT,
                  device_id TEXT NOT NULL,
                  employee_number TEXT NOT NULL,
                  timestamp_utc TEXT NOT NULL,
                  source_key TEXT NOT NULL UNIQUE,
                  status TEXT NOT NULL DEFAULT 'pending',
                  attempt_count INTEGER NOT NULL DEFAULT 0,
                  last_error TEXT,
                  created_at TEXT NOT NULL,
                  updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS sync_state (
                  device_id TEXT PRIMARY KEY,
                  last_event_utc TEXT NOT NULL,
                  updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_attendance_queue_status ON attendance_queue(status, id);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            foreach (var column in new[] { "machine_person", "machine_direction", "unknown_site", "unknown_name", "unknown_refresh", "unknown_attempt" })
                await EnsureColumnAsync(connection, "attendance_queue", column, "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "unknown_image", "INTEGER DEFAULT 0");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_url", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_data", "BLOB");
            await EnsureColumnAsync(connection, "attendance_queue", "checkin_sent", "INTEGER");
            await EnsureColumnAsync(connection, "attendance_queue", "attachment_sent", "INTEGER");
            await EnsureColumnAsync(connection, "attendance_queue", "erpnext_checkin_name", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_mime_type", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_filename", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "event_serial_number", "INTEGER");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_attempt_count", "INTEGER NOT NULL DEFAULT 0");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_last_attempt_utc", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "last_picture_error", "TEXT");
            command = connection.CreateCommand();
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_attendance_picture_retry
                ON attendance_queue(picture_attempt_count,picture_last_attempt_utc)
                WHERE picture_url IS NOT NULL AND picture_data IS NULL;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await EnsureColumnAsync(connection, "attendance_queue", "device_timestamp", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "attachment_attempt_count", "INTEGER NOT NULL DEFAULT 0");
            await EnsureColumnAsync(connection, "attendance_queue", "last_attachment_error", "TEXT");
            command = connection.CreateCommand();
            command.CommandText = """
                UPDATE attendance_queue
                SET attachment_sent=0,
                    last_attachment_error=COALESCE(last_attachment_error,
                      'Previous attachment state was reconciled because the local image or confirmed checkin name is missing.')
                WHERE COALESCE(attachment_sent,0)=1
                  AND (picture_data IS NULL OR erpnext_checkin_name IS NULL);
                UPDATE attendance_queue
                SET checkin_sent=0,status='pending',
                    last_error=COALESCE(last_error,'Previous checkin state had no confirmed ERPNext document name; queued for safe duplicate-aware recovery.')
                WHERE COALESCE(checkin_sent,0)=1 AND erpnext_checkin_name IS NULL;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<PictureRetry>> GetPictureRetriesAsync(int maxCount, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,device_id,employee_number,timestamp_utc,source_key,picture_url,event_serial_number,
                   picture_attempt_count,picture_mime_type,picture_filename,device_timestamp
            FROM attendance_queue
            WHERE picture_url IS NOT NULL AND picture_data IS NULL AND COALESCE(picture_attempt_count,0)<10
              AND (picture_last_attempt_utc IS NULL OR
                   julianday(picture_last_attempt_utc) <= julianday('now',
                     '-' || CASE WHEN (1 << MIN(COALESCE(picture_attempt_count,0),6)) > 60 THEN 60
                                 ELSE (1 << MIN(COALESCE(picture_attempt_count,0),6)) END || ' minutes'))
            ORDER BY id LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", maxCount);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var retries = new List<PictureRetry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var attendance = new AttendanceEvent(reader.GetString(1), reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                reader.GetString(4), reader.GetString(5), EventSerialNumber: reader.IsDBNull(6) ? null : reader.GetInt64(6),
                PictureMimeType: reader.IsDBNull(8) ? null : reader.GetString(8),
                PictureFileName: reader.IsDBNull(9) ? null : reader.GetString(9),
                DeviceTimestamp: reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10)));
            retries.Add(new PictureRetry(reader.GetInt64(0), attendance, reader.GetInt32(7)));
        }
        return retries;
    }

    public async Task<byte[]?> GetPictureDataAsync(long queueId, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT picture_data FROM attendance_queue WHERE id=$id";
        command.Parameters.AddWithValue("$id", queueId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is byte[] bytes ? bytes : null;
    }

    public async Task SavePictureAsync(long queueId, byte[] bytes, string mimeType, string fileName, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue SET picture_data=$bytes,picture_mime_type=$mime,
              picture_filename=$filename,last_picture_error=NULL,
              status=CASE WHEN checkin_sent=1 AND COALESCE(attachment_sent,0)=0 THEN 'pending' ELSE status END,
              updated_at=$now WHERE id=$id
            """;
        command.Parameters.AddWithValue("$bytes", bytes);
        command.Parameters.AddWithValue("$mime", mimeType);
        command.Parameters.AddWithValue("$filename", fileName);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", queueId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkPictureAttemptAsync(long queueId, string? error, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue SET picture_attempt_count=COALESCE(picture_attempt_count,0)+1,
              picture_last_attempt_utc=$now,last_picture_error=$error,updated_at=$now WHERE id=$id
            """;
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$error", error is null ? DBNull.Value : error);
        command.Parameters.AddWithValue("$id", queueId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RetryFailedPicturesAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue SET picture_attempt_count=0,picture_last_attempt_utc=NULL,
              last_picture_error=NULL,updated_at=$now
            WHERE picture_url IS NOT NULL AND picture_data IS NULL
            """;
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> EnqueueAsync(AttendanceEvent attendance, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO attendance_queue
                (device_id, employee_number, timestamp_utc, source_key, picture_url, picture_data,
                 picture_mime_type, picture_filename, event_serial_number, device_timestamp, machine_person, machine_direction, status, created_at, updated_at)
                VALUES ($device, $employee, $timestamp, $key, $picture_url, $picture_data,
                 $mime, $filename, $serial, $device_timestamp, $person, $direction, 'pending', $now, $now)
                ON CONFLICT(source_key) DO UPDATE SET
                  unknown_refresh=CASE WHEN excluded.machine_person IS NOT NULL OR excluded.event_serial_number IS NOT NULL
                    THEN CASE WHEN (COALESCE(attendance_queue.machine_person,'')='' AND COALESCE(excluded.machine_person,'')!='')
                         OR (attendance_queue.event_serial_number IS NULL AND excluded.event_serial_number IS NOT NULL)
                         THEN 'needed' ELSE attendance_queue.unknown_refresh END ELSE attendance_queue.unknown_refresh END,
                  machine_person=COALESCE(NULLIF(excluded.machine_person,''), attendance_queue.machine_person),
                  machine_direction=COALESCE(excluded.machine_direction, attendance_queue.machine_direction),
                  picture_url=COALESCE(excluded.picture_url, attendance_queue.picture_url),
                  picture_data=COALESCE(attendance_queue.picture_data, excluded.picture_data),
                  picture_mime_type=COALESCE(attendance_queue.picture_mime_type, excluded.picture_mime_type),
                  picture_filename=COALESCE(attendance_queue.picture_filename, excluded.picture_filename),
                  event_serial_number=COALESCE(attendance_queue.event_serial_number, excluded.event_serial_number),
                  device_timestamp=COALESCE(attendance_queue.device_timestamp, excluded.device_timestamp),
                  status=CASE WHEN attendance_queue.checkin_sent=1
                                   AND COALESCE(attendance_queue.attachment_sent,0)=0
                                   AND excluded.picture_data IS NOT NULL
                              THEN 'pending' ELSE attendance_queue.status END,
                  updated_at=excluded.updated_at;
                SELECT id FROM attendance_queue WHERE source_key = $key;
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$device", attendance.DeviceId);
            command.Parameters.AddWithValue("$employee", attendance.EmployeeNumber);
            command.Parameters.AddWithValue("$timestamp", attendance.Timestamp.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$person", (object?)attendance.EmployeeName ?? DBNull.Value);
            command.Parameters.AddWithValue("$direction", (object?)attendance.AttendanceStatus ?? DBNull.Value);
            command.Parameters.AddWithValue("$key", attendance.SourceRecordKey);
            command.Parameters.AddWithValue("$picture_url",
                attendance.PictureUrl is null ? DBNull.Value : attendance.PictureUrl);
            command.Parameters.AddWithValue("$picture_data",
                attendance.PictureData is null ? DBNull.Value : attendance.PictureData);
            command.Parameters.AddWithValue("$mime", attendance.PictureMimeType is null ? DBNull.Value : attendance.PictureMimeType);
            command.Parameters.AddWithValue("$filename", attendance.PictureFileName is null ? DBNull.Value : attendance.PictureFileName);
            command.Parameters.AddWithValue("$serial", attendance.EventSerialNumber.HasValue ? attendance.EventSerialNumber.Value : DBNull.Value);
            command.Parameters.AddWithValue("$device_timestamp", attendance.DeviceTimestamp.HasValue ? attendance.DeviceTimestamp.Value.ToString("O") : DBNull.Value);
            command.Parameters.AddWithValue("$now", now);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<QueuedAttendance>> GetPendingAsync(int maxCount, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, device_id, employee_number, timestamp_utc, source_key, attempt_count,
                   picture_url, picture_data, event_serial_number, picture_mime_type, picture_filename, device_timestamp
            FROM attendance_queue
            WHERE status IN ('pending','failed')
              AND (status='pending' OR attempt_count < 10)
               OR (checkin_sent=1 AND attachment_sent=0 AND picture_data IS NOT NULL
                   AND COALESCE(attachment_attempt_count,0)<10)
            ORDER BY id LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", maxCount);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<QueuedAttendance>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var attendance = new AttendanceEvent(
                reader.GetString(1),
                reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                reader.GetString(4),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                PictureMimeType: reader.IsDBNull(9) ? null : reader.GetString(9),
                PictureFileName: reader.IsDBNull(10) ? null : reader.GetString(10),
                DeviceTimestamp: reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11)));
            result.Add(new QueuedAttendance(id, attendance, reader.GetInt32(5)));
        }
        return result;
    }

    public async Task<QueuedAttendance?> GetByIdAsync(long queueId, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,device_id,employee_number,timestamp_utc,source_key,attempt_count,
                   picture_url,picture_data,event_serial_number,picture_mime_type,picture_filename,device_timestamp,
                   erpnext_checkin_name,COALESCE(checkin_sent,0),COALESCE(attachment_sent,0)
            FROM attendance_queue WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", queueId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var attendance = new AttendanceEvent(reader.GetString(1), reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
            reader.GetString(4), reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            PictureMimeType: reader.IsDBNull(9) ? null : reader.GetString(9),
            PictureFileName: reader.IsDBNull(10) ? null : reader.GetString(10),
            DeviceTimestamp: reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11)));
        return new QueuedAttendance(reader.GetInt64(0), attendance, reader.GetInt32(5),
            reader.IsDBNull(12) ? null : reader.GetString(12), reader.GetInt32(13) != 0, reader.GetInt32(14) != 0);
    }

    public async Task MarkSubmittedAsync(long queueId, CancellationToken cancellationToken)
    {
        await UpdateAsync(queueId, "submitted", null, cancellationToken);
    }

    public async Task MarkCheckinAndAttachmentAsync(
        long queueId,
        string? checkinName,
        bool attachmentSent,
        CancellationToken cancellationToken,
        string? attachmentError = null)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue
            SET checkin_sent=CASE WHEN $checkin IS NOT NULL THEN 1 ELSE COALESCE(checkin_sent,0) END,
                attachment_sent=CASE WHEN $checkin IS NOT NULL THEN $attachment ELSE COALESCE(attachment_sent,0) END,
                last_attachment_error=$attachment_error,
                attachment_attempt_count=CASE WHEN $attachment=0 AND picture_data IS NOT NULL
                                              THEN COALESCE(attachment_attempt_count,0)+1
                                              ELSE COALESCE(attachment_attempt_count,0) END,
                erpnext_checkin_name=$checkin,
                updated_at=$now
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$attachment", attachmentSent ? 1 : 0);
        command.Parameters.AddWithValue("$checkin", checkinName is null ? DBNull.Value : checkinName);
        command.Parameters.AddWithValue("$attachment_error", attachmentError is null ? DBNull.Value : attachmentError);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", queueId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(long queueId, string error, CancellationToken cancellationToken)
    {
        await UpdateAsync(queueId, "failed", error, cancellationToken);
    }

    public async Task MarkBlockedAsync(long queueId, string error, CancellationToken cancellationToken)
    {
        await UpdateAsync(queueId, "blocked", error, cancellationToken);
    }

    public async Task RetryFailedAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue
            SET status='pending', attachment_attempt_count=0, last_attachment_error=NULL, updated_at=$now
            WHERE status IN ('failed','blocked')
               OR (checkin_sent=1 AND attachment_sent=0 AND picture_data IS NOT NULL
                   AND last_attachment_error IS NOT NULL)
            """;
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CountPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM attendance_queue
            WHERE status='pending'
               OR (status='failed' AND attempt_count < 10)
               OR (checkin_sent=1 AND attachment_sent=0 AND picture_data IS NOT NULL
                   AND COALESCE(attachment_attempt_count,0)<10)
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<int> CountBlockedAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM attendance_queue WHERE status='blocked'";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<DateTimeOffset?> GetDeviceCursorAsync(
        string deviceId,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT last_event_utc FROM sync_state WHERE device_id=$device";
        command.Parameters.AddWithValue("$device", deviceId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null
            ? null
            : DateTimeOffset.Parse(
                value.ToString()!,
                null,
                System.Globalization.DateTimeStyles.RoundtripKind);
    }

    public async Task SetDeviceCursorAsync(
        string deviceId,
        DateTimeOffset cursor,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sync_state(device_id, last_event_utc, updated_at)
            VALUES($device, $cursor, $now)
            ON CONFLICT(device_id) DO UPDATE SET
              last_event_utc=excluded.last_event_utc,
              updated_at=excluded.updated_at
            """;
        command.Parameters.AddWithValue("$device", deviceId);
        command.Parameters.AddWithValue("$cursor", cursor.UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<QueueFailure>> GetRecentFailuresAsync(
        int maxCount,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, employee_number, timestamp_utc, device_id, attempt_count, status, COALESCE(last_error,'')
            FROM attendance_queue
            WHERE status IN ('failed','blocked')
            ORDER BY updated_at DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", maxCount);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var failures = new List<QueueFailure>();
        while (await reader.ReadAsync(cancellationToken))
        {
            failures.Add(new QueueFailure(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetString(6)));
        }
        return failures;
    }

    public async Task<IReadOnlyList<AttendanceRecordStatus>> GetRecordStatusesAsync(
        int maxCount,
        CancellationToken cancellationToken) => await BrowseAsync(maxCount,0,0,DateTime.UtcNow,cancellationToken);

    public async Task<IReadOnlyList<AttendanceRecordStatus>> BrowseAsync(int maxCount, int offset,
        int view, DateTime todayUtc, CancellationToken cancellationToken)
    {
        var condition = view switch
        {
            1 => "timestamp_utc >= $today",
            2 => "timestamp_utc < $today",
            3 => "picture_data IS NULL",
            4 => "picture_data IS NOT NULL AND COALESCE(attachment_sent,0)=0 AND COALESCE(unknown_image,0)=0",
            5 => "attachment_sent=1 OR unknown_image=1",
            6 => "status='blocked'",
            7 => "status IN ('pending','failed')",
            _ => "1"
        };
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, employee_number, timestamp_utc, device_id, status,
                   CASE WHEN picture_data IS NOT NULL AND length(picture_data)>0 THEN 1 ELSE 0 END,
                   COALESCE(checkin_sent,0),
                   COALESCE(attachment_sent,0),
                   erpnext_checkin_name,
                   COALESCE(last_error,''),
                   CASE WHEN picture_data IS NOT NULL AND length(picture_data)>0 THEN 'Received'
                        WHEN picture_url IS NULL THEN 'Not Available'
                        WHEN COALESCE(picture_attempt_count,0)>=10 THEN 'Failed' ELSE 'Pending Retry' END,
                   COALESCE(last_picture_error,''),
                   CASE WHEN picture_data IS NULL AND picture_url IS NOT NULL THEN 'Waiting for Image'
                        WHEN picture_data IS NULL THEN 'Not Required'
                        WHEN COALESCE(attachment_sent,0)=1 THEN 'Verified'
                        WHEN last_attachment_error IS NOT NULL AND COALESCE(attachment_attempt_count,0)>=10 THEN 'Failed'
                        ELSE 'Pending' END
                   ,COALESCE(last_attachment_error,''),
                   CASE WHEN unknown_name IS NULL THEN ''
                        WHEN unknown_image=1 THEN unknown_name || ' (image verified)'
                        ELSE unknown_name END, COALESCE(machine_person,''), CAST(COALESCE(event_serial_number,'') AS TEXT),
                   COALESCE(unknown_image,0)
            FROM attendance_queue WHERE {condition}
            ORDER BY timestamp_utc DESC, id DESC
            LIMIT $limit OFFSET $offset
            """;
        command.Parameters.AddWithValue("$limit", maxCount);
        command.Parameters.AddWithValue("$offset", offset);
        if (view is 1 or 2) command.Parameters.AddWithValue("$today", todayUtc.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var statuses = new List<AttendanceRecordStatus>();
        while (await reader.ReadAsync(cancellationToken))
        {
            statuses.Add(new AttendanceRecordStatus(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5) == 1,
                reader.GetInt32(6) == 1,
                reader.GetInt32(7) == 1,
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetString(11),
                reader.GetString(12),
                reader.GetString(13), reader.GetString(14), reader.GetString(15), reader.GetString(16), reader.GetInt32(17)!=0));
        }
        return statuses;
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string tableName,
        string columnName,
        string columnType)
    {
        var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({tableName})";
        await using var reader = await pragma.ExecuteReaderAsync();
        var found = false;
        while (await reader.ReadAsync())
        {
            if (reader.GetString(1).Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                break;
            }
        }
        if (!found)
        {
            await reader.CloseAsync();
            var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnType}";
            await alter.ExecuteNonQueryAsync();
        }
    }

    private async Task UpdateAsync(long queueId, string status, string? error, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue SET status=$status, last_error=$error,
              attempt_count=attempt_count+1, updated_at=$now
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$error", error is null ? DBNull.Value : error);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", queueId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
