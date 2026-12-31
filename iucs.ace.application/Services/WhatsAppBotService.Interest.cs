using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using iucs.ace.application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// The short form after someone taps Yes on a campaign: name, child's name and age, course, then a
    /// demo time (see WhatsAppBotService.Demo.cs) or a call time.
    /// Every answer is saved on the lead at once, so a half-finished form is still useful.
    /// </summary>
    public partial class WhatsAppBotService
    {
        /// <summary>Button ids the campaign puts on its template's first and second buttons.</summary>
        public const string InterestYes = "interest:yes";
        public const string InterestNo = "interest:no";

        private const string CoursePrefix = "course:";
        private const string NotSure = "Not sure yet";

        /// <summary>The courses offered on WhatsApp, in order. Category finds the teachers for a demo.</summary>
        private static readonly (string Name, string Category)[] OfferedCourses =
        [
            ("Junior Readers", "Phonics"),
            ("Phonics", "Phonics"),
            ("Grammar Level 1", "Grammar"),
            ("Grammar Level 2", "Grammar"),
            ("Public Speaking", "Public Speaking"),
            ("Creative Writing", "Creative Writing"),
            ("Maths", "Maths"),
        ];

        /// <summary>WhatsApp only allows free replies for 24 hours after the parent's last message.</summary>
        private static readonly TimeSpan FormLife = TimeSpan.FromHours(24);

        private sealed record Turn(WhatsAppReply Reply, string Note, bool Request, Action<Lead>? Apply = null)
        {
            /// <summary>The message id is already saved.</summary>
            public bool Recorded { get; init; }

            /// <summary>The child just named; a brother or sister gets their own lead.</summary>
            public string? Child { get; init; }

            /// <summary>The demo this is about; the note goes on that child's lead.</summary>
            public Guid? DemoId { get; init; }
        }

        /// <summary>True when the message belongs to the form, which works even while the menu bot is off.</summary>
        public async Task<bool> IsInterestReplyAsync(WhatsAppInbound message, CancellationToken cancellationToken = default)
        {
            if (message.ChoiceId is InterestYes or InterestNo || IsDemoChoice(message.ChoiceId)) return true;
            if (!IsMenuRequest(message) && await HasOpenFormAsync(message.From, cancellationToken)) return true;
            return !IsMenuRequest(message) && await IsIntroDetailsStartAsync(message.From, null, cancellationToken);
        }

        /// <summary>The form has asked something and still waits for the answer.</summary>
        private Task<bool> HasOpenFormAsync(string from, CancellationToken cancellationToken)
        {
            var tail = PhoneTail(from);
            var since = DateTime.UtcNow - FormLife;
            return _unitOfWork.Repository<WhatsAppInterestForm>()
                .ExistsAsync(f => f.PhoneTail == tail && f.Step != WhatsAppInterestStep.Done && f.LastReplyAtUtc >= since, cancellationToken);
        }

        /// <summary>The next question, or null when this message is not part of the form.</summary>
        private async Task<Turn?> InterestTurnAsync(WhatsAppInbound message, CancellationToken cancellationToken)
        {
            var forms = _unitOfWork.Repository<WhatsAppInterestForm>();
            var tail = PhoneTail(message.From);
            var now = DateTime.UtcNow;
            var form = await forms.FirstOrDefaultAsync(f => f.PhoneTail == tail, cancellationToken);

            if (message.ChoiceId == InterestNo)
            {
                if (form is not null) form.Step = WhatsAppInterestStep.Done;
                return new Turn(new WhatsAppReply("No problem, thank you for telling us. Message us any time if you change your mind.", []),
                    "Tapped No on a campaign", false);
            }

            if (message.ChoiceId == InterestYes)
            {
                var campaign = message.ContextId is null ? null : await _unitOfWork.Repository<WhatsAppCampaignMessage>().Query()
                    .Where(m => m.ProviderMessageId == message.ContextId).Select(m => m.Campaign.Name).FirstOrDefaultAsync(cancellationToken);
                var booked = await UpcomingDemoAsync(message.From, cancellationToken);
                if (booked is not null && form is not null) form.Step = WhatsAppInterestStep.Done;
                return new Turn(booked is null
                        ? await AskNameAsync(form, message.From, cancellationToken)
                        : await DetailsAsync(message.From, booked, BookedHeading, cancellationToken),
                    message.ContextId is null ? "INTERESTED: replied Interested"
                        : campaign is null ? "INTERESTED: tapped Yes on a campaign" : $"INTERESTED: tapped Yes on \"{campaign}\"", false,
                    lead => lead.Campaign ??= campaign is null ? null : Clip(campaign, 150)) { DemoId = booked?.Id };
            }

            if (IsDemoChoice(message.ChoiceId)) return await DemoTurnAsync(message, form, cancellationToken);

            // A finished form (Step == Done) from an earlier conversation must not block a fresh intro-details
            // send from starting its own guided flow - only "mid-form" (any other step) should.
            if (form?.Step is null or WhatsAppInterestStep.Done && await IsIntroDetailsStartAsync(message.From, form?.LastReplyAtUtc, cancellationToken))
            {
                if (form is null) await forms.AddAsync(new WhatsAppInterestForm { PhoneTail = tail, Step = WhatsAppInterestStep.IntroName, LastReplyAtUtc = now }, cancellationToken);
                else { form.Step = WhatsAppInterestStep.IntroName; form.LastReplyAtUtc = now; }
                return new Turn(AskIntroName, "Replied to the intro details message", false);
            }

            if (form is null || form.Step == WhatsAppInterestStep.Done || form.LastReplyAtUtc < now - FormLife) return null;
            if (IsMenuRequest(message))
            {
                form.Step = WhatsAppInterestStep.Done;
                return null;
            }

            form.LastReplyAtUtc = now;
            var text = message.Text?.Trim() ?? "";
            var choosingDemo = form.Step is WhatsAppInterestStep.DemoDay or WhatsAppInterestStep.DemoTime;
            var changedCourse = choosingDemo && message.ChoiceId?.StartsWith(CoursePrefix, StringComparison.Ordinal) == true;
            if (form.Step is WhatsAppInterestStep.IntroName or WhatsAppInterestStep.IntroChildName or WhatsAppInterestStep.IntroAge
                or WhatsAppInterestStep.IntroDemo or WhatsAppInterestStep.IntroCallback)
            {
                return IntroDetailsTurn(form, text) ?? throw new InvalidOperationException($"Unhandled intro details step {form.Step}.");
            }

            switch (changedCourse ? WhatsAppInterestStep.Course : form.Step)
            {
                case WhatsAppInterestStep.Name:
                {
                    if (!text.Any(char.IsLetter)) return new Turn(new WhatsAppReply("Please type your name.", []), "Was asked for their name again", false);
                    var name = Clip(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 100);
                    form.Step = WhatsAppInterestStep.ChildName;
                    return new Turn(new WhatsAppReply($"Thank you, {name}! What is your child's name?", []), $"Name: {name}", false, lead => lead.Name = name);
                }
                case WhatsAppInterestStep.ChildName:
                {
                    if (!text.Any(char.IsLetter)) return new Turn(new WhatsAppReply("Please type your child's name.", []), "Was asked for the child's name again", false);
                    var child = Clip(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 100);
                    form.Step = WhatsAppInterestStep.Age;
                    return new Turn(new WhatsAppReply($"How old is {child}?", []), $"Child's name: {child}", false, lead => lead.ChildName = child) { Child = child };
                }
                case WhatsAppInterestStep.Age:
                {
                    if (text.Length == 0) return new Turn(new WhatsAppReply("Please type your child's age, for example: 6 years.", []), "Was asked for the child's age again", false);
                    form.Step = WhatsAppInterestStep.Course;
                    var age = Clip(text, 30);
                    var options = OfferedCourses.Select(c => new WhatsAppOption(CoursePrefix + c.Name, c.Name)).ToList();
                    return new Turn(new WhatsAppReply("Which course are you interested in?", options, "Choose a course"), $"Child's age: {age}", false, lead => lead.ChildAge = age);
                }
                case WhatsAppInterestStep.Course:
                {
                    var course = message.ChoiceId?.StartsWith(CoursePrefix, StringComparison.Ordinal) == true ? message.ChoiceId[CoursePrefix.Length..] : text;
                    if (course.Length == 0) return new Turn(new WhatsAppReply("Please type the course you would like.", []), "Was asked for the course again", false);
                    if (await UpcomingDemoAsync(message.From, cancellationToken) is { } already)
                    {
                        // The team booked a demo while the parent was answering.
                        form.Step = WhatsAppInterestStep.Done;
                        return new Turn(await DetailsAsync(message.From, already, BookedHeading, cancellationToken), $"Course: {Clip(course, 200)}", false, lead => lead.Interest = Clip(course, 80));
                    }

                    return await AskDayAsync(form, message.From, await DepartmentAsync(course, cancellationToken),
                        $"Course: {Clip(course, 200)}", "", cancellationToken, lead => lead.Interest = Clip(course, 80));
                }
                case WhatsAppInterestStep.DemoDay or WhatsAppInterestStep.DemoTime:
                {
                    // Typed instead of tapped: keep what they wrote for the team and show the days again.
                    var turn = await DemoTurnAsync(message with { ChoiceId = DemoDays }, form, cancellationToken);
                    return text.Length == 0 ? turn : turn with { Note = "Wrote: " + Clip(text, 1000) };
                }
                default:
                {
                    var time = CallTimes.GetValueOrDefault(message.ChoiceId ?? "", text);
                    if (time.Length == 0) time = "Any time";
                    form.Step = WhatsAppInterestStep.Done;
                    return new Turn(new WhatsAppReply("Thank you! 📚 We have your details. Our team will call you soon.", []),
                        $"CALLBACK REQUESTED: {Clip(time, 200)}", true) { DemoId = (await UpcomingDemoAsync(message.From, cancellationToken))?.Id };
                }
            }
        }

        /// <summary>Typing "menu", or tapping an older menu button, leaves the form.</summary>
        private static bool IsMenuRequest(WhatsAppInbound message) => message.ChoiceId is { } choice
            ? !choice.StartsWith(CoursePrefix, StringComparison.Ordinal) && !CallTimes.ContainsKey(choice)
            : string.Equals(message.Text?.Trim(), "menu", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// What a template button's own words mean. They win over the payload, which goes by position:
        /// the second button is not always No ("Book Demo", "Call Me", "Not Interested").
        /// </summary>
        private static string? ChoiceForLabel(string? label) => Plain(label) switch
        {
            "BOOK DEMO" or "BOOK A DEMO" or "BOOK A FREE DEMO" or "YES" or "YES, TELL ME MORE" or "YES, I'M INTERESTED" or "I'M INTERESTED" or "INTERESTED" => InterestYes,
            "CALL ME" or "CALL ME INSTEAD" => DemoCall,
            "NOT INTERESTED" or "NOT NOW" or "NO" or "NO THANKS" or "NO, THANKS" or "NO THANK YOU" or "NO, THANK YOU" or "MAYBE LATER" => InterestNo,
            _ => null,
        };

        /// <summary>The whole message is "Interested" or "I'm interested", typed or from a plain template button.</summary>
        private static bool SaysInterested(string? text) =>
            Plain(text) is "INTERESTED" or "I'M INTERESTED" or "I AM INTERESTED" or "YES, I'M INTERESTED" or "YES I'M INTERESTED" or "YES, I AM INTERESTED" or "YES I AM INTERESTED";

        private static string? Plain(string? text) => text?.Trim().TrimEnd('.', '!').Replace('’', '\'').ToUpperInvariant();

        private static string PhoneTail(string from)
        {
            var digits = Digits(from);
            return digits.Length > 10 ? digits[^10..] : digits;
        }
    }
}
