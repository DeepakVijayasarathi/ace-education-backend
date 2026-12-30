namespace iucs.ace.application.Dto.Reports
{
    /// <summary>
    /// The admin home page: the client's own dashboard layout, filled only with recorded figures.
    /// "This month" is always the academy's (Indian) calendar month. A null means the figure can't be
    /// worked out yet (nothing to compare with, or no target set), never "zero".
    /// </summary>
    public class BusinessOverviewDto
    {
        public int TotalStudents { get; set; }

        /// <summary>Change since the first of this month.</summary>
        public double? TotalStudentsGrowthPercent { get; set; }

        public int ActiveStudents { get; set; }

        public double? ActiveStudentsGrowthPercent { get; set; }

        public decimal RevenueThisMonth { get; set; }

        /// <summary>Against the whole of last month.</summary>
        public double? RevenueGrowthPercent { get; set; }

        public decimal PendingFees { get; set; }

        /// <summary>Set under Settings; null until an admin does.</summary>
        public decimal? MonthlyTarget { get; set; }

        /// <summary>Money received per month, last 12 months, oldest first.</summary>
        public IReadOnlyList<RevenuePointDto> RevenueTrend { get; set; } = [];

        public AdmissionsPipelineDto Admissions { get; set; } = new();

        public IReadOnlyList<CoursePerformanceDto> Courses { get; set; } = [];

        public TeacherOverviewDto Teachers { get; set; } = new();

        public RetentionOverviewDto Retention { get; set; } = new();

        public AttentionRequiredDto Attention { get; set; } = new();
    }

    public class AdmissionsPipelineDto
    {
        /// <summary>Families who first asked this month (website, ads, store or a demo booking), each counted once.</summary>
        public int NewEnquiries { get; set; }

        /// <summary>Open enquiries whose follow-up date is today or already past.</summary>
        public int FollowUpsDue { get; set; }

        public int DemoClasses { get; set; }

        /// <summary>How many of this month's enquiries have enrolled.</summary>
        public int AdmissionsClosed { get; set; }

        /// <summary>AdmissionsClosed over NewEnquiries.</summary>
        public double? ConversionRatePercent { get; set; }
    }

    public class CoursePerformanceDto
    {
        public string Name { get; set; } = null!;

        public int ActiveStudents { get; set; }

        /// <summary>Received this month.</summary>
        public decimal Revenue { get; set; }
    }

    public class TeacherOverviewDto
    {
        public int ActiveTeachers { get; set; }

        public int ClassesConducted { get; set; }

        /// <summary>Classes the teacher came to, over all classes due this month.</summary>
        public double? AttendancePercent { get; set; }

        /// <summary>Every teacher payout not marked paid yet.</summary>
        public decimal PaymentsPayable { get; set; }
    }

    public class RetentionOverviewDto
    {
        public int NewStudents { get; set; }

        public int CoursesCompleted { get; set; }

        public int DueForRenewal { get; set; }

        public int Discontinued { get; set; }
    }

    public class AttentionRequiredDto
    {
        /// <summary>Students with an unpaid fee.</summary>
        public int FeeReminders { get; set; }

        /// <summary>No-shows in the last 30 days with no replacement class.</summary>
        public int MissedClasses { get; set; }

        public int CourseRenewals { get; set; }

        /// <summary>Demos and courses finished in the last 30 days that the parent hasn't rated.</summary>
        public int ParentFeedback { get; set; }
    }
}
