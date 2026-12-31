using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Billing;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IScholarshipService
    {
        Task<IReadOnlyList<ScholarshipSchemeDto>> ListSchemesAsync(CancellationToken cancellationToken = default);
        Task<ScholarshipSchemeDto> SaveSchemeAsync(Guid? id, SaveScholarshipSchemeRequest request, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<ScholarshipAwardDto>> ListAwardsAsync(CancellationToken cancellationToken = default);
        Task<ScholarshipAwardDto> AwardAsync(AwardScholarshipRequest request, CancellationToken cancellationToken = default);
        Task RevokeAsync(Guid awardId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<ScholarshipChildDto>> SearchChildrenAsync(string? search, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<InvoiceDiscountDto>> ListDiscountsAsync(CancellationToken cancellationToken = default);
    }

    public class ScholarshipService : IScholarshipService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public ScholarshipService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task<IReadOnlyList<ScholarshipSchemeDto>> ListSchemesAsync(CancellationToken cancellationToken = default)
        {
            var schemes = await _unitOfWork.Repository<ScholarshipScheme>().Query()
                .OrderBy(s => s.Name)
                .ToListAsync(cancellationToken);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var counts = await _unitOfWork.Repository<ScholarshipAward>().Query()
                .Where(a => a.RevokedAtUtc == null && (a.ValidTo == null || a.ValidTo >= today))
                .GroupBy(a => a.SchemeId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            return schemes.Select(s => ToDto(s, counts.GetValueOrDefault(s.Id))).ToList();
        }

        public async Task<ScholarshipSchemeDto> SaveSchemeAsync(
            Guid? id, SaveScholarshipSchemeRequest request, CancellationToken cancellationToken = default)
        {
            var name = request.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new DomainValidationException("Give the scholarship a name.");
            }

            if (request.Value <= 0 || (request.Type == ScholarshipType.Percent && request.Value > 100))
            {
                throw new DomainValidationException(request.Type == ScholarshipType.Percent
                    ? "A percentage must be above 0 and at most 100."
                    : "The amount must be above 0.");
            }

            ScholarshipScheme scheme;
            if (id is null)
            {
                scheme = new ScholarshipScheme();
                await _unitOfWork.Repository<ScholarshipScheme>().AddAsync(scheme, cancellationToken);
            }
            else
            {
                scheme = await _unitOfWork.Repository<ScholarshipScheme>().GetByIdAsync(id.Value, cancellationToken)
                    ?? throw new NotFoundException(nameof(ScholarshipScheme), id.Value);
            }

            scheme.Name = name;
            scheme.Type = request.Type;
            scheme.Value = Math.Round(request.Value, 2);
            scheme.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            scheme.IsActive = request.IsActive;

            await _auditLog.StageAsync(id is null ? AuditAction.Create : AuditAction.Update, nameof(ScholarshipScheme), scheme.Id.ToString(),
                changesJson: System.Text.Json.JsonSerializer.Serialize(new { scheme.Name, Type = scheme.Type.ToString(), scheme.Value, scheme.IsActive }),
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToDto(scheme, 0);
        }

        public async Task<IReadOnlyList<ScholarshipAwardDto>> ListAwardsAsync(CancellationToken cancellationToken = default)
        {
            var awards = await _unitOfWork.Repository<ScholarshipAward>().Query()
                .Include(a => a.Scheme)
                .OrderByDescending(a => a.CreatedAtUtc)
                .ToListAsync(cancellationToken);
            var names = await ChildNamesAsync(awards.Select(a => a.ChildId), cancellationToken);
            return awards.Select(a => ToDto(a, a.Scheme.Name, names.GetValueOrDefault(a.ChildId, "Removed student"))).ToList();
        }

        public async Task<ScholarshipAwardDto> AwardAsync(AwardScholarshipRequest request, CancellationToken cancellationToken = default)
        {
            var scheme = await _unitOfWork.Repository<ScholarshipScheme>().GetByIdAsync(request.SchemeId, cancellationToken)
                ?? throw new NotFoundException(nameof(ScholarshipScheme), request.SchemeId);
            if (!scheme.IsActive)
            {
                throw new DomainValidationException("This scholarship is switched off.");
            }

            var child = await _unitOfWork.Repository<Child>().GetByIdAsync(request.ChildId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), request.ChildId);
            if (request.ValidTo < request.ValidFrom)
            {
                throw new DomainValidationException("The end date can't be before the start date.");
            }

            var clash = await _unitOfWork.Repository<ScholarshipAward>().ExistsAsync(
                a => a.ChildId == request.ChildId && a.SchemeId == request.SchemeId && a.RevokedAtUtc == null
                     && (a.ValidTo == null || a.ValidTo >= request.ValidFrom)
                     && (request.ValidTo == null || a.ValidFrom <= request.ValidTo),
                cancellationToken);
            if (clash)
            {
                throw new ConflictException("This child already has this scholarship for those dates.");
            }

            var award = new ScholarshipAward
            {
                SchemeId = scheme.Id,
                ChildId = child.Id,
                ValidFrom = request.ValidFrom,
                ValidTo = request.ValidTo,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            };
            await _unitOfWork.Repository<ScholarshipAward>().AddAsync(award, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Create, nameof(ScholarshipAward), award.Id.ToString(),
                changesJson: System.Text.Json.JsonSerializer.Serialize(new { award.ChildId, scheme.Name, award.ValidFrom, award.ValidTo }),
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToDto(award, scheme.Name, $"{child.FirstName} {child.LastName}".Trim());
        }

        public async Task RevokeAsync(Guid awardId, CancellationToken cancellationToken = default)
        {
            var award = await _unitOfWork.Repository<ScholarshipAward>().GetByIdAsync(awardId, cancellationToken)
                ?? throw new NotFoundException(nameof(ScholarshipAward), awardId);
            if (award.RevokedAtUtc is not null)
            {
                return;
            }

            award.RevokedAtUtc = DateTime.UtcNow;
            await _auditLog.StageAsync(AuditAction.Update, nameof(ScholarshipAward), award.Id.ToString(),
                changesJson: "{\"revoked\":true}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<ScholarshipChildDto>> SearchChildrenAsync(string? search, CancellationToken cancellationToken = default)
        {
            var query = _unitOfWork.Repository<Child>().Query().Where(c => c.IsActive);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLowerInvariant();
                query = query.Where(c => (c.FirstName + " " + c.LastName).ToLower().Contains(term)
                    || (c.StudentProfile.User.FirstName + " " + c.StudentProfile.User.LastName).ToLower().Contains(term));
            }

            var rows = await query
                .OrderBy(c => c.FirstName).ThenBy(c => c.LastName)
                .Take(20)
                .Select(c => new
                {
                    c.Id,
                    Name = c.FirstName + " " + c.LastName,
                    Parent = c.StudentProfile.User.FirstName + " " + c.StudentProfile.User.LastName,
                })
                .ToListAsync(cancellationToken);
            return rows.Select(r => new ScholarshipChildDto { Id = r.Id, Name = r.Name.Trim(), ParentName = r.Parent.Trim() }).ToList();
        }

        public async Task<IReadOnlyList<InvoiceDiscountDto>> ListDiscountsAsync(CancellationToken cancellationToken = default)
        {
            var discounts = await _unitOfWork.Repository<InvoiceDiscount>().Query()
                .OrderByDescending(d => d.CreatedAtUtc)
                .Take(200)
                .ToListAsync(cancellationToken);
            var invoiceIds = discounts.Select(d => d.InvoiceId).ToList();
            var invoices = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => invoiceIds.Contains(i.Id))
                .Select(i => new { i.Id, i.InvoiceNumber, i.Currency })
                .ToDictionaryAsync(i => i.Id, cancellationToken);
            var names = await ChildNamesAsync(discounts.Select(d => d.ChildId), cancellationToken);
            return discounts.Select(d => new InvoiceDiscountDto
            {
                Id = d.Id,
                InvoiceId = d.InvoiceId,
                InvoiceNumber = invoices.TryGetValue(d.InvoiceId, out var invoice) ? invoice.InvoiceNumber : "-",
                Currency = invoice?.Currency ?? "INR",
                ChildName = names.GetValueOrDefault(d.ChildId, "Removed student"),
                SchemeName = d.SchemeName,
                OriginalAmount = d.OriginalAmount,
                DiscountAmount = d.DiscountAmount,
                CreatedAtUtc = d.CreatedAtUtc,
            }).ToList();
        }

        private async Task<Dictionary<Guid, string>> ChildNamesAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
        {
            var list = ids.Distinct().ToList();
            var rows = await _unitOfWork.Repository<Child>().Query()
                .Where(c => list.Contains(c.Id))
                .Select(c => new { c.Id, c.FirstName, c.LastName })
                .ToListAsync(cancellationToken);
            return rows.ToDictionary(r => r.Id, r => $"{r.FirstName} {r.LastName}".Trim());
        }

        private static ScholarshipSchemeDto ToDto(ScholarshipScheme s, int activeAwards) => new()
        {
            Id = s.Id,
            Name = s.Name,
            Type = s.Type,
            Value = s.Value,
            Description = s.Description,
            IsActive = s.IsActive,
            ActiveAwards = activeAwards,
        };

        private static ScholarshipAwardDto ToDto(ScholarshipAward a, string schemeName, string childName) => new()
        {
            Id = a.Id,
            SchemeId = a.SchemeId,
            SchemeName = schemeName,
            ChildId = a.ChildId,
            ChildName = childName,
            ValidFrom = a.ValidFrom,
            ValidTo = a.ValidTo,
            Note = a.Note,
            RevokedAtUtc = a.RevokedAtUtc,
        };
    }
}
