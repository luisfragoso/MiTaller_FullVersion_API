namespace MiTaller.Services
{
    /// <summary>Renewal reminders for manually paid plans and the "your plan ended" notice (see SubscriptionService).</summary>
    public class SubscriptionReminderService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<SubscriptionReminderService> _logger;

        private static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);

        public SubscriptionReminderService(IServiceScopeFactory scopeFactory, ILogger<SubscriptionReminderService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(PollInterval);
            do
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var sent = await scope.ServiceProvider.GetRequiredService<SubscriptionService>().SendRenewalNoticesAsync();
                    if (sent > 0) _logger.LogInformation("Sent {Count} subscription renewal notice(s)", sent);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error sending subscription renewal notices");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
