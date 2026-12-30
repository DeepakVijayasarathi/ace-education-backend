using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Dto.Admission
{
    public class DocumentRequirementDto
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = null!;

        public string? Description { get; set; }

        public bool IsMandatory { get; set; }

        public bool IsActive { get; set; }

        public bool IsStudentPhoto { get; set; }

        public int SortOrder { get; set; }
    }

    public class SaveDocumentRequirementRequest
    {
        [Required, MaxLength(150)]
        public string Name { get; set; } = null!;

        [MaxLength(500)]
        public string? Description { get; set; }

        public bool IsMandatory { get; set; } = true;

        public bool IsActive { get; set; } = true;

        public bool IsStudentPhoto { get; set; }

        public int SortOrder { get; set; }
    }

    public class StudentDocumentDto
    {
        public Guid Id { get; set; }

        public string FileName { get; set; } = null!;

        public long SizeBytes { get; set; }

        public StudentDocumentStatus Status { get; set; }

        public string? RejectionReason { get; set; }

        public DateTime UploadedAtUtc { get; set; }
    }

    public class ChecklistItemDto
    {
        public Guid RequirementId { get; set; }

        public string Name { get; set; } = null!;

        public string? Description { get; set; }

        public bool IsMandatory { get; set; }

        public StudentDocumentDto? Document { get; set; }
    }

    public class StudentRecordDto
    {
        public Guid ChildId { get; set; }

        public string StudentName { get; set; } = null!;

        public string? AdmissionNumber { get; set; }

        public List<ChecklistItemDto> Items { get; set; } = [];
    }

    public class StudentRecordSummaryDto
    {
        public Guid ChildId { get; set; }

        public string StudentName { get; set; } = null!;

        public int? Age { get; set; }

        public string? Grade { get; set; }

        public string ParentName { get; set; } = null!;

        public string? ParentPhone { get; set; }

        /// <summary>The courses the student is in now, or the last one they were in.</summary>
        public string? Courses { get; set; }

        public string? Teachers { get; set; }

        /// <summary>"Group", "Personal", or both when the student is in one of each.</summary>
        public string? BatchType { get; set; }

        public string? Batches { get; set; }

        /// <summary>The day the student's record was made.</summary>
        public DateTime AdmittedAtUtc { get; set; }

        public string? AdmissionNumber { get; set; }

        /// <summary>Uploaded and waiting for staff to check.</summary>
        public int Pending { get; set; }

        /// <summary>Mandatory items with no file, or only a rejected one.</summary>
        public int Missing { get; set; }
    }

    public class ReviewStudentDocumentRequest
    {
        public bool Approve { get; set; }

        [MaxLength(500)]
        public string? Reason { get; set; }
    }
}
