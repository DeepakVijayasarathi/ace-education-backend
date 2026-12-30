using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Batches
{
    public class BatchDto
    {
        public Guid Id { get; set; }

        public Guid CourseId { get; set; }

        public string CourseName { get; set; } = null!;

        /// <summary>The course's own configured class length — unaffected by this batch's own override, if any.</summary>
        public int CourseDurationMinutes { get; set; }

        /// <summary>This batch's own class length if set (e.g. a shorter paired-batch session);
        /// null means it follows CourseDurationMinutes.</summary>
        public int? DurationMinutesOverride { get; set; }

        /// <summary>What every session in this batch is actually scheduled at: DurationMinutesOverride if set, else CourseDurationMinutes.</summary>
        public int EffectiveDurationMinutes { get; set; }

        /// <summary>Flat per-class teacher payout for this batch; null means the centre's per-minute rate card applies instead.</summary>
        public decimal? TeacherPayoutPerClass { get; set; }

        public TeacherPayBasis TeacherPayoutBasis { get; set; }

        public Guid TeacherProfileId { get; set; }

        public string TeacherName { get; set; } = null!;

        public string Name { get; set; } = null!;

        public int Capacity { get; set; }

        public int EnrolledCount { get; set; }

        public BatchStatus Status { get; set; }

        /// <summary>IANA zone for batches abroad; null means India.</summary>
        public string? TimeZoneId { get; set; }

        public DateOnly? StartDate { get; set; }

        public DateOnly? EndDate { get; set; }

        public BatchPaymentPlanType PaymentPlanType { get; set; }

        public int? PaymentAfterSessionsCount { get; set; }

        public DateOnly? PaymentDueDate { get; set; }

        public string? OwnerName { get; set; }

        /// <summary>Classes held so far. Filled by the list only.</summary>
        public int CompletedSessions { get; set; }
    }

    /// <summary>A batch at or near the class where its next instalment is collected.</summary>
    public class InstalmentDueDto
    {
        public Guid BatchId { get; set; }

        public string BatchName { get; set; } = null!;

        public string CourseName { get; set; } = null!;

        public string? OwnerName { get; set; }

        public int CompletedSessions { get; set; }

        public int DueAfterSessions { get; set; }

        public List<InstalmentDueStudentDto> Students { get; set; } = [];
    }

    public class InstalmentDueStudentDto
    {
        public string ChildName { get; set; } = null!;

        public string ParentName { get; set; } = null!;

        public string? ParentPhone { get; set; }
    }
}
