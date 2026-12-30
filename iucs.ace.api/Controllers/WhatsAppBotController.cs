using System.Text.Json;
using iucs.ace.api.Auth;
using iucs.ace.api.Services;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.WhatsApp;
using iucs.ace.application.Services;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace iucs.ace.api.Controllers
{
    /// <summary>
    /// WhatsApp Cloud API webhook for the button menu bot. Meta calls GET once to verify, then POSTs
    /// every incoming message, signed with the app secret. No login: the signature is the proof.
    /// </summary>
    [ApiController]
    [Route("api/whatsapp/webhook")]
    [EnableRateLimiting("whatsapp-webhook")]
    public class WhatsAppWebhookController : ControllerBase
    {
        private readonly IWhatsAppBotService _bot;
        private readonly IWhatsAppCampaignService _campaigns;
        private readonly IWhatsAppMenuSender _sender;
        private readonly IWhatsAppChatService _chat;
        private readonly LeadOutbound _outbound;
        private readonly ILogger<WhatsAppWebhookController> _logger;

        public WhatsAppWebhookController(IWhatsAppBotService bot, IWhatsAppCampaignService campaigns, IWhatsAppMenuSender sender, IWhatsAppChatService chat, LeadOutbound outbound, ILogger<WhatsAppWebhookController> logger)
        {
            _bot = bot;
            _campaigns = campaigns;
            _sender = sender;
            _chat = chat;
            _outbound = outbound;
            _logger = logger;
        }

        [HttpGet]
        public async Task<IActionResult> Verify(
            [FromQuery(Name = "hub.mode")] string? mode,
            [FromQuery(Name = "hub.verify_token")] string? token,
            [FromQuery(Name = "hub.challenge")] string? challenge,
            CancellationToken cancellationToken)
        {
            return mode == "subscribe" && await _bot.VerifyTokenMatchesAsync(token, cancellationToken)
                ? Content(challenge ?? "", "text/plain")
                : StatusCode(StatusCodes.Status403Forbidden);
        }

        [HttpPost]
        [RequestSizeLimit(256 * 1024)]
        public async Task<IActionResult> Receive(CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await Request.Body.CopyToAsync(buffer, cancellationToken);
            var raw = buffer.ToArray();
            if (!await _bot.IsSignedAsync(raw, Request.Headers["X-Hub-Signature-256"].ToString(), cancellationToken))
                return StatusCode(StatusCodes.Status403Forbidden);

            List<WhatsAppInbound> messages;
            List<WhatsAppUnnumbered> unnumbered;
            try
            {
                messages = WhatsAppBotService.Parse(raw);
                unnumbered = WhatsAppBotService.ParseUnnumbered(raw);
            }
            catch (JsonException) { return BadRequest(); }

            // Campaign receipts and STOP count even while the menu bot is off.
            foreach (var failed in await _campaigns.ApplyReceiptsAsync(raw, cancellationToken))
            {
                _logger.LogWarning("WhatsApp could not deliver message {Id}: {Reason}", failed.MessageId, failed.Reason);
                if (await _bot.ClaimAsync("failed:" + failed.MessageId, cancellationToken))
                    await _chat.NoteAsync(failed.Phone, WhatsAppLog.NotDelivered + failed.Reason, cancellationToken);
            }

            var botOn = await _bot.IsEnabledAsync(cancellationToken);
            foreach (var hidden in unnumbered) await AskForNumberAsync(hidden, botOn, cancellationToken);

            foreach (var message in messages)
            {
                if (await _campaigns.HandleOptOutAsync(message, cancellationToken) is { } confirmation)
                {
                    // Delivered twice: answered already.
                    if (!await _bot.ClaimAsync(message.MessageId, cancellationToken)) continue;
                    await _chat.NoteAsync(message.From, "Wrote: " + message.Text!.Trim(), cancellationToken);
                    await ReplyAsync(message.From, new WhatsAppReply(confirmation, []), cancellationToken);
                    continue;
                }

                await _campaigns.NoteInterestAsync(message, cancellationToken);
                // The details form after a campaign works on its own; everything else needs the menu bot.
                // Without it the message is still saved: this number has no phone, so ACE is the only place to read it.
                WhatsAppOutcome? outcome;
                using (await WhatsAppPhoneGate.EnterAsync(message.From, cancellationToken))
                {
                    var quiet = !botOn && !await _bot.IsInterestReplyAsync(message, cancellationToken);
                    outcome = await _bot.HandleAsync(message, quiet, cancellationToken);
                }
                if (outcome is null) continue;

                if (outcome.Alert) _outbound.NewLead(outcome.Lead);
                else _outbound.Changed(outcome.Lead);

                if (outcome.Reply != WhatsAppBotService.NoReply) await ReplyAsync(outcome.To, outcome.Reply, cancellationToken);
            }

            return Ok();
        }

        /// <summary>Asks for the phone number, at most once an hour; ACE knows parents only by their number.</summary>
        private async Task AskForNumberAsync(WhatsAppUnnumbered message, bool botOn, CancellationToken cancellationToken)
        {
            if (!botOn)
            {
                _logger.LogWarning("A WhatsApp message came without a phone number while the bot is off, so nobody was asked for it");
                return;
            }

            if (!await _bot.ClaimAsync($"ask:{message.UserId}:{DateTime.UtcNow:yyyyMMddHH}", cancellationToken)) return;
            try
            {
                await _sender.RequestPhoneAsync(message.UserId, "Welcome to ACE Education (I)! Please share your phone number with the button below, so we can help you.", cancellationToken);
            }
            catch (Exception ex) when (ex is DomainValidationException or HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "A WhatsApp sender without a phone number could not be asked for it");
            }
        }

        private async Task ReplyAsync(string to, WhatsAppReply reply, CancellationToken cancellationToken)
        {
            try
            {
                await _sender.SendReplyAsync(to, reply, cancellationToken);
            }
            catch (Exception ex) when (ex is DomainValidationException or HttpRequestException or TaskCanceledException)
            {
                // What the parent chose is already saved; a redelivery would be ignored anyway.
                _logger.LogWarning(ex, "WhatsApp reply could not be sent");
                if (!cancellationToken.IsCancellationRequested)
                    await _chat.NoteAsync(to, WhatsAppLog.NotDelivered + (ex is DomainValidationException ? ex.Message : "WhatsApp did not answer."), cancellationToken);
            }
        }
    }

    /// <summary>Admin screen for the bot: webhook settings and menu answers. Secrets are write-only.</summary>
    [ApiController]
    [Route("api/whatsapp/bot")]
    public class WhatsAppBotController : ControllerBase
    {
        private readonly IWhatsAppBotService _bot;

        public WhatsAppBotController(IWhatsAppBotService bot) => _bot = bot;

        [HttpGet]
        [HasPermission(PermissionModule.Settings, PermissionAction.View)]
        public async Task<ActionResult<WhatsAppBotSettingsDto>> Get(CancellationToken cancellationToken) =>
            Ok(await _bot.GetSettingsAsync(cancellationToken));

        [HttpPut("settings")]
        [HasPermission(PermissionModule.Settings, PermissionAction.Edit)]
        public async Task<ActionResult<WhatsAppBotSettingsDto>> SaveSettings(SaveWhatsAppBotSettingsRequest request, CancellationToken cancellationToken) =>
            Ok(await _bot.SaveSettingsAsync(request, cancellationToken));

        [HttpPut("answers/{key}")]
        [HasPermission(PermissionModule.Settings, PermissionAction.Edit)]
        public async Task<ActionResult<WhatsAppBotSettingsDto>> SaveAnswer(string key, SaveWhatsAppMenuAnswerRequest request, CancellationToken cancellationToken) =>
            Ok(await _bot.SaveAnswerAsync(key, request, cancellationToken));
    }
}
