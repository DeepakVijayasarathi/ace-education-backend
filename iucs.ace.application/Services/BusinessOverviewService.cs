using System.Globalization;
using iucs.ace.application.Common;
using iucs.ace.application.Dto.Reports;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Payouts;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IBusinessOverviewService
    {
        Task<BusinessOverviewDto> GetAsync(CancellationToken cancellationToken = default);
    }

    public class BusinessOverviewService : IBusinessOverviewService
    {
        public const string TargetKey = "revenue.monthlyTarget";
        private const int TrendMonths = 12;
        private const int LookbackDays = 30;

        private readonly IUnitOfWork _unitOfWork;
        private readonly IRenewalService _renewals;

        public BusinessOverviewService(IUnitOfWork unitOfWork, IRenewalService renewals)
        {
            _unitOfWork = unitOfWork;
            _renewals = renewals;
        }

        public async Task<BusinessOverviewDto> GetAsync(CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            var today = IstTime.DateOf(now);
            var firstDay = new DateOnly(today.Year, today.Month, 1);
            var (monthStart, monthEnd) = IstTime.MonthUtc(today.Year, today.Month);

            var children = _unitOfWork.Repository<Child>().Query();
            var total = await children.CountAsync(cancellationToken);
            var active = await children.CountAsync(c => c.IsActive, cancellationToken);
            var added = await children.CountAsync(c => c.CreatedAtUtc >= monthStart, cancellationToken);
            var addedActive = await children.CountAsync(c => c.IsActive && c.CreatedAtUtc >= monthStart, cancellationToken);
            var leavers = await _unitOfWork.Repository<AlumniRecord>().Query()
                .Where(a => a.LeftOn >= firstDay)
                .Select(a => new { a.ChildId, a.Status })
                .ToListAsync(cancellationToken);
            var leaverIds = leavers.Select(a => a.ChildId).ToList();
            var leaversHereBefore = await children
                .CountAsync(c => leaverIds.Contains(c.Id) && c.CreatedAtUtc < monthStart, cancellationToken);

            var renewalsDue = (await _renewals.GetBoardAsync(cancellationToken)).Due.Select(d => d.ChildId).Distinct().Count();
            var (trend, courseRevenue) = await RevenueAsync(firstDay, monthStart, cancellationToken);
            var received = trend[^1].Revenue;

            var open = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => i.Status == InvoiceStatus.Pending || i.Status == InvoiceStatus.PartiallyPaid || i.Status == InvoiceStatus.Overdue)
                .Select(i => new { Owed = (i.Amount - i.AmountPaid) * i.InrRate, Owner = i.ChildId ?? i.StudentProfileId })
                .ToListAsync(cancellationToken);

            return new BusinessOverviewDto
            {
                TotalStudents = total,
                TotalStudentsGrowthPercent = Growth(total, total - added),
                ActiveStudents = active,
                ActiveStudentsGrowthPercent = Growth(active, active - addedActive + leaversHereBefore),
                RevenueThisMonth = received,
                RevenueGrowthPercent = Growth(received, trend[^2].Revenue),
                PendingFees = open.Sum(i => i.Owed),
                MonthlyTarget = await TargetAsync(cancellationToken),
                RevenueTrend = trend,
                Admissions = await AdmissionsAsync(today, monthStart, monthEnd, cancellationToken),
                Courses = await CoursesAsync(courseRevenue, cancellationToken),
                Teachers = await TeachersAsync(now, monthStart, cancellationToken),
                Retention = new RetentionOverviewDto
                {
                    NewStudents = added,
                    CoursesCompleted = await _unitOfWork.Repository<BatchEnrollment>().Query()
                        .CountAsync(e => e.Status != EnrollmentStatus.Withdrawn && e.Batch.CompletedAtUtc >= monthStart, cancellationToken),
                    DueForRenewal = renewalsDue,
                    Discontinued = leavers.Count(a => a.Status == AlumniStatus.Left),
                },
                Attention = new AttentionRequiredDto
                {
                    FeeReminders = open.Where(i => i.Owed > 0).Select(i => i.Owner).Distinct().Count(),
                    MissedClasses = await MissedClassesAsync(now, cancellationToken),
                    CourseRenewals = renewalsDue,
                    ParentFeedback = await UnratedAsync(now, cancellationToken),
                },
            };
        }

        private static double? Growth(decimal current, decimal before) =>
            before <= 0 ? null : (double)Math.Round(100m * (current - before) / before, 1);

        private async Task<decimal?> TargetAsync(CancellationToken cancellationToken)
        {
            var value = await _unitOfWork.Repository<AppSetting>().Query()
                .Where(s => s.Key == TargetKey)
                .Select(s => s.Value)
                .FirstOrDefaultAsync(cancellationToken);
            return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var target) && target > 0 ? target : null;
        }

        /// <summary>The same money as the "Monthly numbers" panel: successful payments plus collections entered by hand.</summary>
        private async Task<(List<RevenuePointDto> Trend, Dictionary<string, decimal> ByCourse)> RevenueAsync(
            DateOnly firstDay, DateTime monthStart, CancellationToken cancellationToken)
        {
            var first = firstDay.AddMonths(1 - TrendMonths);
            var from = IstTime.StartOfDayUtc(first);
            var payments = await _unitOfWork.Repository<PaymentTransaction>().Query()
                .Where(t => t.Status == TransactionStatus.Success && t.PaidAtUtc != null && t.PaidAtUtc >= from)
                .Select(t => new
                {
                    PaidAtUtc = t.PaidAtUtc!.Value,
                    Amount = t.Amount * t.Invoice.InrRate,
                    Course = t.Invoice.Course != null ? t.Invoice.Course.Name
                        : t.Invoice.Subscription != null && t.Invoice.Subscription.PackagePlan.Course != null
                            ? t.Invoice.Subscription.PackagePlan.Course.Name : null,
                })
                .ToListAsync(cancellationToken);
            var manual = await _unitOfWork.Repository<ManualCollection>().Query()
                .Where(m => m.CollectedAtUtc >= from)
                .Select(m => new { m.CollectedAtUtc, m.Amount })
                .ToListAsync(cancellationToken);

            var all = payments.Select(p => (p.PaidAtUtc, p.Amount, Course: p.Course ?? "Other fees"))
                .Concat(manual.Select(m => (PaidAtUtc: m.CollectedAtUtc, m.Amount, Course: "Other fees")))
                .ToList();
            var byMonth = all.ToLookup(p => { var d = IstTime.DateOf(p.PaidAtUtc); return (d.Year, d.Month); }, p => p.Amount);
            var trend = Enumerable.Range(0, TrendMonths)
                .Select(first.AddMonths)
                .Select(m => new RevenuePointDto { Month = m.ToString("MMM", CultureInfo.InvariantCulture), Revenue = byMonth[(m.Year, m.Month)].Sum() })
                .ToList();
            var byCourse = all.Where(p => p.PaidAtUtc >= monthStart)
                .GroupBy(p => p.Course)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
            return (trend, byCourse);
        }

        private async Task<List<CoursePerformanceDto>> CoursesAsync(Dictionary<string, decimal> revenue, CancellationToken cancellationToken)
        {
            var students = (await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => e.Status == EnrollmentStatus.Active && e.Batch.Status == BatchStatus.Active)
                    .Select(e => new { e.Batch.Course.Name, e.ChildId })
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .GroupBy(e => e.Name)
                .ToDictionary(g => g.Key, g => g.Count());
            return students.Keys.Union(revenue.Keys)
                .Select(name => new CoursePerformanceDto
                {
                    Name = name,
                    ActiveStudents = students.GetValueOrDefault(name),
                    Revenue = revenue.GetValueOrDefault(name),
                })
                .OrderByDescending(c => c.Revenue).ThenByDescending(c => c.ActiveStudents).ThenBy(c => c.Name)
                .ToList();
        }

        private async Task<AdmissionsPipelineDto> AdmissionsAsync(
            DateOnly today, DateTime monthStart, DateTime monthEnd, CancellationToken cancellationToken)
        {
            var leads = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.CreatedAtUtc >= monthStart)
                .Select(l => new { l.Id, l.Phone, l.Email, Enrolled = l.Status == LeadStatus.Enrolled })
                .ToListAsync(cancellationToken);
            var inquiries = await _unitOfWork.Repository<StoreInquiry>().Query()
                .Where(i => i.CreatedAtUtc >= monthStart)
                .Select(i => new { i.Id, Phone = (string?)i.ParentPhone, Email = (string?)i.ParentEmail })
                .ToListAsync(cancellationToken);
            var bookings = await _unitOfWork.Repository<DemoBooking>().Query()
                .Where(b => b.CreatedAtUtc >= monthStart)
                .Select(b => new
                {
                    b.Id, Phone = b.ParentPhone, Email = (string?)b.ParentEmail,
                    Enrolled = b.ConversionStatus == ConversionStatus.Enrolled || b.ConversionStatus == ConversionStatus.ReadyForEnrollment,
                })
                .ToListAsync(cancellationToken);

            // One family often shows up twice: an enquiry first, then the demo booked from it.
            var families = new List<(string Phone, string Email, bool Enrolled)>();
            foreach (var (phone, email, enrolled) in leads.Select(l => (Digits(l.Phone), Clean(l.Email), l.Enrolled))
                .Concat(inquiries.Select(i => (Digits(i.Phone), Clean(i.Email), false)))
                .Concat(bookings.Select(b => (Digits(b.Phone), Clean(b.Email), b.Enrolled))))
            {
                var at = families.FindIndex(f => (phone != "" && f.Phone == phone) || (email != "" && f.Email == email));
                if (at < 0)
                {
                    families.Add((phone, email, enrolled));
                }
                else
                {
                    var f = families[at];
                    families[at] = (f.Phone != "" ? f.Phone : phone, f.Email != "" ? f.Email : email, f.Enrolled || enrolled);
                }
            }

            var closed = families.Count(f => f.Enrolled);
            return new AdmissionsPipelineDto
            {
                NewEnquiries = families.Count,
                FollowUpsDue =
                    await _unitOfWork.Repository<Lead>().Query().CountAsync(
                        l => l.FollowUpOn != null && l.FollowUpOn <= today && l.Status != LeadStatus.Enrolled && l.Status != LeadStatus.Lost, cancellationToken)
                    + await _unitOfWork.Repository<DemoBooking>().Query().CountAsync(
                        b => b.NextFollowUpOn != null && b.NextFollowUpOn <= today
                            && b.ConversionStatus != ConversionStatus.Enrolled && b.ConversionStatus != ConversionStatus.ReadyForEnrollment
                            && b.ConversionStatus != ConversionStatus.NotInterested, cancellationToken),
                DemoClasses = await _unitOfWork.Repository<ClassSession>().Query().CountAsync(
                    s => s.Type == SessionType.Demo && s.ScheduledStartAtUtc >= monthStart && s.ScheduledStartAtUtc < monthEnd
                        && s.Status != SessionStatus.Cancelled && s.Status != SessionStatus.Rescheduled, cancellationToken),
                AdmissionsClosed = closed,
                ConversionRatePercent = families.Count == 0 ? null : Math.Round(100.0 * closed / families.Count, 1),
            };
        }

        private async Task<TeacherOverviewDto> TeachersAsync(DateTime now, DateTime monthStart, CancellationToken cancellationToken)
        {
            var byStatus = await _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.ScheduledStartAtUtc >= monthStart && s.ScheduledStartAtUtc <= now)
                .GroupBy(s => s.Status)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            var completed = byStatus.GetValueOrDefault(SessionStatus.Completed);
            // The teacher was there when only the student didn't come.
            var came = completed + byStatus.GetValueOrDefault(SessionStatus.StudentNoShow);
            var due = came + byStatus.GetValueOrDefault(SessionStatus.TeacherNoShow);
            var payable = await _unitOfWork.Repository<Payout>().Query()
                .Where(p => p.Status != PayoutStatus.Paid)
                .Select(p => p.TotalAmount)
                .ToListAsync(cancellationToken);
            return new TeacherOverviewDto
            {
                ActiveTeachers = await _unitOfWork.Repository<TeacherProfile>().Query()
                    .CountAsync(t => t.User.Status == UserStatus.Active, cancellationToken),
                ClassesConducted = completed,
                AttendancePercent = due == 0 ? null : Math.Round(100.0 * came / due, 1),
                PaymentsPayable = payable.Sum(),
            };
        }

        private Task<int> MissedClassesAsync(DateTime now, CancellationToken cancellationToken)
        {
            var since = now.AddDays(-LookbackDays);
            var sessions = _unitOfWork.Repository<ClassSession>().Query();
            return sessions.CountAsync(s => s.ScheduledStartAtUtc >= since
                && (s.Status == SessionStatus.TeacherNoShow || s.Status == SessionStatus.StudentNoShow)
                && !sessions.Any(n => n.CarriedForwardFromSessionId == s.Id || n.RescheduledFromSessionId == s.Id), cancellationToken);
        }

        /// <summary>The same finished demos and courses the parent is asked to rate (ParentFeedbackService).</summary>
        private async Task<int> UnratedAsync(DateTime now, CancellationToken cancellationToken)
        {
            var since = now.AddDays(-LookbackDays);
            var ratings = _unitOfWork.Repository<ParentFeedback>().Query();
            var demos = await _unitOfWork.Repository<DemoBooking>().Query().CountAsync(
                d => d.ClassSession != null && d.ClassSession.Status == SessionStatus.Completed
                    && (d.ClassSession.ActualEndAtUtc ?? d.ClassSession.ScheduledEndAtUtc) >= since
                    && !ratings.Any(f => f.DemoBookingId == d.Id), cancellationToken);
            var courses = await _unitOfWork.Repository<BatchEnrollment>().Query().CountAsync(
                e => e.Status != EnrollmentStatus.Withdrawn && e.Batch.CompletedAtUtc >= since
                    && !ratings.Any(f => f.BatchId == e.BatchId && f.ChildId == e.ChildId), cancellationToken);
            return demos + courses;
        }

        /// <summary>Last ten digits, so "+91 98765 43210" and "9876543210" match.</summary>
        private static string Digits(string? phone)
        {
            var digits = new string((phone ?? "").Where(char.IsDigit).ToArray());
            return digits.Length > 10 ? digits[^10..] : digits;
        }

        private static string Clean(string? email) => (email ?? "").Trim().ToLowerInvariant();
    }
}
