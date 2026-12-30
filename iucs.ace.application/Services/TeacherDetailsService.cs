using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    public interface ITeacherDetailsService
    {
        /// <summary>The secret at the end of the form link; made on first use.</summary>
        Task<string> GetFormTokenAsync(CancellationToken cancellationToken = default);

        /// <summary>Makes a new secret, so the old link stops working.</summary>
        Task<string> ReplaceFormTokenAsync(CancellationToken cancellationToken = default);

        Task EnsureFormTokenAsync(string token, CancellationToken cancellationToken = default);

        Task SubmitAsync(string token, SubmitTeacherDetailRequest request, Stream aadhaarCard, string fileName, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<TeacherDetailSummaryDto>> ListAsync(CancellationToken cancellationToken = default);

        Task<TeacherPersonalDetailDto> GetPersonalAsync(Guid id, CancellationToken cancellationToken = default);

        Task<StudentFile> OpenAadhaarCardAsync(Guid id, CancellationToken cancellationToken = default);

        Task UpdateAsync(Guid id, UpdateTeacherDetailRequest request, CancellationToken cancellationToken = default);

        /// <summary>Removes the form for good, Aadhaar number and card file included.</summary>
        Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>The same, for the form (if any) of a teacher whose account is being deleted.</summary>
        Task DeleteForTeacherAsync(Guid teacherProfileId, CancellationToken cancellationToken = default);
    }

    public class TeacherDetailsService : ITeacherDetailsService
    {
        public const string TokenKey = "teacherForm.token";
        private const int MaxWorkingHours = 28;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly IUnitOfWork _unitOfWork;
        private readonly IFileStorage _files;
        private readonly IPinVault _vault;
        private readonly IAuditLogService _auditLog;
        private readonly ILogger<TeacherDetailsService>? _logger;

        public TeacherDetailsService(
            IUnitOfWork unitOfWork, IFileStorage files, IPinVault vault, IAuditLogService auditLog, ILogger<TeacherDetailsService>? logger = null)
        {
            _unitOfWork = unitOfWork;
            _files = files;
            _vault = vault;
            _auditLog = auditLog;
            _logger = logger;
        }

        public async Task<string> GetFormTokenAsync(CancellationToken cancellationToken = default)
        {
            var setting = await TokenSettingAsync(cancellationToken);
            return string.IsNullOrEmpty(setting?.Value) ? await ReplaceFormTokenAsync(cancellationToken) : setting.Value;
        }

        public async Task<string> ReplaceFormTokenAsync(CancellationToken cancellationToken = default)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var setting = await TokenSettingAsync(cancellationToken);
            if (setting is null)
            {
                await _unitOfWork.Repository<AppSetting>().AddAsync(
                    new AppSetting { Category = SettingCategory.General, Key = TokenKey, Value = token }, cancellationToken);
            }
            else
            {
                setting.Value = token;
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return token;
        }

        public async Task EnsureFormTokenAsync(string token, CancellationToken cancellationToken = default)
        {
            var expected = (await TokenSettingAsync(cancellationToken))?.Value;
            if (string.IsNullOrEmpty(expected)
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token)))
            {
                throw new NotFoundException("This form link is no longer valid. Please ask the academy for the new link.");
            }
        }

        public async Task SubmitAsync(
            string token, SubmitTeacherDetailRequest request, Stream aadhaarCard, string fileName, CancellationToken cancellationToken = default)
        {
            await EnsureFormTokenAsync(token, cancellationToken);
            if (!request.Consent)
            {
                throw new DomainValidationException("Please tick the box to agree before sending the form.");
            }

            var phone = ParentLogin.NormalizePhone(request.Phone)
                ?? throw new DomainValidationException("Enter a valid mobile number.");
            var aadhaar = new string(request.AadhaarNumber.Where(c => c is not (' ' or '-')).ToArray());
            if (aadhaar.Length != 12 || !aadhaar.All(char.IsAsciiDigit) || aadhaar[0] is '0' or '1')
            {
                throw new DomainValidationException("Enter the 12-digit Aadhaar number.");
            }

            var hours = Parse(request.WorkingHours) ?? throw new DomainValidationException("The working hours could not be read. Please enter them again.");
            if (hours.Count == 0)
            {
                throw new DomainValidationException("Choose at least one working day and its hours.");
            }

            Check(hours);
            var repository = _unitOfWork.Repository<TeacherDetail>();
            if (await repository.ExistsAsync(d => d.Phone == phone, cancellationToken))
            {
                throw new ConflictException("We already have a form from this mobile number. To change it, please contact the academy.");
            }

            var (bytes, contentType) = await StudentRecordsService.ReadAndCheckAsync(aadhaarCard, fileName, cancellationToken);
            var name = Path.GetFileName(fileName);
            var stored = await _files.StoreAsync(new MemoryStream(bytes), name, cancellationToken);
            var detail = new TeacherDetail
            {
                TeacherProfileId = await FindProfileAsync(phone, cancellationToken),
                FullName = request.FullName.Trim(),
                Phone = phone,
                GuardianName = string.IsNullOrWhiteSpace(request.GuardianName) ? null : request.GuardianName.Trim(),
                City = request.City.Trim(),
                PostalAddress = request.PostalAddress.Trim(),
                AadhaarCipher = _vault.Protect(aadhaar),
                AadhaarFileKey = stored.RelativePath,
                AadhaarFileName = name.Length > 200 ? name[^200..] : name,
                AadhaarContentType = contentType,
                WorkingHoursJson = JsonSerializer.Serialize(hours, Json),
                ConsentAtUtc = DateTime.UtcNow,
            };
            await repository.AddAsync(detail, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<TeacherDetailSummaryDto>> ListAsync(CancellationToken cancellationToken = default)
        {
            var rows = await _unitOfWork.Repository<TeacherDetail>().Query()
                .OrderBy(d => d.FullName)
                .Select(d => new { d.Id, d.TeacherProfileId, d.FullName, d.WorkingHoursJson })
                .ToListAsync(cancellationToken);
            return rows.Select(d => new TeacherDetailSummaryDto
            {
                Id = d.Id,
                TeacherProfileId = d.TeacherProfileId,
                FullName = d.FullName,
                WorkingHours = Parse(d.WorkingHoursJson) ?? [],
            }).ToList();
        }

        public async Task<TeacherPersonalDetailDto> GetPersonalAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var detail = await FindAsync(id, cancellationToken);
            await _auditLog.StageAsync(AuditAction.Access, nameof(TeacherDetail), id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new TeacherPersonalDetailDto
            {
                Id = detail.Id,
                TeacherProfileId = detail.TeacherProfileId,
                FullName = detail.FullName,
                WorkingHours = Parse(detail.WorkingHoursJson) ?? [],
                Phone = detail.Phone,
                GuardianName = detail.GuardianName,
                City = detail.City,
                PostalAddress = detail.PostalAddress,
                AadhaarNumber = _vault.TryReveal(detail.AadhaarCipher),
                AadhaarFileName = detail.AadhaarFileName,
                SubmittedAtUtc = detail.CreatedAtUtc,
            };
        }

        public async Task<StudentFile> OpenAadhaarCardAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var detail = await FindAsync(id, cancellationToken);
            var stream = await _files.OpenReadAsync(detail.AadhaarFileKey, cancellationToken)
                ?? throw new NotFoundException("The stored file could not be found.");
            await _auditLog.StageAsync(AuditAction.Access, nameof(TeacherDetail), id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new StudentFile(stream, detail.AadhaarContentType, detail.AadhaarFileName);
        }

        public async Task UpdateAsync(Guid id, UpdateTeacherDetailRequest request, CancellationToken cancellationToken = default)
        {
            var detail = await FindAsync(id, cancellationToken);
            Check(request.WorkingHours);
            if (request.TeacherProfileId is { } profileId && profileId != detail.TeacherProfileId)
            {
                if (!await _unitOfWork.Repository<TeacherProfile>().ExistsAsync(t => t.Id == profileId, cancellationToken))
                {
                    throw new NotFoundException(nameof(TeacherProfile), profileId);
                }

                if (await _unitOfWork.Repository<TeacherDetail>().ExistsAsync(d => d.TeacherProfileId == profileId && d.Id != id, cancellationToken))
                {
                    throw new ConflictException("That teacher login already has a form.");
                }
            }

            detail.TeacherProfileId = request.TeacherProfileId;
            detail.WorkingHoursJson = JsonSerializer.Serialize(request.WorkingHours, Json);
            await _auditLog.StageAsync(AuditAction.Update, nameof(TeacherDetail), id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var detail = await FindAsync(id, cancellationToken);
            var fileKey = detail.AadhaarFileKey;
            // Removal here keeps a hidden row, so the personal details are blanked first.
            detail.TeacherProfileId = null;
            detail.FullName = "Deleted";
            detail.Phone = string.Empty;
            detail.GuardianName = null;
            detail.City = string.Empty;
            detail.PostalAddress = string.Empty;
            detail.AadhaarCipher = string.Empty;
            detail.AadhaarFileKey = string.Empty;
            detail.AadhaarFileName = string.Empty;
            await _auditLog.StageAsync(AuditAction.Delete, nameof(TeacherDetail), id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            _unitOfWork.Repository<TeacherDetail>().Remove(detail);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _files.DeleteStoredFilesAsync([fileKey], _logger);
        }

        public async Task DeleteForTeacherAsync(Guid teacherProfileId, CancellationToken cancellationToken = default)
        {
            var ids = await _unitOfWork.Repository<TeacherDetail>().Query()
                .Where(d => d.TeacherProfileId == teacherProfileId).Select(d => d.Id).ToListAsync(cancellationToken);
            foreach (var id in ids)
            {
                await DeleteAsync(id, cancellationToken);
            }
        }

        private Task<AppSetting?> TokenSettingAsync(CancellationToken cancellationToken) =>
            _unitOfWork.Repository<AppSetting>().TrackedQuery().FirstOrDefaultAsync(s => s.Key == TokenKey, cancellationToken);

        private async Task<TeacherDetail> FindAsync(Guid id, CancellationToken cancellationToken) =>
            await _unitOfWork.Repository<TeacherDetail>().TrackedQuery().FirstOrDefaultAsync(d => d.Id == id, cancellationToken)
            ?? throw new NotFoundException(nameof(TeacherDetail), id);

        /// <summary>The one teacher login with this mobile number, if it has no form yet.</summary>
        private async Task<Guid?> FindProfileAsync(string phone, CancellationToken cancellationToken)
        {
            var taken = _unitOfWork.Repository<TeacherDetail>().Query();
            var teachers = await _unitOfWork.Repository<TeacherProfile>().Query()
                .Where(t => t.User.Phone != null && !taken.Any(d => d.TeacherProfileId == t.Id))
                .Select(t => new { t.Id, t.User.Phone })
                .ToListAsync(cancellationToken);
            var matches = teachers.Where(t => ParentLogin.NormalizePhone(t.Phone) == phone).ToList();
            return matches.Count == 1 ? matches[0].Id : null;
        }

        private static List<WorkingHourDto>? Parse(string json)
        {
            try
            {
                return JsonSerializer.Deserialize<List<WorkingHourDto>>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static void Check(List<WorkingHourDto> hours)
        {
            static TimeOnly? Time(string? value) =>
                TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

            if (hours.Count > MaxWorkingHours)
            {
                throw new DomainValidationException("Too many working periods.");
            }

            foreach (var hour in hours)
            {
                if (hour is null || hour.Day is < 0 or > 6 || Time(hour.From) is not { } from || Time(hour.To) is not { } to || from >= to)
                {
                    throw new DomainValidationException("Each working day needs a start time that is before its end time.");
                }
            }
        }
    }
}
