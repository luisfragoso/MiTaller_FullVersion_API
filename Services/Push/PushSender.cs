using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;
using MiTaller.Data;

namespace MiTaller.Services.Push
{
    /// <summary>Sends FCM pushes to every phone registered on an account; does nothing until Firebase:ServiceAccountPath exists.</summary>
    public class PushSender
    {
        public const string AndroidChannelId = "avisos";
        private const int MaxBodyLength = 240;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<PushSender> _logger;
        private readonly FirebaseMessaging? _messaging;

        public PushSender(IConfiguration configuration, IServiceScopeFactory scopeFactory, ILogger<PushSender> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;

            var path = configuration["Firebase:ServiceAccountPath"];
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                _logger.LogWarning("Push disabled: Firebase:ServiceAccountPath not set or file missing");
                return;
            }
            var app = FirebaseApp.GetInstance("push") ?? FirebaseApp.Create(new AppOptions
            {
                Credential = GoogleCredential.FromFile(path),
            }, "push");
            _messaging = FirebaseMessaging.GetMessaging(app);
        }

        public bool Enabled => _messaging != null;

        public async Task SendAsync(PushMessage push, CancellationToken ct)
        {
            if (_messaging == null) return;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DataContext>();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == push.UserId && !u.IsDeleted, ct);
            if (user == null || string.IsNullOrWhiteSpace(user.DeviceTokens)) return;

            var tokens = DeviceTokenList.Parse(user.DeviceTokens);
            if (tokens.Count == 0) return;

            var body = push.Body.Length > MaxBodyLength ? push.Body[..(MaxBodyLength - 1)] + "…" : push.Body;
            var messages = tokens.Select(token => new Message
            {
                Token = token,
                Notification = new Notification { Title = push.Title, Body = string.IsNullOrWhiteSpace(body) ? null : body },
                Data = push.Data.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value),
                Android = new AndroidConfig
                {
                    Priority = Priority.High,
                    Notification = new AndroidNotification { ChannelId = AndroidChannelId },
                },
                Apns = new ApnsConfig { Aps = new Aps { Sound = "default" } },
            }).ToList();

            var result = await _messaging.SendEachAsync(messages, ct);

            // Uninstalled apps and logged-out phones answer Unregistered; drop them so the list doesn't grow forever
            var dead = new List<string>();
            for (var i = 0; i < result.Responses.Count; i++)
            {
                var error = result.Responses[i].Exception?.MessagingErrorCode;
                if (error is MessagingErrorCode.Unregistered or MessagingErrorCode.InvalidArgument or MessagingErrorCode.SenderIdMismatch)
                    dead.Add(tokens[i]);
                else if (result.Responses[i].Exception != null)
                    _logger.LogWarning("Push to {UserId} failed: {Error}", push.UserId, result.Responses[i].Exception!.Message);
            }
            if (dead.Count > 0)
            {
                user.DeviceTokens = DeviceTokenList.Join(tokens.Except(dead));
                await db.SaveChangesAsync(ct);
            }
        }
    }

    public static class DeviceTokenList
    {
        // A phone that keeps logging into different accounts shouldn't make one account's list grow unbounded
        public const int MaxPerUser = 10;

        public static List<string> Parse(string? raw) =>
            (raw ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

        public static string Join(IEnumerable<string> tokens) => string.Join(",", tokens);

        public static string Add(string? raw, string token)
        {
            var tokens = Parse(raw);
            tokens.Remove(token);
            tokens.Add(token);
            return Join(tokens.TakeLast(MaxPerUser));
        }
    }
}
