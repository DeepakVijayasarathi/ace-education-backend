using System.Globalization;
using System.Text.RegularExpressions;
using iucs.ace.domain.Entities.Marketing;

namespace iucs.ace.application.Services
{
    /// <summary>
    /// Rule-based lead qualifier. Every point has a reason staff can read. No AI, no external calls.
    /// The admin "Scoring rules" screen mirrors these points.
    /// </summary>
    public static partial class LeadScorer
    {
        public sealed record Result(int Score, string Tier, IReadOnlyList<string> Reasons);

        public static Result Score(Lead lead)
        {
            var score = 0;
            var reasons = new List<string>();
            void Add(int points, string why) { score += points; reasons.Add(why); }

            if ((lead.Phone ?? "").Count(char.IsDigit) >= 10) Add(25, "Phone number given");
            if (!string.IsNullOrWhiteSpace(lead.Email)) Add(5, "Email given");

            var match = Number().Match(lead.ChildAge ?? "");
            double? age = match.Success ? double.Parse(match.Value, CultureInfo.InvariantCulture) : null;
            if (age is >= 3.5 and <= 14) Add(25, "Child is in our age range");

            if (lead.WantsCall) Add(25, "Wants a call within 24 hours");
            if (string.Equals(lead.WillInvest, "yes", StringComparison.OrdinalIgnoreCase)) Add(15, "Ready to invest in classes");
            if (Programme().IsMatch($"{lead.Interest} {lead.Message}")) Add(10, "Asked about a programme or a demo");
            if (string.Equals(lead.WillInvest, "no", StringComparison.OrdinalIgnoreCase)) Add(-20, "Not ready to invest");
            if (age is < 3 or > 16) Add(-25, "Child is outside our age range");

            score = Math.Clamp(score, 0, 100);
            return new Result(score, Tier(score), reasons);
        }

        public static string Tier(int score) => score >= 70 ? "hot" : score >= 45 ? "warm" : "cold";

        /// <summary>Hot leads are due today, warm tomorrow, cold in three days.</summary>
        public static DateOnly FollowUpFor(int score, DateOnly today) =>
            today.AddDays(Tier(score) switch { "hot" => 0, "warm" => 1, _ => 3 });

        [GeneratedRegex(@"\d+(\.\d+)?")]
        private static partial Regex Number();

        [GeneratedRegex(@"phonic|gramm|read|writ|speak|spell|math|hindi|general knowledge|demo", RegexOptions.IgnoreCase)]
        private static partial Regex Programme();
    }
}
