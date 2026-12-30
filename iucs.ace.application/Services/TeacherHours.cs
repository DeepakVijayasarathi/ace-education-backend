using System.Globalization;
using System.Text.Json;
using iucs.ace.application.Common;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>The working hours teachers gave on their details form, for choosing demo times by itself.</summary>
    internal static class TeacherHours
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// Tells whether a teacher works for the whole of a time. One without a linked form, or with no
        /// hours on it, has said nothing and counts as free.
        /// </summary>
        public static async Task<Func<Guid, DateTime, DateTime, bool>> LoadAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
        {
            var rows = await unitOfWork.Repository<TeacherDetail>().Query()
                .Where(d => d.TeacherProfileId != null)
                .Select(d => new { Teacher = d.TeacherProfileId!.Value, d.WorkingHoursJson }).ToListAsync(cancellationToken);
            var hours = rows.GroupBy(r => r.Teacher).ToDictionary(g => g.Key, g => g.SelectMany(r => Periods(r.WorkingHoursJson)).ToList());
            return (teacher, startUtc, endUtc) =>
            {
                if (!hours.TryGetValue(teacher, out var periods) || periods.Count == 0) return true;
                var start = startUtc.Add(IstTime.Offset);
                var length = endUtc - startUtc;
                return periods.Any(p => p.Day == (int)start.DayOfWeek && p.From <= start.TimeOfDay && p.To >= start.TimeOfDay + length);
            };
        }

        private static List<(int Day, TimeSpan From, TimeSpan To)> Periods(string json)
        {
            List<WorkingHourDto>? hours;
            try { hours = JsonSerializer.Deserialize<List<WorkingHourDto>>(json, Json); }
            catch (JsonException) { return []; }

            static TimeSpan? Time(string? value) =>
                TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time.ToTimeSpan() : null;

            var result = new List<(int Day, TimeSpan From, TimeSpan To)>();
            foreach (var hour in (hours ?? []).Where(h => h is not null).OrderBy(h => h.Day).ThenBy(h => h.From, StringComparer.Ordinal))
            {
                if (Time(hour.From) is not { } from || Time(hour.To) is not { } to) continue;
                // Two periods that touch are one, so a class may run across the join.
                if (result.Count > 0 && result[^1].Day == hour.Day && result[^1].To >= from)
                    result[^1] = (hour.Day, result[^1].From, to > result[^1].To ? to : result[^1].To);
                else result.Add((hour.Day, from, to));
            }

            return result;
        }
    }
}
