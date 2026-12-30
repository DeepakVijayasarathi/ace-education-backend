using System.Globalization;
using System.Text.RegularExpressions;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>What staff did with a demo that its parent should know.</summary>
    public enum DemoNews { Booked, Moved, Cancelled }

    public interface IWhatsAppChatService
    {
        /// <summary>Sends a staff member's message to an enquiry's parent and keeps it in the enquiry's chat.</summary>
        Task<LeadDto> SendToLeadAsync(Guid leadId, string text, CancellationToken cancellationToken = default);

        /// <summary>Sends to a demo's parent. False when WhatsApp would not deliver it, so staff must tell them another way.</summary>
        Task<bool> TrySendToDemoAsync(Guid bookingId, string? phone, string text, CancellationToken cancellationToken = default);

        /// <summary>
        /// Tells a demo's parent what staff did; the id is the booking's or its class's. Never fails, as the
        /// change itself is saved. False: not sent, so staff must tell them. Null: not a demo to come.
        /// </summary>
        Task<bool?> TellDemoParentAsync(Guid id, DemoNews news, CancellationToken cancellationToken = default);

        /// <summary>Adds a line to this number's newest enquiry that is not a message.</summary>
        Task NoteAsync(string phone, string note, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Ordinary WhatsApp messages from the office. WhatsApp delivers them only within 24 hours of the parent's
    /// last message: a later one is accepted and then silently dropped, so that is checked here first.
    /// </summary>
    public class WhatsAppChatService : IWhatsAppChatService
    {
        private static readonly TimeSpan Window = TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5);

        private readonly IUnitOfWork _unitOfWork;
        private readonly ILeadService _leads;
        private readonly IWhatsAppMenuSender _sender;

        public WhatsAppChatService(IUnitOfWork unitOfWork, ILeadService leads, IWhatsAppMenuSender sender)
        {
            _unitOfWork = unitOfWork;
            _leads = leads;
            _sender = sender;
        }

        public async Task<LeadDto> SendToLeadAsync(Guid leadId, string text, CancellationToken cancellationToken = default)
        {
            text = text.Trim();
            if (text.Length == 0) throw new DomainValidationException("Type a message first.");
            var lead = await _unitOfWork.Repository<Lead>().Query().FirstOrDefaultAsync(l => l.Id == leadId, cancellationToken)
                ?? throw new NotFoundException(nameof(Lead), leadId);
            var phone = WhatsAppCampaignService.NormalisePhone(lead.Phone)
                ?? throw new DomainValidationException("This enquiry has no valid mobile number.");
            if (await StoppedAsync(phone, cancellationToken))
                throw new DomainValidationException("This parent replied STOP, so ACE does not message them on WhatsApp.");
            if (!await WroteRecentlyAsync(phone, cancellationToken))
                throw new DomainValidationException("WhatsApp allows a message only within 24 hours of the parent's last one. Call them, or use the WhatsApp button to write from your own phone.");

            try
            {
                await _sender.SendReplyAsync(phone, new WhatsAppReply(text, []), cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new DomainValidationException("WhatsApp did not answer, so the message may not have been sent. Please try again in a minute.");
            }

            return await LogAsync(lead.Id, WhatsAppLog.Sent + text, cancellationToken);
        }

        public async Task<bool> TrySendToDemoAsync(Guid bookingId, string? phone, string text, CancellationToken cancellationToken = default)
        {
            if (WhatsAppCampaignService.NormalisePhone(phone) is not { } to
                || await StoppedAsync(to, cancellationToken) || !await WroteRecentlyAsync(to, cancellationToken)) return false;

            await _sender.SendReplyAsync(to, new WhatsAppReply(text, []), cancellationToken);
            var leadId = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.DemoBookingId == bookingId).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(cancellationToken);
            if (leadId is { } id) await LogAsync(id, WhatsAppLog.Sent + text, cancellationToken);
            return true;
        }

        public async Task<bool?> TellDemoParentAsync(Guid id, DemoNews news, CancellationToken cancellationToken = default)
        {
            var demo = await _unitOfWork.Repository<DemoBooking>().Query()
                .Where(b => (b.Id == id || b.ClassSessionId == id) && b.ClassSession != null)
                .Select(b => new { b.Id, b.ParentPhone, b.ChildName, Start = b.ClassSession!.ScheduledStartAtUtc, HasLink = b.ClassSession.MeetingLink != null })
                .FirstOrDefaultAsync(cancellationToken);
            if (demo is null || demo.Start <= DateTime.UtcNow) return null;

            var when = demo.Start.Add(IstTime.Offset).ToString("ddd, d MMM 'at' h:mm tt", CultureInfo.InvariantCulture);
            var link = demo.HasLink ? "The class link stays the same." : "Our team will send you the class link before the class.";
            var text = news switch
            {
                DemoNews.Booked => $"Congratulations! 🎉 {demo.ChildName}'s free demo class is booked.\n\n{when} (India time)\n\n{link}",
                DemoNews.Moved => $"{demo.ChildName}'s free demo class has a new time.\n\n{when} (India time)\n\n{link}",
                _ => $"{demo.ChildName}'s free demo class on {when} (India time) is cancelled.\n\nReply MENU to book another time.",
            };
            try
            {
                return await TrySendToDemoAsync(demo.Id, demo.ParentPhone, text, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return false; // the sender has logged why
            }
        }

        public async Task NoteAsync(string phone, string note, CancellationToken cancellationToken = default)
        {
            var pattern = LeadService.PhonePattern(Tail(phone));
            var family = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.Phone != null && EF.Functions.Like(l.Phone, pattern))
                .OrderByDescending(l => l.CreatedAtUtc).Select(l => new { l.Id, l.Phone }).ToListAsync(cancellationToken);
            if (family.FirstOrDefault(l => WhatsAppCampaignService.NormalisePhone(l.Phone) == phone) is { } lead)
                await LogAsync(lead.Id, note, cancellationToken);
        }

        /// <summary>Reads the enquiry again: the parent may have written while the message was on its way.</summary>
        private async Task<LeadDto> LogAsync(Guid leadId, string note, CancellationToken cancellationToken)
        {
            var phone = await _unitOfWork.Repository<Lead>().Query().Where(l => l.Id == leadId).Select(l => l.Phone).FirstOrDefaultAsync(cancellationToken);
            using var gate = await WhatsAppPhoneGate.EnterAsync(phone, cancellationToken);
            var lead = await _unitOfWork.Repository<Lead>().Query().FirstOrDefaultAsync(l => l.Id == leadId, cancellationToken)
                ?? throw new NotFoundException(nameof(Lead), leadId);
            return await _leads.UpdateAsync(lead.Id, new UpdateLeadRequest
            {
                Status = lead.Status, FollowUpOn = lead.FollowUpOn, Notes = WhatsAppLog.Append(lead.Notes, note),
            }, cancellationToken);
        }

        private Task<bool> StoppedAsync(string phone, CancellationToken cancellationToken)
        {
            var tail = Tail(phone);
            return _unitOfWork.Repository<WhatsAppOptOut>().ExistsAsync(o => o.PhoneTail == tail, cancellationToken);
        }

        private async Task<bool> WroteRecentlyAsync(string phone, CancellationToken cancellationToken)
        {
            var tail = Tail(phone);
            var since = DateTime.UtcNow - Window;
            if (await _unitOfWork.Repository<WhatsAppInterestForm>().ExistsAsync(f => f.PhoneTail == tail && f.LastReplyAtUtc >= since, cancellationToken)) return true;

            var pattern = LeadService.PhonePattern(tail);
            var family = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.Phone != null && l.Notes != null && EF.Functions.Like(l.Phone, pattern))
                .Select(l => new { l.Phone, l.Notes }).ToListAsync(cancellationToken);
            return family.Any(l => WhatsAppCampaignService.NormalisePhone(l.Phone) == phone && WhatsAppLog.LastAtUtc(l.Notes, sent: false) >= since);
        }

        private static string Tail(string phone) => phone.Length > 10 ? phone[^10..] : phone;
    }

    /// <summary>The WhatsApp lines in an enquiry's notes: one per message, "[29 Dec 20:14] WhatsApp: ...", India time.</summary>
    public static partial class WhatsAppLog
    {
        /// <summary>Starts a line staff sent; every other line but <see cref="NotDelivered"/> is something the parent did.</summary>
        public const string Sent = "Sent: ";
        public const string NotDelivered = "NOT DELIVERED: ";
        private const int MaxLength = Lead.NotesMaxLength;

        /// <summary>Kept free by the chat, so staff can always add notes of their own.</summary>
        private const int StaffRoom = 2000;

        [GeneratedRegex(@"^\[(\d{2} \w{3} \d{2}:\d{2})\] WhatsApp: (Sent: |NOT DELIVERED: )?", RegexOptions.Multiline)]
        private static partial Regex Line();

        /// <summary>Adds a line. When the notes are full the oldest chat lines go first, so what staff wrote is kept.</summary>
        public static string Append(string? notes, string note)
        {
            var at = DateTime.UtcNow.Add(IstTime.Offset).ToString("dd MMM HH:mm", CultureInfo.InvariantCulture);
            var line = $"[{at}] WhatsApp: {string.Join(' ', note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}";
            var all = string.IsNullOrWhiteSpace(notes) ? line : notes + "\n" + line;
            if (all.Length > MaxLength - StaffRoom)
            {
                var lines = all.Split('\n').ToList();
                var length = all.Length;
                for (var i = 0; i < lines.Count - 1 && length > MaxLength - StaffRoom;)
                {
                    if (!Line().IsMatch(lines[i])) { i++; continue; }
                    length -= lines[i].Length + 1;
                    lines.RemoveAt(i);
                }

                all = string.Join('\n', lines);
            }

            return all.Length <= MaxLength ? all : all[^(char.IsLowSurrogate(all[^MaxLength]) ? MaxLength - 1 : MaxLength)..];
        }

        /// <summary>Since staff last wrote, the parent has only typed: no button tapped and no question answered.</summary>
        public static bool StaffWroteLast(string? notes)
        {
            var lines = (notes ?? "").Split('\n').Where(l => Line().IsMatch(l)).ToList();
            var sent = lines.FindLastIndex(l => l.Contains("] WhatsApp: " + Sent, StringComparison.Ordinal));
            return sent >= 0 && lines.Skip(sent + 1).All(l =>
                l.Contains("] WhatsApp: Wrote: ", StringComparison.Ordinal) || l.Contains("] WhatsApp: Sent a", StringComparison.Ordinal)
                || l.Contains("] WhatsApp: " + NotDelivered, StringComparison.Ordinal));
        }

        /// <summary>When the last such line was written. They hold no year, so the latest past one is meant.</summary>
        public static DateTime? LastAtUtc(string? notes, bool sent)
        {
            var last = Line().Matches(notes ?? "").LastOrDefault(m => m.Groups[2].Value == (sent ? Sent : ""));
            if (last is null) return null;
            var now = DateTime.UtcNow.Add(IstTime.Offset);
            foreach (var year in new[] { now.Year, now.Year - 1 })
            {
                if (DateTime.TryParseExact($"{year} {last.Groups[1].Value}", "yyyy dd MMM HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    && at <= now.AddMinutes(1)) return DateTime.SpecifyKind(at - IstTime.Offset, DateTimeKind.Utc);
            }

            return null;
        }
    }
}
