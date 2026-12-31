using System.ComponentModel.DataAnnotations;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public class SaveLevelRequest
    {
        [Required, MaxLength(100)] public string Name { get; set; } = null!;
        [Range(1, 100)] public int SortOrder { get; set; }
        [MaxLength(2000)] public string? Books { get; set; }
        [MaxLength(2000)] public string? Goals { get; set; }
    }

    public class SaveAssessmentRequest
    {
        public Guid ChildId { get; set; }
        public Guid LevelId { get; set; }
        public DateOnly TakenOn { get; set; }
        [Range(0, 100)] public int Score { get; set; }
        public bool Passed { get; set; }
        [MaxLength(1000)] public string? Remarks { get; set; }
    }

    public record CurriculumCourseDto(Guid Id, string Name);
    public record LevelDto(Guid Id, string Name, int SortOrder, string? Books, string? Goals);
    public record AssessmentDto(Guid Id, Guid LevelId, string LevelName, DateOnly TakenOn, int Score, bool Passed, string? Remarks);

    public class StudentProgressDto
    {
        public Guid ChildId { get; set; }
        public string ChildName { get; set; } = null!;
        public Guid CourseId { get; set; }
        public string CourseName { get; set; } = null!;
        /// <summary>The first level not yet passed; null when all are, or the course has none.</summary>
        public Guid? CurrentLevelId { get; set; }
        public List<LevelDto> Levels { get; set; } = [];
        public List<AssessmentDto> Assessments { get; set; } = [];
    }

    public class CourseCurriculumDto
    {
        public List<LevelDto> Levels { get; set; } = [];
        public List<StudentProgressDto> Students { get; set; } = [];
    }

    public interface ICurriculumService
    {
        /// <param name="teacherUserId">Set for a teacher, who sees only their own batches.</param>
        Task<IReadOnlyList<CurriculumCourseDto>> ListCoursesAsync(Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<CourseCurriculumDto> GetCourseAsync(Guid courseId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task SaveLevelAsync(Guid courseId, Guid? levelId, SaveLevelRequest request, CancellationToken cancellationToken = default);
        Task DeleteLevelAsync(Guid levelId, CancellationToken cancellationToken = default);
        Task RecordAssessmentAsync(SaveAssessmentRequest request, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<StudentProgressDto>> GetForParentAsync(Guid studentUserId, CancellationToken cancellationToken = default);
    }

    public class CurriculumService : ICurriculumService
    {
        private readonly IUnitOfWork _unitOfWork;

        public CurriculumService(IUnitOfWork unitOfWork) => _unitOfWork = unitOfWork;

        /// <summary>Enrolments that count: current or finished, never withdrawn.</summary>
        private IQueryable<BatchEnrollment> Enrollments(Guid? teacherUserId)
        {
            var query = _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.Status != EnrollmentStatus.Withdrawn);
            return teacherUserId is null ? query : query.Where(e => e.Batch.TeacherProfile.UserId == teacherUserId);
        }

        public async Task<IReadOnlyList<CurriculumCourseDto>> ListCoursesAsync(Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var query = _unitOfWork.Repository<Course>().Query();
            if (teacherUserId is not null)
            {
                var mine = await Enrollments(teacherUserId).Select(e => e.Batch.CourseId).Distinct().ToListAsync(cancellationToken);
                query = query.Where(c => mine.Contains(c.Id));
            }
            var courses = await query.OrderBy(c => c.Name).Select(c => new { c.Id, c.Name }).ToListAsync(cancellationToken);
            return courses.Select(c => new CurriculumCourseDto(c.Id, c.Name)).ToList();
        }

        public async Task<CourseCurriculumDto> GetCourseAsync(Guid courseId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var students = await Enrollments(teacherUserId)
                .Where(e => e.Batch.CourseId == courseId)
                .Select(e => new { e.ChildId, e.Child.FirstName, e.Child.LastName, CourseId = e.Batch.CourseId, Course = e.Batch.Course.Name })
                .Distinct()
                .ToListAsync(cancellationToken);
            var levels = await LevelsAsync([courseId], cancellationToken);
            var assessments = await AssessmentsAsync(students.Select(s => s.ChildId).ToList(), cancellationToken);

            return new CourseCurriculumDto
            {
                Levels = levels.Select(ToDto).ToList(),
                Students = students
                    .OrderBy(s => s.FirstName)
                    .Select(s => Progress(s.ChildId, $"{s.FirstName} {s.LastName}".Trim(), s.CourseId, s.Course, levels, assessments))
                    .ToList(),
            };
        }

        public async Task<IReadOnlyList<StudentProgressDto>> GetForParentAsync(Guid studentUserId, CancellationToken cancellationToken = default)
        {
            var rows = await Enrollments(null)
                .Where(e => e.Child.StudentProfile.UserId == studentUserId)
                .Select(e => new { e.ChildId, e.Child.FirstName, e.Child.LastName, CourseId = e.Batch.CourseId, Course = e.Batch.Course.Name })
                .Distinct()
                .ToListAsync(cancellationToken);
            var levels = await LevelsAsync(rows.Select(r => r.CourseId).Distinct().ToList(), cancellationToken);
            var assessments = await AssessmentsAsync(rows.Select(r => r.ChildId).Distinct().ToList(), cancellationToken);
            return rows
                .OrderBy(r => r.FirstName).ThenBy(r => r.Course)
                .Select(r => Progress(r.ChildId, $"{r.FirstName} {r.LastName}".Trim(), r.CourseId, r.Course, levels, assessments))
                .Where(p => p.Levels.Count > 0)
                .ToList();
        }

        public async Task SaveLevelAsync(Guid courseId, Guid? levelId, SaveLevelRequest request, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new DomainValidationException("Give the level a name.");
            var repository = _unitOfWork.Repository<CurriculumLevel>();
            CurriculumLevel level;
            if (levelId is null)
            {
                if (!await _unitOfWork.Repository<Course>().ExistsAsync(c => c.Id == courseId, cancellationToken))
                    throw new NotFoundException(nameof(Course), courseId);
                level = new CurriculumLevel { CourseId = courseId };
                await repository.AddAsync(level, cancellationToken);
            }
            else
            {
                level = await repository.FirstOrDefaultAsync(l => l.Id == levelId && l.CourseId == courseId, cancellationToken)
                    ?? throw new NotFoundException(nameof(CurriculumLevel), levelId.Value);
            }
            level.Name = request.Name.Trim();
            level.SortOrder = request.SortOrder;
            level.Books = string.IsNullOrWhiteSpace(request.Books) ? null : request.Books.Trim();
            level.Goals = string.IsNullOrWhiteSpace(request.Goals) ? null : request.Goals.Trim();
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task DeleteLevelAsync(Guid levelId, CancellationToken cancellationToken = default)
        {
            var repository = _unitOfWork.Repository<CurriculumLevel>();
            var level = await repository.FirstOrDefaultAsync(l => l.Id == levelId, cancellationToken)
                ?? throw new NotFoundException(nameof(CurriculumLevel), levelId);
            if (await _unitOfWork.Repository<LevelAssessment>().ExistsAsync(a => a.LevelId == levelId, cancellationToken))
                throw new ConflictException("Children already have results on this level, so it can't be removed.");
            repository.Remove(level);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task RecordAssessmentAsync(SaveAssessmentRequest request, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var level = await _unitOfWork.Repository<CurriculumLevel>().Query()
                .FirstOrDefaultAsync(l => l.Id == request.LevelId, cancellationToken)
                ?? throw new NotFoundException(nameof(CurriculumLevel), request.LevelId);
            var enrolled = await Enrollments(teacherUserId)
                .AnyAsync(e => e.ChildId == request.ChildId && e.Batch.CourseId == level.CourseId, cancellationToken);
            if (!enrolled) throw new DomainValidationException("This child is not one of your students on this course.");

            await _unitOfWork.Repository<LevelAssessment>().AddAsync(
                new LevelAssessment
                {
                    ChildId = request.ChildId,
                    LevelId = level.Id,
                    TakenOn = request.TakenOn,
                    Score = request.Score,
                    Passed = request.Passed,
                    Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim(),
                },
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private Task<List<CurriculumLevel>> LevelsAsync(List<Guid> courseIds, CancellationToken cancellationToken) =>
            _unitOfWork.Repository<CurriculumLevel>().Query()
                .Where(l => courseIds.Contains(l.CourseId))
                .OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
                .ToListAsync(cancellationToken);

        private Task<List<LevelAssessment>> AssessmentsAsync(List<Guid> childIds, CancellationToken cancellationToken) =>
            _unitOfWork.Repository<LevelAssessment>().Query()
                .Where(a => childIds.Contains(a.ChildId))
                .OrderByDescending(a => a.TakenOn)
                .ToListAsync(cancellationToken);

        private static LevelDto ToDto(CurriculumLevel l) => new(l.Id, l.Name, l.SortOrder, l.Books, l.Goals);

        private static StudentProgressDto Progress(Guid childId, string name, Guid courseId, string course, List<CurriculumLevel> allLevels, List<LevelAssessment> all)
        {
            var levels = allLevels.Where(l => l.CourseId == courseId).ToList();
            var byId = levels.ToDictionary(l => l.Id);
            var mine = all.Where(a => a.ChildId == childId && byId.ContainsKey(a.LevelId)).ToList();
            return new StudentProgressDto
            {
                ChildId = childId,
                ChildName = name,
                CourseId = courseId,
                CourseName = course,
                CurrentLevelId = levels.FirstOrDefault(l => !mine.Any(a => a.LevelId == l.Id && a.Passed))?.Id,
                Levels = levels.Select(ToDto).ToList(),
                Assessments = mine.Select(a => new AssessmentDto(a.Id, a.LevelId, byId[a.LevelId].Name, a.TakenOn, a.Score, a.Passed, a.Remarks)).ToList(),
            };
        }
    }
}
