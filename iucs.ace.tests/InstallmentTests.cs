using Xunit;
using iucs.ace.application.Common;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Enums;

namespace iucs.ace.tests
{
    public class InstallmentTests
    {
        private static readonly DateOnly Today = new(2027, 1, 15);

        private static List<InvoiceInstallment> Plan() =>
        [
            new() { Sequence = 1, DueDate = new(2027, 1, 1), Amount = 1000 },
            new() { Sequence = 2, DueDate = new(2027, 2, 1), Amount = 1000 },
            new() { Sequence = 3, DueDate = new(2027, 3, 1), Amount = 500 },
        ];

        [Fact]
        public void Money_fills_instalments_in_order()
        {
            var paid = InstallmentSchedule.Allocate(Plan(), 1400).Select(x => x.Paid);
            Assert.Equal([1000m, 400m, 0m], paid);
        }

        [Fact]
        public void Due_date_follows_the_first_unpaid_instalment_and_clears_overdue()
        {
            var invoice = new Invoice { Amount = 2500, AmountPaid = 1000, Status = InvoiceStatus.Overdue };
            InstallmentSchedule.Sync(invoice, Plan(), Today);
            Assert.Equal(new DateOnly(2027, 2, 1), invoice.DueDate);
            Assert.Equal(InvoiceStatus.PartiallyPaid, invoice.Status);
        }

        [Fact]
        public void An_instalment_already_past_stays_overdue()
        {
            var invoice = new Invoice { Amount = 2500, AmountPaid = 200, Status = InvoiceStatus.Overdue };
            InstallmentSchedule.Sync(invoice, Plan(), Today);
            Assert.Equal(new DateOnly(2027, 1, 1), invoice.DueDate);
            Assert.Equal(InvoiceStatus.Overdue, invoice.Status);
        }
    }
}
