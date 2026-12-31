using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Admission;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    public record StudentFile(Stream Content, string ContentType, string FileName);

    /// <summary>
    /// Admission paperwork: the required-document checklist, the files uploaded against it,
    /// admission numbers and ID cards. The *ForParent methods check the child is the caller's own;
    /// the rest are for staff and rely on the controller's permission check.
    /// </summary>
    public interface IStudentRecordsService
    {
        Task<IReadOnlyList<DocumentRequirementDto>> ListRequirementsAsync(CancellationToken cancellationToken = default);

        Task<DocumentRequirementDto> SaveRequirementAsync(Guid? id, SaveDocumentRequirementRequest request, CancellationToken cancellationToken = default);

        Task DeleteRequirementAsync(Guid id, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<StudentRecordSummaryDto>> ListStudentsAsync(CancellationToken cancellationToken = default);

        Task<StudentRecordDto> GetStudentAsync(Guid childId, CancellationToken cancellationToken = default);

        Task<StudentRecordDto> UploadAsync(Guid childId, Guid requirementId, Stream content, string fileName, bool byStaff, CancellationToken cancellationToken = default);

        Task<StudentRecordDto> ReviewAsync(Guid documentId, ReviewStudentDocumentRequest request, CancellationToken cancellationToken = default);

        Task<StudentFile> OpenDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

        Task<string> AssignNumberAsync(Guid childId, CancellationToken cancellationToken = default);

        /// <summary>Numbers every student who has none, oldest first, in the year they joined. Returns how many.</summary>
        Task<int> BackfillNumbersAsync(CancellationToken cancellationToken = default);

        Task<StudentFile> GenerateIdCardAsync(Guid childId, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<StudentRecordDto>> ListForParentAsync(Guid studentUserId, CancellationToken cancellationToken = default);

        Task<StudentRecordDto> UploadForParentAsync(Guid studentUserId, Guid childId, Guid requirementId, Stream content, string fileName, CancellationToken cancellationToken = default);

        Task<StudentFile> OpenDocumentForParentAsync(Guid studentUserId, Guid documentId, CancellationToken cancellationToken = default);

        Task<StudentFile> GenerateIdCardForParentAsync(Guid studentUserId, Guid childId, CancellationToken cancellationToken = default);
    }

    public class StudentRecordsService : IStudentRecordsService
    {
        public const int MaxFileBytes = 5 * 1024 * 1024;

        private readonly IUnitOfWork _unitOfWork;
        private readonly IFileStorage _fileStorage;
        private readonly IStudentIdCardGenerator _idCards;
        private readonly IAuditLogService _auditLog;
        private readonly ILogger<StudentRecordsService>? _logger;

        public StudentRecordsService(
            IUnitOfWork unitOfWork,
            IFileStorage fileStorage,
            IStudentIdCardGenerator idCards,
            IAuditLogService auditLog,
            ILogger<StudentRecordsService>? logger = null)
        {
            _logger = logger;
            _unitOfWork = unitOfWork;
            _fileStorage = fileStorage;
            _idCards = idCards;
            _auditLog = auditLog;
        }

        public async Task<IReadOnlyList<DocumentRequirementDto>> ListRequirementsAsync(CancellationToken cancellationToken = default)
        {
            var requirements = await _unitOfWork.Repository<DocumentRequirement>().Query()
                .OrderBy(r => r.SortOrder).ThenBy(r => r.Name)
                .ToListAsync(cancellationToken);
            return requirements.Select(ToDto).ToList();
        }

        public async Task<DocumentRequirementDto> SaveRequirementAsync(
            Guid? id, SaveDocumentRequirementRequest request, CancellationToken cancellationToken = default)
        {
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                throw new DomainValidationException("Give the document a name.");
            }

            var repository = _unitOfWork.Repository<DocumentRequirement>();
            var lower = name.ToLower();
            if (await repository.ExistsAsync(r => r.Id != id && r.Name.ToLower() == lower, cancellationToken))
            {
                throw new ConflictException($"'{name}' is already on the checklist.");
            }

            DocumentRequirement requirement;
            if (id is { } existingId)
            {
                requirement = await repository.FirstOrDefaultAsync(r => r.Id == existingId, cancellationToken)
                    ?? throw new NotFoundException(nameof(DocumentRequirement), existingId);
            }
            else
            {
                requirement = new DocumentRequirement();
                await repository.AddAsync(requirement, cancellationToken);
            }

            requirement.Name = name;
            requirement.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            requirement.IsMandatory = request.IsMandatory;
            requirement.IsActive = request.IsActive;
            requirement.IsStudentPhoto = request.IsStudentPhoto;
            requirement.SortOrder = request.SortOrder;

            await _auditLog.StageAsync(id is null ? AuditAction.Create : AuditAction.Update,
                nameof(DocumentRequirement), requirement.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToDto(requirement);
        }

        public async Task DeleteRequirementAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var repository = _unitOfWork.Repository<DocumentRequirement>();
            var requirement = await repository.FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(DocumentRequirement), id);
            repository.Remove(requirement);
            await _auditLog.StageAsync(AuditAction.Delete, nameof(DocumentRequirement), id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<StudentRecordSummaryDto>> ListStudentsAsync(CancellationToken cancellationToken = default)
        {
            var children = await _unitOfWork.Repository<Child>().Query()
                .Include(c => c.StudentProfile).ThenInclude(p => p.User)
                .OrderBy(c => c.FirstName).ThenBy(c => c.LastName)
                .ToListAsync(cancellationToken);
            var mandatory = await _unitOfWork.Repository<DocumentRequirement>().Query()
                .Where(r => r.IsActive && r.IsMandatory)
                .Select(r => r.Id)
                .ToListAsync(cancellationToken);
            var activeIds = (await _unitOfWork.Repository<DocumentRequirement>().Query()
                    .Where(r => r.IsActive)
                    .Select(r => r.Id)
                    .ToListAsync(cancellationToken))
                .ToHashSet();
            var documents = (await _unitOfWork.Repository<StudentDocument>().Query()
                    .Select(d => new { d.ChildId, d.RequirementId, d.Status })
                    .ToListAsync(cancellationToken))
                .Where(d => activeIds.Contains(d.RequirementId))
                .ToLookup(d => d.ChildId);
            var numbers = await _unitOfWork.Repository<AdmissionNumber>().Query()
                .ToDictionaryAsync(n => n.ChildId, n => n.Number, cancellationToken);
            var enrollments = (await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => e.Status != EnrollmentStatus.Withdrawn)
                    .Select(e => new
                    {
                        e.ChildId,
                        e.CreatedAtUtc,
                        Current = e.Status == EnrollmentStatus.Active && e.Batch.Status == BatchStatus.Active,
                        Batch = e.Batch.Name,
                        Course = e.Batch.Course.Name,
                        Type = e.Batch.Course.Type,
                        TeacherFirst = e.Batch.TeacherProfile.User.FirstName,
                        TeacherLast = e.Batch.TeacherProfile.User.LastName,
                    })
                    .ToListAsync(cancellationToken))
                .GroupBy(e => e.ChildId)
                .ToDictionary(g => g.Key, g =>
                {
                    // Now running, else the last one, so a student between batches isn't shown blank.
                    var rows = g.Any(e => e.Current)
                        ? g.Where(e => e.Current).OrderBy(e => e.CreatedAtUtc).ToList()
                        : g.OrderByDescending(e => e.CreatedAtUtc).Take(1).ToList();
                    return new
                    {
                        Courses = Joined(rows.Select(e => e.Course)),
                        Teachers = Joined(rows.Select(e => $"{e.TeacherFirst} {e.TeacherLast}".Trim())),
                        BatchType = Joined(rows.Select(e => e.Type == CourseType.Group ? "Group" : "Personal")),
                        Batches = Joined(rows.Select(e => e.Batch)),
                    };
                });

            static string Joined(IEnumerable<string> values) => string.Join(", ", values.Distinct());

            return children.Select(c => new StudentRecordSummaryDto
            {
                ChildId = c.Id,
                StudentName = $"{c.FirstName} {c.LastName}".Trim(),
                ParentName = c.StudentProfile?.User is { } u ? $"{u.FirstName} {u.LastName}".Trim() : "—",
                ParentPhone = c.StudentProfile?.User?.Phone,
                Age = AgeInYears.From(c.DateOfBirth),
                Grade = c.AcademicLevel,
                Courses = enrollments.GetValueOrDefault(c.Id)?.Courses,
                Teachers = enrollments.GetValueOrDefault(c.Id)?.Teachers,
                BatchType = enrollments.GetValueOrDefault(c.Id)?.BatchType,
                Batches = enrollments.GetValueOrDefault(c.Id)?.Batches,
                AdmittedAtUtc = c.CreatedAtUtc,
                AdmissionNumber = numbers.GetValueOrDefault(c.Id),
                Pending = documents[c.Id].Count(d => d.Status == StudentDocumentStatus.Pending),
                Missing = mandatory.Count(id => !documents[c.Id].Any(d => d.RequirementId == id && d.Status != StudentDocumentStatus.Rejected)),
            }).ToList();
        }

        public async Task<StudentRecordDto> GetStudentAsync(Guid childId, CancellationToken cancellationToken = default)
        {
            var child = await GetChildAsync(childId, cancellationToken);
            var requirements = await _unitOfWork.Repository<DocumentRequirement>().Query()
                .Where(r => r.IsActive)
                .OrderBy(r => r.SortOrder).ThenBy(r => r.Name)
                .ToListAsync(cancellationToken);
            var documents = await _unitOfWork.Repository<StudentDocument>().Query()
                .Where(d => d.ChildId == childId)
                .ToListAsync(cancellationToken);
            var number = await _unitOfWork.Repository<AdmissionNumber>().Query()
                .Where(n => n.ChildId == childId)
                .Select(n => n.Number)
                .FirstOrDefaultAsync(cancellationToken);

            return new StudentRecordDto
            {
                ChildId = child.Id,
                StudentName = $"{child.FirstName} {child.LastName}".Trim(),
                AdmissionNumber = number,
                Items = requirements.Select(r =>
                {
                    var document = documents.Where(d => d.RequirementId == r.Id).OrderByDescending(d => d.CreatedAtUtc).FirstOrDefault();
                    return new ChecklistItemDto
                    {
                        RequirementId = r.Id,
                        Name = r.Name,
                        Description = r.Description,
                        IsMandatory = r.IsMandatory,
                        Document = document is null ? null : new StudentDocumentDto
                        {
                            Id = document.Id,
                            FileName = document.OriginalFileName,
                            SizeBytes = document.SizeBytes,
                            Status = document.Status,
                            RejectionReason = document.RejectionReason,
                            UploadedAtUtc = document.CreatedAtUtc,
                        },
                    };
                }).ToList(),
            };
        }

        public async Task<StudentRecordDto> UploadAsync(
            Guid childId, Guid requirementId, Stream content, string fileName, bool byStaff,
            CancellationToken cancellationToken = default)
        {
            await GetChildAsync(childId, cancellationToken);
            if (!await _unitOfWork.Repository<DocumentRequirement>().ExistsAsync(
                    r => r.Id == requirementId && r.IsActive, cancellationToken))
            {
                throw new NotFoundException(nameof(DocumentRequirement), requirementId);
            }

            var repository = _unitOfWork.Repository<StudentDocument>();
            var previous = await repository.TrackedQuery()
                .Where(d => d.ChildId == childId && d.RequirementId == requirementId)
                .ToListAsync(cancellationToken);
            if (!byStaff && previous.Any(d => d.Status == StudentDocumentStatus.Verified))
            {
                throw new ConflictException("This document is already verified. Please contact the school to change it.");
            }

            var (bytes, contentType) = await ReadAndCheckAsync(content, fileName, cancellationToken);
            var name = Path.GetFileName(fileName);
            if (name.Length > 200)
            {
                name = name[^200..];
            }

            var stored = await _fileStorage.StoreAsync(new MemoryStream(bytes), name, cancellationToken);

            previous.ForEach(repository.Remove);
            var document = new StudentDocument
            {
                ChildId = childId,
                RequirementId = requirementId,
                FileKey = stored.RelativePath,
                OriginalFileName = name,
                ContentType = contentType,
                SizeBytes = bytes.Length,
            };
            await repository.AddAsync(document, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Create, nameof(StudentDocument), document.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _fileStorage.DeleteStoredFilesAsync(previous.Select(d => d.FileKey), _logger);
            return await GetStudentAsync(childId, cancellationToken);
        }

        public async Task<StudentRecordDto> ReviewAsync(
            Guid documentId, ReviewStudentDocumentRequest request, CancellationToken cancellationToken = default)
        {
            var reason = request.Reason?.Trim();
            if (!request.Approve && string.IsNullOrEmpty(reason))
            {
                throw new DomainValidationException("Say why the document is rejected, so the parent knows what to send instead.");
            }

            var document = await _unitOfWork.Repository<StudentDocument>()
                .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
                ?? throw new NotFoundException(nameof(StudentDocument), documentId);
            document.Status = request.Approve ? StudentDocumentStatus.Verified : StudentDocumentStatus.Rejected;
            document.RejectionReason = request.Approve ? null : reason;
            document.ReviewedAtUtc = DateTime.UtcNow;

            await _auditLog.StageAsync(AuditAction.Update, nameof(StudentDocument), document.Id.ToString(),
                $"{{\"status\":\"{document.Status}\"}}", cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return await GetStudentAsync(document.ChildId, cancellationToken);
        }

        public async Task<StudentFile> OpenDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
        {
            var document = await _unitOfWork.Repository<StudentDocument>().Query()
                .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
                ?? throw new NotFoundException(nameof(StudentDocument), documentId);
            var stream = await _fileStorage.OpenReadAsync(document.FileKey, cancellationToken)
                ?? throw new NotFoundException("The stored file could not be found. Please upload it again.");
            return new StudentFile(stream, document.ContentType, document.OriginalFileName);
        }

        public async Task<string> AssignNumberAsync(Guid childId, CancellationToken cancellationToken = default)
        {
            await GetChildAsync(childId, cancellationToken);
            return await AdmissionNumbers.EnsureAsync(
                _unitOfWork, childId, AdmissionNumbers.YearOf(DateTime.UtcNow), cancellationToken);
        }

        public async Task<int> BackfillNumbersAsync(CancellationToken cancellationToken = default)
        {
            var numbers = _unitOfWork.Repository<AdmissionNumber>().Query();
            var waiting = await _unitOfWork.Repository<Child>().Query()
                .Where(c => !numbers.Any(n => n.ChildId == c.Id))
                .OrderBy(c => c.CreatedAtUtc).ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.CreatedAtUtc })
                .ToListAsync(cancellationToken);

            foreach (var child in waiting)
            {
                await AdmissionNumbers.EnsureAsync(
                    _unitOfWork, child.Id, AdmissionNumbers.YearOf(child.CreatedAtUtc), cancellationToken);
            }

            return waiting.Count;
        }

        public async Task<StudentFile> GenerateIdCardAsync(Guid childId, CancellationToken cancellationToken = default)
        {
            var child = await GetChildAsync(childId, cancellationToken);
            var number = await _unitOfWork.Repository<AdmissionNumber>().Query()
                .Where(n => n.ChildId == childId)
                .Select(n => n.Number)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new DomainValidationException("An admission number is needed before the ID card can be made.");

            var bytes = _idCards.Generate(new StudentIdCardData
            {
                StudentName = $"{child.FirstName} {child.LastName}".Trim(),
                AdmissionNumber = number,
                DateOfBirth = child.DateOfBirth,
                ParentName = $"{child.StudentProfile.User.FirstName} {child.StudentProfile.User.LastName}".Trim(),
                ParentPhone = child.StudentProfile.User.Phone,
                Photo = await LoadPhotoAsync(childId, cancellationToken),
            });
            return new StudentFile(new MemoryStream(bytes), "application/pdf", $"id-card-{number}.pdf");
        }

        public async Task<IReadOnlyList<StudentRecordDto>> ListForParentAsync(Guid studentUserId, CancellationToken cancellationToken = default)
        {
            var childIds = await _unitOfWork.Repository<Child>().Query()
                .Where(c => c.StudentProfile.UserId == studentUserId)
                .OrderBy(c => c.FirstName)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
            var records = new List<StudentRecordDto>();
            foreach (var childId in childIds)
            {
                records.Add(await GetStudentAsync(childId, cancellationToken));
            }

            return records;
        }

        public async Task<StudentRecordDto> UploadForParentAsync(
            Guid studentUserId, Guid childId, Guid requirementId, Stream content, string fileName,
            CancellationToken cancellationToken = default)
        {
            await EnsureOwnChildAsync(studentUserId, childId, cancellationToken);
            return await UploadAsync(childId, requirementId, content, fileName, byStaff: false, cancellationToken);
        }

        public async Task<StudentFile> OpenDocumentForParentAsync(
            Guid studentUserId, Guid documentId, CancellationToken cancellationToken = default)
        {
            var childId = await _unitOfWork.Repository<StudentDocument>().Query()
                .Where(d => d.Id == documentId)
                .Select(d => (Guid?)d.ChildId)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException(nameof(StudentDocument), documentId);
            await EnsureOwnChildAsync(studentUserId, childId, cancellationToken);
            return await OpenDocumentAsync(documentId, cancellationToken);
        }

        public async Task<StudentFile> GenerateIdCardForParentAsync(
            Guid studentUserId, Guid childId, CancellationToken cancellationToken = default)
        {
            await EnsureOwnChildAsync(studentUserId, childId, cancellationToken);
            return await GenerateIdCardAsync(childId, cancellationToken);
        }

        /// <summary>"Not found" rather than "forbidden", so another family's ids can't be probed.</summary>
        private async Task EnsureOwnChildAsync(Guid studentUserId, Guid childId, CancellationToken cancellationToken)
        {
            if (!await _unitOfWork.Repository<Child>().ExistsAsync(
                    c => c.Id == childId && c.StudentProfile.UserId == studentUserId, cancellationToken))
            {
                throw new NotFoundException(nameof(Child), childId);
            }
        }

        private async Task<Child> GetChildAsync(Guid childId, CancellationToken cancellationToken) =>
            await _unitOfWork.Repository<Child>().Query()
                .Include(c => c.StudentProfile).ThenInclude(p => p.User)
                .FirstOrDefaultAsync(c => c.Id == childId, cancellationToken)
            ?? throw new NotFoundException(nameof(Child), childId);

        private async Task<byte[]?> LoadPhotoAsync(Guid childId, CancellationToken cancellationToken)
        {
            var photoRequirements = await _unitOfWork.Repository<DocumentRequirement>().Query()
                .Where(r => r.IsStudentPhoto)
                .Select(r => r.Id)
                .ToListAsync(cancellationToken);
            var key = await _unitOfWork.Repository<StudentDocument>().Query()
                .Where(d => d.ChildId == childId && photoRequirements.Contains(d.RequirementId)
                    && d.Status == StudentDocumentStatus.Verified && d.ContentType.StartsWith("image/"))
                .OrderByDescending(d => d.CreatedAtUtc)
                .Select(d => d.FileKey)
                .FirstOrDefaultAsync(cancellationToken);
            if (key is null)
            {
                return null;
            }

            await using var stream = await _fileStorage.OpenReadAsync(key, cancellationToken);
            if (stream is null)
            {
                return null;
            }

            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }

        /// <summary>PDF, JPEG or PNG up to 5 MB, judged by the file's first bytes as well as its name.</summary>
        internal static async Task<(byte[] Bytes, string ContentType)> ReadAndCheckAsync(
            Stream content, string fileName, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxFileBytes)
                {
                    throw new DomainValidationException("The file is larger than 5 MB. Please upload a smaller scan or photo.");
                }
            }

            var bytes = buffer.ToArray();
            var (contentType, signature) = Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".pdf" => ("application/pdf", "%PDF"u8.ToArray()),
                ".png" => ("image/png", new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
                ".jpg" or ".jpeg" => ("image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF }),
                _ => throw new DomainValidationException("Only PDF, JPG or PNG files can be uploaded."),
            };
            if (!bytes.AsSpan().StartsWith(signature))
            {
                throw new DomainValidationException("This file doesn't look like a real PDF, JPG or PNG. Please choose another.");
            }

            return (bytes, contentType);
        }

        private static DocumentRequirementDto ToDto(DocumentRequirement r) => new()
        {
            Id = r.Id,
            Name = r.Name,
            Description = r.Description,
            IsMandatory = r.IsMandatory,
            IsActive = r.IsActive,
            IsStudentPhoto = r.IsStudentPhoto,
            SortOrder = r.SortOrder,
        };
    }
}
