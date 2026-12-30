namespace iucs.ace.application.Common.Interfaces
{
    public record WhatsAppOption(string Id, string Title);

    /// <summary>
    /// A bot reply. No options sends plain text; up to three options without a ListButton send
    /// reply buttons; with a ListButton they are sent as a list (ten rows at most).
    /// </summary>
    public record WhatsAppReply(string Body, IReadOnlyList<WhatsAppOption> Options, string? ListButton = null);

    public interface IWhatsAppMenuSender
    {
        Task SendReplyAsync(string toPhone, WhatsAppReply reply, CancellationToken cancellationToken = default);

        /// <summary>
        /// Asks someone who hides their number behind a WhatsApp username to share it, with WhatsApp's own
        /// button. <paramref name="userId"/> is Meta's id for them ("IN.1234"), the only address there is.
        /// </summary>
        Task RequestPhoneAsync(string userId, string text, CancellationToken cancellationToken = default);
    }
}
