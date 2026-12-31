using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Admission;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface ILeadService
    {
        /// <summary>One path for every captured lead: qualify, schedule the follow-up, save.</summary>
        Task<LeadDto> IntakeAsync(Lead lead, CancellationToken cancellationToken = default);
        Task<LeadDto> AddManualAsync(ManualLeadRequest request, CancellationToken cancellationToken = default);
        Task<bool> ExistsExternalAsync(string externalId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<LeadDto>> ListAsync(CancellationToken cancellationToken = default);
        Task<LeadDto> GetAsync(Guid id, CancellationToken cancellationToken = default);
        Task<LeadDto> UpdateAsync(Guid id, UpdateLeadRequest request, CancellationToken cancellationToken = default);
        /// <summary>Puts many leads in a group or takes them out. Their other groups stay as they are.</summary>
        Task<AssignLeadGroupResult> AssignGroupAsync(AssignLeadGroupRequest request, CancellationToken cancellationToken = default);
        /// <summary>Books a demo from a lead. A second child gets their own lead, and that one is returned.</summary>
        Task<LeadDto> BookDemoAsync(Guid id, BookLeadDemoRequest request, CancellationToken cancellationToken = default);
        Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
        /// <summary>Deletes many leads, all or none. Returns how many were still there.</summary>
        Task<int> DeleteManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
    }

    public class LeadService : ILeadService
    {
        private const int DemoMinutes = 30;

        private readonly IUnitOfWork _unitOfWork;
        private readonly IDemoBookingService? _demos;

        public LeadService(IUnitOfWork unitOfWork, IDemoBookingService? demos = null)
        {
            _unitOfWork = unitOfWork;
            _demos = demos;
        }

        private IRepository<Lead> Leads => _unitOfWork.Repository<Lead>();

        // Follow-up dates are calendar days for the team in India (UTC+5:30, no daylight saving).
        private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));

        public async Task<LeadDto> IntakeAsync(Lead lead, CancellationToken cancellationToken = default)
        {
            lead.Score = LeadScorer.Score(lead).Score;
            lead.FollowUpOn ??= LeadScorer.FollowUpFor(lead.Score, Today);
            await Leads.AddAsync(lead, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return await ReadAsync(lead, cancellationToken);
        }

        public async Task<LeadDto> AddManualAsync(ManualLeadRequest request, CancellationToken cancellationToken = default)
        {
            var digits = Digits(request.Phone);
            if (string.IsNullOrWhiteSpace(request.Name) || digits.Length < 10)
                throw new DomainValidationException("Add the name and the full number with country code.");

            // Compare the last ten digits so "+91 98…" and "098…" count as the same parent.
            var tail = digits[^10..];
            var sameDigits = PhonePattern(tail);
            var known = await Leads.Query()
                .Where(l => l.Phone != null && EF.Functions.Like(l.Phone, sameDigits))
                .Select(l => new { l.Name, l.Phone })
                .ToListAsync(cancellationToken);
            var same = known.FirstOrDefault(l => Digits(l.Phone!).EndsWith(tail, StringComparison.Ordinal));
            if (same is not null)
                throw new ConflictException($"This number is already in your list, as {same.Name}.");

            return await IntakeAsync(new Lead
            {
                Name = request.Name.Trim(),
                Phone = request.Phone.Trim(),
                ChildName = Clean(request.ChildName),
                ChildAge = Clean(request.ChildAge),
                Interest = Clean(request.Interest),
                Country = Clean(request.Country),
                Message = Clean(request.Message),
                WantsCall = request.WantsCall,
                FollowUpOn = request.FollowUpOn,
                Groups = JoinGroups(request.Groups),
                Source = "whatsapp",
            }, cancellationToken);
        }

        public Task<bool> ExistsExternalAsync(string externalId, CancellationToken cancellationToken = default) =>
            Leads.ExistsAsync(l => l.ExternalId == externalId, cancellationToken);

        public async Task<IReadOnlyList<LeadDto>> ListAsync(CancellationToken cancellationToken = default)
        {
            var rows = await WithDemo(Leads.Query().OrderByDescending(l => l.CreatedAtUtc)).ToListAsync(cancellationToken);
            return rows.Select(r => ToDto(r.Lead, r)).ToList();
        }

        public async Task<LeadDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var row = await WithDemo(Leads.Query().Where(l => l.Id == id)).FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException("That enquiry no longer exists.");
            return ToDto(row.Lead, row);
        }

        public async Task<LeadDto> UpdateAsync(Guid id, UpdateLeadRequest request, CancellationToken cancellationToken = default)
        {
            var lead = await FindAsync(id, cancellationToken);
            // PostgreSQL keeps microseconds and .NET counts ticks, so allow a millisecond.
            if (request.UpdatedAtUtc is { } seen
                && ((seen.Kind == DateTimeKind.Local ? seen.ToUniversalTime() : seen) - LastChange(lead)).Duration() > TimeSpan.FromMilliseconds(1))
                throw new ConflictException("This enquiry changed while you had it open. The latest details are shown now; please make your change again.");
            lead.Status = request.Status;
            lead.FollowUpOn = request.Status is LeadStatus.Enrolled or LeadStatus.Lost ? null : request.FollowUpOn;
            lead.Notes = Clean(request.Notes);
            if (request.Groups is not null) lead.Groups = JoinGroups(request.Groups);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return await ReadAsync(lead, cancellationToken);
        }

        public async Task<AssignLeadGroupResult> AssignGroupAsync(AssignLeadGroupRequest request, CancellationToken cancellationToken = default)
        {
            var group = JoinGroups([request.Group]) ?? throw new DomainValidationException("Choose a group.");
            var ids = request.LeadIds.Distinct().ToList();
            var leads = await Leads.TrackedQuery().Where(l => ids.Contains(l.Id)).ToListAsync(cancellationToken);
            int changed = 0, full = 0;
            foreach (var lead in leads)
            {
                var current = SplitGroups(lead.Groups);
                if (current.Contains(group, StringComparer.OrdinalIgnoreCase) != request.Remove) continue;
                var next = request.Remove
                    ? current.Where(g => !string.Equals(g, group, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : [.. current, group];
                if (!request.Remove && string.Join(GroupSeparator, next).Length > MaxGroupsLength)
                {
                    full++;
                    continue;
                }
                lead.Groups = Clean(string.Join(GroupSeparator, next));
                changed++;
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new AssignLeadGroupResult(changed, full);
        }

        public async Task<LeadDto> BookDemoAsync(Guid id, BookLeadDemoRequest request, CancellationToken cancellationToken = default)
        {
            var demos = _demos ?? throw new InvalidOperationException("Demo booking is not available here.");
            var row = await WithDemo(Leads.Query().Where(l => l.Id == id)).FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException("That enquiry no longer exists.");
            var lead = row.Lead;
            var child = Clean(request.ChildName) ?? throw new DomainValidationException("Enter the child's name.");
            if (request.StartAtUtc <= DateTime.UtcNow) throw new DomainValidationException("Pick a time that is still to come.");

            // The booking keeps 20 characters of phone and refuses a malformed email, so pass only what it can use.
            var digits = Digits(lead.Phone ?? "");
            var phone = digits.Length is < 10 or > 15 ? null : lead.Phone!.Trim().Length <= 20 ? lead.Phone.Trim() : "+" + digits;
            var email = ParentLogin.IsDeliverable(lead.Email) && new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(lead.Email!.Trim())
                ? lead.Email.Trim() : null;
            if (phone is null && email is null)
                throw new DomainValidationException("This lead has no usable phone number or email, so a demo can't be booked from it.");

            if (row.Stage == ConversionStatus.DemoScheduled && row.ClassStatus is SessionStatus.Scheduled or SessionStatus.CarriedForward
                && row.StartsAtUtc > DateTime.UtcNow && LeadDemoLink.SameChild(row.ChildName, child))
                throw new ConflictException($"{row.ChildName} already has a demo booked. Reschedule that one instead.");

            var booking = await demos.CreateAsync(new CreateDemoBookingRequest
            {
                ParentName = lead.Name,
                ParentEmail = email,
                ParentPhone = phone,
                ChildName = child,
                ChildAge = request.ChildAge,
                DepartmentId = request.DepartmentId,
                TeacherProfileId = request.TeacherProfileId,
                ScheduledStartAtUtc = request.StartAtUtc,
                ScheduledEndAtUtc = request.StartAtUtc.AddMinutes(DemoMinutes),
                LeadId = id,
            }, cancellationToken);

            var saved = await WithDemo(Leads.Query().Where(l => l.DemoBookingId == booking.Id || l.Id == id))
                .ToListAsync(cancellationToken);
            var holder = saved.FirstOrDefault(r => r.Lead.DemoBookingId == booking.Id) ?? saved.FirstOrDefault() ?? row;
            return ToDto(holder.Lead, holder);
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var lead = await FindAsync(id, cancellationToken);
            Leads.Remove(lead);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<int> DeleteManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
        {
            var leads = await Leads.TrackedQuery().Where(l => ids.Contains(l.Id)).ToListAsync(cancellationToken);
            foreach (var lead in leads) Leads.Remove(lead);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return leads.Count;
        }

        private async Task<Lead> FindAsync(Guid id, CancellationToken cancellationToken) =>
            await Leads.FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
                ?? throw new NotFoundException("That enquiry no longer exists.");

        /// <summary>
        /// Those digits in that order with anything between them, so the database returns only the few
        /// numbers worth comparing exactly, however they were typed ("98765-43210", "+91 98765 43210").
        /// </summary>
        internal static string PhonePattern(string digits) => $"%{string.Join('%', digits.AsEnumerable())}%";

        private static string Digits(string value) => new(value.Where(char.IsDigit).ToArray());

        private const string GroupSeparator = "; ";
        private const int MaxGroupsLength = 500;

        internal static string[] SplitGroups(string? groups) =>
            groups?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        private static string? JoinGroups(IEnumerable<string>? groups)
        {
            var names = (groups ?? []).Select(g => g?.Trim() ?? "").Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Any(g => g.Length > 100 || g.Contains(';')))
                throw new DomainValidationException("Keep each group name under 100 letters, without a semicolon.");
            var joined = string.Join(GroupSeparator, names);
            if (joined.Length > MaxGroupsLength) throw new DomainValidationException("That is too many groups for one lead.");
            return Clean(joined);
        }

        /// <summary>Leads in exactly this group: "Grammar" does not match "Grammar Level 1".</summary>
        internal static IQueryable<Lead> InGroup(IQueryable<Lead> leads, string group)
        {
            var wanted = GroupSeparator + group + GroupSeparator;
            return leads.Where(l => l.Groups != null && (GroupSeparator + l.Groups + GroupSeparator).Contains(wanted));
        }

        /// <summary>Leads in any of these groups (OR, not AND): one group each is enough to match.</summary>
        internal static IQueryable<Lead> InAnyGroup(IQueryable<Lead> leads, IReadOnlyCollection<string> groups)
        {
            var wanted = groups.Select(g => GroupSeparator + g + GroupSeparator).ToList();
            return leads.Where(l => l.Groups != null && wanted.Any(w => (GroupSeparator + l.Groups + GroupSeparator).Contains(w)));
        }

        private static DateTime LastChange(Lead lead) => lead.UpdatedAtUtc ?? lead.CreatedAtUtc;

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private sealed class DemoRow
        {
            public Lead Lead { get; init; } = null!;
            public string? ChildName { get; init; }
            public ConversionStatus? Stage { get; init; }
            public DateTime? StartsAtUtc { get; init; }
            public SessionStatus? ClassStatus { get; init; }
        }

        private static IQueryable<DemoRow> WithDemo(IQueryable<Lead> leads) => leads.Select(l => new DemoRow
        {
            Lead = l,
            ChildName = l.DemoBooking!.ChildName,
            Stage = (ConversionStatus?)l.DemoBooking.ConversionStatus,
            StartsAtUtc = (DateTime?)l.DemoBooking.ClassSession!.ScheduledStartAtUtc,
            ClassStatus = (SessionStatus?)l.DemoBooking.ClassSession.Status,
        });

        private async Task<LeadDto> ReadAsync(Lead lead, CancellationToken cancellationToken) =>
            ToDto(lead, lead.DemoBookingId is null
                ? null
                : await WithDemo(Leads.Query().Where(l => l.Id == lead.Id)).FirstOrDefaultAsync(cancellationToken));

        private static LeadDto ToDto(Lead lead, DemoRow? demo)
        {
            // A cancelled class that nobody has rebooked is not a demo the parent can still attend.
            if (demo is { Stage: ConversionStatus.DemoScheduled, ClassStatus: SessionStatus.Cancelled }) demo = null;
            var scored = LeadScorer.Score(lead);
            return new LeadDto
            {
                Id = lead.Id,
                CreatedAtUtc = lead.CreatedAtUtc,
                UpdatedAtUtc = LastChange(lead),
                Name = lead.Name,
                Phone = lead.Phone,
                Email = lead.Email,
                ChildName = lead.ChildName,
                ChildAge = lead.ChildAge,
                City = lead.City,
                Country = lead.Country,
                Message = lead.Message,
                Interest = lead.Interest,
                Source = lead.Source,
                Campaign = lead.Campaign,
                Ad = lead.Ad,
                LandingPage = lead.LandingPage,
                Page = lead.Page,
                Referrer = lead.Referrer,
                Score = scored.Score,
                Tier = scored.Tier,
                Reasons = scored.Reasons,
                Status = lead.Status,
                FollowUpOn = lead.FollowUpOn,
                Notes = lead.Notes,
                Groups = SplitGroups(lead.Groups),
                DemoBookingId = lead.DemoBookingId,
                DemoAtUtc = demo?.StartsAtUtc,
                DemoStage = demo?.Stage,
            };
        }
    }
}
