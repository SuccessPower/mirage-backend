using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Mirage.Domain.Enums;
using Mirage.Infrastructure.Identity;
using Mirage.Infrastructure.Persistence;

namespace Mirage.Api.Services;

/// <summary>
/// Tells every member their Mirage Wrap is out: one in-app notification, push and email each,
/// sent through NotificationService so the usual delivery rules (push suppression, email
/// preferences) apply. Starts at Wrap:LaunchAt and drains the member list in batches.
/// The WrapReady notification row itself is the "already told" marker, so a restart or a
/// second run never sends a member the announcement twice.
/// </summary>
public sealed class WrapAnnouncementService(MirageDbContext db, NotificationService notifications,
    IOptionsMonitor<WrapOptions> options, IConfiguration configuration, ILogger<WrapAnnouncementService> logger)
{
    public const string Title = "Your Mirage Wrap is here 🎁";

    // Returns how many members were notified, so the worker knows whether to keep draining.
    // A batch where every send failed returns 0, so the worker backs off instead of spinning.
    public async Task<int> RunBatchAsync(int batchSize, CancellationToken ct)
    {
        var o = options.CurrentValue;
        var now = DateTimeOffset.UtcNow;
        if (!o.AnnounceEnabled || now < o.LaunchAt || now > o.LaunchAt.AddDays(Math.Max(1, o.AnnounceForDays)))
            return 0;

        // Anything sent from a month before launch counts, so moving LaunchAt slightly
        // after an announcement has gone out can't trigger a second round.
        var alreadyToldSince = o.LaunchAt.AddDays(-30);
        var candidates = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && !u.IsDeleted && u.Email != SystemAccounts.MirageTeamEmail
                && !db.Notifications.Any(n => n.UserId == u.Id && n.Type == NotificationType.WrapReady
                                              && n.CreatedAt >= alreadyToldSince))
            .OrderBy(u => u.CreatedAt)
            .Select(u => u.Id)
            .Take(batchSize)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var userId in candidates)
        {
            try
            {
                await SendAsync(userId, o.LaunchAt.Year, ct);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Wrap announcement to {UserId} failed.", userId);
            }
        }
        if (sent > 0) logger.LogInformation("Wrap announcement sent to {Count} members.", sent);
        return sent;
    }

    // Also used by the admin "send me a test" endpoint, which ignores the launch date.
    public Task SendAsync(Guid userId, int year, CancellationToken ct)
    {
        var appUrl = (configuration["Frontend:BaseUrl"] ?? "https://www.themiragehub.com").TrimEnd('/');
        // Members who join in January still get told, just without the Christmas greeting.
        var greeting = DateTimeOffset.UtcNow.Year == year ? "Merry Christmas! " : string.Empty;
        return notifications.NotifyAsync(userId, NotificationType.WrapReady, Title,
            $"{greeting}Your {year} on Mirage is wrapped and waiting: the conversations, community " +
            "and moments that made your year. Grab a cup of something warm and take a look.",
            referenceType: "Wrap", cancellationToken: ct,
            actionUrl: $"{appUrl}/wrap/{year}", actionLabel: "Open my Wrap");
    }
}

public sealed class WrapAnnouncementWorker(IServiceScopeFactory scopeFactory, ILogger<WrapAnnouncementWorker> logger)
    : BackgroundService
{
    private const int BatchSize = 100;
    // Cheap check while waiting for launch / after the list is drained (no DB hit before launch).
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(5);
    // Short breather between full batches so the email provider isn't hit in one burst.
    private static readonly TimeSpan BusyInterval = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                using var scope = scopeFactory.CreateScope();
                processed = await scope.ServiceProvider.GetRequiredService<WrapAnnouncementService>()
                    .RunBatchAsync(BatchSize, stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Wrap announcement worker run failed.");
            }

            await Task.Delay(processed >= BatchSize ? BusyInterval : IdleInterval, stoppingToken);
        }
    }
}
