using Microsoft.EntityFrameworkCore;
using MiTaller.Data;

namespace MiTaller.Services
{
    /// <summary>
    /// Erases the personal data of customer accounts deleted more than RetentionDays ago (Play / LFPDPPP).
    /// Workshop-owned records (appointments, quotes, inspections, reviews) stay, pointing to an anonymous account.
    /// Raw SQL on purpose: the audit interceptor would otherwise copy the old values into AuditLogs.
    /// </summary>
    public class CustomerErasureService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<CustomerErasureService> _logger;
        private readonly bool _enabled;
        private readonly int _retentionDays;

        private static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);

        public CustomerErasureService(IServiceScopeFactory scopeFactory, ILogger<CustomerErasureService> logger, IConfiguration config)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _enabled = config.GetValue("CustomerErasure:Enabled", true);
            _retentionDays = config.GetValue("CustomerErasure:RetentionDays", 30);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_enabled)
            {
                _logger.LogWarning("CustomerErasure disabled: deleted customers keep their personal data");
                return;
            }

            using var timer = new PeriodicTimer(PollInterval);
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error erasing deleted customers");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }

        public async Task<int> RunOnceAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DataContext>();
            var cutoff = DateTime.Now.AddDays(-_retentionDays);

            var dueIds = await context.Customers
                .Where(c => c.IsDeleted && !c.IsPurged && c.DeletedAt != null && c.DeletedAt <= cutoff)
                .Select(c => c.Id)
                .ToListAsync(ct);

            foreach (var id in dueIds)
            {
                await EraseAsync(context, id, ct);
            }

            if (dueIds.Count > 0)
            {
                _logger.LogInformation("Erased personal data of {Count} deleted customer(s)", dueIds.Count);
            }
            return dueIds.Count;
        }

        private static async Task EraseAsync(DataContext context, Guid id, CancellationToken ct)
        {
            var placeholder = $"deleted-{id:N}@deleted.invalid";
            var placeholderUpper = placeholder.ToUpperInvariant();
            var strategy = context.Database.CreateExecutionStrategy();

            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await context.Database.BeginTransactionAsync(ct);

                // Audit history first: it holds old names, emails, phones and addresses in plain text.
                await context.Database.ExecuteSqlInterpolatedAsync($@"
                    DELETE FROM AuditLogs WHERE EntityId = LOWER(CAST({id} AS nvarchar(50)))
                       OR (EntityName = 'EmergencyContact' AND EntityId IN (SELECT CAST(Id AS nvarchar(50)) FROM EmergencyContacts WHERE CustomerId = {id}))
                       OR (EntityName = 'CustomerAddress' AND EntityId IN (SELECT CAST(Id AS nvarchar(50)) FROM CustomerAddresses WHERE CustomerId = {id}))
                       OR (EntityName = 'CustomerFile' AND EntityId IN (SELECT LOWER(CAST(Id AS nvarchar(50))) FROM CustomerFiles WHERE CustomerId = {id}));

                    DELETE FROM EmergencyContacts WHERE CustomerId = {id};
                    DELETE FROM CustomerFiles WHERE CustomerId = {id};
                    UPDATE CustomerAddresses SET Street = '', IsDeleted = 1, DeletedAt = GETDATE() WHERE CustomerId = {id};

                    DELETE FROM Notifications WHERE UserId = {id} AND UserType = 0;
                    DELETE FROM NotificationSettings WHERE UserId = {id} AND UserType = 0;
                    DELETE FROM FeatureInterests WHERE CustomerId = {id};
                    DELETE FROM SupportTicketMessages WHERE TicketId IN (SELECT Id FROM SupportTickets WHERE Audience = 1 AND CreatedByUserId = {id});
                    DELETE FROM SupportTickets WHERE Audience = 1 AND CreatedByUserId = {id};

                    DELETE FROM AccidentOwnerAlerts WHERE OwnerId = {id};
                    UPDATE Accidents SET Latitude = NULL, Longitude = NULL WHERE CustomerId = {id};
                    UPDATE RoadsideAssistances SET Latitude = NULL, Longitude = NULL WHERE CustomerId = {id};
                    UPDATE Vehicles SET Image = NULL, EmergencyCode = NULL WHERE CustomerId = {id};

                    UPDATE Customers SET FullName = 'Cliente eliminado', Landline = '', ProfileImage = NULL WHERE Id = {id};
                    UPDATE AspNetUsers SET
                        Email = {placeholder}, NormalizedEmail = {placeholderUpper},
                        UserName = {placeholder}, NormalizedUserName = {placeholderUpper},
                        EmailConfirmed = 0, PhoneNumber = NULL, PhoneNumberConfirmed = 0, NormalizedPhoneNumber = '',
                        PasswordHash = NULL, SecurityStamp = CAST(NEWID() AS nvarchar(50)),
                        PasswordResetCode = NULL, PasswordResetCodeExpires = NULL,
                        EmailVerificationCode = NULL, EmailVerificationExpires = NULL,
                        DeviceTokens = '', LockoutEnabled = 1, LockoutEnd = '9999-12-31T00:00:00+00:00',
                        IsPurged = 1, PurgedAt = GETDATE()
                    WHERE Id = {id} AND UserType = 0;", ct);

                await tx.CommitAsync(ct);
            });
        }
    }
}
