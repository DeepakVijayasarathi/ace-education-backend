using iucs.ace.application.Dto.Monitoring;

namespace iucs.ace.application.Services
{
    public interface IRecordingPipelineService
    {
        /// <summary>Null if main could not be reached -- callers should treat that as "unknown".</summary>
        Task<RecordingPipelineDto?> GetAsync(CancellationToken cancellationToken = default);
    }
}
