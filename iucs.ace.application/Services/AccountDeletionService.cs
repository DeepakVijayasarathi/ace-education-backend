using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Notes;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IAccountDeletionService
    {
        Task<MyAccountDeletionDto?> GetMineAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<MyAccountDeletionDto> RequestAsync(Guid userId, CreateAccountDeletionRequest request, CancellationToken cancellationToken = default);
        Task CancelAsync(Guid userId, CancellationToken cancellationToken = default);

        /// <summary>The public web form. Behaves the same whether or not an account exists.</summary>
        Task RequestFromWebAsync(PublicAccountDeletionRequest request, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<AccountDeletionRequestDto>> ListAsync(CancellationToken cancellationToken = default);
        Task<DataDeletionPreviewDto> PreviewAsync(Guid requestId, CancellationToken cancellationToken = default);
        Task ApproveAsync(Guid requestId, Guid adminUserId, CancellationToken cancellationToken = default);
        Task RejectAsync(Guid requestId, Guid adminUserId, string note, CancellationToken cancellationToken = default);
    }

    public class AccountDeletionService : IAccountDeletionService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IUserDeletionService _deletion;
        private readonly IPasswordHasher _passwordHasher;
        private readonly IAuditLogService _auditLog;
        private readonly ITeacherDetailsService _teacherDetails;

        public AccountDeletionService(IUnitOfWork unitOfWork, IUserDeletionService deletion, IPasswordHasher passwordHasher, IAuditLogService auditLog, ITeacherDetailsService teacherDetails)
        {
            _unitOfWork = unitOfWork;
            _deletion = deletion;
            _passwordHasher = passwordHasher;
            _auditLog = auditLog;
            _teacherDetails = teacherDetails;
        }

        private static bool CanRequest(UserRole role) => role is UserRole.Student or UserRole.Teacher;

        public async Task<MyAccountDeletionDto?> GetMineAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            var latest = await _unitOfWork.Repository<AccountDeletionRequest>().Query()
                .Where(r => r.UserId == userId)
                .OrderByDescending(r => r.CreatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);
            return latest is null ? null : ToMine(latest);
        }

        public async Task<MyAccountDeletionDto> RequestAsync(Guid userId, CreateAccountDeletionRequest request, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), userId);
            if (!CanRequest(user.Role))
            {
                throw new ForbiddenException("Only parent and teacher accounts can be deleted this way.");
            }
            // Not a 401: the app treats that as a signed-out session.
            if (!_passwordHasher.Verify(request.Pin, user.PinHash))
            {
                throw new DomainValidationException("Your PIN is not correct.");
            }

            var pending = await PendingFor(userId).FirstOrDefaultAsync(cancellationToken);
            if (pending is not null)
            {
                return ToMine(pending);
            }

            var entity = new AccountDeletionRequest
            {
                UserId = userId,
                Contact = ParentLogin.IsDeliverable(user.Email) ? user.Email : user.Phone ?? string.Empty,
                Reason = Clean(request.Reason),
            };
            await _unitOfWork.Repository<AccountDeletionRequest>().AddAsync(entity, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToMine(entity);
        }

        public async Task CancelAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            var pending = await PendingFor(userId).ToListAsync(cancellationToken);
            if (pending.Count == 0)
            {
                throw new DomainValidationException("There is no deletion request to cancel.");
            }
            foreach (var request in pending)
            {
                request.Status = AccountDeletionStatus.Cancelled;
                request.DecidedAtUtc = DateTime.UtcNow;
            }
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task RequestFromWebAsync(PublicAccountDeletionRequest request, CancellationToken cancellationToken = default)
        {
            var value = request.Identifier.Trim();
            var isPhone = ParentLogin.LooksLikePhone(value);
            // A format check only: it says nothing about whether an account exists.
            if (!isPhone && !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(value))
            {
                throw new DomainValidationException("Enter the email address or mobile number of the account.");
            }
            var contact = isPhone ? ParentLogin.NormalizePhone(value)! : value.ToLowerInvariant();

            var repository = _unitOfWork.Repository<AccountDeletionRequest>();
            var user = await FindAccountAsync(contact, isPhone, cancellationToken);
            var userId = user?.Id;
            var duplicate = await repository.Query().AnyAsync(
                r => r.Status == AccountDeletionStatus.Pending && (r.Contact == contact || (userId != null && r.UserId == userId)),
                cancellationToken);
            if (duplicate)
            {
                return;
            }

            // Unmatched requests are kept too, so staff can answer the sender.
            await repository.AddAsync(
                new AccountDeletionRequest { UserId = userId, Contact = contact, FromWeb = true, Reason = Clean(request.Reason) },
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<AccountDeletionRequestDto>> ListAsync(CancellationToken cancellationToken = default)
        {
            var requests = await _unitOfWork.Repository<AccountDeletionRequest>().Query()
                .OrderByDescending(r => r.Status == AccountDeletionStatus.Pending)
                .ThenByDescending(r => r.CreatedAtUtc)
                .Take(200)
                .ToListAsync(cancellationToken);
            var ids = requests.Where(r => r.UserId != null).Select(r => r.UserId!.Value).Distinct().ToList();
            var users = await _unitOfWork.Repository<User>().Query()
                .Where(u => ids.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, cancellationToken);

            return requests.Select(r =>
            {
                var user = r.UserId is { } id ? users.GetValueOrDefault(id) : null;
                return new AccountDeletionRequestDto
                {
                    Id = r.Id,
                    Contact = r.Contact,
                    FromWeb = r.FromWeb,
                    Reason = r.Reason,
                    Status = r.Status,
                    RequestedAtUtc = r.CreatedAtUtc,
                    DecidedAtUtc = r.DecidedAtUtc,
                    AdminNote = r.AdminNote,
                    AccountName = user is null ? null : $"{user.FirstName} {user.LastName}".Trim(),
                    AccountRole = user?.Role,
                };
            }).ToList();
        }

        public async Task<DataDeletionPreviewDto> PreviewAsync(Guid requestId, CancellationToken cancellationToken = default)
        {
            var request = await LoadPendingAsync(requestId, cancellationToken);
            var user = await LoadAccountAsync(request, cancellationToken);
            if (await HasParentProfileAsync(user, cancellationToken))
            {
                return await _deletion.PreviewParentDeletionAsync(user.Id, cancellationToken);
            }
            return new DataDeletionPreviewDto
            {
                TargetName = $"{user.FirstName} {user.LastName}".Trim(),
                Items = [new DataDeletionPreviewItemDto { Table = "User", Label = "Sign-in and contact details (name stays on class and pay records)", Count = 1 }],
            };
        }

        public async Task ApproveAsync(Guid requestId, Guid adminUserId, CancellationToken cancellationToken = default)
        {
            var request = await LoadPendingAsync(requestId, cancellationToken);
            var userId = request.UserId
                ?? throw new DomainValidationException("No parent or teacher account matches this request. Reject it instead.");

            // Already gone (deleted from the Users screen, or an earlier approval stopped half way).
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken);
            if (user is not null)
            {
                if (!CanRequest(user.Role))
                {
                    throw new DomainValidationException("Only parent and teacher accounts can be deleted this way.");
                }
                if (await HasParentProfileAsync(user, cancellationToken))
                {
                    await _deletion.DeleteParentAsync(userId, adminUserId, cancellationToken);
                }
                else
                {
                    await CloseAccountAsync(user, cancellationToken);
                }
            }
            await _deletion.MinimiseDeletionLogAsync(userId, cancellationToken);

            var sameAccount = await PendingFor(userId).ToListAsync(cancellationToken);
            foreach (var item in sameAccount)
            {
                item.Status = AccountDeletionStatus.Completed;
                item.DecidedAtUtc = DateTime.UtcNow;
                item.DecidedByUserId = adminUserId;
                item.Contact = string.Empty;
                item.Reason = null;
            }
            await _auditLog.StageAsync(AuditAction.Delete, nameof(AccountDeletionRequest), request.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task RejectAsync(Guid requestId, Guid adminUserId, string note, CancellationToken cancellationToken = default)
        {
            var reason = Clean(note) ?? throw new DomainValidationException("Say why the request is rejected.");
            var request = await LoadPendingAsync(requestId, cancellationToken);
            request.Status = AccountDeletionStatus.Rejected;
            request.AdminNote = reason;
            request.DecidedAtUtc = DateTime.UtcNow;
            request.DecidedByUserId = adminUserId;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// For accounts the hard delete does not cover (teachers): class and pay history point at
        /// them, so the row and name stay while sign-in, contact details and personal items go.
        /// </summary>
        private async Task CloseAccountAsync(User user, CancellationToken cancellationToken)
        {
            var teacher = await _unitOfWork.Repository<TeacherProfile>().FirstOrDefaultAsync(t => t.UserId == user.Id, cancellationToken);
            if (teacher is not null)
            {
                var now = DateTime.UtcNow;
                var hasClasses = await _unitOfWork.Repository<ClassSession>().Query().AnyAsync(
                    s => s.TeacherProfileId == teacher.Id && s.ScheduledStartAtUtc > now && s.Status == SessionStatus.Scheduled,
                    cancellationToken);
                if (hasClasses)
                {
                    throw new DomainValidationException("This teacher still has upcoming classes. Move or cancel them first.");
                }
                teacher.Bio = null;
                teacher.Specialization = null;
                await _teacherDetails.DeleteForTeacherAsync(teacher.Id, cancellationToken);
            }

            var id = user.Id;
            await _unitOfWork.Repository<Notification>().ExecuteHardDeleteAsync(n => n.RecipientUserId == id, cancellationToken);
            await _unitOfWork.Repository<ChatEscalation>().ExecuteHardDeleteAsync(e => e.UserId == id, cancellationToken);
            await _unitOfWork.Repository<ChatMessage>().ExecuteHardDeleteAsync(m => m.UserId == id, cancellationToken);
            await _unitOfWork.Repository<FloatingNote>().ExecuteHardDeleteAsync(n => n.UserId == id, cancellationToken);
            await _unitOfWork.Repository<PinResetToken>().ExecuteHardDeleteAsync(t => t.UserId == id, cancellationToken);

            // A placeholder address: unique, and every email sender skips it.
            user.Email = $"deleted-{user.Id:N}@{ParentLogin.NoEmailDomain}";
            user.Phone = null;
            user.PinHash = _passwordHasher.Hash(Guid.NewGuid().ToString("N"));
            user.PinEncrypted = null;
            user.Status = UserStatus.Inactive;
            user.CalendarFeedToken = null;
            user.PersonalMeetingRoomId = null;
            user.MenuOrderJson = null;
        }

        private IQueryable<AccountDeletionRequest> PendingFor(Guid userId) =>
            _unitOfWork.Repository<AccountDeletionRequest>().TrackedQuery()
                .Where(r => r.UserId == userId && r.Status == AccountDeletionStatus.Pending);

        private async Task<User?> FindAccountAsync(string contact, bool isPhone, CancellationToken cancellationToken)
        {
            var users = _unitOfWork.Repository<User>().Query()
                .Where(u => u.Role == UserRole.Student || u.Role == UserRole.Teacher);
            if (!isPhone)
            {
                return await users.FirstOrDefaultAsync(u => u.Email == contact, cancellationToken);
            }

            var lastFour = contact[^4..];
            var matches = (await users.Where(u => u.Phone != null && u.Phone.Contains(lastFour)).ToListAsync(cancellationToken))
                .Where(u => ParentLogin.NormalizePhone(u.Phone) == contact)
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private async Task<AccountDeletionRequest> LoadPendingAsync(Guid requestId, CancellationToken cancellationToken)
        {
            var request = await _unitOfWork.Repository<AccountDeletionRequest>().TrackedQuery()
                .FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken)
                ?? throw new NotFoundException(nameof(AccountDeletionRequest), requestId);
            if (request.Status != AccountDeletionStatus.Pending)
            {
                throw new DomainValidationException("This request has already been dealt with.");
            }
            return request;
        }

        private async Task<User> LoadAccountAsync(AccountDeletionRequest request, CancellationToken cancellationToken)
        {
            var user = request.UserId is { } id ? await _unitOfWork.Repository<User>().GetByIdAsync(id, cancellationToken) : null;
            return user ?? throw new DomainValidationException("No parent or teacher account matches this request.");
        }

        private async Task<bool> HasParentProfileAsync(User user, CancellationToken cancellationToken) =>
            user.Role == UserRole.Student
            && await _unitOfWork.Repository<StudentProfile>().Query().AnyAsync(p => p.UserId == user.Id, cancellationToken);

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static MyAccountDeletionDto ToMine(AccountDeletionRequest r) => new()
        {
            Status = r.Status,
            RequestedAtUtc = r.CreatedAtUtc,
            DecidedAtUtc = r.DecidedAtUtc,
            AdminNote = r.AdminNote,
        };
    }
}
