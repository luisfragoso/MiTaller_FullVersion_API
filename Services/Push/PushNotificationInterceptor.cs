using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MiTaller.Models.Notification;
using MiTaller.Models.Workshop;

namespace MiTaller.Services.Push
{
    /// <summary>Every new bell notification or workshop inbox row also goes out as a phone push, once it is saved.</summary>
    public class PushNotificationInterceptor : SaveChangesInterceptor
    {
        private readonly PushQueue _queue;
        private readonly List<object> _pending = new();

        public PushNotificationInterceptor(PushQueue queue) => _queue = queue;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Collect(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Collect(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            Flush();
            return base.SavedChanges(eventData, result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Flush();
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }

        public override void SaveChangesFailed(DbContextErrorEventData eventData)
        {
            _pending.Clear();
            base.SaveChangesFailed(eventData);
        }

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            _pending.Clear();
            return base.SaveChangesFailedAsync(eventData, cancellationToken);
        }

        private void Collect(DbContext? context)
        {
            if (context == null) return;
            _pending.AddRange(context.ChangeTracker.Entries<Notifications>()
                .Where(e => e.State == EntityState.Added).Select(e => (object)e.Entity));
            _pending.AddRange(context.ChangeTracker.Entries<WorkshopInbox>()
                .Where(e => e.State == EntityState.Added).Select(e => (object)e.Entity));
        }

        private void Flush()
        {
            foreach (var item in _pending)
            {
                switch (item)
                {
                    case Notifications n:
                        _queue.Enqueue(new PushMessage(n.UserId, n.Title, n.Content, new()
                        {
                            ["kind"] = "notification",
                            ["event"] = n.Event,
                            ["id"] = n.Id.ToString(),
                        }));
                        break;
                    case WorkshopInbox i:
                        _queue.Enqueue(new PushMessage(i.WorkshopId, i.Title, i.Details, new()
                        {
                            ["kind"] = "inbox",
                            ["parentType"] = i.ParentModelType,
                            ["parentId"] = i.ParentModelId.ToString(),
                        }));
                        break;
                }
            }
            _pending.Clear();
        }
    }
}
