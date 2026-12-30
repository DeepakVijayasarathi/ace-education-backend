using iucs.ace.application.Common;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// Ties a demo booking to the enquiry it came from. Static, so the booking service needs no lead
    /// service. <see cref="LeadStageInterceptor"/> then keeps the enquiry in step with the booking.
    /// </summary>
    internal static class LeadDemoLink
    {
        private sealed record Candidate(
            Guid Id, string? Phone, LeadStatus Status, string? ChildName, string? DemoChild);

        /// <summary>The calendar day in India (UTC+5:30, no daylight saving).</summary>
        public static DateOnly IndiaDay(DateTime utc) => DateOnly.FromDateTime(utc.AddHours(5.5));

        /// <summary>A booking with no class is a direct admission: the family is in contact, with no demo.</summary>
        public static LeadStatus StageFor(ConversionStatus status, bool hasDemo) => status switch
        {
            ConversionStatus.Enrolled => LeadStatus.Enrolled,
            ConversionStatus.NotInterested => LeadStatus.Lost,
            _ => hasDemo ? LeadStatus.DemoBooked : LeadStatus.Contacted,
        };

        /// <summary>"Asha" and "asha Kumar" are one child; "Mohammed Ali" and "Mohammed Omar" are two.</summary>
        public static bool SameChild(string? a, string? b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            var (x, y) = (a.Trim() + " ", b.Trim() + " ");
            return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Links a saved booking to its enquiry, or adds one. The booking is already committed, so any
        /// failure here is only logged and leaves nothing behind for the caller's next save.
        /// </summary>
        public static async Task LinkAsync(
            IUnitOfWork unitOfWork, DemoBooking booking, DateTime? demoAtUtc, string source, Guid? leadId, ILogger logger)
        {
            var leads = unitOfWork.Repository<Lead>();
            Lead? known = null, added = null;
            (LeadStatus, DateOnly?, Guid?, string?, string?, string?, int) before = default;
            try
            {
                // No cancellation: a visitor closing the page must not leave the booking without its enquiry.
                if (await FindAsync(leads.Query(), booking, leadId, default) is { } id)
                {
                    known = await leads.GetByIdAsync(id);
                }

                if (known is not null)
                {
                    before = (known.Status, known.FollowUpOn, known.DemoBookingId, known.ChildName, known.ChildAge, known.Phone, known.Score);
                }
                else
                {
                    added = new Lead
                    {
                        Name = Clip(booking.ParentName),
                        Email = ParentLogin.IsDeliverable(booking.ParentEmail) && booking.ParentEmail.Length <= 120 ? booking.ParentEmail : null,
                        Source = source,
                    };
                }

                var lead = known ?? added!;
                lead.DemoBookingId = booking.Id;
                lead.Phone ??= booking.ParentPhone;
                if (string.IsNullOrWhiteSpace(lead.ChildName)) lead.ChildName = Clip(booking.ChildName);
                if (string.IsNullOrWhiteSpace(lead.ChildAge)) lead.ChildAge = booking.ChildAge?.ToString();
                if (lead.Status != LeadStatus.Enrolled) lead.Status = StageFor(booking.ConversionStatus, demoAtUtc is not null);
                lead.FollowUpOn = IndiaDay(demoAtUtc ?? DateTime.UtcNow);
                lead.Score = LeadScorer.Score(lead).Score;
                if (added is not null) await leads.AddAsync(added);
                await unitOfWork.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Demo booking {BookingId} could not be linked to its enquiry", booking.Id);
                if (added is not null) leads.Remove(added); // never saved, so this only forgets it
                if (known is not null && before != default)
                {
                    (known.Status, known.FollowUpOn, known.DemoBookingId, known.ChildName, known.ChildAge, known.Phone, known.Score) = before;
                }
            }
        }

        /// <summary>
        /// The enquiry this booking belongs to. A parent's second child never takes over the enquiry
        /// of the first: null then, so it gets its own.
        /// </summary>
        public static async Task<Guid?> FindAsync(
            IQueryable<Lead> leads, DemoBooking booking, Guid? leadId, CancellationToken cancellationToken)
        {
            if (leadId is not null)
            {
                var chosen = await CandidatesAsync(leads.Where(l => l.Id == leadId), cancellationToken);
                if (Pick(chosen, booking) is { } id) return id;
            }

            return Pick(await SameParentAsync(leads, booking.ParentPhone, booking.ParentEmail, cancellationToken), booking);
        }

        /// <summary>Every enquiry of one family, by the last ten digits of the phone, or by email where a phone is missing.</summary>
        public static async Task<List<Guid>> FamilyAsync(
            IQueryable<Lead> leads, string? phone, string? email, CancellationToken cancellationToken) =>
            (await SameParentAsync(leads, phone, email, cancellationToken)).Select(l => l.Id).ToList();

        /// <summary>
        /// The notes without the lines the WhatsApp bot added, which can hold a child's name. Notes cut
        /// to their full length may start inside such a line, so that first piece goes too.
        /// </summary>
        public static string? WithoutBotLines(string? notes)
        {
            const string botLine = "] WhatsApp: ";
            if (notes is null || !notes.Contains(botLine, StringComparison.Ordinal)) return notes;
            var kept = string.Join('\n', notes.Split('\n').Skip(notes.Length >= Lead.NotesMaxLength ? 1 : 0)
                .Where(l => !l.Contains(botLine, StringComparison.Ordinal))).Trim();
            return kept.Length == 0 ? null : kept;
        }

        private static async Task<List<Candidate>> SameParentAsync(
            IQueryable<Lead> leads, string? phone, string? email, CancellationToken cancellationToken)
        {
            var tail = ParentLogin.NormalizePhone(phone);
            var pattern = tail is null ? "" : LeadService.PhonePattern(tail);
            var address = ParentLogin.IsDeliverable(email) ? email!.Trim().ToLowerInvariant() : "";
            var noPhone = tail is null;
            var found = await CandidatesAsync(
                leads.Where(l => (pattern != "" && l.Phone != null && EF.Functions.Like(l.Phone, pattern))
                    || (address != "" && (noPhone || l.Phone == null) && l.Email != null && l.Email.ToLower() == address)),
                cancellationToken);
            return found.Where(l => noPhone || l.Phone is null || SameNumber(l.Phone, phone!)).ToList();
        }

        /// <summary>The same last ten digits, unless both country codes are known and differ: +91 92555 50134 is not +1 925 555 0134.</summary>
        private static bool SameNumber(string a, string b) =>
            ParentLogin.NormalizePhone(a) == ParentLogin.NormalizePhone(b)
            && (WhatsAppCampaignService.NormalisePhone(a) is not { } x || WhatsAppCampaignService.NormalisePhone(b) is not { } y || x == y);

        private static Task<List<Candidate>> CandidatesAsync(IQueryable<Lead> leads, CancellationToken cancellationToken) =>
            leads.OrderByDescending(l => l.CreatedAtUtc)
                .Select(l => new Candidate(l.Id, l.Phone, l.Status, l.ChildName, l.DemoBooking == null ? null : l.DemoBooking.ChildName))
                .ToListAsync(cancellationToken);

        private static Guid? Pick(List<Candidate> leads, DemoBooking booking) =>
            (leads.FirstOrDefault(l => SameChild(l.DemoChild ?? l.ChildName, booking.ChildName))
                // An enquiry with no booking yet is the one this booking answers. One already enrolled
                // is only that when no demo is involved: a new demo there is a new child or course.
                ?? leads.FirstOrDefault(l => l.DemoChild is null
                    && (l.Status != LeadStatus.Enrolled || (l.ChildName is null && booking.ClassSessionId is null))))?.Id;

        private static string Clip(string value) => WhatsAppBotService.Clip(value, 100);
    }
}
