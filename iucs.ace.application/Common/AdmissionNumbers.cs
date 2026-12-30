using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Common
{
    /// <summary>Hands out ACE-{year}-{sequence} admission numbers, one per child, sequential within a year.</summary>
    public static class AdmissionNumbers
    {
        private const int MaxAttempts = 5;

        public static string Format(int year, int sequence) => $"ACE-{year}-{sequence:D4}";

        /// <summary>The year a moment falls in on the school's (India) calendar.</summary>
        public static int YearOf(DateTime utc) => utc.AddMinutes(330).Year;

        /// <summary>
        /// Returns the child's number, assigning the next free one first if they have none. Safe to
        /// call repeatedly and from concurrent requests. Saves on its own, so call it after the
        /// caller's own changes are saved.
        /// </summary>
        public static async Task<string> EnsureAsync(
            IUnitOfWork unitOfWork, Guid childId, int year, CancellationToken cancellationToken = default)
        {
            var repository = unitOfWork.Repository<AdmissionNumber>();
            for (var attempt = 1; ; attempt++)
            {
                AdmissionNumber? staged = null;
                try
                {
                    return await unitOfWork.ExecuteInSerializableTransactionAsync(async ct =>
                    {
                        // Deleted rows count too: a number is never handed out a second time.
                        var existing = await repository.Query().IgnoreQueryFilters()
                            .Where(n => n.ChildId == childId)
                            .Select(n => n.Number)
                            .FirstOrDefaultAsync(ct);
                        if (existing is not null)
                        {
                            return existing;
                        }

                        var last = await repository.Query().IgnoreQueryFilters()
                            .Where(n => n.Year == year)
                            .MaxAsync(n => (int?)n.Sequence, ct) ?? 0;
                        staged = new AdmissionNumber
                        {
                            ChildId = childId,
                            Year = year,
                            Sequence = last + 1,
                            Number = Format(year, last + 1),
                        };
                        await repository.AddAsync(staged, ct);
                        await unitOfWork.SaveChangesAsync(ct);
                        return staged.Number;
                    }, cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // Someone else took that number first. Removing a never-saved entity just
                    // detaches it, so neither the next attempt nor the caller's next save repeats it.
                    if (staged is not null)
                    {
                        repository.Remove(staged);
                    }

                    if (attempt >= MaxAttempts)
                    {
                        throw;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt + Random.Shared.Next(30)), cancellationToken);
                }
            }
        }
    }
}
