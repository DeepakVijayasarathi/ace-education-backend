using iucs.ace.application.Common.Exceptions;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public record StudentStarsDto(int Stars, IReadOnlyList<string> Badges);

    public interface IStudentHomeService
    {
        /// <summary>One child's own stars and badges; only for that child's parent.</summary>
        Task<StudentStarsDto> GetStarsAsync(Guid studentUserId, Guid childId, CancellationToken cancellationToken = default);
    }

    public class StudentHomeService : IStudentHomeService
    {
        private readonly IUnitOfWork _unitOfWork;

        public StudentHomeService(IUnitOfWork unitOfWork) => _unitOfWork = unitOfWork;

        public async Task<StudentStarsDto> GetStarsAsync(Guid studentUserId, Guid childId, CancellationToken cancellationToken = default)
        {
            var child = await _unitOfWork.Repository<Child>().Query()
                .FirstOrDefaultAsync(c => c.Id == childId && c.StudentProfile.UserId == studentUserId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);

            var name = $"{child.FirstName} {child.LastName}".Trim();
            var batchIds = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.ChildId == childId)
                .Select(e => e.BatchId)
                .ToListAsync(cancellationToken);
            var sessionIds = _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId != null && batchIds.Contains(s.BatchId.Value))
                .Select(s => s.Id);

            // Classroom awards carry only a display name, so a name match counts only inside the
            // child's own batches -- a namesake elsewhere in the school is never mixed in.
            var awards = await _unitOfWork.Repository<StudentAward>().Query()
                .Where(a => a.ChildId == childId
                    || (a.ChildId == null && a.ParticipantName == name
                        && a.ClassSessionId != null && sessionIds.Contains(a.ClassSessionId.Value)))
                .OrderBy(a => a.CreatedAtUtc)
                .ToListAsync(cancellationToken);

            return new StudentStarsDto(
                awards.Where(a => a.Kind == AwardKind.Star).Sum(a => a.Points),
                awards.Where(a => a.Kind != AwardKind.Star && a.Label != null).Select(a => a.Label!).Distinct().ToList());
        }
    }
}
