using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Common;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Helper;
using iucs.ace.application.Mappings;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Communication;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    public class UserService : IUserService
    {
        /// <summary>Most rows one CSV export carries — far above the Users screen's page cap.</summary>
        private const int MaxExportRows = 5000;

        private readonly IUnitOfWork _unitOfWork;
        private readonly IPasswordHasher _passwordHasher;
        private readonly INotificationService _notifications;
        private readonly IEmailTemplateService _emailTemplateService;
        private readonly IAuditLogService _auditLog;
        private readonly IEmailSender _emailSender;
        private readonly IWhatsAppSender _whatsAppSender;
        private readonly ISmsSender _smsSender;
        private readonly IBulkFileReader _bulkFileReader;
        private readonly IPinVault _pinVault;
        private readonly ILogger<UserService> _logger;

        public UserService(
            IUnitOfWork unitOfWork,
            IPasswordHasher passwordHasher,
            INotificationService notifications,
            IEmailTemplateService emailTemplateService,
            IAuditLogService auditLog,
            IEmailSender emailSender,
            IWhatsAppSender whatsAppSender,
            ISmsSender smsSender,
            IBulkFileReader bulkFileReader,
            IPinVault pinVault,
            ILogger<UserService> logger)
        {
            _unitOfWork = unitOfWork;
            _passwordHasher = passwordHasher;
            _notifications = notifications;
            _emailTemplateService = emailTemplateService;
            _auditLog = auditLog;
            _emailSender = emailSender;
            _whatsAppSender = whatsAppSender;
            _smsSender = smsSender;
            _bulkFileReader = bulkFileReader;
            _pinVault = pinVault;
            _logger = logger;
        }

        public async Task<PagedResult<UserDto>> ListAsync(
            UserRole? role,
            string? search,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default)
        {
            page = Math.Max(page, 1);
            pageSize = Math.Clamp(pageSize, 1, 100);

            return await LoadPageAsync(role, search, page, pageSize, cancellationToken);
        }

        /// <summary>The Users query behind both the paged screen and the CSV export; each caller sets its own size limit.</summary>
        private async Task<PagedResult<UserDto>> LoadPageAsync(
            UserRole? role,
            string? search,
            int page,
            int pageSize,
            CancellationToken cancellationToken)
        {
            var query = _unitOfWork.Repository<User>().Query().Include(u => u.TeacherProfile).ThenInclude(t => t!.Department).AsQueryable();

            if (role.HasValue)
            {
                query = query.Where(u => u.Role == role.Value);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                query = query.Where(u =>
                    u.FirstName.ToLower().Contains(term) ||
                    u.LastName.ToLower().Contains(term) ||
                    u.Email.ToLower().Contains(term));
            }

            var total = await query.CountAsync(cancellationToken);

            // Every enum column (Role, Status, TeacherProfile.Department, ...) is stored as a
            // string and converted back on read; a single row whose stored value doesn't match
            // any current enum member throws while EF materializes it. Selecting just the ids
            // triggers no such conversion (Id is a plain Guid column), so it can't fail here —
            // only the per-row fetch below can, and it's scoped to one row at a time instead of
            // taking down the whole page the way a single ToListAsync() over the batch did.
            var pageIds = await query
                .OrderByDescending(u => u.CreatedAtUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(u => u.Id)
                .ToListAsync(cancellationToken);

            // Fast path: one query for the whole page instead of one round trip per row. This
            // only fails if a row in THIS page is corrupt (see the comment above), which is
            // rare — so it's worth trying as a batch first and only paying for per-row
            // isolation on the pages that actually contain a bad value.
            var items = new List<UserDto>(pageIds.Count);
            try
            {
                var batch = await _unitOfWork.Repository<User>().Query()
                    .Include(u => u.TeacherProfile).ThenInclude(t => t!.Department)
                    .Where(u => pageIds.Contains(u.Id))
                    .ToListAsync(cancellationToken);
                var byId = batch.ToDictionary(u => u.Id);
                foreach (var id in pageIds)
                {
                    if (byId.TryGetValue(id, out var user)) items.Add(user.ToDto());
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The batch failed partway through materializing — which row(s) is unknown
                // (EF surfaces the failure once, not per-row), so fall back to loading this
                // page one row at a time and skip only the ones that actually don't load.
                items.Clear();
                foreach (var id in pageIds)
                {
                    try
                    {
                        var user = await _unitOfWork.Repository<User>().Query()
                            .Include(u => u.TeacherProfile).ThenInclude(t => t!.Department)
                            .FirstAsync(u => u.Id == id, cancellationToken);
                        items.Add(user.ToDto());
                    }
                    catch (Exception rowEx) when (rowEx is not OperationCanceledException)
                    {
                        // Skipped, not defaulted — this is a corrupt/stale value that needs a real
                        // data fix, and silently guessing a role or status for it would be worse
                        // than leaving it off an admin list page.
                        _logger.LogError(rowEx, "Failed to load user {UserId} for the Users list; skipping this row.", id);
                    }
                }
            }

            return new PagedResult<UserDto>
            {
                Items = items,
                TotalCount = total,
                Page = page,
                PageSize = pageSize,
            };
        }

        public async Task<UserDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().Query()
                .Include(u => u.TeacherProfile).ThenInclude(t => t!.Department)
                .FirstOrDefaultAsync(u => u.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(User), id);

            return user.ToDto();
        }

        public async Task<IReadOnlyList<TeacherOptionDto>> ListTeachersAsync(CancellationToken cancellationToken = default)
        {
            var teachers = await _unitOfWork.Repository<TeacherProfile>().Query()
                .Include(t => t.User)
                .Include(t => t.Department)
                .Where(t => t.User.Status == UserStatus.Active)
                .OrderBy(t => t.User.FirstName)
                .ToListAsync(cancellationToken);

            return teachers
                .Select(t => new TeacherOptionDto
                {
                    TeacherProfileId = t.Id,
                    UserId = t.UserId,
                    FullName = $"{t.User.FirstName} {t.User.LastName}".Trim(),
                    DepartmentId = t.DepartmentId,
                    DepartmentName = t.Department?.Name,
                })
                .ToList();
        }

        public Task<UserDto> CreateAsync(CreateUserRequest request, CancellationToken cancellationToken = default) =>
            CreateCoreAsync(request, null, cancellationToken);

        public Task<UserDto> CreateAsync(CreateUserRequest request, Guid currentUserId, CancellationToken cancellationToken = default) =>
            CreateCoreAsync(request, currentUserId, cancellationToken);

        private async Task<UserDto> CreateCoreAsync(CreateUserRequest request, Guid? currentUserId, CancellationToken cancellationToken)
        {
            if (request.Role == UserRole.Admin)
            {
                throw new DomainValidationException("Admin accounts cannot be created through this endpoint.");
            }

            if (request.RoleDefinitionId.HasValue && request.Role != UserRole.SubAdmin)
            {
                throw new DomainValidationException("A role can only be assigned to Sub Admin users.");
            }

            var email = request.Email.Trim().ToLowerInvariant();
            var users = _unitOfWork.Repository<User>();

            if (await users.ExistsAsync(u => u.Email == email, cancellationToken))
            {
                throw new ConflictException($"A user with email '{email}' already exists.");
            }

            await EnsureCanGiveRoleAsync(request.Role, currentUserId, cancellationToken);

            // Only when a person creates the account: enrolment and demo booking must not stall a
            // family that is already paying over a number someone else also typed.
            if (request.Role == UserRole.Student && currentUserId.HasValue)
            {
                await EnsurePhoneFreeForLoginAsync(null, request.Phone, cancellationToken);
            }

            RoleDefinition? assignedRole = null;
            if (request.RoleDefinitionId.HasValue)
            {
                assignedRole = await _unitOfWork.Repository<RoleDefinition>().Query()
                    .Include(r => r.Permissions)
                    .FirstOrDefaultAsync(r => r.Id == request.RoleDefinitionId.Value, cancellationToken)
                    ?? throw new NotFoundException(nameof(RoleDefinition), request.RoleDefinitionId.Value);

                // Mirrors UsersController.ApplyPermissionPreset's guard — that endpoint only
                // covers re-assigning an existing Sub Admin's preset, not creating a brand new
                // one with a RoleDefinitionId already set in the request body, which this was
                // missing entirely (how a real account once ended up on the "student" preset).
                if (NonSubAdminPresetNames.Names.Contains(assignedRole.Name))
                {
                    throw new DomainValidationException(
                        $"'{assignedRole.DisplayName}' is a fixed-portal system role, not a Sub Admin preset, and can't be assigned to a new account.");
                }

                // Creating an account on a preset grants that preset's whole matrix, so it needs
                // the same ceiling as SetPermissionsAsync.
                if (currentUserId.HasValue)
                {
                    var ceiling = await PermissionCeiling.LoadAsync(_unitOfWork, currentUserId.Value, cancellationToken);
                    ceiling.EnsureCanGrant(assignedRole.Permissions.Select(RoleService.ToPermissionDto));
                }
            }

            var temporaryPin = TemporaryPinGenerator.Generate();
            var user = new User
            {
                Email = email,
                PinHash = _passwordHasher.Hash(temporaryPin),
                PinEncrypted = _pinVault.Protect(temporaryPin),
                FirstName = request.FirstName.Trim(),
                LastName = request.LastName?.Trim() ?? string.Empty,
                Phone = request.Phone,
                Role = request.Role,
                TimeZoneId = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "Asia/Kolkata" : request.TimeZoneId,
                RoleDefinitionId = assignedRole?.Id,
            };
            await users.AddAsync(user, cancellationToken);

            switch (request.Role)
            {
                case UserRole.Student:
                    await _unitOfWork.Repository<StudentProfile>()
                        .AddAsync(
                            new StudentProfile
                            {
                                User = user,
                                // Until an enrollment form says otherwise, whoever the account was opened for is the contact.
                                GuardianName = $"{user.FirstName} {user.LastName}".Trim(),
                                GuardianEmail = ParentLogin.IsDeliverable(user.Email) ? user.Email : null,
                                GuardianPhone = user.Phone,
                            },
                            cancellationToken);
                    break;
                case UserRole.Teacher:
                    await _unitOfWork.Repository<TeacherProfile>()
                        .AddAsync(new TeacherProfile { User = user, DepartmentId = request.DepartmentId }, cancellationToken);
                    break;
            }

            if (assignedRole is not null)
            {
                var permissionRepository = _unitOfWork.Repository<SubAdminPermission>();
                foreach (var grant in assignedRole.Permissions)
                {
                    await permissionRepository.AddAsync(
                        new SubAdminPermission
                        {
                            User = user,
                            Module = grant.Module,
                            CanView = grant.CanView,
                            CanCreate = grant.CanCreate,
                            CanEdit = grant.CanEdit,
                            CanDelete = grant.CanDelete,
                            CanApprove = grant.CanApprove,
                        },
                        cancellationToken);
                }
            }

            // Requirement: the account holder receives login credentials on creation.
            // The plain-text temp PIN lives only in this email, never in the database.
            if (!request.SuppressWelcomeEmail)
            {
                await _notifications.SendTemplatedEmailAsync(
                    user.Id,
                    user.Email,
                    NotificationType.General,
                    "welcome-credentials",
                    new Dictionary<string, string>
                    {
                        ["FirstName"] = user.FirstName,
                        ["Email"] = user.Email,
                        ["TemporaryPin"] = temporaryPin,
                    },
                    cancellationToken);
            }

            await _auditLog.StageAsync(AuditAction.Create, nameof(User), user.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return user.ToDto();
        }

        public async Task<UserDto> UpdateAsync(
            Guid id, UpdateUserRequest request, Guid? currentUserId = null, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().TrackedQuery()
                .Include(u => u.TeacherProfile).ThenInclude(t => t!.Department)
                .FirstOrDefaultAsync(u => u.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(User), id);

            // Email and phone are where a new PIN gets sent, so changing them on someone else's
            // account is a takeover of it. A name or timezone fix on a colleague stays allowed.
            var changesContact =
                (!string.IsNullOrWhiteSpace(request.Email) && request.Email.Trim().ToLowerInvariant() != user.Email)
                || (request.Phone?.Trim() ?? string.Empty) != (user.Phone?.Trim() ?? string.Empty);
            if (user.Role == UserRole.Admin || changesContact)
            {
                await EnsureCanManageAccountAsync(user, currentUserId, cancellationToken);
            }

            if (user.Role == UserRole.Student)
            {
                await EnsurePhoneFreeForLoginAsync(user, request.Phone, cancellationToken);
            }

            user.FirstName = request.FirstName.Trim();
            user.LastName = request.LastName?.Trim() ?? string.Empty;
            user.Phone = request.Phone;
            if (!string.IsNullOrWhiteSpace(request.TimeZoneId))
            {
                user.TimeZoneId = request.TimeZoneId;
            }

            if (!string.IsNullOrWhiteSpace(request.Email))
            {
                var newEmail = request.Email.Trim().ToLowerInvariant();
                if (newEmail != user.Email)
                {
                    if (await _unitOfWork.Repository<User>().ExistsAsync(u => u.Email == newEmail && u.Id != id, cancellationToken))
                    {
                        throw new ConflictException($"A user with email '{newEmail}' already exists.");
                    }

                    user.Email = newEmail;
                }
            }

            if (request.DepartmentId.HasValue && user.TeacherProfile is not null)
            {
                user.TeacherProfile.DepartmentId = request.DepartmentId.Value;
            }

            await _auditLog.StageAsync(AuditAction.Update, nameof(User), user.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return user.ToDto();
        }

        /// <summary>
        /// Stops a non-Admin acting on an account more powerful than their own: any Admin, or a
        /// Sub Admin or Admission Team member holding a grant the caller lacks. Taking such an
        /// account over (new PIN, new email) would hand the caller access nobody gave them. Null
        /// caller = internal/system call. Parents and teachers are left out on purpose: their
        /// presets hold own-portal grants (e.g. a parent's BillingFinance view) that the staff who
        /// look after them don't have.
        /// </summary>
        private async Task EnsureCanManageAccountAsync(User target, Guid? currentUserId, CancellationToken cancellationToken)
        {
            if (currentUserId is null || currentUserId == target.Id || target.Role is not (UserRole.Admin or UserRole.SubAdmin or UserRole.AdmissionTeam))
            {
                return;
            }

            var ceiling = await PermissionCeiling.LoadAsync(_unitOfWork, currentUserId.Value, cancellationToken);
            if (ceiling.IsUnrestricted)
            {
                return;
            }

            if (target.Role == UserRole.Admin)
            {
                throw new ForbiddenException("Only an Admin can change an Admin account.");
            }

            var held = target.Role == UserRole.AdmissionTeam
                ? await AdmissionTeamGrantsAsync(cancellationToken)
                : await GetPermissionsAsync(target.Id, cancellationToken);
            if (ceiling.FirstExceeded(held) is { } module)
            {
                throw new ForbiddenException($"This account holds '{module}' permissions you don't have, so only an Admin can change it.");
            }
        }

        /// <summary>The Admission Team is the one staff type that gets a whole preset just from its
        /// role, so handing that role out needs the same ceiling as assigning a preset.</summary>
        private async Task EnsureCanGiveRoleAsync(UserRole role, Guid? currentUserId, CancellationToken cancellationToken)
        {
            if (currentUserId is null || role != UserRole.AdmissionTeam)
            {
                return;
            }

            var ceiling = await PermissionCeiling.LoadAsync(_unitOfWork, currentUserId.Value, cancellationToken);
            ceiling.EnsureCanGrant(await AdmissionTeamGrantsAsync(cancellationToken));
        }

        /// <summary>What every Admission Team account can do: its grants live on the role itself
        /// (AuthService.LoadPermissionClaimsAsync), not on the user.</summary>
        private async Task<IReadOnlyList<PermissionDto>> AdmissionTeamGrantsAsync(CancellationToken cancellationToken)
        {
            var role = await _unitOfWork.Repository<RoleDefinition>().Query()
                .Include(r => r.Permissions)
                .FirstOrDefaultAsync(r => r.Name == "admission", cancellationToken);
            return role?.Permissions.Select(RoleService.ToPermissionDto).ToList() ?? [];
        }

        /// <summary>
        /// Phone login needs exactly one parent per number (AuthService.FindLoginUserAsync, whose
        /// matching this mirrors), so a parent saving another parent's number would lock both out
        /// of it. An unchanged number is let through, so a pair already sharing one can still save.
        /// Null parent = an account that isn't a parent yet.
        /// </summary>
        private async Task EnsurePhoneFreeForLoginAsync(User? parent, string? newPhone, CancellationToken cancellationToken)
        {
            var phone = ParentLogin.NormalizePhone(newPhone);
            if (phone is null || phone == ParentLogin.NormalizePhone(parent?.Phone))
            {
                return;
            }

            var parentId = parent?.Id;

            var lastFour = phone[^4..];
            var candidates = await _unitOfWork.Repository<User>().Query()
                .Where(u => u.Role == UserRole.Student && u.Id != parentId && u.Phone != null && u.Phone.Contains(lastFour))
                .Select(u => u.Phone)
                .ToListAsync(cancellationToken);
            if (candidates.Any(p => ParentLogin.NormalizePhone(p) == phone))
            {
                throw new ConflictException("This phone number is already used by another parent account.");
            }
        }

        public async Task<UserDto> SetStatusAsync(
            Guid id, UserStatus status, Guid? currentUserId = null, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(User), id);

            // Same blanket rule as ChangeRoleAsync/CreateAsync: Admin accounts are untouchable
            // through this generic action. Without it, anyone holding UserManagement:Edit — a
            // routine grant for e.g. a Relationship Manager Sub Admin — could suspend the real
            // Admin account outright (self-preservation after a privilege-escalation attempt,
            // or standalone sabotage/denial of service).
            if (user.Role == UserRole.Admin)
            {
                throw new DomainValidationException("Admin accounts can't be changed through this action.");
            }

            await EnsureCanManageAccountAsync(user, currentUserId, cancellationToken);

            var wasActive = user.Status == UserStatus.Active;
            user.Status = status;

            var action = status == UserStatus.Suspended ? AuditAction.Suspend
                : status == UserStatus.Active ? AuditAction.Restore
                : AuditAction.Update;
            await _auditLog.StageAsync(action, nameof(User), user.Id.ToString(), cancellationToken: cancellationToken);

            // A parent who can no longer sign in can't pay either — leaving their
            // subscription Active would let BillingBackgroundService keep invoicing (and
            // eventually suspend/dun) an account nobody can act on. Pausing is one-way here:
            // resuming billing after a restore is a deliberate admin call, not an automatic one.
            if (user.Role == UserRole.Student && wasActive && status != UserStatus.Active)
            {
                await PauseSubscriptionsForParentUserAsync(id, cancellationToken);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return user.ToDto();
        }

        private async Task PauseSubscriptionsForParentUserAsync(Guid studentUserId, CancellationToken cancellationToken)
        {
            var studentProfile = await _unitOfWork.Repository<StudentProfile>()
                .FirstOrDefaultAsync(p => p.UserId == studentUserId, cancellationToken);
            if (studentProfile is null)
            {
                return;
            }

            var subscriptions = await _unitOfWork.Repository<Subscription>().TrackedQuery()
                .Where(s => s.StudentProfileId == studentProfile.Id && s.Status == SubscriptionStatus.Active)
                .ToListAsync(cancellationToken);

            foreach (var subscription in subscriptions)
            {
                subscription.Status = SubscriptionStatus.Paused;
            }
        }

        public async Task<UserDto> ChangeRoleAsync(
            Guid id, UserRole newRole, Guid? currentUserId = null, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(User), id);

            if (user.Role == UserRole.Admin || newRole == UserRole.Admin)
            {
                throw new DomainValidationException("Admin accounts can't be reassigned through this action.");
            }

            if (user.Role == newRole)
            {
                return user.ToDto();
            }

            await EnsureCanManageAccountAsync(user, currentUserId, cancellationToken);
            await EnsureCanGiveRoleAsync(newRole, currentUserId, cancellationToken);
            if (newRole == UserRole.Student)
            {
                await EnsurePhoneFreeForLoginAsync(null, user.Phone, cancellationToken);
            }

            // Refuse to strand real operational history behind a profile we're about to remove.
            switch (user.Role)
            {
                case UserRole.Student:
                    if (await _unitOfWork.Repository<Child>().ExistsAsync(c => c.StudentProfile.UserId == id, cancellationToken))
                    {
                        throw new ConflictException(
                            "This parent has children on file — reassign or remove them before changing the account type.");
                    }
                    break;
                case UserRole.Teacher:
                    if (await _unitOfWork.Repository<ClassSession>().ExistsAsync(s => s.TeacherProfile.UserId == id, cancellationToken))
                    {
                        throw new ConflictException(
                            "This teacher has class sessions on file — reassign them before changing the account type.");
                    }
                    break;
            }

            // Remove the old type's side record/grants.
            switch (user.Role)
            {
                case UserRole.Student:
                    var studentProfile = await _unitOfWork.Repository<StudentProfile>()
                        .FirstOrDefaultAsync(p => p.UserId == id, cancellationToken);
                    if (studentProfile is not null)
                    {
                        _unitOfWork.Repository<StudentProfile>().Remove(studentProfile);
                    }
                    break;
                case UserRole.Teacher:
                    var teacherProfile = await _unitOfWork.Repository<TeacherProfile>()
                        .FirstOrDefaultAsync(t => t.UserId == id, cancellationToken);
                    if (teacherProfile is not null)
                    {
                        _unitOfWork.Repository<TeacherProfile>().Remove(teacherProfile);
                    }
                    break;
                case UserRole.SubAdmin:
                    var grants = await _unitOfWork.Repository<SubAdminPermission>().Query()
                        .Where(p => p.UserId == id)
                        .ToListAsync(cancellationToken);
                    foreach (var grant in grants)
                    {
                        _unitOfWork.Repository<SubAdminPermission>().Remove(grant);
                    }
                    user.RoleDefinitionId = null;
                    break;
            }

            user.Role = newRole;

            // Create the new type's side record (mirrors CreateAsync).
            switch (newRole)
            {
                case UserRole.Student:
                    await _unitOfWork.Repository<StudentProfile>().AddAsync(new StudentProfile { User = user }, cancellationToken);
                    break;
                case UserRole.Teacher:
                    await _unitOfWork.Repository<TeacherProfile>().AddAsync(new TeacherProfile { User = user }, cancellationToken);
                    break;
            }

            _unitOfWork.Repository<User>().Update(user);
            await _auditLog.StageAsync(
                AuditAction.Update, nameof(User), user.Id.ToString(), $"Role changed to {newRole}", cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return await GetAsync(id, cancellationToken);
        }

        public async Task<IReadOnlyList<PermissionDto>> GetPermissionsAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            var grants = await _unitOfWork.Repository<SubAdminPermission>().Query()
                .Where(p => p.UserId == userId)
                .ToListAsync(cancellationToken);

            return grants.Select(g => g.ToDto()).ToList();
        }

        public async Task SetPermissionsAsync(
            Guid userId,
            Guid currentUserId,
            IReadOnlyList<PermissionDto> permissions,
            Guid? roleDefinitionId = null,
            CancellationToken cancellationToken = default)
        {
            if (userId == currentUserId)
            {
                throw new DomainValidationException("You cannot change your own permissions.");
            }

            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), userId);

            if (user.Role != UserRole.SubAdmin)
            {
                throw new DomainValidationException("Module permissions can only be assigned to Sub Admin users.");
            }

            // A Sub Admin holding only UserManagement:Edit could otherwise grant a colleague — or,
            // combined with ResetPinAsync, a colleague's account they then take over — any
            // module/action neither of them was ever given.
            var ceiling = await PermissionCeiling.LoadAsync(_unitOfWork, currentUserId, cancellationToken);
            ceiling.EnsureCanGrant(permissions);

            // SubAdminPermission is uniquely indexed on (UserId, Module), so the same module
            // twice in one matrix inserts two colliding rows and fails at SaveChanges as an
            // opaque 500. RoleService.MapPermissions already rejects exactly this for the
            // role-level matrix; the per-user matrix written here needs the same guard.
            var duplicateModule = permissions.GroupBy(p => p.Module).FirstOrDefault(g => g.Count() > 1);
            if (duplicateModule is not null)
            {
                throw new DomainValidationException($"Module '{duplicateModule.Key}' appears more than once.");
            }

            // Module was a compile-time-checked enum on the wire until it became a plain
            // string key (to allow Admin-defined custom modules) — model binding no longer
            // rejects a bogus value on its own.
            var requestedKeys = permissions.Select(p => p.Module).Distinct().ToList();
            if (requestedKeys.Count > 0)
            {
                var validKeys = (await _unitOfWork.Repository<PermissionModuleDefinition>().Query()
                    .Select(m => m.Key)
                    .ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var unknown = requestedKeys.Where(k => !validKeys.Contains(k)).ToList();
                if (unknown.Count > 0)
                {
                    throw new DomainValidationException($"Unknown permission module(s): {string.Join(", ", unknown)}.");
                }
            }

            // Only an explicit role assignment (apply-preset) stamps the user's
            // named role; hand-editing individual checkboxes leaves it as-is.
            if (roleDefinitionId.HasValue)
            {
                // UsersController.ApplyPermissionPreset already checks the preset name before
                // it ever gets here, but that's this method's only caller today, not a
                // guarantee for its next one — CreateAsync had the identical class of gap
                // until this same reserved-name set was pushed down there too. Enforcing it
                // here as well means the invariant holds regardless of which caller forgets.
                var assignedRole = await _unitOfWork.Repository<RoleDefinition>().GetByIdAsync(roleDefinitionId.Value, cancellationToken)
                    ?? throw new NotFoundException(nameof(RoleDefinition), roleDefinitionId.Value);
                if (NonSubAdminPresetNames.Names.Contains(assignedRole.Name))
                {
                    throw new DomainValidationException(
                        $"'{assignedRole.DisplayName}' is a fixed-portal system role, not a Sub Admin preset, and can't be assigned to an account.");
                }

                user.RoleDefinitionId = roleDefinitionId;
            }

            var repository = _unitOfWork.Repository<SubAdminPermission>();
            var existing = await repository.Query()
                .Where(p => p.UserId == userId)
                .ToListAsync(cancellationToken);

            // Replace-all semantics: the admin's permission screen submits the full matrix.
            foreach (var grant in existing)
            {
                repository.Remove(grant);
            }

            foreach (var dto in permissions)
            {
                await repository.AddAsync(
                    new SubAdminPermission
                    {
                        UserId = userId,
                        Module = dto.Module,
                        CanView = dto.CanView,
                        CanCreate = dto.CanCreate,
                        CanEdit = dto.CanEdit,
                        CanDelete = dto.CanDelete,
                        CanApprove = dto.CanApprove,
                    },
                    cancellationToken);
            }

            await _auditLog.StageAsync(
                AuditAction.Update,
                nameof(SubAdminPermission),
                userId.ToString(),
                cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task ResendCredentialsAsync(
            Guid userId,
            CredentialChannel channel,
            Guid? currentUserId = null,
            CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), userId);

            await EnsureCanManageAccountAsync(user, currentUserId, cancellationToken);

            // Gate on the channel's integration being switched on (is_enabled). Do this
            // before regenerating the PIN so a disabled channel changes nothing.
            var channelKey = channel switch
            {
                CredentialChannel.WhatsApp => "whatsapp",
                CredentialChannel.Sms => "sms",
                _ => "email",
            };
            if (!await IsIntegrationEnabledAsync(channelKey, cancellationToken))
            {
                throw new DomainValidationException(
                    $"{channel} delivery is turned off. Enable it in Settings → Integrations first.");
            }

            var temporaryPin = TemporaryPinGenerator.Generate();
            var welcomeTokens = new Dictionary<string, string>
            {
                ["FirstName"] = user.FirstName,
                ["Email"] = StudentLogin.DisplayId(user.Email),
                ["TemporaryPin"] = temporaryPin,
            };
            // WhatsApp/SMS are plain-text transports, not part of the Email Template Master.
            var plainBody =
                $"Hello {user.FirstName},\n\nYour ACE Education (I) account is ready.\n\n" +
                $"Login: {StudentLogin.DisplayId(user.Email)}\nTemporary PIN: {temporaryPin}\n\n" +
                "Please sign in with this PIN. Contact your admin if you need it changed.";
            var (subject, emailHtmlBody) = await _emailTemplateService.RenderAsync(
                "welcome-credentials", welcomeTokens, cancellationToken);

            // Deliver BEFORE resetting the PIN: if the send fails we must not
            // leave the account with a new PIN nobody received. The senders
            // throw on failure so the admin gets a clear reason.
            var notificationChannel = NotificationChannel.Email;
            try
            {
                switch (channel)
                {
                    case CredentialChannel.WhatsApp:
                        if (string.IsNullOrWhiteSpace(user.Phone))
                        {
                            throw new DomainValidationException("This account has no phone number on file for WhatsApp.");
                        }

                        notificationChannel = NotificationChannel.WhatsApp;
                        await _whatsAppSender.SendAsync(user.Phone, plainBody, cancellationToken);
                        break;

                    case CredentialChannel.Sms:
                        if (string.IsNullOrWhiteSpace(user.Phone))
                        {
                            throw new DomainValidationException("This account has no phone number on file for SMS.");
                        }

                        notificationChannel = NotificationChannel.Sms;
                        await _smsSender.SendAsync(user.Phone, plainBody, cancellationToken);
                        break;

                    default:
                        if (user.Role == UserRole.Student)
                        {
                            // user.Email is the student's own synthetic login key, never a real
                            // address — the guardian's actual inbox lives on StudentProfile.
                            var guardianEmail = (await _unitOfWork.Repository<StudentProfile>()
                                .FirstOrDefaultAsync(p => p.UserId == user.Id, cancellationToken))?.GuardianEmail;
                            if (string.IsNullOrWhiteSpace(guardianEmail))
                            {
                                throw new DomainValidationException("This account has no guardian email on file.");
                            }

                            await _emailSender.SendRequiredAsync(guardianEmail, subject, emailHtmlBody, cancellationToken);
                        }
                        else
                            await _emailSender.SendAsync(user.Email, subject, emailHtmlBody, cancellationToken);
                        break;
                }
            }
            catch (AppException)
            {
                throw; // already a friendly, mapped failure
            }
            catch (Exception ex)
            {
                throw new DomainValidationException($"Could not send the {channel} message: {ex.Message}");
            }

            user.PinHash = _passwordHasher.Hash(temporaryPin);
            user.PinEncrypted = _pinVault.Protect(temporaryPin);
            _unitOfWork.Repository<User>().Update(user);

            // The original welcome notification (and any earlier resend) still shows the
            // now-invalid PIN in plaintext in the parent's persistent Notifications feed —
            // redact those before adding this send's own (PIN-free) confirmation row below.
            await RedactStalePinNotificationsAsync(user.Id, cancellationToken);

            await _unitOfWork.Repository<Notification>().AddAsync(
                new Notification
                {
                    RecipientUserId = user.Id,
                    Type = NotificationType.General,
                    Channel = notificationChannel,
                    Subject = subject,
                    Body = $"Login details sent for {StudentLogin.DisplayId(user.Email)}.",
                    Status = NotificationStatus.Sent,
                    SentAtUtc = DateTime.UtcNow,
                },
                cancellationToken);

            await _auditLog.StageAsync(
                AuditAction.Update,
                nameof(User),
                user.Id.ToString(),
                $"Resent onboarding credentials via {channel}",
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<string> RevealPinAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), userId);

            // Same rule as ResetPinAsync: a PIN is the whole credential (email + PIN), so an Admin
            // account's is never shown through this action.
            if (user.Role == UserRole.Admin)
            {
                throw new DomainValidationException("Admin accounts' PINs can't be viewed through this action.");
            }

            var pin = string.IsNullOrEmpty(user.PinEncrypted) ? null : _pinVault.TryReveal(user.PinEncrypted);
            if (pin is null)
            {
                throw new DomainValidationException(
                    "No PIN is stored for this account to view -- the user chose their own PIN, or it was set before PIN viewing existed. Use Reset PIN to issue a new one.");
            }

            // Reading a credential is itself a sensitive action: recorded with who did it.
            await _auditLog.StageAsync(
                AuditAction.Update,
                nameof(User),
                user.Id.ToString(),
                "System-issued PIN viewed by admin",
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return pin;
        }

        public async Task<string> ResetPinAsync(
            Guid userId, Guid? currentUserId = null, CancellationToken cancellationToken = default)
        {
            var user = await _unitOfWork.Repository<User>().GetByIdAsync(userId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), userId);

            // Every account — Admin included — authenticates with email+PIN alone (see
            // AuthService.LoginAsync), so the PIN this method hands back in the HTTP response
            // IS the full credential. Without this guard, anyone holding UserManagement:Edit
            // could reset the Admin account's PIN, read the new one straight off the screen,
            // and log in as Admin: a full account takeover from a routine, mid-tier grant.
            // Same blanket "Admin accounts can't be touched through this action" rule as
            // ChangeRoleAsync/SetStatusAsync.
            if (user.Role == UserRole.Admin)
            {
                throw new DomainValidationException("Admin accounts can't be reset through this action.");
            }

            await EnsureCanManageAccountAsync(user, currentUserId, cancellationToken);

            var temporaryPin = TemporaryPinGenerator.Generate();
            user.PinHash = _passwordHasher.Hash(temporaryPin);
            user.PinEncrypted = _pinVault.Protect(temporaryPin);
            _unitOfWork.Repository<User>().Update(user);

            // Same staleness problem as ResendCredentialsAsync: the original welcome
            // notification still shows the PIN this reset just invalidated.
            await RedactStalePinNotificationsAsync(user.Id, cancellationToken);

            // Logged as an admin-visible action, distinct from ResendCredentialsAsync's audit
            // entry, since this one was never sent anywhere and only the viewing admin ever
            // saw the plaintext PIN.
            await _auditLog.StageAsync(
                AuditAction.Update,
                nameof(User),
                user.Id.ToString(),
                "PIN reset by admin and shown on screen (not delivered via any channel)",
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return temporaryPin;
        }

        // The welcome-credentials notification (and, in principle, any future template that
        // embeds a plaintext PIN) is a permanent row in the recipient's Notifications feed —
        // once the PIN it shows has been superseded by a reset or resend, leaving the old
        // plaintext value on screen is actively misleading, not just stale. Blank it out in
        // place rather than deleting the row, so the feed still shows that onboarding happened.
        private async Task RedactStalePinNotificationsAsync(Guid userId, CancellationToken cancellationToken)
        {
            const string redactedBody =
                "Your login PIN was reset after this message was sent, so it no longer shows your current PIN. Contact your admin if you need it resent.";

            await _unitOfWork.Repository<Notification>().ExecuteUpdateAsync(
                n => n.RecipientUserId == userId && n.TemplateKey == "welcome-credentials" && n.Body != redactedBody,
                setters => setters.SetProperty(n => n.Body, redactedBody),
                cancellationToken);
        }

        public async Task<CredentialChannelsDto> GetCredentialChannelsAsync(CancellationToken cancellationToken = default)
        {
            return new CredentialChannelsDto
            {
                Email = await IsIntegrationEnabledAsync("email", cancellationToken),
                WhatsApp = await IsIntegrationEnabledAsync("whatsapp", cancellationToken),
                Sms = await IsIntegrationEnabledAsync("sms", cancellationToken),
            };
        }

        public async Task DeleteAsync(Guid id, Guid currentUserId, CancellationToken cancellationToken = default)
        {
            if (id == currentUserId)
            {
                throw new DomainValidationException("You cannot delete your own account.");
            }

            var repository = _unitOfWork.Repository<User>();
            var user = await repository.GetByIdAsync(id, cancellationToken)
                ?? throw new NotFoundException(nameof(User), id);

            if (user.Role == UserRole.Admin)
            {
                // Unlike ChangeRoleAsync/SetStatusAsync/ResetPinAsync's blanket "never touch an
                // Admin" rule, removing one Admin account is a legitimate Admin-to-Admin
                // offboarding action — but only when the CALLER is also an Admin. The
                // [HasPermission(UserManagement, Delete)] attribute on this endpoint doesn't
                // restrict to Admin callers, so without this a Sub Admin holding only
                // UserManagement:Delete could remove any non-last Admin account outright.
                var currentUser = await repository.GetByIdAsync(currentUserId, cancellationToken)
                    ?? throw new NotFoundException(nameof(User), currentUserId);
                if (currentUser.Role != UserRole.Admin)
                {
                    throw new ForbiddenException("Only an Admin can delete another Admin account.");
                }

                var otherAdminExists = await repository.ExistsAsync(
                    u => u.Role == UserRole.Admin && u.Id != id, cancellationToken);
                if (!otherAdminExists)
                {
                    throw new ConflictException("Cannot delete the last remaining Admin account.");
                }
            }

            await EnsureCanManageAccountAsync(user, currentUserId, cancellationToken);

            // Same "don't strand operational history" rule ChangeRoleAsync applies before
            // swapping a profile's role — a hard delete is even less reversible, so it needs
            // the same guard: a parent with children, or a teacher with sessions on the
            // calendar, must be reassigned/removed through that flow first.
            switch (user.Role)
            {
                case UserRole.Student:
                    if (await _unitOfWork.Repository<Child>().ExistsAsync(c => c.StudentProfile.UserId == id, cancellationToken))
                    {
                        throw new ConflictException(
                            "This parent has children on file — reassign or remove them before deleting the account.");
                    }
                    break;
                case UserRole.Teacher:
                    if (await _unitOfWork.Repository<ClassSession>().ExistsAsync(
                        s => s.TeacherProfile.UserId == id
                            && s.Status != SessionStatus.Completed
                            && s.Status != SessionStatus.Cancelled
                            && s.Status != SessionStatus.Rescheduled,
                        cancellationToken))
                    {
                        throw new ConflictException(
                            "This teacher has upcoming or unresolved class sessions on file — reassign or cancel them before deleting the account.");
                    }
                    break;
            }

            repository.Remove(user);

            await _auditLog.StageAsync(AuditAction.Delete, nameof(User), user.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<BulkImportResult> BulkImportAsync(
            Stream file, string fileName, UserRole role, bool suppressWelcomeEmail = false, CancellationToken cancellationToken = default)
        {
            if (role != UserRole.Student && role != UserRole.Teacher)
            {
                throw new DomainValidationException("Only Student and Teacher accounts can be bulk-imported.");
            }

            var rows = _bulkFileReader.ReadRows(file, fileName);
            var result = new BulkImportResult { TotalRows = rows.Count };

            for (var i = 0; i < rows.Count; i++)
            {
                var rowNumber = i + 2;
                try
                {
                    var row = rows[i];
                    var email = row.GetOrNull("Email") ?? throw new DomainValidationException("Email is required.");
                    var firstName = row.GetOrNull("FirstName") ?? throw new DomainValidationException("FirstName is required.");

                    Guid? departmentId = null;
                    if (role == UserRole.Teacher)
                    {
                        var departmentName = row.GetOrNull("DepartmentName");
                        if (departmentName is not null)
                        {
                            var department = await _unitOfWork.Repository<Department>()
                                .FirstOrDefaultAsync(d => d.Name == departmentName, cancellationToken)
                                ?? throw new NotFoundException($"No department named '{departmentName}'.");
                            departmentId = department.Id;
                        }
                    }

                    if (role == UserRole.Student)
                    {
                        await EnsurePhoneFreeForLoginAsync(null, row.GetOrNull("Phone"), cancellationToken);
                    }

                    await CreateAsync(
                        new CreateUserRequest
                        {
                            Email = email,
                            FirstName = firstName,
                            LastName = row.GetOrNull("LastName"),
                            Phone = row.GetOrNull("Phone"),
                            Role = role,
                            DepartmentId = departmentId,
                            SuppressWelcomeEmail = suppressWelcomeEmail,
                        },
                        cancellationToken);
                    result.SucceededCount++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.FailedCount++;
                    result.Errors.Add(new BulkImportRowError { RowNumber = rowNumber, Message = ex.Message });
                }
            }

            return result;
        }

        public async Task<string> ExportCsvAsync(UserRole? role, CancellationToken cancellationToken = default)
        {
            // Same query the Users screen pages through, but at the export's own size: generous
            // enough to cover a school's whole roster without being an unbounded table scan.
            var page = await LoadPageAsync(role, null, 1, MaxExportRows, cancellationToken);
            if (page.TotalCount > MaxExportRows)
            {
                _logger.LogWarning("Users export stopped at {Limit} of {Total} accounts.", MaxExportRows, page.TotalCount);
            }

            string[] headers = ["Email", "FirstName", "LastName", "Phone", "Role", "Status", "DepartmentName", "CreatedAtUtc"];
            var rows = page.Items.Select(u => new List<string?>
            {
                u.Email, u.FirstName, u.LastName, u.Phone, u.Role.ToString(), u.Status.ToString(),
                u.DepartmentName, u.CreatedAtUtc.ToString("yyyy-MM-dd"),
            });
            return CsvWriter.BuildCsv(headers, rows);
        }

        private async Task<bool> IsIntegrationEnabledAsync(string key, CancellationToken cancellationToken)
        {
            var integration = await _unitOfWork.Repository<Integration>().Query()
                .FirstOrDefaultAsync(i => i.Key == key, cancellationToken);
            return integration is { IsEnabled: true };
        }
    }
}
