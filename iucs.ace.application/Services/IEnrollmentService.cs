using iucs.ace.application.Dto.Common;
using iucs.ace.application.Dto.Enrollment;
using iucs.ace.domain.Enums;

namespace iucs.ace.application.Services
{
    public interface IEnrollmentService
    {
        /// <summary>
        /// Public, unauthenticated submission (or resubmission after rejection, by FormId) of
        /// the enrollment form a prospective family fills in before they have any account.
        /// </summary>
        Task<EnrollmentFormDto> SubmitAsync(SubmitEnrollmentFormRequest request, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<EnrollmentFormDto>> ListAsync(EnrollmentFormStatus? status, CancellationToken cancellationToken = default);

        Task<EnrollmentFormDto> GetAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>Admin edits the submitted answers before approval (approved forms are immutable).</summary>
        Task<EnrollmentFormDto> UpdateFormDataAsync(Guid id, UpdateEnrollmentFormRequest request, CancellationToken cancellationToken = default);

        /// <summary>
        /// Admin review: approval creates the Child record, links it to the form and
        /// unlocks the parent dashboard (EnrollmentFormCompleted).
        /// </summary>
        Task<EnrollmentFormDto> ReviewAsync(Guid id, ReviewEnrollmentFormRequest request, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<ChildDto>> ListChildrenForParentUserAsync(Guid studentUserId, CancellationToken cancellationToken = default);

        /// <summary>Admin students directory: every enrolled child with its parent and current course resolved.</summary>
        Task<IReadOnlyList<StudentDto>> ListAllStudentsAsync(CancellationToken cancellationToken = default);

        /// <summary>Relationship Manager's special enrolment notes on a child's profile.</summary>
        Task UpdateChildNotesAsync(Guid childId, string? notes, CancellationToken cancellationToken = default);

        /// <summary>
        /// Soft-deletes a child (e.g. a mistaken or test enrolment). Refuses if the child has
        /// any not-yet-settled invoice, since removing the child while one still references it
        /// would strand real billing history rather than clean it up — cancel/settle it first.
        /// An Active batch enrolment is refused the same way by default; pass
        /// <paramref name="withdrawFromBatches"/> to withdraw every one of the child's Active
        /// enrolments first (freeing each seat) and proceed with the delete in the same call —
        /// there was previously no way to discover or clear the blocking enrolment(s) from the
        /// student-delete flow itself, silently dead-ending an admin who'd finished a child's
        /// course (0 classes remaining) but never separately visited that batch to withdraw them.
        /// </summary>
        Task RemoveChildAsync(Guid childId, bool withdrawFromBatches = false, CancellationToken cancellationToken = default);

        Task<string> ExportStudentsCsvAsync(CancellationToken cancellationToken = default);
    }
}
