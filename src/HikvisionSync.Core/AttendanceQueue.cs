using Microsoft.Data.Sqlite;

namespace HikvisionSync.Core;

public sealed class AttendanceQueue : IAttendanceQueue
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
            await EnsureColumnAsync(connection, "attendance_queue", "picture_url", "TEXT");
            await EnsureColumnAsync(connection, "attendance_queue", "picture_data", "BLOB");
            await EnsureColumnAsync(connection, "attendance_queue", "checkin_sent", "INTEGER");
            await EnsureColumnAsync(connection, "attendance_queue", "attachment_sent", "INTEGER");
            await EnsureColumnAsync(connection, "attendance_queue", "erpnext_checkin_name", "TEXT");
        }
        finally { _gate.Release(); }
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
                INSERT OR IGNORE INTO attendance_queue
                (device_id, employee_number, timestamp_utc, source_key, picture_url, picture_data,
                 status, created_at, updated_at)
                VALUES ($device, $employee, $timestamp, $key, $picture_url, $picture_data,
                 'pending', $now, $now);
                SELECT id FROM attendance_queue WHERE source_key = $key;
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$device", attendance.DeviceId);
            command.Parameters.AddWithValue("$employee", attendance.EmployeeNumber);
            command.Parameters.AddWithValue("$timestamp", attendance.Timestamp.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$key", attendance.SourceRecordKey);
            command.Parameters.AddWithValue("$picture_url",
                attendance.PictureUrl is null ? DBNull.Value : attendance.PictureUrl);
            command.Parameters.AddWithValue("$picture_data",
                attendance.PictureData is null ? DBNull.Value : attendance.PictureData);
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
                   picture_url, picture_data
            FROM attendance_queue
            WHERE status IN ('pending','failed')
              AND (status='pending' OR attempt_count < 10)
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
                reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7));
            result.Add(new QueuedAttendance(id, attendance, reader.GetInt32(5)));
        }
        return result;
    }

    public async Task MarkSubmittedAsync(long queueId, CancellationToken cancellationToken)
    {
        await UpdateAsync(queueId, "submitted", null, cancellationToken);
    }

    public async Task MarkCheckinAndAttachmentAsync(
        long queueId,
        string? checkinName,
        bool attachmentSent,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE attendance_queue
            SET checkin_sent=1,
                attachment_sent=$attachment,
                erpnext_checkin_name=$checkin,
                updated_at=$now
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$attachment", attachmentSent ? 1 : 0);
        command.Parameters.AddWithValue("$checkin", checkinName is null ? DBNull.Value : checkinName);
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
            SET status='pending', updated_at=$now
            WHERE status IN ('failed','blocked')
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
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, employee_number, timestamp_utc, device_id, status,
                   CASE WHEN picture_url IS NOT NULL OR picture_data IS NOT NULL THEN 1 ELSE 0 END,
                   COALESCE(checkin_sent,0),
                   COALESCE(attachment_sent,0),
                   erpnext_checkin_name,
                   COALESCE(last_error,'')
            FROM attendance_queue
            ORDER BY id DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", maxCount);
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
                reader.GetString(9)));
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
