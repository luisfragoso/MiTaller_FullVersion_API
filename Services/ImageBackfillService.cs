using Microsoft.EntityFrameworkCore;
using MiTaller.Data;

namespace MiTaller.Services
{
    /// <summary>
    /// One pass at startup that downsizes photos stored before uploads were resized (they travel in every list).
    /// Raw SQL on purpose: the audit interceptor would otherwise copy each old image into AuditLogs.
    /// </summary>
    public class ImageBackfillService : BackgroundService
    {
        private const int ProfileThreshold = 120 * 1024;
        private const int VehicleThreshold = 250 * 1024;
        private const int WorkshopThreshold = 400 * 1024;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ImageBackfillService> _logger;
        private readonly bool _enabled;

        public ImageBackfillService(IServiceScopeFactory scopeFactory, ILogger<ImageBackfillService> logger, IConfiguration config)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _enabled = config.GetValue("ImageBackfill:Enabled", true);
        }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            if (!_enabled) return;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DataContext>();

                var customers = await ShrinkAsync(db, ct,
                    db.Customers.Where(c => c.ProfileImage != null && c.ProfileImage.Length > ProfileThreshold).Select(c => c.Id),
                    id => db.Customers.Where(c => c.Id == id).Select(c => c.ProfileImage),
                    ImageResizer.ProfileMaxSide,
                    (id, img) => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE Customers SET ProfileImage = {img} WHERE Id = {id}", ct));

                var vehicles = await ShrinkAsync(db, ct,
                    db.Vehicles.Where(v => v.Image != null && v.Image.Length > VehicleThreshold).Select(v => v.Id),
                    id => db.Vehicles.Where(v => v.Id == id).Select(v => v.Image),
                    ImageResizer.VehicleMaxSide,
                    (id, img) => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE Vehicles SET Image = {img} WHERE Id = {id}", ct));

                var workshops = await ShrinkAsync(db, ct,
                    db.Workshops.Where(w => w.ProfileImage != null && (w.ProfileImage.Length > WorkshopThreshold || w.ProfileImageThumb == null)).Select(w => w.Id),
                    id => db.Workshops.Where(w => w.Id == id).Select(w => w.ProfileImage),
                    ImageResizer.FullMaxSide,
                    (id, img) => db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE Workshops SET ProfileImage = {img}, ProfileImageThumb = {ImageResizer.ToJpeg(img, ImageResizer.ThumbMaxSide)} WHERE Id = {id}", ct),
                    alwaysWrite: true);

                if (customers + vehicles + workshops > 0)
                    _logger.LogInformation("ImageBackfill: {C} customer, {V} vehicle and {W} workshop photos downsized", customers, vehicles, workshops);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ImageBackfill failed");
            }
        }

        // One row at a time so only a single image is in memory.
        private static async Task<int> ShrinkAsync<TId>(DataContext db, CancellationToken ct,
            IQueryable<TId> ids, Func<TId, IQueryable<byte[]?>> load, int maxSide,
            Func<TId, byte[], Task<int>> save, bool alwaysWrite = false)
        {
            var done = 0;
            foreach (var id in await ids.ToListAsync(ct))
            {
                var original = await load(id).FirstOrDefaultAsync(ct);
                if (original == null) continue;
                var shrunk = ImageResizer.Shrink(original, maxSide);
                if (!alwaysWrite && shrunk.Length >= original.Length) continue;
                if (ImageResizer.ToJpeg(shrunk, ImageResizer.ThumbMaxSide) == null) continue; // not an image
                await save(id, shrunk);
                done++;
            }
            return done;
        }
    }
}
