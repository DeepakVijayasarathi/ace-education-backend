using System.Text.RegularExpressions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.WhatsApp;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// The lead_intro_details template opens the chat with no buttons, so there's nothing to tap: this asks
    /// its own five questions one at a time once a parent replies to it (see IsIntroDetailsStartAsync), the
    /// same way the Interest form asks after a Yes tap elsewhere. TryParseIntroDetails is the fallback for
    /// someone who answers everything in one message anyway, or replies outside the window the guided
    /// sequence looks for; the raw text is always kept in Notes regardless (see RecordAsync), so nothing is
    /// lost even when neither path understands the reply.
    /// </summary>
    public partial class WhatsAppBotService
    {
        private const string IntroDetailsTemplate = "lead_intro_details";

        /// <summary>
        /// A lead_intro_details send from the last 24 hours, newer than <paramref name="after"/> - so a
        /// finished guided flow's own old form doesn't make every later message restart it; only a genuinely
        /// new send does. Null <paramref name="after"/> for "no earlier flow to compare against".
        /// </summary>
        private async Task<bool> IsIntroDetailsStartAsync(string from, DateTime? after, CancellationToken cancellationToken)
        {
            var tail = PhoneTail(from);
            var since = DateTime.UtcNow.AddHours(-24);
            return await _unitOfWork.Repository<WhatsAppCampaignMessage>().Query()
                .AnyAsync(m => m.Phone.EndsWith(tail) && m.SentAtUtc != null && m.SentAtUtc >= since
                    && (after == null || m.SentAtUtc > after) && m.Campaign.TemplateName == IntroDetailsTemplate, cancellationToken);
        }

        private static readonly WhatsAppReply AskIntroName =
            new("Wonderful! \U0001F60A Thank you for showing interest in ACE Education.\n\n1. Parent's Name:", []);
        private static readonly WhatsAppReply AskIntroChildName = new("2. Child's Name:", []);
        private static readonly WhatsAppReply AskIntroAge = new("3. Child's Exact Age:", []);
        private static readonly WhatsAppReply AskIntroDemo =
            new("Also, please let us know:\n\n4. Would you like to schedule a free demo session to experience our teaching methodology?", []);
        private static readonly WhatsAppReply AskIntroCallback =
            new("5. Would you like us to arrange a callback from our academic counsellor to explain the programs in detail?", []);

        /// <summary>The five lead_intro_details questions, one per turn. Null when the step isn't one of these.</summary>
        private static Turn? IntroDetailsTurn(WhatsAppInterestForm form, string text) => form.Step switch
        {
            WhatsAppInterestStep.IntroName when !text.Any(char.IsLetter) =>
                new Turn(new WhatsAppReply("Please type the parent's name.", []), "Was asked for the parent's name again", false),
            WhatsAppInterestStep.IntroName => Advance(form, WhatsAppInterestStep.IntroChildName, AskIntroChildName,
                $"Name: {Clip(Words(text), 100)}", lead => lead.Name = Clip(Words(text), 100)),

            WhatsAppInterestStep.IntroChildName when !text.Any(char.IsLetter) =>
                new Turn(new WhatsAppReply("Please type the child's name.", []), "Was asked for the child's name again", false),
            WhatsAppInterestStep.IntroChildName => Advance(form, WhatsAppInterestStep.IntroAge, AskIntroAge,
                $"Child's name: {Clip(Words(text), 100)}", lead => lead.ChildName = Clip(Words(text), 100)) with { Child = Clip(Words(text), 100) },

            WhatsAppInterestStep.IntroAge when text.Length == 0 =>
                new Turn(new WhatsAppReply("Please type the child's exact age.", []), "Was asked for the child's age again", false),
            WhatsAppInterestStep.IntroAge => Advance(form, WhatsAppInterestStep.IntroDemo, AskIntroDemo,
                $"Child's age: {Clip(text, 30)}", lead => lead.ChildAge = Clip(text, 30)),

            WhatsAppInterestStep.IntroDemo => Advance(form, WhatsAppInterestStep.IntroCallback, AskIntroCallback,
                IsYes(text) == true ? "Wants a free demo session" : "Does not want a demo session right now",
                IsYes(text) == true ? lead => lead.Interest ??= "Demo" : null),

            WhatsAppInterestStep.IntroCallback => Done(form,
                new WhatsAppReply("Thank you! \U0001F4DA We have your details. Our team will be in touch soon. - ACE Education", []),
                IsYes(text) == true ? "Wants a callback from the academic counsellor" : "Does not want a callback right now",
                request: IsYes(text) == true),

            _ => null,
        };

        private static Turn Advance(WhatsAppInterestForm form, WhatsAppInterestStep next, WhatsAppReply reply, string note, Action<Lead>? apply)
        {
            form.Step = next;
            return new Turn(reply, note, false, apply);
        }

        private static Turn Done(WhatsAppInterestForm form, WhatsAppReply reply, string note, bool request)
        {
            form.Step = WhatsAppInterestStep.Done;
            return new Turn(reply, note, request);
        }

        private static string Words(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));


        /// <summary>A line starting with 1-5 followed by . ) : or -, the same markers the template itself uses.</summary>
        private static readonly Regex IntroAnswerMarker = new(@"(?<![0-9])([1-5])[.\):-]\s*", RegexOptions.Compiled);

        private static readonly Regex YesLike = new(@"^\s*(yes|yeah|yep|yup|sure|ok(ay)?|interested)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NoLike = new(@"^\s*(no|nope|not( now| interested)?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Apply writes what was understood onto the lead; RequestsCallback also means "ask staff to follow up now" (see RecordAsync's own request flag). Null when the text has too little numbered structure to be worth acting on.</summary>
        private static (Action<Lead> Apply, bool RequestsCallback)? TryParseIntroDetails(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var markers = IntroAnswerMarker.Matches(text);
            if (markers.Count < 2) return null;

            var answers = new Dictionary<int, string>();
            for (var i = 0; i < markers.Count; i++)
            {
                var start = markers[i].Index + markers[i].Length;
                var end = i + 1 < markers.Count ? markers[i + 1].Index : text.Length;
                var num = int.Parse(markers[i].Groups[1].Value);
                var value = text[start..end].Trim();
                if (value.Length > 0 && !answers.ContainsKey(num)) answers[num] = value;
            }

            var name = answers.GetValueOrDefault(1);
            var childName = answers.GetValueOrDefault(2);
            var childAge = answers.GetValueOrDefault(3);
            var wantsDemo = answers.TryGetValue(4, out var demo) ? IsYes(demo) : null;
            var wantsCallback = answers.TryGetValue(5, out var callback) ? IsYes(callback) : null;

            // Need at least a name to say with confidence this is really an answer to the form, not coincidence.
            if (!(name?.Any(char.IsLetter) ?? false) && !(childName?.Any(char.IsLetter) ?? false)) return null;

            void Apply(Lead lead)
            {
                if (name?.Any(char.IsLetter) ?? false) lead.Name = Clip(string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 100);
                if (childName?.Any(char.IsLetter) ?? false) lead.ChildName = Clip(string.Join(' ', childName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 100);
                if (!string.IsNullOrWhiteSpace(childAge)) lead.ChildAge = Clip(childAge, 30);
                if (wantsDemo == true) lead.Interest ??= "Demo";
            }

            return (Apply, wantsCallback == true);
        }

        private static bool? IsYes(string answer) =>
            YesLike.IsMatch(answer) ? true : NoLike.IsMatch(answer) ? false : null;
    }
}
