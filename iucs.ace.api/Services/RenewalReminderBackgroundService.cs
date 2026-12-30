using iucs.ace.application.Services;

namespace iucs.ace.api.Services
{
    /// <summary>Once a day, late morning in India, when automatic renewal reminders are switched on.</summary>
    public class RenewalReminderBackgroundService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<RenewalReminderBackgroundService> _logger;

        public RenewalReminderBackgroundService(IServiceScopeFactory scopeFactory, ILogger<RenewalReminderBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (DateTime.UtcNow.Hour == 5)
                    {
                        using var scope = _scopeFactory.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IRenewalService>().RemindAutomaticallyAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Renewal reminders failed; retrying next hour.");
                }

                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
            }
        }
    }
}
