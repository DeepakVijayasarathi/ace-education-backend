using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Common
{
    public static class InstallmentSchedule
    {
        /// <summary>The instalments in order, each with how much of it the money received so far covers.</summary>
        public static IEnumerable<(InvoiceInstallment Part, decimal Paid)> Allocate(IEnumerable<InvoiceInstallment> parts, decimal amountPaid)
        {
            foreach (var part in parts.OrderBy(p => p.Sequence))
            {
                var paid = Math.Clamp(amountPaid, 0, part.Amount);
                amountPaid -= paid;
                yield return (part, paid);
            }
        }

        /// <summary>
        /// Moves the invoice's due date to the first instalment not yet covered, so reminders, the
        /// overdue check and fee suspension all follow the schedule without knowing about it.
        /// </summary>
        public static void Sync(Invoice invoice, IReadOnlyCollection<InvoiceInstallment> parts, DateOnly today)
        {
            if (parts.Count == 0 || invoice.Status is InvoiceStatus.Paid or InvoiceStatus.Cancelled) return;
            var next = Allocate(parts, invoice.AmountPaid).FirstOrDefault(x => x.Paid < x.Part.Amount).Part;
            if (next is null) return;
            invoice.DueDate = next.DueDate;
            if (next.DueDate >= today && invoice.Status == InvoiceStatus.Overdue)
                invoice.Status = invoice.AmountPaid > 0 ? InvoiceStatus.PartiallyPaid : InvoiceStatus.Pending;
        }
    }
}
