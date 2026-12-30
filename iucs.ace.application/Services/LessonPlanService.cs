using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Assessments;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>Lesson plans per batch. "teacherUserId" limits a teacher to their own batches.</summary>
    public interface ILessonPlanService
    {
        Task<List<LessonPlanDto>> ListAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<LessonOptionsDto> GetOptionsAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<Guid> SaveAsync(Guid? planId, SaveLessonPlanRequest request, Guid teacherUserId, CancellationToken cancellationToken = default);
        Task DeleteAsync(Guid planId, Guid teacherUserId, CancellationToken cancellationToken = default);
    }

    public class LessonPlanService : ILessonPlanService
    {
        private readonly IUnitOfWork _unitOfWork;

        public LessonPlanService(IUnitOfWork unitOfWork) => _unitOfWork = unitOfWork;

        private async Task<Guid> EnsureBatchAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken)
        {
            var query = _unitOfWork.Repository<Batch>().Query().Where(b => b.Id == batchId);
            if (teacherUserId is not null) query = query.Where(b => b.TeacherProfile.UserId == teacherUserId);
            var courseId = await query.Select(b => (Guid?)b.CourseId).FirstOrDefaultAsync(cancellationToken);
            return courseId ?? throw new NotFoundException(nameof(Batch), batchId);
        }

        public async Task<List<LessonPlanDto>> ListAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var courseId = await EnsureBatchAsync(batchId, teacherUserId, cancellationToken);
            var batch = await _unitOfWork.Repository<Batch>().Query()
                .Where(b => b.Id == batchId)
                .Select(b => new { b.Name, b.TeacherProfile.User.FirstName, b.TeacherProfile.User.LastName })
                .FirstAsync(cancellationToken);
            var levels = await _unitOfWork.Repository<CurriculumLevel>().Query()
                .Where(l => l.CourseId == courseId)
                .ToDictionaryAsync(l => l.Id, l => l.Name, cancellationToken);
            var plans = await _unitOfWork.Repository<LessonPlan>().Query()
                .Where(p => p.BatchId == batchId)
                .OrderByDescending(p => p.LessonDate)
                .ToListAsync(cancellationToken);
            var teacher = $"{batch.FirstName} {batch.LastName}".Trim();
            return plans
                .Select(p => new LessonPlanDto(p.Id, p.BatchId, batch.Name, teacher, p.ClassSessionId, p.LevelId,
                    p.LevelId is { } level ? levels.GetValueOrDefault(level) : null,
                    p.LessonDate, p.Title, p.Objectives, p.Activities, p.Materials, p.Homework))
                .ToList();
        }

        public async Task<LessonOptionsDto> GetOptionsAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var courseId = await EnsureBatchAsync(batchId, teacherUserId, cancellationToken);
            var from = DateTime.UtcNow.AddDays(-14);
            var sessions = await _unitOfWork.Repository<ClassSession>().Query()
                .Where(s => s.BatchId == batchId && s.ScheduledStartAtUtc >= from)
                .OrderBy(s => s.ScheduledStartAtUtc)
                .Take(60)
                .Select(s => new { s.Id, s.ScheduledStartAtUtc })
                .ToListAsync(cancellationToken);
            var levels = await _unitOfWork.Repository<CurriculumLevel>().Query()
                .Where(l => l.CourseId == courseId)
                .OrderBy(l => l.SortOrder)
                .Select(l => new { l.Id, l.Name })
                .ToListAsync(cancellationToken);
            return new LessonOptionsDto(
                sessions.Select(s => new LessonSessionDto(s.Id, s.ScheduledStartAtUtc)).ToList(),
                levels.Select(l => new LessonLevelDto(l.Id, l.Name)).ToList());
        }

        public async Task<Guid> SaveAsync(Guid? planId, SaveLessonPlanRequest request, Guid teacherUserId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(request.Title)) throw new DomainValidationException("Give the lesson a title.");
            if (request.LessonDate == default) throw new DomainValidationException("Choose the lesson date.");

            var repository = _unitOfWork.Repository<LessonPlan>();
            LessonPlan? plan = null;
            if (planId is not null)
            {
                plan = await repository.FirstOrDefaultAsync(p => p.Id == planId, cancellationToken)
                    ?? throw new NotFoundException(nameof(LessonPlan), planId.Value);
            }

            var batchId = plan?.BatchId ?? request.BatchId;
            var courseId = await EnsureBatchAsync(batchId, teacherUserId, cancellationToken);
            if (request.ClassSessionId is { } sessionId
                && !await _unitOfWork.Repository<ClassSession>().ExistsAsync(s => s.Id == sessionId && s.BatchId == batchId, cancellationToken))
                throw new DomainValidationException("That class is not part of this batch.");
            if (request.LevelId is { } levelId
                && !await _unitOfWork.Repository<CurriculumLevel>().ExistsAsync(l => l.Id == levelId && l.CourseId == courseId, cancellationToken))
                throw new DomainValidationException("That level is not part of this course.");

            if (plan is null)
            {
                plan = new LessonPlan { BatchId = batchId };
                await repository.AddAsync(plan, cancellationToken);
            }
            else
            {
                repository.Update(plan);
            }

            static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            plan.ClassSessionId = request.ClassSessionId;
            plan.LevelId = request.LevelId;
            plan.LessonDate = request.LessonDate;
            plan.Title = request.Title.Trim();
            plan.Objectives = Clean(request.Objectives);
            plan.Activities = Clean(request.Activities);
            plan.Materials = Clean(request.Materials);
            plan.Homework = Clean(request.Homework);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return plan.Id;
        }

        public async Task DeleteAsync(Guid planId, Guid teacherUserId, CancellationToken cancellationToken = default)
        {
            var repository = _unitOfWork.Repository<LessonPlan>();
            var plan = await repository.FirstOrDefaultAsync(p => p.Id == planId, cancellationToken)
                ?? throw new NotFoundException(nameof(LessonPlan), planId);
            await EnsureBatchAsync(plan.BatchId, teacherUserId, cancellationToken);
            repository.Remove(plan);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}
