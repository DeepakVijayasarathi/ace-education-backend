namespace iucs.ace.application.Common
{
    /// <summary>
    /// A batch for families abroad keeps its class time on their clock, so weekly slots are read
    /// in the batch's own zone and daylight saving moves the UTC instant, not the class time.
    /// Batches without a zone give their slots in UTC, as before.
    /// </summary>
    public static class BatchClock
    {
        public static TimeZoneInfo Zone(string? timeZoneId) =>
            string.IsNullOrEmpty(timeZoneId) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);

        public static DateTime ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
        {
            var local = date.ToDateTime(time, DateTimeKind.Unspecified);
            // The hour skipped when clocks go forward doesn't exist; hold the class an hour later.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, zone), DateTimeKind.Utc);
        }

        /// <summary>The instant as a clock in the zone reads it.</summary>
        public static DateTime Local(DateTime utc, TimeZoneInfo zone) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
    }
}
