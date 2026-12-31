using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Billing;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace iucs.ace.tests
{
    public class FinanceTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        private AuditLogService Audit => new(_db.UnitOfWork, _db.CurrentUser);

        private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

        private async Task<(Child Child, Invoice Invoice)> SeedInvoiceAsync(decimal amount = 1000m)
        {
            var user = await _db.SeedUserAsync("p@test.com", "x", UserRole.Student);
            var child = new Child { StudentProfile = new StudentProfile { UserId = user.Id }, FirstName = "Asha", LastName = "Rao" };
            var account = new PaymentAccount { Name = "A", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "test", GatewayAccountRef = "ref" };
            _db.Context.AddRange(child, account);
            var invoice = new Invoice
            {
                InvoiceNumber = "INV-1",
                StudentProfile = child.StudentProfile,
                ChildId = child.Id,
                PaymentAccount = account,
                DepartmentId = WellKnownDepartments.Phonics,
                Amount = amount,
                DueDate = Today.AddDays(-5),
                IssuedAtUtc = DateTime.UtcNow,
                Status = InvoiceStatus.Overdue,
            };
            _db.Context.Add(invoice);
            await _db.Context.SaveChangesAsync();
            return (child, invoice);
        }

        [Theory]
        [InlineData(ScholarshipType.Percent, 25, 1000, 1, 250)]
        [InlineData(ScholarshipType.Fixed, 300, 1000, 1, 300)]
        [InlineData(ScholarshipType.Fixed, 5000, 1000, 1, 1000)]
        [InlineData(ScholarshipType.Fixed, 830, 100, 83, 10)]
        public void Discount_is_worked_out_and_never_exceeds_the_amount(
            ScholarshipType type, double value, double amount, double rate, double expected)
        {
            Assert.Equal((decimal)expected, ScholarshipDiscounts.Calculate(type, (decimal)value, (decimal)amount, (decimal)rate));
        }

        [Fact]
        public async Task The_best_award_is_applied_once_and_recorded()
        {
            var (child, invoice) = await SeedInvoiceAsync();
            var service = new ScholarshipService(_db.UnitOfWork, Audit);
            var small = await service.SaveSchemeAsync(null, new SaveScholarshipSchemeRequest { Name = "Sibling", Type = ScholarshipType.Percent, Value = 10 });
            var big = await service.SaveSchemeAsync(null, new SaveScholarshipSchemeRequest { Name = "Merit", Type = ScholarshipType.Fixed, Value = 400 });
            await service.AwardAsync(new AwardScholarshipRequest { SchemeId = small.Id, ChildId = child.Id, ValidFrom = Today });
            await service.AwardAsync(new AwardScholarshipRequest { SchemeId = big.Id, ChildId = child.Id, ValidFrom = Today });

            await ScholarshipDiscounts.ApplyAsync(_db.UnitOfWork, Audit, invoice, default);
            await _db.UnitOfWork.SaveChangesAsync();

            Assert.Equal(600m, invoice.Amount);
            var record = await _db.Context.Set<InvoiceDiscount>().SingleAsync();
            Assert.Equal(("Merit", 1000m, 400m), (record.SchemeName, record.OriginalAmount, record.DiscountAmount));
        }

        [Fact]
        public async Task A_discount_on_a_not_yet_added_invoice_still_points_at_it()
        {
            var (child, seeded) = await SeedInvoiceAsync();
            var service = new ScholarshipService(_db.UnitOfWork, Audit);
            var scheme = await service.SaveSchemeAsync(null, new SaveScholarshipSchemeRequest { Name = "Sibling", Type = ScholarshipType.Percent, Value = 10 });
            await service.AwardAsync(new AwardScholarshipRequest { SchemeId = scheme.Id, ChildId = child.Id, ValidFrom = Today });

            var invoice = new Invoice
            {
                InvoiceNumber = "INV-2",
                StudentProfileId = seeded.StudentProfileId,
                ChildId = child.Id,
                PaymentAccountId = seeded.PaymentAccountId,
                DepartmentId = seeded.DepartmentId,
                Amount = 1000,
                DueDate = Today,
                IssuedAtUtc = DateTime.UtcNow,
            };
            await ScholarshipDiscounts.ApplyAsync(_db.UnitOfWork, Audit, invoice, default);
            await _db.UnitOfWork.Repository<Invoice>().AddAsync(invoice);
            await _db.UnitOfWork.SaveChangesAsync();

            var listed = Assert.Single(await service.ListDiscountsAsync());
            Assert.Equal((invoice.Id, "INV-2"), (listed.InvoiceId, listed.InvoiceNumber));
        }

        [Fact]
        public async Task A_revoked_award_changes_nothing()
        {
            var (child, invoice) = await SeedInvoiceAsync();
            var service = new ScholarshipService(_db.UnitOfWork, Audit);
            var scheme = await service.SaveSchemeAsync(null, new SaveScholarshipSchemeRequest { Name = "Full", Type = ScholarshipType.Percent, Value = 100 });
            var award = await service.AwardAsync(new AwardScholarshipRequest { SchemeId = scheme.Id, ChildId = child.Id, ValidFrom = Today });
            await service.RevokeAsync(award.Id);

            await ScholarshipDiscounts.ApplyAsync(_db.UnitOfWork, Audit, invoice, default);

            Assert.Equal(1000m, invoice.Amount);
        }

        [Fact]
        public async Task A_promise_is_kept_when_paid_and_counts_as_recovered()
        {
            var (_, invoice) = await SeedInvoiceAsync();
            var service = new PaymentPromiseService(_db.UnitOfWork, Audit);
            var request = new SavePaymentPromiseRequest { InvoiceId = invoice.Id, PromisedDate = Today.AddDays(2), Amount = 500 };
            var promise = await service.CreateAsync(request);
            Assert.Equal(PromiseStatus.Open, promise.Status);
            await Assert.ThrowsAsync<ConflictException>(() => service.CreateAsync(request));

            _db.Context.Add(new PaymentTransaction
            {
                InvoiceId = invoice.Id,
                PaymentAccountId = invoice.PaymentAccountId,
                Amount = 500,
                Status = TransactionStatus.Success,
                PaidAtUtc = DateTime.UtcNow,
            });
            await _db.Context.SaveChangesAsync();

            var queue = await service.GetQueueAsync();
            Assert.Equal(PromiseStatus.Kept, Assert.Single(queue.Promises).Status);
            Assert.Equal(500m, queue.RecoveredInr);
        }

        [Fact]
        public async Task Expenses_are_filtered_totalled_and_exported()
        {
            var service = new ExpenseService(_db.UnitOfWork, Audit);
            var rent = await service.CreateCategoryAsync(new SaveExpenseCategoryRequest { Name = "Rent" });
            var other = await service.CreateCategoryAsync(new SaveExpenseCategoryRequest { Name = "Other" });
            await service.SaveAsync(null, new SaveExpenseRequest { CategoryId = rent.Id, SpentOn = Today, Amount = 100, Payee = "=cmd" });
            await service.SaveAsync(null, new SaveExpenseRequest { CategoryId = other.Id, SpentOn = Today.AddDays(-40), Amount = 50 });

            var list = await service.ListAsync(Today.AddDays(-7), null, null, null);
            Assert.Equal(100m, list.Total);
            Assert.Equal("Rent", Assert.Single(list.ByCategory).CategoryName);

            var csv = await service.ExportCsvAsync(null, null, rent.Id, null);
            Assert.Contains("'=cmd", csv);
            Assert.DoesNotContain("Other", csv);
        }

        [Fact]
        public async Task Attendance_is_marked_once_per_day_and_summarised()
        {
            var admin = await _db.SeedUserAsync("a@test.com", "x", UserRole.Admin);
            var teacher = await _db.SeedUserAsync("t@test.com", "x", UserRole.Teacher);
            var parent = await _db.SeedUserAsync("p2@test.com", "x", UserRole.Student);
            var service = new StaffAttendanceService(_db.UnitOfWork, Audit);
            var date = Today.AddDays(-1);
            SaveStaffAttendanceRequest Mark(Guid userId, StaffAttendanceStatus status) =>
                new() { Date = date, Marks = [new StaffAttendanceMark { UserId = userId, Status = status }] };

            await service.SaveDayAsync(admin.Id, Mark(teacher.Id, StaffAttendanceStatus.Absent));
            await service.SaveDayAsync(admin.Id, Mark(teacher.Id, StaffAttendanceStatus.Present));
            await Assert.ThrowsAsync<DomainValidationException>(
                () => service.SaveDayAsync(admin.Id, Mark(parent.Id, StaffAttendanceStatus.Present)));

            var row = Assert.Single(await service.GetSummaryAsync(date.Year, date.Month));
            Assert.Equal((1, 0), (row.Present, row.Absent));
            Assert.Single(await service.GetMineAsync(teacher.Id, date.Year, date.Month));
            Assert.Empty(await service.GetMineAsync(parent.Id, date.Year, date.Month));
        }
    }
}
