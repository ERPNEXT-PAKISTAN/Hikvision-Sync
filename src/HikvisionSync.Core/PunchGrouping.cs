namespace HikvisionSync.Core;

public static class PunchGrouping
{
    public static DateOnly GetShiftDate(DateTimeOffset timestamp, int shiftStartHour)
    {
        var hour = Math.Clamp(shiftStartHour, 0, 23);
        var localDate = DateOnly.FromDateTime(timestamp.DateTime);
        return timestamp.Hour < hour
            ? localDate.AddDays(-1)
            : localDate;
    }

    public static string GetAlternatingLogType(int existingCheckinCount) =>
        existingCheckinCount % 2 == 0 ? "IN" : "OUT";
}
