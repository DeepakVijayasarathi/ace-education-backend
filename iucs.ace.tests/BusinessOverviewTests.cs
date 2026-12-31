using iucs.ace.application.Common;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Payouts;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    public class BusinessOverviewTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        private BusinessOverviewService Service()
        {
            var templates = new EmailTemplateService(_db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser), new MemoryCache(new MemoryCacheOptions()));
            return new BusinessOverviewService(_db.UnitOfWork, new RenewalService(
                _db.UnitOfWork, new NotificationService(_db.UnitOfWork, new FakeEmailSender(), templates, NullLogger<NotificationService>.Instance)));
        }

        [Fact]
        public async Task An_empty_academy_has_no_percentages_and_no_target()
        {
            var o = await Service().GetAsync();

            Assert.Equal(0, o.TotalStudents);
            Assert.Null(o.TotalStudentsGrowthPercent);
            Assert.Null(o.RevenueGrowthPercent);
            Assert.Null(o.MonthlyTarget);
            Assert.Null(o.Admissions.ConversionRatePercent);
            Assert.Null(o.Teachers.AttendancePercent);
            Assert.Equal(12, o.RevenueTrend.Count);
        }

        [Fact]
        public async Task Every_figure_comes_from_the_records()
        {
            var now = DateTime.UtcNow;
            var today = IstTime.Today;
            // A batch can't hold two classes at the same moment, so each is a second earlier.
            var seconds = 0;
            var studentUser = await _db.SeedUserAsync("p@test.com", "x", UserRole.Student);
            var benUser = await _db.SeedUserAsync("p2@test.com", "x", UserRole.Student);
            var teacherUser = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var parent = new StudentProfile { UserId = studentUser.Id };
            var benProfile = new StudentProfile { UserId = benUser.Id };
            var teacher = new TeacherProfile { UserId = teacherUser.Id };
            var category = new CourseCategory { Name = "Phonics", DepartmentId = WellKnownDepartments.Phonics };
            var course = new Course { CourseCategory = category, Name = "Phonics 1", DepartmentId = WellKnownDepartments.Phonics, TotalSessions = 24, DurationMinutes = 45 };
            var batch = new Batch { Course = course, TeacherProfile = teacher, Name = "Morning", Capacity = 5 };
            var asha = new Child { StudentProfile = parent, FirstName = "Asha", LastName = "Rao" };
            var ben = new Child { StudentProfile = benProfile, FirstName = "Ben", LastName = "Rao", IsActive = false };
            var account = new PaymentAccount { Name = "A", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "test", GatewayAccountRef = "ref" };
            var invoice = new Invoice
            {
                InvoiceNumber = "INV-1", StudentProfile = parent, Child = asha, Course = course, PaymentAccount = account,
                DepartmentId = WellKnownDepartments.Phonics, Amount = 1000, AmountPaid = 400, DueDate = today, IssuedAtUtc = now,
                Status = InvoiceStatus.PartiallyPaid,
            };
            ClassSession Class(SessionStatus status, DateTime? at = null)
            {
                var start = at ?? now.AddSeconds(-++seconds);
                return new ClassSession { Batch = batch, TeacherProfile = teacher, Status = status, ScheduledStartAtUtc = start, ScheduledEndAtUtc = start };
            }
            var replaced = Class(SessionStatus.TeacherNoShow);
            var next = Class(SessionStatus.CarriedForward, now.AddDays(1));
            next.CarriedForwardFromSession = replaced;
            _db.Context.AddRange(
                parent, benProfile, teacher, category, course, batch, asha, ben, account, invoice,
                new BatchEnrollment { Batch = batch, Child = asha },
                new PaymentTransaction { Invoice = invoice, PaymentAccount = account, Amount = 400, Status = TransactionStatus.Success, PaidAtUtc = now },
                Class(SessionStatus.Completed), Class(SessionStatus.Completed), Class(SessionStatus.StudentNoShow), replaced, next,
                new Payout { TeacherProfile = teacher, PeriodYear = 2020, PeriodMonth = 1, Status = PayoutStatus.Finalized, TotalAmount = 250 },
                new Payout { TeacherProfile = teacher, PeriodYear = 2020, PeriodMonth = 2, Status = PayoutStatus.Paid, TotalAmount = 900 },
                // One family: it enquired, then booked a demo from the same number and enrolled.
                new Lead { Name = "Lead", Phone = "+91 98765 43210", FollowUpOn = today },
                new DemoBooking { ParentName = "Lead", ParentEmail = "l@test.com", ParentPhone = "9876543210", ChildName = "Chi", ConversionStatus = ConversionStatus.Enrolled },
                new Lead { Name = "Other", Email = "other@test.com", Status = LeadStatus.Lost, FollowUpOn = today },
                new AppSetting { Category = SettingCategory.General, Key = BusinessOverviewService.TargetKey, Value = "2000" });
            await _db.Context.SaveChangesAsync();

            _db.Context.Add(new AlumniRecord { ChildId = ben.Id, Status = AlumniStatus.Left, LeftOn = today });
            await _db.Context.SaveChangesAsync();

            var o = await Service().GetAsync();

            Assert.Equal((2, 1), (o.TotalStudents, o.ActiveStudents));
            Assert.Equal((400m, 600m, 2000m), (o.RevenueThisMonth, o.PendingFees, o.MonthlyTarget));
            Assert.Equal((2, 1, 1), (o.Admissions.NewEnquiries, o.Admissions.AdmissionsClosed, o.Admissions.FollowUpsDue));
            Assert.Equal(50, o.Admissions.ConversionRatePercent);
            var row = Assert.Single(o.Courses);
            Assert.Equal(("Phonics 1", 1, 400m), (row.Name, row.ActiveStudents, row.Revenue));
            Assert.Equal((1, 2, 250m), (o.Teachers.ActiveTeachers, o.Teachers.ClassesConducted, o.Teachers.PaymentsPayable));
            Assert.Equal(75, o.Teachers.AttendancePercent);
            Assert.Equal((2, 1), (o.Retention.NewStudents, o.Retention.Discontinued));
            Assert.Equal((1, 1), (o.Attention.FeeReminders, o.Attention.MissedClasses));
        }
    }
}
