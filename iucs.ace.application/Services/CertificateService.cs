using System.Security.Cryptography;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Assessments;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface ICertificateService
    {
        Task<List<CertificateDto>> ListAsync(CancellationToken cancellationToken = default);
        Task<CertificateDto> IssueAsync(IssueCertificateRequest request, CancellationToken cancellationToken = default);
        Task RevokeAsync(Guid certificateId, CancellationToken cancellationToken = default);
        /// <param name="studentUserId">Set for a parent, who may only fetch their own child's live certificate.</param>
        Task<CertificateDto> GetAsync(Guid certificateId, Guid? studentUserId, CancellationToken cancellationToken = default);
        Task<CertificateVerificationDto> VerifyAsync(string code, CancellationToken cancellationToken = default);
    }

    public class CertificateService : ICertificateService
    {
        // No 0/O or 1/I/L, so a code can be read off paper.
        private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

        private readonly IUnitOfWork _unitOfWork;

        public CertificateService(IUnitOfWork unitOfWork) => _unitOfWork = unitOfWork;

        public static CertificateDto ToDto(Certificate c) =>
            new(c.Id, c.ChildId, c.ChildName, c.CourseName, c.Title, c.IssuedOn, c.Code, c.RevokedAtUtc != null);

        public async Task<List<CertificateDto>> ListAsync(CancellationToken cancellationToken = default) =>
            (await _unitOfWork.Repository<Certificate>().Query()
                .OrderByDescending(c => c.IssuedOn).ThenBy(c => c.ChildName)
                .ToListAsync(cancellationToken))
            .Select(ToDto).ToList();

        public async Task<CertificateDto> IssueAsync(IssueCertificateRequest request, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(request.Title)) throw new DomainValidationException("Give the certificate a title.");
            if (request.IssuedOn == default) throw new DomainValidationException("Choose the issue date.");
            var student = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.BatchId == request.BatchId && e.ChildId == request.ChildId && e.Status != EnrollmentStatus.Withdrawn)
                .Select(e => new { e.Child.FirstName, e.Child.LastName, Course = e.Batch.Course.Name })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new DomainValidationException("This child is not in that batch.");

            // Serializable so two clicks at once can't both find no earlier certificate.
            return await _unitOfWork.ExecuteInSerializableTransactionAsync(async ct =>
            {
                var title = request.Title.Trim();
                await EnsureNotAlreadyIssuedAsync(request, title, ct);

                var certificate = new Certificate
                {
                    ChildId = request.ChildId,
                    BatchId = request.BatchId,
                    Code = RandomNumberGenerator.GetString(CodeAlphabet, 12),
                    ChildName = $"{student.FirstName} {student.LastName}".Trim(),
                    CourseName = student.Course,
                    Title = title,
                    IssuedOn = request.IssuedOn,
                };
                await _unitOfWork.Repository<Certificate>().AddAsync(certificate, ct);
                await _unitOfWork.SaveChangesAsync(ct);
                return ToDto(certificate);
            }, cancellationToken);
        }

        /// <summary>The same title for the same child and batch, still valid, and either dated the same day or created today (IST).</summary>
        private async Task EnsureNotAlreadyIssuedAsync(IssueCertificateRequest request, string title, CancellationToken cancellationToken)
        {
            var today = IstTime.StartOfDayUtc(IstTime.Today);
            var sameDay = await _unitOfWork.Repository<Certificate>().Query()
                .Where(c => c.ChildId == request.ChildId && c.BatchId == request.BatchId && c.RevokedAtUtc == null
                    && (c.IssuedOn == request.IssuedOn || c.CreatedAtUtc >= today))
                .Select(c => new { c.Title, c.Code })
                .ToListAsync(cancellationToken);
            if (sameDay.FirstOrDefault(c => c.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) is { } earlier)
            {
                throw new ConflictException(
                    $"This child already has the certificate \"{earlier.Title}\" for this batch (code {earlier.Code}). Revoke it first if you need to issue it again.");
            }
        }

        public async Task RevokeAsync(Guid certificateId, CancellationToken cancellationToken = default)
        {
            var certificate = await _unitOfWork.Repository<Certificate>()
                .FirstOrDefaultAsync(c => c.Id == certificateId, cancellationToken)
                ?? throw new NotFoundException(nameof(Certificate), certificateId);
            certificate.RevokedAtUtc ??= DateTime.UtcNow;
            _unitOfWork.Repository<Certificate>().Update(certificate);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<CertificateDto> GetAsync(Guid certificateId, Guid? studentUserId, CancellationToken cancellationToken = default)
        {
            var certificate = await _unitOfWork.Repository<Certificate>().Query()
                .FirstOrDefaultAsync(c => c.Id == certificateId, cancellationToken)
                ?? throw new NotFoundException(nameof(Certificate), certificateId);
            if (studentUserId is not null)
            {
                var own = await _unitOfWork.Repository<iucs.ace.domain.Entities.Users.Child>().Query()
                    .AnyAsync(c => c.Id == certificate.ChildId && c.StudentProfile.UserId == studentUserId, cancellationToken);
                if (!own || certificate.RevokedAtUtc != null) throw new NotFoundException(nameof(Certificate), certificateId);
            }
            return ToDto(certificate);
        }

        public async Task<CertificateVerificationDto> VerifyAsync(string code, CancellationToken cancellationToken = default)
        {
            var normalised = (code ?? "").Trim().ToUpperInvariant();
            var c = await _unitOfWork.Repository<Certificate>().Query()
                .FirstOrDefaultAsync(x => x.Code == normalised, cancellationToken)
                ?? throw new NotFoundException("No certificate has this code.");

            // First name and surname initial only.
            var parts = c.ChildName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var name = parts.Length > 1 ? $"{parts[0]} {parts[^1][0]}." : c.ChildName;
            return new CertificateVerificationDto(name, c.Title, c.CourseName, c.IssuedOn, c.RevokedAtUtc != null);
        }
    }
}
