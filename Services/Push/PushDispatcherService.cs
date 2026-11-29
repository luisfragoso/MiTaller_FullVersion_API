namespace MiTaller.Services.Push
{
    public class PushDispatcherService : BackgroundService
    {
        private readonly PushQueue _queue;
        private readonly PushSender _sender;
        private readonly ILogger<PushDispatcherService> _logger;

        public PushDispatcherService(PushQueue queue, PushSender sender, ILogger<PushDispatcherService> logger)
        {
            _queue = queue;
            _sender = sender;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var push in _queue.ReadAllAsync(stoppingToken))
            {
                if (!_sender.Enabled) continue;
                try
                {
                    await _sender.SendAsync(push, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Push to {UserId} failed", push.UserId);
                }
            }
        }
    }
}
