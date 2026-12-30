using iucs.ace.application.Dto.Users;

namespace iucs.ace.application.Services
{
    public interface IRoleService
    {
        Task<IReadOnlyList<RoleDto>> ListAsync(CancellationToken cancellationToken = default);

        /// <summary>A non-Admin currentUserId can only put permissions they hold themselves into a role.
        /// Null only for a system call with no person behind it.</summary>
        Task<RoleDto> CreateAsync(SaveRoleRequest request, Guid? currentUserId, CancellationToken cancellationToken = default);

        /// <summary>Same limit as CreateAsync, and a non-Admin can't edit the role they are assigned.</summary>
        Task<RoleDto> UpdateAsync(Guid id, SaveRoleRequest request, Guid? currentUserId, CancellationToken cancellationToken = default);

        Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>Full role record by name (case-insensitive), for applying it to a user; null when no such role exists.</summary>
        Task<RoleDto?> FindByNameAsync(string name, CancellationToken cancellationToken = default);
    }
}
