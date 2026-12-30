using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// A Sub Admin's self-service "request additional access" flow: submit, list your own
    /// history, or (Admin) list and review everyone's requests.
    /// </summary>
    public interface IAccessRequestService
    {
        Task<AccessRequestDto> SubmitAsync(
            Guid requestedByUserId,
            SubmitAccessRequestRequest request,
            CancellationToken cancellationToken = default);

        Task<IReadOnlyList<AccessRequestDto>> ListMineAsync(
            Guid requestedByUserId,
            CancellationToken cancellationToken = default);

        Task<IReadOnlyList<AccessRequestDto>> ListAsync(
            AccessRequestStatus? status,
            CancellationToken cancellationToken = default);

        /// <summary>Nobody reviews their own request, and a non-Admin reviewer can only approve
        /// modules they can view themselves.</summary>
        Task<AccessRequestDto> ReviewAsync(
            Guid id,
            Guid reviewerUserId,
            ReviewAccessRequestRequest request,
            CancellationToken cancellationToken = default);
    }
}
