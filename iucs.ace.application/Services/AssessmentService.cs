using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Assessments;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Assessments;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>Exams, marks, grading, report cards and rank lists.</summary>
    /// <remarks>
    /// Every "teacherUserId" is set for a teacher, who is limited to their own batches, and null
    /// for Admin/Sub Admin (whose permission the controller has already checked).
    /// </remarks>
    public interface IAssessmentService
    {
        Task<List<AssessmentBatchDto>> ListBatchesAsync(Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<List<AssessmentStudentDto>> ListStudentsAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<List<GradeBandDto>> GetGradeBandsAsync(CancellationToken cancellationToken = default);
        Task SaveGradeBandsAsync(List<GradeBandDto> bands, CancellationToken cancellationToken = default);
        Task<List<ExamDto>> ListExamsAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<Guid> SaveExamAsync(Guid? examId, SaveExamRequest request, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task DeleteExamAsync(Guid examId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task SetPublishedAsync(Guid examId, bool published, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<List<MarkRowDto>> GetMarksAsync(Guid examId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task SaveMarksAsync(Guid examId, List<SaveMarkRequest> marks, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<List<RankRowDto>> GetRankListAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default);
        Task<ChildResultsDto> GetChildResultsForParentAsync(Guid childId, Guid studentUserId, CancellationToken cancellationToken = default);
        Task<ChildResultsDto> GetChildResultsForStaffAsync(Guid childId, Guid? teacherUserId, CancellationToken cancellationToken = default);
    }

    public class AssessmentService : IAssessmentService
    {
        private static readonly (int Min, string Grade)[] DefaultBands = [(90, "A+"), (75, "A"), (60, "B"), (40, "C"), (0, "D")];

        private readonly IUnitOfWork _unitOfWork;

        public AssessmentService(IUnitOfWork unitOfWork) => _unitOfWork = unitOfWork;

        private IQueryable<Batch> Batches(Guid? teacherUserId)
        {
            var query = _unitOfWork.Repository<Batch>().Query();
            return teacherUserId is null ? query : query.Where(b => b.TeacherProfile.UserId == teacherUserId);
        }

        private IQueryable<BatchEnrollment> Enrollments() =>
            _unitOfWork.Repository<BatchEnrollment>().Query().Where(e => e.Status != EnrollmentStatus.Withdrawn);

        /// <summary>Another teacher's batch is reported as missing, not forbidden.</summary>
        private async Task EnsureBatchAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken)
        {
            if (!await Batches(teacherUserId).AnyAsync(b => b.Id == batchId, cancellationToken))
                throw new NotFoundException(nameof(Batch), batchId);
        }

        public async Task<List<AssessmentBatchDto>> ListBatchesAsync(Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var rows = await Batches(teacherUserId)
                .OrderBy(b => b.Name)
                .Select(b => new { b.Id, b.Name, b.CourseId, Course = b.Course.Name })
                .ToListAsync(cancellationToken);
            return rows.Select(b => new AssessmentBatchDto(b.Id, b.Name, b.CourseId, b.Course)).ToList();
        }

        public async Task<List<AssessmentStudentDto>> ListStudentsAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            await EnsureBatchAsync(batchId, teacherUserId, cancellationToken);
            return await StudentsAsync(batchId, cancellationToken);
        }

        private async Task<List<AssessmentStudentDto>> StudentsAsync(Guid batchId, CancellationToken cancellationToken)
        {
            var rows = await Enrollments()
                .Where(e => e.BatchId == batchId)
                .Select(e => new { e.ChildId, e.Child.FirstName, e.Child.LastName })
                .ToListAsync(cancellationToken);
            return rows
                .OrderBy(r => r.FirstName).ThenBy(r => r.LastName)
                .Select(r => new AssessmentStudentDto(r.ChildId, $"{r.FirstName} {r.LastName}".Trim()))
                .ToList();
        }

        public async Task<List<GradeBandDto>> GetGradeBandsAsync(CancellationToken cancellationToken = default) =>
            (await BandsAsync(cancellationToken)).Select(b => new GradeBandDto { MinPercent = b.Min, Grade = b.Grade }).ToList();

        private async Task<(int Min, string Grade)[]> BandsAsync(CancellationToken cancellationToken)
        {
            var saved = await _unitOfWork.Repository<GradeBand>().Query()
                .OrderByDescending(b => b.MinPercent)
                .ToListAsync(cancellationToken);
            return saved.Count == 0 ? DefaultBands : saved.Select(b => (b.MinPercent, b.Grade)).ToArray();
        }

        public async Task SaveGradeBandsAsync(List<GradeBandDto> bands, CancellationToken cancellationToken = default)
        {
            if (bands.Count == 0 || bands.Any(b => string.IsNullOrWhiteSpace(b.Grade) || b.MinPercent is < 0 or > 100))
                throw new DomainValidationException("Give every grade a name and a starting percentage from 0 to 100.");
            if (bands.Select(b => b.MinPercent).Distinct().Count() != bands.Count)
                throw new DomainValidationException("Two grades can't start at the same percentage.");
            if (bands.All(b => b.MinPercent != 0))
                throw new DomainValidationException("The lowest grade must start at 0%.");

            var repository = _unitOfWork.Repository<GradeBand>();
            foreach (var old in await repository.TrackedQuery().ToListAsync(cancellationToken))
                repository.Remove(old);
            foreach (var band in bands)
                await repository.AddAsync(new GradeBand { MinPercent = band.MinPercent, Grade = band.Grade.Trim() }, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private static string GradeFor(decimal percent, (int Min, string Grade)[] bands) =>
            bands.First(b => percent >= b.Min).Grade;

        private static decimal Percent(decimal total, int max) => max == 0 ? 0 : Math.Round(total * 100 / max, 2);

        public async Task<List<ExamDto>> ListExamsAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            await EnsureBatchAsync(batchId, teacherUserId, cancellationToken);
            var exams = await _unitOfWork.Repository<Exam>().Query()
                .Where(e => e.BatchId == batchId)
                .OrderByDescending(e => e.ScheduledOn).ThenBy(e => e.Title)
                .ToListAsync(cancellationToken);
            var ids = exams.Select(e => e.Id).ToList();
            var marked = (await _unitOfWork.Repository<ExamMark>().Query()
                    .Where(m => ids.Contains(m.ExamId))
                    .Select(m => m.ExamId)
                    .ToListAsync(cancellationToken))
                .GroupBy(id => id)
                .ToDictionary(g => g.Key, g => g.Count());
            return exams
                .Select(e => new ExamDto(e.Id, e.BatchId, e.Title, e.ScheduledOn, e.StartTime, e.MaxMarks, e.Syllabus,
                    e.PublishedAtUtc != null, marked.GetValueOrDefault(e.Id)))
                .ToList();
        }

        private async Task<Exam> FindExamAsync(Guid examId, Guid? teacherUserId, CancellationToken cancellationToken)
        {
            var exam = await _unitOfWork.Repository<Exam>().FirstOrDefaultAsync(e => e.Id == examId, cancellationToken)
                ?? throw new NotFoundException(nameof(Exam), examId);
            await EnsureBatchAsync(exam.BatchId, teacherUserId, cancellationToken);
            return exam;
        }

        public async Task<Guid> SaveExamAsync(Guid? examId, SaveExamRequest request, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(request.Title)) throw new DomainValidationException("Give the exam a title.");
            if (request.MaxMarks is < 1 or > 1000) throw new DomainValidationException("Maximum marks must be between 1 and 1000.");
            if (request.ScheduledOn == default) throw new DomainValidationException("Choose the exam date.");

            Exam exam;
            if (examId is null)
            {
                await EnsureBatchAsync(request.BatchId, teacherUserId, cancellationToken);
                exam = new Exam { BatchId = request.BatchId };
                await _unitOfWork.Repository<Exam>().AddAsync(exam, cancellationToken);
            }
            else
            {
                // The batch of an existing exam never changes.
                exam = await FindExamAsync(examId.Value, teacherUserId, cancellationToken);
                if (await _unitOfWork.Repository<ExamMark>().ExistsAsync(m => m.ExamId == exam.Id && m.Marks > request.MaxMarks, cancellationToken))
                    throw new ConflictException("Some marks already entered are higher than this maximum.");
            }

            exam.Title = request.Title.Trim();
            exam.ScheduledOn = request.ScheduledOn;
            exam.StartTime = request.StartTime;
            exam.MaxMarks = request.MaxMarks;
            exam.Syllabus = string.IsNullOrWhiteSpace(request.Syllabus) ? null : request.Syllabus.Trim();
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return exam.Id;
        }

        public async Task DeleteExamAsync(Guid examId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var exam = await FindExamAsync(examId, teacherUserId, cancellationToken);
            if (exam.PublishedAtUtc != null)
                throw new ConflictException("Hide the results from parents before deleting this exam.");
            var marks = _unitOfWork.Repository<ExamMark>();
            foreach (var mark in await marks.TrackedQuery().Where(m => m.ExamId == examId).ToListAsync(cancellationToken))
                marks.Remove(mark);
            _unitOfWork.Repository<Exam>().Remove(exam);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task SetPublishedAsync(Guid examId, bool published, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var exam = await FindExamAsync(examId, teacherUserId, cancellationToken);
            if (published && !await _unitOfWork.Repository<ExamMark>().ExistsAsync(m => m.ExamId == examId, cancellationToken))
                throw new DomainValidationException("Enter marks before publishing the results.");
            exam.PublishedAtUtc = published ? DateTime.UtcNow : null;
            _unitOfWork.Repository<Exam>().Update(exam);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<List<MarkRowDto>> GetMarksAsync(Guid examId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var exam = await FindExamAsync(examId, teacherUserId, cancellationToken);
            var marks = (await _unitOfWork.Repository<ExamMark>().ListAsync(m => m.ExamId == examId, cancellationToken))
                .ToDictionary(m => m.ChildId);
            return (await StudentsAsync(exam.BatchId, cancellationToken))
                .Select(s =>
                {
                    var m = marks.GetValueOrDefault(s.ChildId);
                    return new MarkRowDto(s.ChildId, s.Name, m?.Marks, m?.Absent ?? false, m?.Remarks);
                })
                .ToList();
        }

        public async Task SaveMarksAsync(Guid examId, List<SaveMarkRequest> marks, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var exam = await FindExamAsync(examId, teacherUserId, cancellationToken);
            var students = (await StudentsAsync(exam.BatchId, cancellationToken)).Select(s => s.ChildId).ToHashSet();
            if (marks.Any(m => !students.Contains(m.ChildId)))
                throw new DomainValidationException("One of these children is not in this batch.");
            if (marks.Select(m => m.ChildId).Distinct().Count() != marks.Count)
                throw new DomainValidationException("A child appears twice.");
            if (marks.Any(m => !m.Absent && m.Marks is { } value && (value < 0 || value > exam.MaxMarks)))
                throw new DomainValidationException($"Marks must be between 0 and {exam.MaxMarks}.");

            var repository = _unitOfWork.Repository<ExamMark>();
            var existing = await repository.TrackedQuery().Where(m => m.ExamId == examId).ToDictionaryAsync(m => m.ChildId, cancellationToken);
            foreach (var entry in marks)
            {
                existing.TryGetValue(entry.ChildId, out var mark);
                if (!entry.Absent && entry.Marks is null)
                {
                    if (mark is not null) repository.Remove(mark);
                    continue;
                }

                if (mark is null)
                {
                    mark = new ExamMark { ExamId = examId, ChildId = entry.ChildId };
                    await repository.AddAsync(mark, cancellationToken);
                }

                mark.Absent = entry.Absent;
                mark.Marks = entry.Absent ? null : Math.Round(entry.Marks!.Value, 2);
                mark.Remarks = string.IsNullOrWhiteSpace(entry.Remarks) ? null : entry.Remarks.Trim();
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<List<RankRowDto>> GetRankListAsync(Guid batchId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            await EnsureBatchAsync(batchId, teacherUserId, cancellationToken);
            var (exams, marks) = await PublishedAsync(batchId, cancellationToken);
            return Rank(await StudentsAsync(batchId, cancellationToken), exams, marks, await BandsAsync(cancellationToken));
        }

        private async Task<(List<Exam> Exams, List<ExamMark> Marks)> PublishedAsync(Guid batchId, CancellationToken cancellationToken)
        {
            var exams = await _unitOfWork.Repository<Exam>().Query()
                .Where(e => e.BatchId == batchId && e.PublishedAtUtc != null)
                .OrderBy(e => e.ScheduledOn).ThenBy(e => e.Title)
                .ToListAsync(cancellationToken);
            var ids = exams.Select(e => e.Id).ToList();
            var marks = await _unitOfWork.Repository<ExamMark>().Query()
                .Where(m => ids.Contains(m.ExamId))
                .ToListAsync(cancellationToken);
            return (exams, marks);
        }

        /// <summary>
        /// Ranks by percentage over the published exams each child has an entry for, so a late
        /// joiner is not marked down for exams set before they arrived. Absent counts as zero.
        /// Equal percentages share a rank (1, 1, 3).
        /// </summary>
        private static List<RankRowDto> Rank(
            List<AssessmentStudentDto> students, List<Exam> exams, List<ExamMark> marks, (int Min, string Grade)[] bands)
        {
            var max = exams.ToDictionary(e => e.Id, e => e.MaxMarks);
            var byChild = marks.ToLookup(m => m.ChildId);
            var scored = students
                .Where(s => byChild[s.ChildId].Any())
                .Select(s =>
                {
                    var total = byChild[s.ChildId].Sum(m => m.Marks ?? 0);
                    var outOf = byChild[s.ChildId].Sum(m => max[m.ExamId]);
                    return (Student: s, Total: total, Max: outOf, Percent: Percent(total, outOf));
                })
                .OrderByDescending(x => x.Percent).ThenBy(x => x.Student.Name)
                .ToList();
            return scored
                .Select(x => new RankRowDto(
                    scored.Count(o => o.Percent > x.Percent) + 1, x.Student.ChildId, x.Student.Name,
                    x.Total, x.Max, x.Percent, GradeFor(x.Percent, bands)))
                .ToList();
        }

        public async Task<ChildResultsDto> GetChildResultsForParentAsync(Guid childId, Guid studentUserId, CancellationToken cancellationToken = default)
        {
            var child = await _unitOfWork.Repository<Child>().Query()
                .FirstOrDefaultAsync(c => c.Id == childId && c.StudentProfile.UserId == studentUserId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);
            var result = await ResultsAsync(child, Enrollments().Where(e => e.ChildId == childId), cancellationToken);

            var certificates = await _unitOfWork.Repository<Certificate>().Query()
                .Where(c => c.ChildId == childId && c.RevokedAtUtc == null)
                .OrderByDescending(c => c.IssuedOn)
                .ToListAsync(cancellationToken);
            result.Certificates = certificates.Select(CertificateService.ToDto).ToList();
            return result;
        }

        public async Task<ChildResultsDto> GetChildResultsForStaffAsync(Guid childId, Guid? teacherUserId, CancellationToken cancellationToken = default)
        {
            var enrollments = Enrollments().Where(e => e.ChildId == childId);
            if (teacherUserId is not null)
                enrollments = enrollments.Where(e => e.Batch.TeacherProfile.UserId == teacherUserId);
            if (!await enrollments.AnyAsync(cancellationToken))
                throw new NotFoundException(nameof(Child), childId);
            var child = await _unitOfWork.Repository<Child>().Query().FirstOrDefaultAsync(c => c.Id == childId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);
            return await ResultsAsync(child, enrollments, cancellationToken);
        }

        private async Task<ChildResultsDto> ResultsAsync(Child child, IQueryable<BatchEnrollment> enrollments, CancellationToken cancellationToken)
        {
            var batches = await enrollments
                .Select(e => new { e.BatchId, Batch = e.Batch.Name, Course = e.Batch.Course.Name })
                .ToListAsync(cancellationToken);
            var bands = await BandsAsync(cancellationToken);
            var name = $"{child.FirstName} {child.LastName}".Trim();
            var result = new ChildResultsDto { ChildId = child.Id, ChildName = name };

            foreach (var batch in batches.OrderBy(b => b.Course))
            {
                var (exams, marks) = await PublishedAsync(batch.BatchId, cancellationToken);
                var ranks = Rank(await StudentsAsync(batch.BatchId, cancellationToken), exams, marks, bands);
                var mine = ranks.FirstOrDefault(r => r.ChildId == child.Id);
                if (mine is null) continue;

                var myMarks = marks.Where(m => m.ChildId == child.Id).ToDictionary(m => m.ExamId);
                result.ReportCards.Add(new ReportCardDto
                {
                    ChildId = child.Id,
                    ChildName = name,
                    BatchId = batch.BatchId,
                    BatchName = batch.Batch,
                    CourseName = batch.Course,
                    Rows = exams.Where(e => myMarks.ContainsKey(e.Id)).Select(e =>
                    {
                        var m = myMarks[e.Id];
                        return new ReportCardRowDto(e.Id, e.Title, e.ScheduledOn, e.MaxMarks, m.Marks, m.Absent,
                            GradeFor(Percent(m.Marks ?? 0, e.MaxMarks), bands), m.Remarks);
                    }).ToList(),
                    Total = mine.Total,
                    MaxTotal = mine.MaxTotal,
                    Percent = mine.Percent,
                    Grade = mine.Grade,
                    Rank = mine.Rank,
                    RankOutOf = ranks.Count,
                });
            }

            var batchIds = batches.Select(b => b.BatchId).ToList();
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var upcoming = await _unitOfWork.Repository<Exam>().Query()
                .Where(e => batchIds.Contains(e.BatchId) && e.PublishedAtUtc == null && e.ScheduledOn >= today)
                .OrderBy(e => e.ScheduledOn)
                .ToListAsync(cancellationToken);
            result.Upcoming = upcoming
                .Select(e => new UpcomingExamDto(e.Id, e.Title, batches.First(b => b.BatchId == e.BatchId).Course,
                    e.ScheduledOn, e.StartTime, e.MaxMarks, e.Syllabus))
                .ToList();
            return result;
        }
    }
}
