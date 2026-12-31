using System.Text.Json;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Billing;
using iucs.ace.application.Dto.Common;
using iucs.ace.application.Dto.Enrollment;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public class EnrollmentService : IEnrollmentService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;
        private readonly IBillingService _billingService;
        private readonly IBatchService _batchService;
        private readonly IUserService _userService;

        public EnrollmentService(
            IUnitOfWork unitOfWork,
            IAuditLogService auditLog,
            IBillingService billingService,
            IBatchService batchService,
            IUserService userService)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
            _billingService = billingService;
            _batchService = batchService;
            _userService = userService;
        }

        /// <summary>
        /// Answer keys the admin review screen is actually built around (docs/ENROLLMENT_FORM_FIELDS.md
        /// marks all four required) — display name, age and course all come straight from these.
        /// The wizard already enforces this client-side, but that's only ever a UX nicety: nothing
        /// stopped a direct API call from posting "{}" and landing a form the review queue can't
        /// meaningfully show (blank name, "Age 0", no course) or even approve into a real child
        /// record with any accuracy. Enforcing it here closes that off for every caller, not just
        /// the wizard.
        /// </summary>
        private static readonly string[] RequiredFormFields = ["childName", "dob", "grade", "courseInterest"];

        /// <summary>
        /// Public, unauthenticated submission: there is no Student account yet, so a prospective
        /// family is identified only by the guardian contact they give here. Approval is what
        /// creates the account (<see cref="ReviewAsync"/>).
        /// </summary>
        public async Task<EnrollmentFormDto> SubmitAsync(
            SubmitEnrollmentFormRequest request,
            CancellationToken cancellationToken = default)
        {
            ValidateRequiredFields(request.FormDataJson);
            if (string.IsNullOrWhiteSpace(request.GuardianEmail) && string.IsNullOrWhiteSpace(request.GuardianPhone))
            {
                throw new DomainValidationException("Give an email or a mobile number so we can reach you.");
            }

            if (request.FormId is { } formId)
            {
                return await ResubmitAsync(formId, request, cancellationToken);
            }

            var form = new EnrollmentForm
            {
                GuardianName = request.GuardianName.Trim(),
                GuardianEmail = string.IsNullOrWhiteSpace(request.GuardianEmail) ? null : request.GuardianEmail.Trim().ToLowerInvariant(),
                GuardianPhone = string.IsNullOrWhiteSpace(request.GuardianPhone) ? null : request.GuardianPhone.Trim(),
                FormDataJson = request.FormDataJson,
                Status = EnrollmentFormStatus.Submitted,
                SubmittedAtUtc = DateTime.UtcNow,
            };

            // Best-effort traceability: if this family booked a demo before submitting this
            // form, link the two so approving this form can auto-mark that lead Enrolled
            // instead of leaving conversion tracking as a disconnected, manually-set label.
            if (form.GuardianEmail is not null)
            {
                // A correlated NOT EXISTS instead of pulling every ever-linked booking id into
                // memory first — that list only grows, system-wide, on every single submission.
                var enrollmentForms = _unitOfWork.Repository<EnrollmentForm>().Query();
                var matchedBooking = await _unitOfWork.Repository<DemoBooking>().Query()
                    .Where(b => b.ParentEmail == form.GuardianEmail
                        && !enrollmentForms.Any(f => f.DemoBookingId == b.Id))
                    .OrderByDescending(b => b.CreatedAtUtc)
                    .FirstOrDefaultAsync(cancellationToken);
                form.DemoBookingId = matchedBooking?.Id;
            }

            await _unitOfWork.Repository<EnrollmentForm>().AddAsync(form, cancellationToken);

            await _auditLog.StageAsync(AuditAction.Create, nameof(EnrollmentForm), form.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return await GetAsync(form.Id, cancellationToken);
        }

        /// <summary>
        /// Corrects a rejected submission. There is no login to check ownership against
        /// pre-approval — knowing the form's id (handed back by the original Submit) is itself
        /// the proof, the same shape as a password-reset link.
        /// </summary>
        private async Task<EnrollmentFormDto> ResubmitAsync(
            Guid formId,
            SubmitEnrollmentFormRequest request,
            CancellationToken cancellationToken)
        {
            var form = await _unitOfWork.Repository<EnrollmentForm>()
                .FirstOrDefaultAsync(f => f.Id == formId, cancellationToken)
                ?? throw new NotFoundException(nameof(EnrollmentForm), formId);
            if (form.Status != EnrollmentFormStatus.Rejected)
            {
                throw new ConflictException("This form is no longer waiting for corrections. It may already have been resubmitted or approved.");
            }

            form.FormDataJson = request.FormDataJson;
            form.GuardianName = request.GuardianName.Trim();
            form.GuardianEmail = string.IsNullOrWhiteSpace(request.GuardianEmail) ? null : request.GuardianEmail.Trim().ToLowerInvariant();
            form.GuardianPhone = string.IsNullOrWhiteSpace(request.GuardianPhone) ? null : request.GuardianPhone.Trim();
            form.Status = EnrollmentFormStatus.Submitted;
            form.SubmittedAtUtc = DateTime.UtcNow;

            await _auditLog.StageAsync(AuditAction.Update, nameof(EnrollmentForm), form.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return await GetAsync(form.Id, cancellationToken);
        }

        public async Task<IReadOnlyList<EnrollmentFormDto>> ListAsync(
            EnrollmentFormStatus? status,
            CancellationToken cancellationToken = default)
        {
            IQueryable<EnrollmentForm> query = BaseQuery();
            if (status.HasValue)
            {
                query = query.Where(f => f.Status == status.Value);
            }

            var forms = await query.OrderByDescending(f => f.SubmittedAtUtc).ToListAsync(cancellationToken);
            return forms.Select(ToDto).ToList();
        }

        public async Task<EnrollmentFormDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var form = await BaseQuery().FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(EnrollmentForm), id);
            return ToDto(form);
        }

        public async Task<EnrollmentFormDto> UpdateFormDataAsync(
            Guid id,
            UpdateEnrollmentFormRequest request,
            CancellationToken cancellationToken = default)
        {
            ValidateRequiredFields(request.FormDataJson);

            // Load tracked so the mutation persists (BaseQuery is AsNoTracking).
            var form = await _unitOfWork.Repository<EnrollmentForm>()
                .FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(EnrollmentForm), id);

            if (form.Status == EnrollmentFormStatus.Approved)
            {
                throw new ConflictException("An approved enrollment form can no longer be edited.");
            }

            form.FormDataJson = request.FormDataJson;
            // The login is sent to these contacts on approval, so a correction has to reach them too.
            if (!string.IsNullOrWhiteSpace(request.GuardianName)) form.GuardianName = request.GuardianName.Trim();
            if (!string.IsNullOrWhiteSpace(request.GuardianEmail)) form.GuardianEmail = request.GuardianEmail.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(request.GuardianPhone)) form.GuardianPhone = request.GuardianPhone.Trim();
            _unitOfWork.Repository<EnrollmentForm>().Update(form);

            await _auditLog.StageAsync(AuditAction.Update, nameof(EnrollmentForm), form.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return await GetAsync(form.Id, cancellationToken);
        }

        public async Task<EnrollmentFormDto> ReviewAsync(
            Guid id,
            ReviewEnrollmentFormRequest request,
            CancellationToken cancellationToken = default)
        {
            // Load TRACKED (not via BaseQuery's AsNoTracking) so the status change
            // and the parent's EnrollmentFormCompleted flag actually persist.
            var form = await _unitOfWork.Repository<EnrollmentForm>().FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                ?? throw new NotFoundException(nameof(EnrollmentForm), id);

            if (form.Status != EnrollmentFormStatus.Submitted)
            {
                throw new DomainValidationException($"Only a submitted form can be reviewed; this one is {form.Status}.");
            }

            Child? child = null;
            Guid? newStudentUserId = null;
            string? newLoginId = null;
            bool? credentialsSent = null;
            string? credentialsError = null;
            if (request.Approve)
            {
                if (request.ChildDateOfBirth > DateOnly.FromDateTime(DateTime.UtcNow))
                {
                    throw new DomainValidationException("Child's date of birth cannot be in the future.");
                }

                // Not [Required] on the DTO — that would also reject Approve=false requests,
                // which never touch this field. DateOfBirth stays optional on Child itself
                // (age display already handles null), but a genuinely missing value at
                // approval is worth catching explicitly rather than silently creating a
                // Child nobody can show an age for.
                if (form.StudentProfileId is null && request.ChildDateOfBirth is null)
                {
                    throw new DomainValidationException("Child's date of birth is required to approve this enrollment.");
                }

                // Nothing logged this family in before now — approval is what creates the
                // student's own login, not a step a pre-existing parent account unlocks. A bad
                // billing/batch pick must still fail before anything is mutated, including
                // before that account is created, so these checks run against the pre-existing
                // profile (null for a brand new one) and the account itself comes last.
                StudentProfile? studentProfile = form.StudentProfileId is { } existingProfileId
                    ? await _unitOfWork.Repository<StudentProfile>().GetByIdAsync(existingProfileId, cancellationToken)
                    : null;

                if (form.StudentProfileId is null && string.IsNullOrWhiteSpace(form.GuardianName))
                {
                    throw new DomainValidationException("This form has no guardian name on file.");
                }

                // Billing plan chosen at approval: validate everything the subscription's
                // first invoice will need BEFORE mutating anything, so a bad pick fails the
                // review cleanly instead of leaving an approved form with broken billing.
                if (request.PackagePlanId.HasValue)
                {
                    await ValidatePlanForBillingAsync(request.PackagePlanId.Value, studentProfile, cancellationToken);
                }

                // Same fail-fast intent as the plan check above: a bad/full/inactive batch
                // should reject the review before anything is mutated, not after the Child
                // and form status are already committed.
                if (request.BatchId.HasValue)
                {
                    await ValidateBatchForAssignmentAsync(request.BatchId.Value, cancellationToken);
                }

                if (form.StudentProfileId is null)
                {
                    var (newFirstName, newLastName) = ResolveChildName(form, request);
                    var createdUser = await _userService.CreateAsync(
                        new CreateUserRequest
                        {
                            Email = StudentLogin.GenerateLoginKey(),
                            FirstName = newFirstName,
                            LastName = newLastName,
                            Phone = form.GuardianPhone,
                            Role = UserRole.Student,
                            SuppressWelcomeEmail = true,
                        },
                        cancellationToken);
                    newStudentUserId = createdUser.Id;
                    newLoginId = StudentLogin.DisplayId(createdUser.Email);

                    studentProfile = await _unitOfWork.Repository<StudentProfile>()
                        .FirstOrDefaultAsync(p => p.UserId == createdUser.Id, cancellationToken)
                        ?? throw new DomainValidationException("The new student account has no profile.");
                    studentProfile.GuardianName = form.GuardianName;
                    studentProfile.GuardianEmail = form.GuardianEmail;
                    studentProfile.GuardianPhone = form.GuardianPhone;
                    _unitOfWork.Repository<StudentProfile>().Update(studentProfile);

                    form.StudentProfileId = studentProfile.Id;
                }

                // One Child per StudentProfile (unique index): reuse it if this form's account
                // already has one (a resubmitted/rejected form being approved a second time)
                // rather than risk a duplicate-key failure trying to add another.
                child = await _unitOfWork.Repository<Child>().TrackedQuery()
                    .FirstOrDefaultAsync(c => c.StudentProfileId == form.StudentProfileId, cancellationToken);
                if (child is null)
                {
                    var (firstName, lastName) = ResolveChildName(form, request);
                    child = new Child
                    {
                        StudentProfileId = form.StudentProfileId!.Value,
                        FirstName = firstName,
                        LastName = lastName,
                        DateOfBirth = request.ChildDateOfBirth,
                    };
                    await _unitOfWork.Repository<Child>().AddAsync(child, cancellationToken);
                }
                else if (child.DateOfBirth is null)
                {
                    child.DateOfBirth = request.ChildDateOfBirth;
                }
                form.Child = child;
                form.Status = EnrollmentFormStatus.Approved;

                if (studentProfile is not null)
                {
                    studentProfile.EnrollmentFormCompleted = true;
                    _unitOfWork.Repository<StudentProfile>().Update(studentProfile);
                }

                // Close the admissions loop: this form's linked demo booking (if any)
                // just produced a real Child record, so mark it Enrolled with actual
                // evidence behind the label instead of requiring a separate manual flip.
                if (form.DemoBookingId.HasValue)
                {
                    var linkedBooking = await _unitOfWork.Repository<DemoBooking>()
                        .GetByIdAsync(form.DemoBookingId.Value, cancellationToken);
                    if (linkedBooking is not null && linkedBooking.ConversionStatus != ConversionStatus.Enrolled)
                    {
                        linkedBooking.ConversionStatus = ConversionStatus.Enrolled;
                        _unitOfWork.Repository<DemoBooking>().Update(linkedBooking);
                    }

                    // Portal admission flow: the course fee was paid before this child existed, so
                    // its invoice is family-level. Attach it to the child now so their fee status
                    // and paid classes show against them rather than as an unassigned family invoice.
                    if (linkedBooking?.InvoiceId is { } paidInvoiceId && child is not null)
                    {
                        var paidInvoice = await _unitOfWork.Repository<Invoice>()
                            .GetByIdAsync(paidInvoiceId, cancellationToken);
                        if (paidInvoice is not null && paidInvoice.ChildId is null
                            && paidInvoice.StudentProfileId == form.StudentProfileId)
                        {
                            paidInvoice.ChildId = child.Id;
                            _unitOfWork.Repository<Invoice>().Update(paidInvoice);
                        }
                    }
                }
            }
            else
            {
                form.Status = EnrollmentFormStatus.Rejected;
            }

            form.ReviewedAtUtc = DateTime.UtcNow;
            _unitOfWork.Repository<EnrollmentForm>().Update(form);

            await _auditLog.StageAsync(AuditAction.Update, nameof(EnrollmentForm), form.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            // Best effort, after the account is already committed: a failed send (channel
            // disabled, etc.) must not make this call look like the approval itself failed.
            // Admission can always send it again later from Users > Resend credentials.
            if (newStudentUserId.HasValue && request.CredentialChannel.HasValue)
            {
                try
                {
                    await _userService.ResendCredentialsAsync(
                        newStudentUserId.Value, request.CredentialChannel.Value, currentUserId: null, cancellationToken);
                    credentialsSent = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    credentialsSent = false;
                    credentialsError = ex is AppException ? ex.Message : "The message could not be sent.";
                    System.Diagnostics.Trace.TraceError(
                        $"Could not send onboarding credentials for new student {newStudentUserId}: {ex.Message}");
                }
            }

            if (request.Approve && child is not null)
            {
                await AssignAdmissionNumberAsync(child.Id, cancellationToken);
            }

            // Auto billing (WBS p.29/32): starting the plan today issues the first invoice
            // immediately and schedules the recurring cycle, so the amount shows up on the
            // parent's Payments & Billing the moment the enrollment is approved.
            if (request.Approve && request.PackagePlanId.HasValue && child is not null)
            {
                await _billingService.CreateSubscriptionAsync(
                    new CreateSubscriptionRequest
                    {
                        StudentProfileId = form.StudentProfileId!.Value,
                        ChildId = child.Id,
                        PackagePlanId = request.PackagePlanId.Value,
                        PriceOverride = request.PackagePlanPriceOverride,
                        StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
                    },
                    cancellationToken);
            }

            // Places the new child straight onto the batch's roster — same "act immediately
            // on approval" pattern as billing above. Runs after the plan is validated but the
            // batch's own capacity/active check happens for real inside AssignStudentAsync
            // (it needs a fresh, serializable read; the pre-check above only rejects garbage
            // input early).
            if (request.Approve && request.BatchId.HasValue && child is not null)
            {
                await _batchService.AssignStudentAsync(request.BatchId.Value, child.Id, cancellationToken);
            }

            var result = await GetAsync(form.Id, cancellationToken);
            result.StudentLoginId = newLoginId;
            result.CredentialsSent = credentialsSent;
            result.CredentialsError = credentialsError;
            return result;
        }

        /// <summary>
        /// Best effort: the approval is already saved, so a failure here must not report it as
        /// failed or skip billing. Staff can assign any missed number from Student Records.
        /// </summary>
        private async Task AssignAdmissionNumberAsync(Guid childId, CancellationToken cancellationToken)
        {
            try
            {
                await AdmissionNumbers.EnsureAsync(
                    _unitOfWork, childId, AdmissionNumbers.YearOf(DateTime.UtcNow), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceError($"Admission number not assigned for child {childId}: {ex.Message}");
            }
        }

        /// <summary>
        /// Mirrors what CreateSubscription/CreateInvoice will require: an active plan and an
        /// active payment account to route the invoice to (the parent's pinned account or the
        /// plan department's default). Throws an actionable error while nothing is saved yet.
        /// </summary>
        private async Task ValidatePlanForBillingAsync(
            Guid packagePlanId,
            StudentProfile? studentProfile,
            CancellationToken cancellationToken)
        {
            var plan = await _unitOfWork.Repository<PackagePlan>().Query()
                .Include(p => p.Course)
                .FirstOrDefaultAsync(p => p.Id == packagePlanId, cancellationToken)
                ?? throw new NotFoundException(nameof(PackagePlan), packagePlanId);

            if (!plan.IsActive)
            {
                throw new DomainValidationException(
                    $"Package plan '{plan.Name}' is inactive — pick an active plan or approve without billing.");
            }

            var pinnedAccountActive = studentProfile?.PaymentAccountId is { } pinned
                && await _unitOfWork.Repository<PaymentAccount>().ExistsAsync(
                    a => a.Id == pinned && a.IsActive, cancellationToken);
            if (pinnedAccountActive)
            {
                return;
            }

            var departmentId = plan.Course?.DepartmentId ?? WellKnownDepartments.Phonics;
            var departmentAccountActive = await _unitOfWork.Repository<PaymentAccount>().ExistsAsync(
                a => a.DepartmentId == departmentId && a.IsActive, cancellationToken);
            if (!departmentAccountActive)
            {
                var departmentName = (await _unitOfWork.Repository<Department>().GetByIdAsync(departmentId, cancellationToken))?.Name
                    ?? "that";
                throw new DomainValidationException(
                    $"Cannot start billing: no active payment account is configured for the {departmentName} department. " +
                    "Set one up under Payment Gateway Mapping, or approve without a plan and assign it later.");
            }
        }

        /// <summary>
        /// Fail-fast check before anything is mutated: the real, race-safe capacity check
        /// still happens inside <see cref="IBatchService.AssignStudentAsync"/> once the child
        /// exists, but there's no reason to create a Child and mark the form Approved only to
        /// discover the chosen batch doesn't exist, is Archived/Dormant, or is already full.
        /// </summary>
        private async Task ValidateBatchForAssignmentAsync(Guid batchId, CancellationToken cancellationToken)
        {
            var batch = await _unitOfWork.Repository<Batch>().GetByIdAsync(batchId, cancellationToken)
                ?? throw new NotFoundException(nameof(Batch), batchId);

            if (batch.Status != BatchStatus.Active)
            {
                throw new DomainValidationException(
                    $"Batch '{batch.Name}' is {batch.Status} and cannot take new enrollments — pick another batch or approve without one.");
            }

            var activeCount = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .CountAsync(e => e.BatchId == batchId && e.Status == EnrollmentStatus.Active, cancellationToken);
            if (activeCount >= batch.Capacity)
            {
                throw new DomainValidationException(
                    $"Batch '{batch.Name}' is at capacity ({batch.Capacity}/{batch.Capacity}). Choose another batch or approve without one.");
            }
        }

        public async Task<IReadOnlyList<ChildDto>> ListChildrenForParentUserAsync(
            Guid studentUserId,
            CancellationToken cancellationToken = default)
        {
            var parent = await _unitOfWork.Repository<StudentProfile>()
                .FirstOrDefaultAsync(p => p.UserId == studentUserId, cancellationToken)
                ?? throw new NotFoundException("No student profile is linked to the current account.");
            var children = await _unitOfWork.Repository<Child>().Query()
                .Where(c => c.StudentProfileId == parent.Id)
                .OrderBy(c => c.FirstName)
                .ToListAsync(cancellationToken);

            return children.Select(c => new ChildDto
            {
                Id = c.Id,
                StudentProfileId = c.StudentProfileId,
                FirstName = c.FirstName,
                LastName = c.LastName,
                DateOfBirth = c.DateOfBirth,
                AcademicLevel = c.AcademicLevel,
                IsActive = c.IsActive,
            }).ToList();
        }

        public async Task<IReadOnlyList<StudentDto>> ListAllStudentsAsync(CancellationToken cancellationToken = default)
        {
            var children = await _unitOfWork.Repository<Child>().Query()
                .Include(c => c.StudentProfile).ThenInclude(p => p.User)
                .OrderBy(c => c.FirstName).ThenBy(c => c.LastName)
                .ToListAsync(cancellationToken);

            if (children.Count == 0)
            {
                return [];
            }

            // Resolve each child's current course in one pass (child → batch enrollment → batch → course).
            var childIds = children.Select(c => c.Id).ToList();
            // Only the course name is needed — project it rather than loading every enrollment
            // with its full Batch and Course entities.
            var enrollments = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => childIds.Contains(e.ChildId))
                .Select(e => new { e.ChildId, CourseName = e.Batch.Course.Name })
                .ToListAsync(cancellationToken);
            var courseByChild = enrollments
                .GroupBy(e => e.ChildId)
                .ToDictionary(g => g.Key, g => g.First().CourseName);

            // Paid total per child — surfaced so the delete/withdraw flow can warn admin/
            // coordinator staff that money was actually collected before they remove the record.
            // Only Paid invoices count: Pending/PartiallyPaid/Overdue already block deletion
            // outright in RemoveChildAsync, so by the time this total is shown, only Paid (and
            // Cancelled, which collected nothing) invoices can exist for a deletable child.
            var paidTotalByChild = await _unitOfWork.Repository<Invoice>().Query()
                .Where(i => i.ChildId != null && childIds.Contains(i.ChildId.Value) && i.Status == InvoiceStatus.Paid)
                .GroupBy(i => i.ChildId!.Value)
                .Select(g => new { ChildId = g.Key, Total = g.Sum(i => i.AmountPaid * i.InrRate) })
                .ToDictionaryAsync(g => g.ChildId, g => g.Total, cancellationToken);

            var preferences = await _unitOfWork.Repository<ChildSchedulePreference>().Query()
                .Include(p => p.Course)
                .Where(p => childIds.Contains(p.ChildId))
                .ToDictionaryAsync(p => p.ChildId, cancellationToken);

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            return children.Select(c => new StudentDto
            {
                Id = c.Id,
                StudentProfileId = c.StudentProfileId,
                StudentUserId = c.StudentProfile?.UserId ?? Guid.Empty,
                LoginId = c.StudentProfile?.User is { } account ? StudentLogin.DisplayId(account.Email) : string.Empty,
                FullName = $"{c.FirstName} {c.LastName}".Trim(),
                Age = c.DateOfBirth is { } dob ? Math.Max(0, (today.DayNumber - dob.DayNumber) / 365) : null,
                AcademicLevel = c.AcademicLevel,
                GuardianName = string.IsNullOrWhiteSpace(c.StudentProfile?.GuardianName) ? "—" : c.StudentProfile!.GuardianName!,
                CourseName = courseByChild.TryGetValue(c.Id, out var name) ? name : null,
                Status = c.StudentProfile?.User?.Status ?? UserStatus.Active,
                PinViewable = c.StudentProfile?.User?.PinEncrypted != null,
                RmNotes = c.RmNotes,
                IsActive = c.IsActive,
                PaidInvoiceTotal = paidTotalByChild.GetValueOrDefault(c.Id),
                SchedulePreference = preferences.TryGetValue(c.Id, out var preference)
                    ? ChildSchedulePreferenceMapper.ToDto(c, preference)
                    : null,
            }).ToList();
        }

        public async Task UpdateChildNotesAsync(Guid childId, string? notes, CancellationToken cancellationToken = default)
        {
            // Load tracked so the mutation persists (Query() is AsNoTracking).
            var child = await _unitOfWork.Repository<Child>().FirstOrDefaultAsync(c => c.Id == childId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);

            child.RmNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
            await _auditLog.StageAsync(AuditAction.Update, nameof(Child), child.Id.ToString(),
                changesJson: "{\"rmNotes\":\"updated\"}", cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task RemoveChildAsync(Guid childId, bool withdrawFromBatches = false, CancellationToken cancellationToken = default)
        {
            var child = await _unitOfWork.Repository<Child>().FirstOrDefaultAsync(c => c.Id == childId, cancellationToken)
                ?? throw new NotFoundException(nameof(Child), childId);

            var activeEnrollmentIds = await _unitOfWork.Repository<BatchEnrollment>().Query()
                .Where(e => e.ChildId == childId && e.Status == EnrollmentStatus.Active)
                .Select(e => e.Id)
                .ToListAsync(cancellationToken);
            if (activeEnrollmentIds.Count > 0)
            {
                if (!withdrawFromBatches)
                {
                    throw new DomainValidationException(
                        "This child has an active batch enrolment. Withdraw them from every batch first.");
                }

                // Set-based update (no entities attached to the tracker) rather than the usual
                // load-mutate-save pattern: a tracked BatchEnrollment still pointing (by its
                // required FK) at a Child the same call is about to Remove() a few lines down
                // makes EF throw ("association... has been severed") the instant Remove() runs,
                // even though the FK is Restrict, not cascading — Child has no inverse
                // BatchEnrollments navigation to .Include() and fix up the graph with. Same
                // effect as BatchService.RemoveStudentAsync (withdraw one batch at a time), just
                // done for every active enrolment here instead of requiring the admin to
                // separately visit each batch's own roster first.
                await _unitOfWork.Repository<BatchEnrollment>().Query()
                    .Where(e => e.ChildId == childId && e.Status == EnrollmentStatus.Active)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, EnrollmentStatus.Withdrawn), cancellationToken);
                foreach (var enrollmentId in activeEnrollmentIds)
                {
                    await _auditLog.StageAsync(AuditAction.Update, nameof(BatchEnrollment), enrollmentId.ToString(),
                        changesJson: "{\"status\":\"Withdrawn\"}", cancellationToken: cancellationToken);
                }
            }

            var hasOutstandingInvoice = await _unitOfWork.Repository<Invoice>().ExistsAsync(
                i => i.ChildId == childId
                    && (i.Status == InvoiceStatus.Pending || i.Status == InvoiceStatus.PartiallyPaid || i.Status == InvoiceStatus.Overdue),
                cancellationToken);
            if (hasOutstandingInvoice)
            {
                throw new DomainValidationException(
                    "This child has an unpaid or overdue invoice. Settle or cancel it first.");
            }

            _unitOfWork.Repository<Child>().Remove(child);
            await _auditLog.StageAsync(AuditAction.Delete, nameof(Child), child.Id.ToString(), cancellationToken: cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<string> ExportStudentsCsvAsync(CancellationToken cancellationToken = default)
        {
            var students = await ListAllStudentsAsync(cancellationToken);
            string[] headers = ["FullName", "GuardianName", "Age", "AcademicLevel", "CourseName", "IsActive"];
            var rows = students.Select(s => new List<string?>
            {
                s.FullName, s.GuardianName, s.Age?.ToString(), s.AcademicLevel, s.CourseName, s.IsActive ? "true" : "false",
            });
            return CsvWriter.BuildCsv(headers, rows);
        }

        /// <summary>
        /// Parses <paramref name="formDataJson"/> and requires every <see cref="RequiredFormFields"/>
        /// key to be present with a non-blank string value. Shared by Submit and the admin Edit
        /// dialog's save — both write the same document the review queue reads back.
        /// </summary>
        private static void ValidateRequiredFields(string formDataJson)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(formDataJson);
            }
            catch (JsonException)
            {
                throw new DomainValidationException("The submitted form data is not valid JSON.");
            }

            using (document)
            {
                var missing = RequiredFormFields.Where(field =>
                    !document.RootElement.TryGetProperty(field, out var value)
                    || value.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(value.GetString())).ToList();

                if (missing.Count > 0)
                {
                    throw new DomainValidationException(
                        $"The enrollment form is missing required field(s): {string.Join(", ", missing)}.");
                }
            }
        }

        private static (string FirstName, string LastName) ResolveChildName(EnrollmentForm form, ReviewEnrollmentFormRequest request)
        {
            if (!string.IsNullOrWhiteSpace(request.ChildFirstName))
            {
                return (request.ChildFirstName.Trim(), request.ChildLastName?.Trim() ?? "");
            }

            // Fall back to the form's own answer (proposed field id: child full name)
            using var document = JsonDocument.Parse(form.FormDataJson);
            if (document.RootElement.TryGetProperty("childName", out var nameElement)
                && nameElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nameElement.GetString()))
            {
                var parts = nameElement.GetString()!.Trim().Split(' ', 2);
                return (parts[0], parts.Length > 1 ? parts[1] : "");
            }

            throw new DomainValidationException(
                "Provide the child's name for approval: the form has no 'childName' answer to fall back on.");
        }

        private IQueryable<EnrollmentForm> BaseQuery()
        {
            return _unitOfWork.Repository<EnrollmentForm>().Query()
                .Include(f => f.StudentProfile).ThenInclude(p => p!.User);
        }

        private static EnrollmentFormDto ToDto(EnrollmentForm form)
        {
            // Null until approval creates the Student account — until then the only contact
            // ACE has is whatever the family gave at submission.
            var studentUser = form.StudentProfile?.User;
            return new EnrollmentFormDto
            {
                Id = form.Id,
                StudentProfileId = form.StudentProfileId,
                ParentName = studentUser is not null
                    ? $"{studentUser.FirstName} {studentUser.LastName}".Trim()
                    : form.GuardianName ?? "",
                ParentEmail = studentUser is not null ? form.StudentProfile!.GuardianEmail : form.GuardianEmail,
                ParentPhone = studentUser?.Phone ?? form.GuardianPhone,
                ChildId = form.ChildId,
                FormDataJson = form.FormDataJson,
                Status = form.Status,
                SubmittedAtUtc = form.SubmittedAtUtc,
                ReviewedAtUtc = form.ReviewedAtUtc,
            };
        }
    }
}
