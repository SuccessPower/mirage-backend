using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Mirage.Domain.Enums;
using Mirage.Infrastructure.Identity;
using Mirage.Infrastructure.Persistence;

namespace Mirage.Api.Services;

/// <summary>Single definition of "who receives a newsletter", shared by the audience preview and the dispatcher
/// so a scheduled recipient count can never drift from who actually gets mailed.</summary>
public static class NewsletterAudience
{
    public static readonly Expression<Func<ApplicationUser, bool>> IsSubscriber =
        x => x.IsActive && !x.IsDeleted && x.EmailConfirmed && x.IsNewsletterSubscribed && x.Email != null;

    /// <summary>Narrows the subscriber base by profile attributes. A null gender and an empty status list each
    /// mean "no narrowing", so the unfiltered audience is exactly the subscriber base. Members without a profile
    /// drop out as soon as any filter is applied — we cannot claim they match something we do not know.</summary>
    public static IQueryable<ApplicationUser> Filtered(MirageDbContext db, Sex? sex,
        IReadOnlyCollection<RelationshipStatus>? statuses)
    {
        var query = db.Users.Where(IsSubscriber);
        if (sex.HasValue)
            query = query.Where(u => db.Profiles.Any(p => p.UserId == u.Id && p.Sex == sex.Value));
        if (statuses is { Count: > 0 })
        {
            var wanted = statuses.Distinct().ToArray();
            query = query.Where(u => db.Profiles.Any(p => p.UserId == u.Id
                && p.RelationshipStatus != null && wanted.Contains(p.RelationshipStatus.Value)));
        }
        return query;
    }

    /// <summary>Parses the comma-separated status list used on the query string and in requests.</summary>
    public static RelationshipStatus[] ParseStatuses(string? value) => (value ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(x => Enum.TryParse<RelationshipStatus>(x, ignoreCase: true, out var parsed) ? parsed : (RelationshipStatus?)null)
        .Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
}

/// <summary>One-click unsubscribe links. The token is an HMAC over the user id keyed with the JWT signing key, so
/// links stay valid across restarts and deployments without a database round trip or a signed-in session.</summary>
public static class NewsletterUnsubscribe
{
    public static string BuildUrl(string appUrl, Guid userId, IConfiguration configuration) =>
        $"{appUrl}/newsletter-unsubscribe?token={Uri.EscapeDataString(CreateToken(userId, configuration))}";

    public static string CreateToken(Guid userId, IConfiguration configuration) =>
        UnsubscribeToken.Create(userId, configuration, purpose: string.Empty);

    public static bool TryReadUserId(string? token, IConfiguration configuration, out Guid userId) =>
        UnsubscribeToken.TryRead(token, configuration, purpose: string.Empty, out userId);
}

/// <summary>Unsubscribe links for automated activity emails (re-engagement, notifications, profile visits,
/// celebrations). Signed for a different purpose than newsletter links, so neither can switch off the other.</summary>
public static class ActivityEmailUnsubscribe
{
    private const string Purpose = "activity-email";

    public static string BuildUrl(string appUrl, Guid userId, IConfiguration configuration) =>
        $"{appUrl.TrimEnd('/')}/email-unsubscribe?token={Uri.EscapeDataString(UnsubscribeToken.Create(userId, configuration, Purpose))}";

    public static string BuildUrl(Guid userId, IConfiguration configuration) =>
        BuildUrl(configuration["Frontend:BaseUrl"] ?? "https://www.themiragehub.com", userId, configuration);

    public static bool TryReadUserId(string? token, IConfiguration configuration, out Guid userId) =>
        UnsubscribeToken.TryRead(token, configuration, Purpose, out userId);
}

internal static class UnsubscribeToken
{
    public static string Create(Guid userId, IConfiguration configuration, string purpose) =>
        $"{Encode(userId.ToByteArray())}.{Encode(Sign(userId, configuration, purpose))}";

    public static bool TryRead(string? token, IConfiguration configuration, string purpose, out Guid userId)
    {
        userId = Guid.Empty;
        var parts = (token ?? string.Empty).Split('.');
        if (parts.Length != 2) return false;
        try
        {
            var idBytes = Decode(parts[0]);
            if (idBytes.Length != 16) return false;
            var candidate = new Guid(idBytes);
            if (!CryptographicOperations.FixedTimeEquals(Decode(parts[1]), Sign(candidate, configuration, purpose))) return false;
            userId = candidate;
            return true;
        }
        catch (FormatException) { return false; }
    }

    // An empty purpose signs the bare user id, which is what newsletter links already in inboxes carry.
    private static byte[] Sign(Guid userId, IConfiguration configuration, string purpose)
    {
        var key = configuration["Jwt:SigningKey"]
            ?? throw new InvalidOperationException("Jwt:SigningKey is required to sign unsubscribe links.");
        var payload = purpose.Length == 0
            ? userId.ToByteArray()
            : [.. Encoding.UTF8.GetBytes(purpose + ":"), .. userId.ToByteArray()];
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), payload);
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }
}
