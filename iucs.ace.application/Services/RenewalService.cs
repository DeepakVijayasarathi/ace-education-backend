using iucs.ace.application.Common.Exceptions;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public class RenewalDto
    {
        public Guid ChildId { get; set; }
        public Guid StudentUserId { get; set; }
        public string ChildName { get; set; } = null!;
        public string ParentName { get; set; } = null!;
        public string Email { get; set; } = null!;
        public string? Phone { get; set; }
        /// <summary>"Plan" (subscription ending) or "Classes" (batch nearly used up).</summary>
        public string Kind { get; set; } = null!;
        public string Detail { get; set; } = null!;
        public DateTime? LastRemindedAtUtc { get; set; }
    }

    public class UpcomingBatchDto
    {
        public string Name { get; set; } = null!;
        public string Course { get; set; } = null!;
        public DateOnly StartDate { get; set; }
        public int SeatsLeft { get; set; }
    }

    public class RenewalBoardDto
    {
        public List<RenewalDto> Due { get; set; } = [];
        public List<UpcomingBatchDto> UpcomingBatches { get; set; } = [];
    }

    public interface IRenewalService
    {
        Task<RenewalBoardDto> GetBoardAsync(CancellationToken cancellationToken = default);
        Task RemindAsync(Guid childId, string kind, CancellationToken cancellationToken = default);
        /// <summary>The daily run: does nothing unless an admin switched automatic reminders on.</summary>
        Task<int> RemindAutomaticallyAsync(CancellationToken cancellationToken = default);
    }

    public class RenewalService : IRenewalService
    {
        public const string TemplateKey = "renewal-reminder";
        public const string AutoSetting = "renewal.autoRemind";
        public const int PlanDays = 14;
        public const int ClassesLeft = 3;
        public const int UpcomingDays = 45;

        private readonly IUnitOfWork _unitOfWork;
        private readonly INotificationService _notifications;

        public RenewalService(IUnitOfWork unitOfWork, INotificationService notifications)
        {
            _unitOfWork = unitOfWork;
            _notifications = notifications;
        }

        public async Task<RenewalBoardDto> GetBoardAsync(CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            var today = DateOnly.FromDateTime(now);
            var planEnd = today.AddDays(PlanDays);

            var plans = await _unitOfWork.Repository<Subscription>().Query()
                .Where(s => s.Status == SubscriptionStatus.Active && s.EndDate != null && s.EndDate >= today && s.EndDate <= planEnd)
                .Select(s => new
                {
                    s.ChildId, s.Child.FirstName, s.Child.LastName,
                    UserId = s.StudentProfile.User.Id, StudentFirst = s.StudentProfile.User.FirstName, StudentLast = s.StudentProfile.User.LastName,
                    s.StudentProfile.User.Email, s.StudentProfile.User.Phone,
                    Plan = s.PackagePlan.Name, s.EndDate,
                })
                .ToListAsync(cancellationToken);

            var ending = await _unitOfWork.Repository<Batch>().Query()
                .Where(b => b.Status == BatchStatus.Active)
                .Select(b => new
                {
                    b.Id, b.Name,
                    Held = _unitOfWork.Repository<domain.Entities.Sessions.ClassSession>().Query()
                        .Count(s => s.BatchId == b.Id && s.Status == SessionStatus.Completed),
                    Left = _unitOfWork.Repository<domain.Entities.Sessions.ClassSession>().Query()
                        .Count(s => s.BatchId == b.Id && s.Status == SessionStatus.Scheduled && s.ScheduledStartAtUtc > now),
                })
                .ToListAsync(cancellationToken);
            // A batch with no classes held yet is new, not finishing.
            var low = ending.Where(b => b.Held > 0 && b.Left <= ClassesLeft).ToDictionary(b => b.Id);
            var lowIds = low.Keys.ToList();

            var members = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => lowIds.Contains(e.BatchId) && e.Status == EnrollmentStatus.Active)
                .Select(e => new
                {
                    e.BatchId, e.ChildId, e.Child.FirstName, e.Child.LastName,
                    UserId = e.Child.StudentProfile.User.Id, StudentFirst = e.Child.StudentProfile.User.FirstName, StudentLast = e.Child.StudentProfile.User.LastName,
                    e.Child.StudentProfile.User.Email, e.Child.StudentProfile.User.Phone,
                })
                .ToListAsync(cancellationToken);

            var due = plans.Select(p => new RenewalDto
            {
                ChildId = p.ChildId, StudentUserId = p.UserId, Kind = "Plan",
                ChildName = $"{p.FirstName} {p.LastName}".Trim(), ParentName = $"{p.StudentFirst} {p.StudentLast}".Trim(),
                Email = p.Email, Phone = p.Phone,
                Detail = $"The {p.Plan} plan for {p.FirstName} ends on {p.EndDate:d MMMM yyyy}.",
            })
            .Concat(members.Select(m => new RenewalDto
            {
                ChildId = m.ChildId, StudentUserId = m.UserId, Kind = "Classes",
                ChildName = $"{m.FirstName} {m.LastName}".Trim(), ParentName = $"{m.StudentFirst} {m.StudentLast}".Trim(),
                Email = m.Email, Phone = m.Phone,
                Detail = low[m.BatchId].Left == 0
                    ? $"{m.FirstName} has no more classes scheduled in {low[m.BatchId].Name}."
                    : $"{m.FirstName} has {low[m.BatchId].Left} class(es) left in {low[m.BatchId].Name}.",
            }))
            .ToList();

            var userIds = due.Select(d => d.StudentUserId).Distinct().ToList();
            var sent = await _unitOfWork.Repository<Notification>().Query()
                .Where(n => n.TemplateKey == TemplateKey && userIds.Contains(n.RecipientUserId) && n.Status != NotificationStatus.Failed)
                .Select(n => new { n.RecipientUserId, n.Subject, n.CreatedAtUtc })
                .ToListAsync(cancellationToken);
            foreach (var row in due)
            {
                row.LastRemindedAtUtc = sent
                    .Where(n => n.RecipientUserId == row.StudentUserId && (n.Subject ?? "").Contains(row.ChildName.Split(' ')[0]))
                    .Select(n => (DateTime?)n.CreatedAtUtc)
                    .Max();
            }

            var until = today.AddDays(UpcomingDays);
            var upcoming = await _unitOfWork.Repository<Batch>().Query()
                .Where(b => b.Status == BatchStatus.Active && b.StartDate != null && b.StartDate >= today && b.StartDate <= until)
                .OrderBy(b => b.StartDate)
                .Select(b => new UpcomingBatchDto
                {
                    Name = b.Name,
                    Course = b.Course.Name,
                    StartDate = b.StartDate!.Value,
                    SeatsLeft = b.Capacity - b.Enrollments.Count(e => !e.IsDeleted && e.Status == EnrollmentStatus.Active),
                })
                .ToListAsync(cancellationToken);

            return new RenewalBoardDto
            {
                Due = due.OrderBy(d => d.LastRemindedAtUtc != null).ThenBy(d => d.ChildName).ToList(),
                UpcomingBatches = upcoming.Where(b => b.SeatsLeft > 0).ToList(),
            };
        }

        public async Task RemindAsync(Guid childId, string kind, CancellationToken cancellationToken = default)
        {
            var board = await GetBoardAsync(cancellationToken);
            var row = board.Due.FirstOrDefault(d => d.ChildId == childId && d.Kind == kind)
                ?? throw new NotFoundException("This child no longer needs a renewal reminder.");
            if (row.LastRemindedAtUtc > DateTime.UtcNow.AddDays(-1))
                throw new ConflictException("A reminder already went to this family in the last day.");
            await SendAsync(row, cancellationToken);
        }

        public async Task<int> RemindAutomaticallyAsync(CancellationToken cancellationToken = default)
        {
            var on = await _unitOfWork.Repository<AppSetting>().ExistsAsync(s => s.Key == AutoSetting && s.Value == "true", cancellationToken);
            if (!on) return 0;

            var board = await GetBoardAsync(cancellationToken);
            // One email per child a fortnight, whichever reason applies.
            var rows = board.Due
                .Where(d => !(d.LastRemindedAtUtc > DateTime.UtcNow.AddDays(-PlanDays)))
                .DistinctBy(d => d.ChildId)
                .ToList();
            foreach (var row in rows) await SendAsync(row, cancellationToken);
            return rows.Count;
        }

        private async Task SendAsync(RenewalDto row, CancellationToken cancellationToken)
        {
            await _notifications.SendTemplatedEmailAsync(
                row.StudentUserId,
                row.Email,
                NotificationType.PaymentReminder,
                TemplateKey,
                new Dictionary<string, string>
                {
                    ["ParentFirstName"] = row.ParentName.Split(' ')[0],
                    ["ChildName"] = row.ChildName,
                    ["Detail"] = row.Detail,
                },
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}
