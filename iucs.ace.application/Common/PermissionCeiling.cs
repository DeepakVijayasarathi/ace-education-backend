using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Users;
using iucs.ace.application.Mappings;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Common
{
    /// <summary>
    /// The most a caller may hand out: nobody but an Admin can grant (directly, through a role
    /// preset, or by approving a request) a module/action they don't hold themselves. Every path
    /// that writes a permission matrix must go through this, or it becomes the way around the rest.
    /// Read from the DB rather than the token, so a grant revoked mid-session stops counting at once.
    /// </summary>
    public sealed class PermissionCeiling
    {
        private readonly IReadOnlyDictionary<string, PermissionDto> _held;
        private readonly IReadOnlyDictionary<string, string> _labels;

        private PermissionCeiling(
            User caller, IReadOnlyDictionary<string, PermissionDto> held, IReadOnlyDictionary<string, string> labels)
        {
            Caller = caller;
            _held = held;
            _labels = labels;
        }

        public User Caller { get; }

        /// <summary>A real Admin passes every permission check, so has no ceiling.</summary>
        public bool IsUnrestricted => Caller.Role == UserRole.Admin;

        public static async Task<PermissionCeiling> LoadAsync(
            IUnitOfWork unitOfWork, Guid callerId, CancellationToken cancellationToken = default)
        {
            var caller = await unitOfWork.Repository<User>().GetByIdAsync(callerId, cancellationToken)
                ?? throw new NotFoundException(nameof(User), callerId);
            var grants = caller.Role == UserRole.Admin
                ? []
                : await unitOfWork.Repository<SubAdminPermission>().Query()
                    .Where(p => p.UserId == callerId)
                    .ToListAsync(cancellationToken);
            var labels = caller.Role == UserRole.Admin
                ? []
                : await unitOfWork.Repository<PermissionModuleDefinition>().Query()
                    .ToDictionaryAsync(m => m.Key, m => m.Label, cancellationToken);
            return new PermissionCeiling(caller, grants.ToDictionary(g => g.Module, g => g.ToDto()), labels);
        }

        /// <summary>The first requested module that goes past what the caller holds, by its label on the
        /// Permissions screen (its key when it has none); null when none does. For messages only.</summary>
        public string? FirstExceeded(IEnumerable<PermissionDto> requested)
        {
            if (IsUnrestricted)
            {
                return null;
            }

            foreach (var dto in requested)
            {
                _held.TryGetValue(dto.Module, out var held);
                if ((dto.CanView && held is not { CanView: true })
                    || (dto.CanCreate && held is not { CanCreate: true })
                    || (dto.CanEdit && held is not { CanEdit: true })
                    || (dto.CanDelete && held is not { CanDelete: true })
                    || (dto.CanApprove && held is not { CanApprove: true }))
                {
                    return _labels.GetValueOrDefault(dto.Module, dto.Module);
                }
            }

            return null;
        }

        public void EnsureCanGrant(IEnumerable<PermissionDto> requested)
        {
            if (FirstExceeded(requested) is { } module)
            {
                throw new ForbiddenException($"You can't grant '{module}' permissions you don't hold yourself.");
            }
        }
    }
}
