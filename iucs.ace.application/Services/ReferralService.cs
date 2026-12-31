using System.Security.Cryptography;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IReferralService
    {
        /// <summary>The family a code belongs to; null for an unknown code or someone referring themselves.</summary>
        Task<Guid?> ResolveAsync(string? code, string? phone, string? email, CancellationToken cancellationToken = default);
        Task<MyReferralsDto> GetMineAsync(Guid studentUserId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<ReferralDto>> ListAsync(CancellationToken cancellationToken = default);
        Task MarkPaidAsync(Guid leadId, decimal amount, CancellationToken cancellationToken = default);
    }

    public class ReferralService : IReferralService
    {
        public const string CashbackSetting = "referral.cashback";

        // No 0/O or 1/I: codes get read out over the phone.
        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public ReferralService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task<Guid?> ResolveAsync(string? code, string? phone, string? email, CancellationToken cancellationToken = default)
        {
            var wanted = code?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(wanted)) return null;
            var parent = await _unitOfWork.Repository<StudentProfile>().Query()
                .Where(p => p.ReferralCode == wanted)
                .Select(p => new { p.Id, p.User.Email, p.User.Phone })
                .FirstOrDefaultAsync(cancellationToken);
            if (parent is null) return null;

            static string Tail(string? value)
            {
                var digits = new string((value ?? "").Where(char.IsDigit).ToArray());
                return digits.Length >= 10 ? digits[^10..] : "";
            }

            var self = string.Equals(parent.Email, email?.Trim(), StringComparison.OrdinalIgnoreCase)
                || (Tail(phone).Length > 0 && Tail(phone) == Tail(parent.Phone));
            return self ? null : parent.Id;
        }

        public async Task<MyReferralsDto> GetMineAsync(Guid studentUserId, CancellationToken cancellationToken = default)
        {
            var parent = await _unitOfWork.Repository<StudentProfile>()
                .FirstOrDefaultAsync(p => p.UserId == studentUserId, cancellationToken)
                ?? throw new NotFoundException("No parent profile is linked to the current account.");
            if (parent.ReferralCode is null)
            {
                string code;
                do
                {
                    code = RandomNumberGenerator.GetString(Alphabet, 7);
                }
                while (await _unitOfWork.Repository<StudentProfile>().ExistsAsync(p => p.ReferralCode == code, cancellationToken));
                parent.ReferralCode = code;
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            var leads = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.ReferrerParentProfileId == parent.Id)
                .OrderByDescending(l => l.CreatedAtUtc)
                .ToListAsync(cancellationToken);
            return new MyReferralsDto
            {
                Code = parent.ReferralCode,
                CashbackPerJoin = await CashbackAsync(cancellationToken),
                // Only a first name goes back: the other family gave their details to the school, not to this one.
                Referrals = leads.Select(l => ToDto(l, l.Name.Split(' ')[0], null)).ToList(),
            };
        }

        public async Task<IReadOnlyList<ReferralDto>> ListAsync(CancellationToken cancellationToken = default)
        {
            var leads = await _unitOfWork.Repository<Lead>().Query()
                .Where(l => l.ReferrerParentProfileId != null)
                .OrderByDescending(l => l.CreatedAtUtc)
                .ToListAsync(cancellationToken);
            var ids = leads.Select(l => l.ReferrerParentProfileId!.Value).Distinct().ToList();
            var names = await _unitOfWork.Repository<StudentProfile>().Query()
                .Where(p => ids.Contains(p.Id))
                .Select(p => new { p.Id, p.User.FirstName, p.User.LastName })
                .ToDictionaryAsync(p => p.Id, p => $"{p.FirstName} {p.LastName}".Trim(), cancellationToken);
            return leads.Select(l => ToDto(l, l.Name, names.GetValueOrDefault(l.ReferrerParentProfileId!.Value))).ToList();
        }

        public async Task MarkPaidAsync(Guid leadId, decimal amount, CancellationToken cancellationToken = default)
        {
            var lead = await _unitOfWork.Repository<Lead>().FirstOrDefaultAsync(l => l.Id == leadId, cancellationToken)
                ?? throw new NotFoundException("That referral no longer exists.");
            if (lead.ReferrerParentProfileId is null || lead.Status != LeadStatus.Enrolled)
                throw new DomainValidationException("Cashback is due only once the referred family has enrolled.");
            if (lead.ReferralPaidAtUtc is not null)
                throw new ConflictException("This referral has already been paid.");
            if (amount <= 0) throw new DomainValidationException("Enter the cashback amount.");

            lead.ReferralCashback = amount;
            lead.ReferralPaidAtUtc = DateTime.UtcNow;
            await _auditLog.StageAsync(AuditAction.Payment, nameof(Lead), lead.Id.ToString(),
                changesJson: $"{{\"referralCashback\":{amount.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private async Task<decimal> CashbackAsync(CancellationToken cancellationToken)
        {
            var value = await _unitOfWork.Repository<AppSetting>().Query()
                .Where(s => s.Key == CashbackSetting).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
            return decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var amount) && amount > 0 ? amount : 0;
        }

        private static ReferralDto ToDto(Lead lead, string name, string? referrer) => new()
        {
            LeadId = lead.Id,
            CreatedAtUtc = lead.CreatedAtUtc,
            Name = name,
            ReferrerName = referrer,
            Status = lead.ReferralPaidAtUtc is not null ? "Paid"
                : lead.Status == LeadStatus.Enrolled ? "Earned"
                : lead.Status == LeadStatus.Lost ? "NotJoined" : "Waiting",
            Cashback = lead.ReferralCashback,
        };
    }
}
