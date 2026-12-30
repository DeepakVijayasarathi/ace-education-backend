using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Sessions;
using System.Globalization;
using iucs.ace.application.Common;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    public interface IClassLinkService
    {
        /// <summary>
        /// Saves (or, when blank, removes) the meeting link of a class the caller has already been
        /// authorized to manage, and optionally of the batch's classes over the next 30 days.
        /// </summary>
        Task<ClassLinkSavedDto> SaveAsync(Guid sessionId, SaveClassLinkRequest request, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sends a demo's link to its parent on WhatsApp. False when it was not sent; null when the class
        /// is not a demo. Never fails.
        /// </summary>
        Task<bool?> SendToDemoParentAsync(Guid sessionId, CancellationToken cancellationToken = default);

        /// <summary>The link of a class the caller has already been authorized to join.</summary>
        Task<ClassLinkJoinDto> GetJoinAsync(Guid sessionId, bool asHost, CancellationToken cancellationToken = default);
    }

    public class ClassLinkService : IClassLinkService
    {
        public const int RepeatDays = 30;

        /// <summary>Opening a class marks it started, so its teacher can't do that hours before.</summary>
        public static readonly TimeSpan HostLeadIn = TimeSpan.FromMinutes(15);

        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;
        private readonly IDemoBookingService _demos;
        private readonly IWhatsAppChatService _chat;
        private readonly ILogger<ClassLinkService> _logger;

        public ClassLinkService(
            IUnitOfWork unitOfWork, IAuditLogService auditLog, IDemoBookingService demos, IWhatsAppChatService chat, ILogger<ClassLinkService> logger)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
            _demos = demos;
            _chat = chat;
            _logger = logger;
        }

        public async Task<ClassLinkSavedDto> SaveAsync(Guid sessionId, SaveClassLinkRequest request, CancellationToken cancellationToken = default)
        {
            var link = Normalize(request.Link);
            var session = await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
                ?? throw new NotFoundException(nameof(ClassSession), sessionId);
            if (session.Status is not (SessionStatus.Scheduled or SessionStatus.CarriedForward or SessionStatus.InProgress))
            {
                throw new DomainValidationException("This class is over, cancelled or moved, so its link can't be changed.");
            }

            var classes = new List<ClassSession> { session };
            if (request.RepeatForBatch && session.BatchId is Guid batchId)
            {
                var until = session.ScheduledStartAtUtc.AddDays(RepeatDays);
                // Only this teacher's classes: a substitute runs theirs on their own meeting.
                classes.AddRange(await _unitOfWork.Repository<ClassSession>().TrackedQuery()
                    .Where(s => s.BatchId == batchId && s.Id != session.Id
                        && s.TeacherProfileId == session.TeacherProfileId
                        && (s.Status == SessionStatus.Scheduled || s.Status == SessionStatus.CarriedForward)
                        && s.ScheduledStartAtUtc > session.ScheduledStartAtUtc && s.ScheduledStartAtUtc < until)
                    .ToListAsync(cancellationToken));
            }

            var isNew = link is not null && link != session.MeetingLink;
            foreach (var item in classes)
            {
                item.MeetingLink = link;
            }
            await _auditLog.StageAsync(AuditAction.Update, nameof(ClassSession), session.Id.ToString(),
                changesJson: $"{{\"classLink\":\"{(link is null ? "removed" : "saved")}\",\"classCount\":{classes.Count}}}",
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new ClassLinkSavedDto
            {
                Link = link,
                ClassCount = classes.Count,
                SentToParent = isNew ? await SendToDemoParentAsync(session.Id, cancellationToken) : null,
            };
        }

        public async Task<bool?> SendToDemoParentAsync(Guid sessionId, CancellationToken cancellationToken = default)
        {
            var booking = await _unitOfWork.Repository<DemoBooking>().Query().Include(b => b.ClassSession)
                .FirstOrDefaultAsync(b => b.ClassSessionId == sessionId, cancellationToken);
            if (booking?.ClassSession is not { } session) return null;

            try
            {
                var when = session.ScheduledStartAtUtc.Add(IstTime.Offset).ToString("ddd, d MMM 'at' h:mm tt", CultureInfo.InvariantCulture);
                return await _chat.TrySendToDemoAsync(booking.Id, booking.ParentPhone,
                    $"Here is the link for {booking.ChildName}'s free demo class.\n\n{when} (India time)\n\nJoin here: {_demos.JoinLinkFor(booking.Id)}", cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "The demo link could not be sent to the parent on WhatsApp");
                return false;
            }
        }

        public async Task<ClassLinkJoinDto> GetJoinAsync(Guid sessionId, bool asHost, CancellationToken cancellationToken = default)
        {
            var session = await _unitOfWork.Repository<ClassSession>().GetByIdAsync(sessionId, cancellationToken)
                ?? throw new NotFoundException(nameof(ClassSession), sessionId);
            if (session.MeetingLink is not null && asHost && DateTime.UtcNow < session.ScheduledStartAtUtc - HostLeadIn)
            {
                throw new DomainValidationException($"You can start this class {HostLeadIn.TotalMinutes:0} minutes before its time.");
            }

            return new ClassLinkJoinDto { SessionId = sessionId, Url = session.MeetingLink, IsHost = asHost };
        }

        /// <summary>Families are sent straight to this address, so only a plain https web address is accepted.</summary>
        private static string? Normalize(string? link)
        {
            var text = link?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            if (!text.Contains("://", StringComparison.Ordinal))
            {
                text = $"https://{text}"; // "meet.google.com/abc-defg-hij", as people copy it
            }

            return !text.Any(char.IsWhiteSpace)
                && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Contains('.') && uri.UserInfo.Length == 0
                && uri.AbsoluteUri.Length <= 1000
                ? uri.AbsoluteUri
                : throw new DomainValidationException("Paste only the full meeting link, for example https://zoom.us/j/123456789.");
        }
    }
}
