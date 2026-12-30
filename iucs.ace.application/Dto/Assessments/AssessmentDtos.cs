using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.Assessments
{
    public record AssessmentBatchDto(Guid Id, string Name, Guid CourseId, string CourseName);

    public record AssessmentStudentDto(Guid ChildId, string Name);

    public class GradeBandDto
    {
        [Range(0, 100)] public int MinPercent { get; set; }
        [Required, MaxLength(10)] public string Grade { get; set; } = null!;
    }

    public class SaveExamRequest
    {
        public Guid BatchId { get; set; }
        [Required, MaxLength(150)] public string Title { get; set; } = null!;
        public DateOnly ScheduledOn { get; set; }
        public TimeOnly? StartTime { get; set; }
        [Range(1, 1000)] public int MaxMarks { get; set; }
        [MaxLength(2000)] public string? Syllabus { get; set; }
    }

    public record ExamDto(
        Guid Id, Guid BatchId, string Title, DateOnly ScheduledOn, TimeOnly? StartTime,
        int MaxMarks, string? Syllabus, bool Published, int MarkedCount);

    public class SaveMarkRequest
    {
        public Guid ChildId { get; set; }
        /// <summary>Leave empty (and not absent) to clear a child's entry.</summary>
        public decimal? Marks { get; set; }
        public bool Absent { get; set; }
        [MaxLength(500)] public string? Remarks { get; set; }
    }

    public record MarkRowDto(Guid ChildId, string Name, decimal? Marks, bool Absent, string? Remarks);

    public record RankRowDto(int Rank, Guid ChildId, string Name, decimal Total, int MaxTotal, decimal Percent, string Grade);

    public record ReportCardRowDto(
        Guid ExamId, string Title, DateOnly ScheduledOn, int MaxMarks, decimal? Marks, bool Absent, string Grade, string? Remarks);

    public class ReportCardDto
    {
        public Guid ChildId { get; set; }
        public string ChildName { get; set; } = null!;
        public Guid BatchId { get; set; }
        public string BatchName { get; set; } = null!;
        public string CourseName { get; set; } = null!;
        public List<ReportCardRowDto> Rows { get; set; } = [];
        public decimal Total { get; set; }
        public int MaxTotal { get; set; }
        public decimal Percent { get; set; }
        public string Grade { get; set; } = null!;
        /// <summary>This child's own position; nobody else's is ever sent to a parent.</summary>
        public int Rank { get; set; }
        public int RankOutOf { get; set; }
    }

    public record UpcomingExamDto(Guid Id, string Title, string CourseName, DateOnly ScheduledOn, TimeOnly? StartTime, int MaxMarks, string? Syllabus);

    public record CertificateDto(
        Guid Id, Guid ChildId, string ChildName, string CourseName, string Title, DateOnly IssuedOn, string Code, bool Revoked);

    public class ChildResultsDto
    {
        public Guid ChildId { get; set; }
        public string ChildName { get; set; } = null!;
        public List<ReportCardDto> ReportCards { get; set; } = [];
        public List<UpcomingExamDto> Upcoming { get; set; } = [];
        public List<CertificateDto> Certificates { get; set; } = [];
    }

    public class IssueCertificateRequest
    {
        public Guid ChildId { get; set; }
        public Guid BatchId { get; set; }
        [Required, MaxLength(150)] public string Title { get; set; } = null!;
        public DateOnly IssuedOn { get; set; }
    }

    /// <summary>What anyone holding the code may see. Deliberately nothing more.</summary>
    public record CertificateVerificationDto(string StudentName, string Title, string CourseName, DateOnly IssuedOn, bool Revoked);

    public class SaveLessonPlanRequest
    {
        public Guid BatchId { get; set; }
        public Guid? ClassSessionId { get; set; }
        public Guid? LevelId { get; set; }
        public DateOnly LessonDate { get; set; }
        [Required, MaxLength(150)] public string Title { get; set; } = null!;
        [MaxLength(2000)] public string? Objectives { get; set; }
        [MaxLength(4000)] public string? Activities { get; set; }
        [MaxLength(2000)] public string? Materials { get; set; }
        [MaxLength(2000)] public string? Homework { get; set; }
    }

    public record LessonPlanDto(
        Guid Id, Guid BatchId, string BatchName, string TeacherName, Guid? ClassSessionId, Guid? LevelId, string? LevelName,
        DateOnly LessonDate, string Title, string? Objectives, string? Activities, string? Materials, string? Homework);

    public record LessonOptionsDto(List<LessonSessionDto> Sessions, List<LessonLevelDto> Levels);
    public record LessonSessionDto(Guid Id, DateTime StartAtUtc);
    public record LessonLevelDto(Guid Id, string Name);
}
