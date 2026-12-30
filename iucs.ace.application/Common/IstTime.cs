namespace iucs.ace.application.Common
{
    /// <summary>
    /// The academy's own calendar (India, UTC+5:30, no daylight saving). A salary month or a "classes
    /// on this day" filter means the Indian day, which starts at 18:30 UTC the evening before.
    /// </summary>
    public static class IstTime
    {
        public static readonly TimeSpan Offset = TimeSpan.FromMinutes(330);

        public static DateOnly Today => DateOf(DateTime.UtcNow);

        public static DateOnly DateOf(DateTime utc) => DateOnly.FromDateTime(utc.Add(Offset));

        public static DateTime StartOfDayUtc(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).Subtract(Offset);

        /// <summary>The month's bounds, end exclusive. The end comes from the next month's own first
        /// day: adding a month to the already shifted start gives 30 Dec for December.</summary>
        public static (DateTime StartUtc, DateTime EndUtc) MonthUtc(int year, int month)
        {
            var firstDay = new DateOnly(year, month, 1);
            return (StartOfDayUtc(firstDay), StartOfDayUtc(firstDay.AddMonths(1)));
        }
    }
}
