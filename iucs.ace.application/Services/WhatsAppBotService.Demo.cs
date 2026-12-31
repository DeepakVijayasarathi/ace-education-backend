using System.Globalization;
using System.Text.RegularExpressions;
using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Admission;
using iucs.ace.application.Dto.Sessions;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Admission;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// Booking, moving and cancelling a free demo class inside WhatsApp. The booking is always found
    /// by the sender's own number and a time is always checked again, so a button id is never trusted.
    /// </summary>
    public partial class WhatsAppBotService
    {
        private const string DemoStart = "demo";
        private const string DemoDetails = "demo:details";
        private const string DemoChange = "demo:change";
        private const string DemoDays = "demo:days";
        internal const string DemoCall = "demo:call";
        private const string DemoCancel = "demo:cancel";
        private const string DemoCancelYes = "demo:cancel:";
        private const string DemoDayPrefix = "demo:day:";
        private const string DemoTimePrefix = "demo:time:";
        private const string DayIdFormat = "yyyy-MM-dd";
        private const string TimeIdFormat = "yyyy-MM-ddTHH:mm";

        /// <summary>The furthest ahead a demo can be booked, as on the website.</summary>
        private const int DemoDaysAhead = 30;

        private static readonly WhatsAppOption BookDemoOption = new(DemoStart, "Book a free demo");
        private static readonly WhatsAppOption CallInsteadOption = new(DemoCall, "Call me instead");

        /// <summary>The same tap is already being handled by another request; nothing is saved or sent.</summary>
        private static readonly Turn Ignored = new(new WhatsAppReply("", []), "", false);

        private sealed record UpcomingDemo(
            Guid Id, Guid SessionId, string ChildName, Guid? DepartmentId, string? Department, Guid TeacherProfileId, DateTime StartAtUtc, ConversionStatus Stage)
        {
            public bool Started => StartAtUtc <= DateTime.UtcNow;

            /// <summary>Past the first stage (a payment link was sent, say) only the team can change it.</summary>
            public bool WithTeam => Stage != ConversionStatus.DemoScheduled;

            public bool Fixed => Started || WithTeam;
        }

        private static bool IsDemoChoice(string? choice) =>
            choice == DemoStart || choice?.StartsWith(DemoStart + ":", StringComparison.Ordinal) == true;

        private async Task<Turn> DemoTurnAsync(WhatsAppInbound message, WhatsAppInterestForm? form, CancellationToken cancellationToken)
        {
            var choice = message.ChoiceId!;
            if (choice.StartsWith(DemoTimePrefix, StringComparison.Ordinal)) return await PickTimeAsync(message, form, cancellationToken);

            if (choice == DemoCall)
            {
                await OpenFormAsync(form, message.From, WhatsAppInterestStep.CallTime, cancellationToken);
                return new Turn(AskCallTime(), "Asked for a call instead of choosing a demo time", false) { DemoId = (await UpcomingDemoAsync(message.From, cancellationToken))?.Id };
            }

            var demo = await UpcomingDemoAsync(message.From, cancellationToken);
            if (demo is not null && (demo.Fixed || choice is DemoStart or DemoDetails))
                return new Turn(await DetailsAsync(message.From, demo, BookedHeading, cancellationToken), "Looked at their demo class", false) { DemoId = demo.Id };

            if (demo is null && (choice is DemoDetails or DemoChange || choice.StartsWith(DemoCancel, StringComparison.Ordinal)))
            {
                return new Turn(new WhatsAppReply("You have no upcoming demo class. Would you like to book one?", [BookDemoOption, .. await MenuAsync(cancellationToken)]),
                    "Asked about a demo, but none is booked", false);
            }

            if (demo is not null && choice == DemoCancelYes + demo.Id.ToString("N"))
            {
                try
                {
                    // Only the class: marking the booking Not interested would make the lead Lost, and nobody would call back.
                    await _sessions.CancelAsync(demo.SessionId, new CancelSessionRequest { Reason = "Parent cancelled on WhatsApp" }, cancellationToken);
                }
                catch (DomainValidationException)
                {
                    // The class was already cancelled by staff or a second tap: the same result.
                }

                return new Turn(new WhatsAppReply("Your demo class is cancelled. You can book another one any time.", [BookDemoOption, .. await MenuAsync(cancellationToken)]),
                    $"DEMO CANCELLED: {When(demo.StartAtUtc)}", false) { DemoId = demo.Id };
            }

            if (demo is not null && choice.StartsWith(DemoCancel, StringComparison.Ordinal))
            {
                return new Turn(new WhatsAppReply($"Do you want to cancel the demo class on {When(demo.StartAtUtc)}?",
                        [new(DemoCancelYes + demo.Id.ToString("N"), "Yes, cancel it"), new(DemoDetails, "No, keep it")]),
                    "Asked to cancel the demo", false) { DemoId = demo.Id };
            }

            // A new booking needs the answers first, even when an old day list is tapped.
            var lead = await KnownLeadAsync(message.From, cancellationToken);
            if (demo is null && (choice == DemoStart || lead?.ChildName is null))
                return new Turn(await AskNameAsync(form, message.From, cancellationToken), "Chose Book a free demo", false);

            var department = demo is not null ? demo.DepartmentId : await DepartmentAsync(lead!.Interest, cancellationToken);
            if (!choice.StartsWith(DemoDayPrefix, StringComparison.Ordinal))
                return await AskDayAsync(form, message.From, department, choice == DemoChange ? "Asked to change the demo time" : "Asked for another demo day", "", cancellationToken) with { DemoId = demo?.Id };

            var slots = DateOnly.TryParseExact(choice[DemoDayPrefix.Length..], DayIdFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? await FreeSlotsAsync(day, department, cancellationToken)
                : [];
            if (slots.Count == 0)
                return await AskDayAsync(form, message.From, department, "Chose a demo day that is full", "Sorry, that day is no longer free.\n\n", cancellationToken) with { DemoId = demo?.Id };

            await OpenFormAsync(form, message.From, WhatsAppInterestStep.DemoTime, cancellationToken);
            var shown = slots.Count <= 8 ? slots : Enumerable.Range(0, 8).Select(i => slots[i * (slots.Count - 1) / 7]).ToList();
            var times = shown.Select(s => new WhatsAppOption(DemoTimePrefix + s.StartAtUtc.ToString(TimeIdFormat, CultureInfo.InvariantCulture), Time(s.StartAtUtc)));
            return new Turn(new WhatsAppReply($"Which time suits you on {Day(day)}?", [.. times, new(DemoDays, "Another day"), CallInsteadOption], "Choose a time"),
                $"Chose demo day {Day(day)}", false) { DemoId = demo?.Id };
        }

        /// <summary>
        /// Books the chosen time, or moves the demo there. Only one request can take the form from
        /// "choosing" to Done, so a double tap or a redelivery during the booking never books twice.
        /// </summary>
        private async Task<Turn> PickTimeAsync(WhatsAppInbound message, WhatsAppInterestForm? form, CancellationToken cancellationToken)
        {
            var tail = PhoneTail(message.From);
            var now = DateTime.UtcNow;
            var claimed = await _unitOfWork.Repository<WhatsAppInterestForm>().ExecuteUpdateAsync(
                f => f.PhoneTail == tail && (f.Step == WhatsAppInterestStep.DemoDay || f.Step == WhatsAppInterestStep.DemoTime),
                s => s.SetProperty(f => f.Step, WhatsAppInterestStep.Done).SetProperty(f => f.LastReplyAtUtc, now), cancellationToken) == 1;

            if (!claimed)
            {
                if (form?.Step is WhatsAppInterestStep.DemoDay or WhatsAppInterestStep.DemoTime) return Ignored;
                if (await UpcomingDemoAsync(message.From, cancellationToken) is { } booked)
                    return new Turn(await DetailsAsync(message.From, booked, BookedHeading, cancellationToken), "Looked at their demo class", false) { DemoId = booked.Id };
                // Another tap finished the form a moment ago and is still booking.
                if (form is { Step: WhatsAppInterestStep.Done } && form.LastReplyAtUtc > now.AddMinutes(-1)) return Ignored;
                return await DemoTurnAsync(message with { ChoiceId = DemoDays }, form, cancellationToken);
            }

            form!.Step = WhatsAppInterestStep.Done;
            var processed = _unitOfWork.Repository<WhatsAppInboundMessage>();
            try
            {
                // Saved before the booking, so the same message delivered again meanwhile is ignored.
                await processed.AddAsync(new WhatsAppInboundMessage { MessageId = message.MessageId }, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                return await BookTimeAsync(message, form, cancellationToken) with { Recorded = true };
            }
            catch
            {
                // Something broke, not a refusal: let the redelivered message try again.
                await processed.ExecuteHardDeleteAsync(m => m.MessageId == message.MessageId, CancellationToken.None);
                await SetStepAsync(tail, WhatsAppInterestStep.DemoTime);
                throw;
            }
        }

        private async Task<Turn> BookTimeAsync(WhatsAppInbound message, WhatsAppInterestForm form, CancellationToken cancellationToken)
        {
            var demo = await UpcomingDemoAsync(message.From, cancellationToken);
            var lead = await KnownLeadAsync(message.From, cancellationToken);
            if (demo is null && lead?.ChildName is null)
                return new Turn(await AskNameAsync(form, message.From, cancellationToken), "Chose Book a free demo", false);

            var department = demo is not null ? demo.DepartmentId : await DepartmentAsync(lead!.Interest, cancellationToken);
            var known = DateTime.TryParseExact(message.ChoiceId![DemoTimePrefix.Length..], TimeIdFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start);
            if (demo is not null && (demo.Fixed || demo.StartAtUtc == start))
                return new Turn(await DetailsAsync(message.From, demo, BookedHeading, cancellationToken), "Looked at their demo class", false) { DemoId = demo.Id };

            var slot = known
                ? (await FreeSlotsAsync(IstTime.DateOf(start), department, cancellationToken)).FirstOrDefault(s => s.StartAtUtc == start)
                : null;
            if (slot is not null)
            {
                try
                {
                    if (demo is not null)
                    {
                        if (await MoveAsync(demo, slot, cancellationToken))
                        {
                            return new Turn(await DetailsAsync(message.From, demo with { StartAtUtc = start }, "Your demo class has been moved. ✅", cancellationToken),
                                $"DEMO MOVED: from {When(demo.StartAtUtc)} to {When(start)}", false) { DemoId = demo.Id };
                        }
                    }
                    else
                    {
                        var booking = await _demos.CreateAsync(new CreateDemoBookingRequest
                        {
                            LeadId = lead!.Id,
                            ParentName = lead.Name,
                            ParentEmail = await ParentEmailAsync(message.From, lead.Email, cancellationToken),
                            ParentPhone = "+" + Digits(message.From),
                            ChildName = lead.ChildName!,
                            ChildAge = AgeInYears(lead.ChildAge),
                            DepartmentId = department,
                            ScheduledStartAtUtc = slot.StartAtUtc,
                            ScheduledEndAtUtc = slot.EndAtUtc,
                            SkipParentEmail = true,
                        }, cancellationToken);
                        var made = new UpcomingDemo(booking.Id, booking.ClassSessionId ?? Guid.Empty, booking.ChildName, booking.DepartmentId, booking.DepartmentName, booking.TeacherProfileId ?? Guid.Empty, start, booking.ConversionStatus);
                        return new Turn(await DetailsAsync(message.From, made, BookedHeading, cancellationToken),
                            $"DEMO BOOKED: {When(start)} for {booking.ChildName}", false) { DemoId = booking.Id };
                    }
                }
                catch (DomainValidationException)
                {
                    // Someone else took the last teacher between the check and the booking.
                }
            }

            await SetStepAsync(form.PhoneTail, WhatsAppInterestStep.DemoDay);
            return await AskDayAsync(form, message.From, department, "Chose a demo time that was just taken", "Sorry, that time is no longer free.\n\n", cancellationToken) with { DemoId = demo?.Id };
        }

        /// <summary>Keeps the teacher when possible, otherwise takes the first other one who is free then.</summary>
        private async Task<bool> MoveAsync(UpcomingDemo demo, AvailableDemoSlotDto slot, CancellationToken cancellationToken)
        {
            var teachers = await _unitOfWork.Repository<TeacherProfile>().Query()
                .Where(t => t.User.Status == UserStatus.Active && (demo.DepartmentId == null || t.DepartmentId == demo.DepartmentId))
                .OrderBy(t => t.Id == demo.TeacherProfileId ? 0 : 1)
                .Select(t => t.Id).ToListAsync(cancellationToken);
            var works = await TeacherHours.LoadAsync(_unitOfWork, cancellationToken);
            foreach (var teacher in teachers.Where(t => works(t, slot.StartAtUtc, slot.EndAtUtc)))
            {
                try
                {
                    await _demos.RescheduleAsync(demo.Id, new RescheduleSessionRequest
                    {
                        ScheduledStartAtUtc = slot.StartAtUtc,
                        ScheduledEndAtUtc = slot.EndAtUtc,
                        TeacherProfileId = teacher,
                        SkipParentEmail = true,
                    }, cancellationToken);
                    return true;
                }
                catch (DomainValidationException)
                {
                    // Busy or on leave: nothing was changed, try the next teacher.
                }
            }

            return false;
        }

        // ---------------------------------------------------------------- questions

        private async Task<WhatsAppReply> AskNameAsync(WhatsAppInterestForm? form, string from, CancellationToken cancellationToken)
        {
            await OpenFormAsync(form, from, WhatsAppInterestStep.Name, cancellationToken);
            return new WhatsAppReply("Wonderful! 🌟 Just a few quick questions.\n\nWhat is your name?", []);
        }

        private static WhatsAppReply AskCallTime() =>
            new("When is a good time for our counsellor to call you?", CallTimes.Select(t => new WhatsAppOption(t.Key, t.Value)).ToList());

        /// <summary>The next days with a free time, or the call question when there are none.</summary>
        private async Task<Turn> AskDayAsync(
            WhatsAppInterestForm? form, string from, Guid? departmentId, string note, string apology, CancellationToken cancellationToken, Action<Lead>? apply = null)
        {
            var days = new List<DateOnly>();
            for (var i = 0; i <= DemoDaysAhead && days.Count < 5; i++)
            {
                var day = IstTime.Today.AddDays(i);
                if ((await FreeSlotsAsync(day, departmentId, cancellationToken)).Count > 0) days.Add(day);
            }

            if (days.Count == 0)
            {
                await OpenFormAsync(form, from, WhatsAppInterestStep.CallTime, cancellationToken);
                return new Turn(AskCallTime(), note + " (no free demo time)", false, apply);
            }

            await OpenFormAsync(form, from, WhatsAppInterestStep.DemoDay, cancellationToken);
            var options = days.Select(d => new WhatsAppOption(DemoDayPrefix + d.ToString(DayIdFormat, CultureInfo.InvariantCulture), Day(d)));
            return new Turn(new WhatsAppReply(apology + "Which day suits you for a free demo class? All times are India time.", [.. options, CallInsteadOption], "Choose a day"),
                note, false, apply);
        }

        private const string BookedHeading = "Congratulations! 🎉 Your free demo class is booked.";

        private async Task<WhatsAppReply> DetailsAsync(string from, UpcomingDemo demo, string heading, CancellationToken cancellationToken)
        {
            var course = (await KnownLeadAsync(from, cancellationToken, demo.Id))?.Interest;
            if (course is null or NotSure) course = demo.Department;
            // Read by booking: a moved demo has a new class. No link until the office has added one.
            var hasLink = await _unitOfWork.Repository<DemoBooking>()
                .ExistsAsync(b => b.Id == demo.Id && b.ClassSession!.MeetingLink != null, cancellationToken);
            var link = hasLink
                ? $"Join here: {await _demos.GetJoinLinkAsync(demo.Id, cancellationToken)}"
                : "Our team will send you the class link before the class.";
            var who = course is null ? demo.ChildName : $"{demo.ChildName}: {course}";
            WhatsAppOption[] change = demo.Started ? []
                : demo.WithTeam ? [CallInsteadOption]
                : [new(DemoChange, "Change time"), new(DemoCancel, "Cancel demo")];
            var help = demo is { WithTeam: true, Started: false } ? "\n\nIf you need to change it, our team will help you." : "";
            return new WhatsAppReply($"{heading}\n\n{who}\n{When(demo.StartAtUtc)} (India time)\n\n{link}{help}", [.. change, .. await MenuAsync(cancellationToken)]);
        }

        /// <summary>The menu button, only while the menu bot is on to answer it.</summary>
        private async Task<WhatsAppOption[]> MenuAsync(CancellationToken cancellationToken) =>
            await IsEnabledAsync(cancellationToken) ? [MenuOption] : [];

        // ---------------------------------------------------------------- lookups

        private async Task<UpcomingDemo?> UpcomingDemoAsync(string from, CancellationToken cancellationToken)
        {
            var pattern = LeadService.PhonePattern(PhoneTail(from));
            var now = DateTime.UtcNow;
            var found = await _unitOfWork.Repository<DemoBooking>().Query()
                .Where(b => b.ParentPhone != null && EF.Functions.Like(b.ParentPhone, pattern)
                    && b.ConversionStatus != ConversionStatus.NotInterested && b.ClassSession != null && b.ClassSession.ScheduledEndAtUtc > now
                    && (b.ClassSession.Status == SessionStatus.Scheduled || b.ClassSession.Status == SessionStatus.CarriedForward || b.ClassSession.Status == SessionStatus.InProgress))
                .OrderBy(b => b.ClassSession!.ScheduledStartAtUtc)
                .Select(b => new
                {
                    b.ParentPhone, b.Id, SessionId = b.ClassSession!.Id, b.ChildName, b.DepartmentId, Department = b.Department == null ? null : b.Department.Name,
                    b.ClassSession!.TeacherProfileId, b.ClassSession.ScheduledStartAtUtc, b.ConversionStatus,
                })
                .ToListAsync(cancellationToken);
            return found.Where(b => IsSameNumber(b.ParentPhone!, from))
                .Select(b => new UpcomingDemo(b.Id, b.SessionId, b.ChildName, b.DepartmentId, b.Department, b.TeacherProfileId, b.ScheduledStartAtUtc, b.ConversionStatus))
                .FirstOrDefault();
        }

        private async Task<Lead?> KnownLeadAsync(string from, CancellationToken cancellationToken, Guid? demoId = null)
        {
            var id = await FindLeadIdAsync(from, demoId, cancellationToken);
            return id is null ? null : await _unitOfWork.Repository<Lead>().Query().FirstOrDefaultAsync(l => l.Id == id, cancellationToken);
        }

        /// <summary>The email of this family's one parent account, so enrolment finds it; otherwise the lead's own, when usable.</summary>
        private async Task<string?> ParentEmailAsync(string from, string? leadEmail, CancellationToken cancellationToken)
        {
            var pattern = LeadService.PhonePattern(PhoneTail(from));
            var parents = (await _unitOfWork.Repository<User>().Query()
                    .Where(u => u.Role == UserRole.Student && u.Phone != null && EF.Functions.Like(u.Phone, pattern))
                    .Select(u => new { u.Phone, u.Email }).ToListAsync(cancellationToken))
                .Where(u => IsSameNumber(u.Phone!, from)).ToList();
            var email = parents.Count == 1 ? parents[0].Email : ParentLogin.IsDeliverable(leadEmail) ? leadEmail!.Trim() : null;
            return new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(email) ? email : null;
        }

        /// <summary>
        /// The stored number is the sender's. Two countries can share the last ten digits, so a stored
        /// number whose country is known must match in full.
        /// </summary>
        private static bool IsSameNumber(string stored, string from) =>
            PhoneTail(stored) == PhoneTail(from) && (WhatsAppCampaignService.NormalisePhone(stored) is not { } full || full == Digits(from));

        /// <summary>True when this lead already stands for a different child: one with a demo booking, or enrolled.</summary>
        private async Task<bool> IsForAnotherChildAsync(Lead lead, string child, CancellationToken cancellationToken)
        {
            var demoChild = lead.DemoBookingId is null ? null : await _unitOfWork.Repository<DemoBooking>().Query()
                .Where(b => b.Id == lead.DemoBookingId).Select(b => b.ChildName).FirstOrDefaultAsync(cancellationToken);
            return (demoChild is not null || lead.Status == LeadStatus.Enrolled) && !LeadDemoLink.SameChild(demoChild ?? lead.ChildName, child);
        }

        /// <summary>Free times on an Indian day; none on a holiday.</summary>
        private async Task<IReadOnlyList<AvailableDemoSlotDto>> FreeSlotsAsync(DateOnly day, Guid? departmentId, CancellationToken cancellationToken) =>
            await _unitOfWork.Repository<Holiday>().ExistsAsync(h => h.Date == day, cancellationToken)
                ? []
                : await _store.ListAvailableDemoSlotsAsync(day, departmentId, cancellationToken);

        /// <summary>The course's department when only one has that course and it has a teacher; otherwise null, meaning any teacher.</summary>
        private async Task<Guid?> DepartmentAsync(string? course, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(course)) return null;
            var name = course.Trim().ToLower();
            name = OfferedCourses.FirstOrDefault(c => c.Name.ToLower() == name).Category?.ToLower() ?? name;
            var ids = await _unitOfWork.Repository<CourseCategory>().Query()
                .Where(c => c.Name.ToLower() == name).Select(c => c.DepartmentId).Distinct().ToListAsync(cancellationToken);
            if (ids.Count != 1) return null;
            var id = ids[0];
            return await _unitOfWork.Repository<TeacherProfile>().ExistsAsync(t => t.DepartmentId == id && t.User.Status == UserStatus.Active, cancellationToken) ? id : null;
        }

        private async Task OpenFormAsync(WhatsAppInterestForm? form, string from, WhatsAppInterestStep step, CancellationToken cancellationToken)
        {
            if (form is null)
            {
                form = new WhatsAppInterestForm { PhoneTail = PhoneTail(from) };
                await _unitOfWork.Repository<WhatsAppInterestForm>().AddAsync(form, cancellationToken);
            }

            form.Step = step;
            form.LastReplyAtUtc = DateTime.UtcNow;
        }

        /// <summary>Written directly: the claim was too, so the tracked form may not see a change.</summary>
        private Task SetStepAsync(string tail, WhatsAppInterestStep step) =>
            _unitOfWork.Repository<WhatsAppInterestForm>().ExecuteUpdateAsync(f => f.PhoneTail == tail, s => s.SetProperty(f => f.Step, step), CancellationToken.None);

        /// <summary>"6 years" is 6; months, or anything outside 1 to 18, is null.</summary>
        public static int? AgeInYears(string? text)
        {
            var match = Regex.Match(text ?? "", @"([0-9]+)\s*(months?\b|m\b)?", RegexOptions.IgnoreCase);
            return match.Success && !match.Groups[2].Success && int.TryParse(match.Groups[1].Value, out var age) && age is >= 1 and <= 18 ? age : null;
        }

        private static string Day(DateOnly day) => day.ToString("ddd, d MMM", CultureInfo.InvariantCulture);

        private static string Time(DateTime utc) => utc.Add(IstTime.Offset).ToString("h:mm tt", CultureInfo.InvariantCulture);

        private static string When(DateTime utc) => $"{Day(IstTime.DateOf(utc))} at {Time(utc)}";
    }
}
