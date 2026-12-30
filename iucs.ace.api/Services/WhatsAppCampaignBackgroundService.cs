using iucs.ace.application.Services;

namespace iucs.ace.api.Services
{
    /// <summary>
    /// Queues and sends WhatsApp campaign messages away from the admin's request. The queue is the
    /// database, so a restart carries on with whatever is still waiting.
    /// </summary>
    public class WhatsAppCampaignBackgroundService : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<WhatsAppCampaignBackgroundService> _logger;

        public WhatsAppCampaignBackgroundService(IServiceScopeFactory scopeFactory, ILogger<WhatsAppCampaignBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Separate steps, so a problem while queueing one campaign never holds up sending another.
                await StepAsync((campaigns, ct) => campaigns.QueueDueAsync(DateTime.UtcNow, ct), "queued", stoppingToken);
                await StepAsync(async (campaigns, ct) =>
                {
                    // The pace is configurable (Settings → Integrations → WhatsApp → sendRatePerMinute), so it is read fresh each cycle.
                    var max = await campaigns.GetSendBatchSizeAsync(Interval, ct);
                    return await campaigns.SendQueuedAsync(DateTime.UtcNow, max, ct);
                }, "attempted", stoppingToken);

                try { await Task.Delay(Interval, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task StepAsync(Func<IWhatsAppCampaignService, CancellationToken, Task<int>> step, string verb, CancellationToken stoppingToken)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var count = await step(scope.ServiceProvider.GetRequiredService<IWhatsAppCampaignService>(), stoppingToken);
                if (count > 0) _logger.LogInformation("WhatsApp campaigns: {Verb} {Count} message(s).", verb, count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "WhatsApp campaign cycle failed; retrying shortly.");
            }
            catch (OperationCanceledException) { }
        }
    }
}
