namespace MiTaller.Services
{
    /// <summary>Every 6 h: settles automatic charges whose MP webhook was lost, then sends renewal and "plan ended" notices.</summary>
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
                    var subscriptions = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
                    var settled = await subscriptions.ReconcileAutoChargesAsync(scope.ServiceProvider.GetRequiredService<MercadoPagoClient>());
                    if (settled > 0) _logger.LogInformation("Reconciled {Count} automatic charge update(s) with Mercado Pago", settled);
                    var sent = await subscriptions.SendRenewalNoticesAsync();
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
