using iucs.ace.application.Dto.Alumni;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Services
{
    public interface IAlumniService
    {
        Task<IReadOnlyList<AlumniDto>> ListAsync(string? search, AlumniStatus? status, CancellationToken cancellationToken = default);

        Task<string> ExportCsvAsync(string? search, AlumniStatus? status, CancellationToken cancellationToken = default);

        /// <summary>Marks a child as passed out or left: withdraws them from every batch and deactivates them.</summary>
        Task<AlumniDto> MarkAsync(MarkAlumniRequest request, CancellationToken cancellationToken = default);

        /// <summary>The child is back: removes the alumni record and reactivates them (assign a batch afterwards).</summary>
        Task RestoreAsync(Guid childId, CancellationToken cancellationToken = default);
    }
}
