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
                CREATE INDEX IF NOT EXISTS idx_attendance_queue_status ON attendance_queue(status, id);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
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
                (device_id, employee_number, timestamp_utc, source_key, status, created_at, updated_at)
                VALUES ($device, $employee, $timestamp, $key, 'pending', $now, $now);
                SELECT id FROM attendance_queue WHERE source_key = $key;
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$device", attendance.DeviceId);
            command.Parameters.AddWithValue("$employee", attendance.EmployeeNumber);
            command.Parameters.AddWithValue("$timestamp", attendance.Timestamp.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$key", attendance.SourceRecordKey);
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
            SELECT id, device_id, employee_number, timestamp_utc, source_key, attempt_count
            FROM attendance_queue
            WHERE status IN ('pending','failed')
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
                reader.GetString(4));
            result.Add(new QueuedAttendance(id, attendance, reader.GetInt32(5)));
        }
        return result;
    }

    public async Task MarkSubmittedAsync(long queueId, CancellationToken cancellationToken)
    {
        await UpdateAsync(queueId, "submitted", null, cancellationToken);
    }

    public async Task MarkFailedAsync(long queueId, string error, CancellationToken cancellationToken)
    {
        await UpdateAsync(queueId, "failed", error, cancellationToken);
    }

    public async Task<int> CountPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM attendance_queue WHERE status IN ('pending','failed')";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<QueueFailure>> GetRecentFailuresAsync(
        int maxCount,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, employee_number, timestamp_utc, device_id, attempt_count, COALESCE(last_error,'')
            FROM attendance_queue
            WHERE status='failed'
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
                reader.GetString(5)));
        }
        return failures;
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
