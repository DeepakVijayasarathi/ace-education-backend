namespace iucs.ace.application.Common.Interfaces
{
    /// <summary>
    /// A template as Meta lists it. Status is Meta's own word (APPROVED, PENDING, REJECTED, PAUSED...).
    /// Problem says why a campaign cannot use it. QuickReplies is empty when any button is another kind.
    /// </summary>
    public record WhatsAppTemplate(
        string Name, string Language, string Category, string Status, string? RejectedReason,
        string Body, IReadOnlyList<string> Variables, IReadOnlyList<string> QuickReplies, string? Problem);

    public record WhatsAppNewTemplate(
        string Name, string Language, string Category, string Body, IReadOnlyList<string> Examples,
        string? Footer, IReadOnlyList<string> QuickReplies);

    /// <summary>
    /// A template send that did not go through. AccountWide means the next message would fail the same
    /// way (bad token, no payment method, Meta busy), so the queue should wait instead of using people up.
    /// </summary>
    public class WhatsAppSendException(string message, bool accountWide) : Exception(message)
    {
        public bool AccountWide { get; } = accountWide;
    }

    /// <summary>
    /// How many different people Meta lets the business start a chat with in any 24 hours. Tier and Quality are Meta's
    /// own words; PerDay is null when there is no limit or Meta did not say.
    /// </summary>
    public record WhatsAppSendingLimit(string? Tier, int? PerDay, string? Quality);

    /// <summary>
    /// Message templates, which Meta approves first. Outside the 24 hours after a parent's own message, WhatsApp only
    /// delivers these, so every campaign and reminder uses them.
    /// </summary>
    public interface IWhatsAppTemplateClient
    {
        Task<IReadOnlyList<WhatsAppTemplate>> ListTemplatesAsync(CancellationToken cancellationToken = default);

        /// <summary>Sends a new template to Meta for approval.</summary>
        Task SubmitTemplateAsync(WhatsAppNewTemplate template, CancellationToken cancellationToken = default);

        /// <summary>Removes a template from the account; it can no longer be used to send messages.</summary>
        Task DeleteTemplateAsync(string name, CancellationToken cancellationToken = default);

        /// <summary>Meta's current sending limit. Never throws for Meta's sake: an unknown limit comes back empty.</summary>
        Task<WhatsAppSendingLimit> GetSendingLimitAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns the message id that delivery receipts refer to. <paramref name="buttonIds"/> come back
        /// when the matching button is tapped, first button first.
        /// </summary>
        Task<string> SendTemplateAsync(
            string toPhone, string template, string language, IReadOnlyDictionary<string, string> variables,
            IReadOnlyList<string> buttonIds, CancellationToken cancellationToken = default);
    }
}
