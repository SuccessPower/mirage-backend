using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Mirage.Api.Contracts;
using Mirage.Api.Security;
using Mirage.Api.Services;
using Mirage.Infrastructure.Identity;
using Mirage.Infrastructure.Persistence;

namespace Mirage.Api.Endpoints;

// Mirage Wrap — every member's end-of-year recap. Hidden until Wrap:LaunchAt, except for
// platform admins and the emails listed in Wrap:PreviewEmails (for testing before launch).
internal static class WrapEndpoints
{
    public static RouteGroupBuilder MapWrapEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/wrap").WithTags("Wrap").RequireAuthorization();
        group.MapGet("/status", GetStatus);
        group.MapGet("/{year:int}", GetMine);

        var admin = api.MapGroup("/admin/wrap").WithTags("Admin")
            .RequireAuthorization(MiragePolicy.PlatformAdmin);
        admin.MapGet("/{userId:guid}/{year:int}", GetForUser);
        admin.MapPost("/announce/test", SendTestAnnouncement);
        return api;
    }

    private static async Task<IResult> GetStatus(HttpContext context, WrapService wraps, MirageDbContext db,
        CancellationToken ct)
    {
        var access = await ResolveAccess(context, wraps, db, ct);
        return ApiResults.Ok(context, new
        {
            Year = wraps.LaunchAt.Year,
            wraps.LaunchAt,
            Available = access != Access.None,
            IsPreview = access == Access.Preview,
        }, "Wrap status retrieved successfully.");
    }

    private static async Task<IResult> GetMine(int year, HttpContext context, WrapService wraps, MirageDbContext db,
        CancellationToken ct)
    {
        if (!IsValidYear(year)) return EndpointHelpers.NotFound(context, "There is no Wrap for that year.");
        if (await ResolveAccess(context, wraps, db, ct) == Access.None)
            return EndpointHelpers.Forbidden(context,
                $"Your Mirage Wrap unlocks on {wraps.LaunchAt:MMMM d}. Check back then!");

        var summary = await wraps.GetAsync(context.User.GetUserId(), year, ct);
        return summary is null
            ? EndpointHelpers.NotFound(context, "We couldn't find your account.")
            : ApiResults.Ok(context, summary, "Wrap retrieved successfully.");
    }

    private static async Task<IResult> GetForUser(Guid userId, int year, HttpContext context, WrapService wraps,
        CancellationToken ct)
    {
        if (!IsValidYear(year)) return EndpointHelpers.NotFound(context, "There is no Wrap for that year.");
        var summary = await wraps.GetAsync(userId, year, ct);
        return summary is null
            ? EndpointHelpers.NotFound(context, "User was not found.")
            : ApiResults.Ok(context, summary, "Wrap retrieved successfully.");
    }

    // Sends the launch-day notification (in-app, push and email) to the calling admin only, so the
    // copy and delivery can be checked before launch. Does not mark anyone else as announced.
    private static async Task<IResult> SendTestAnnouncement(HttpContext context, WrapService wraps,
        WrapAnnouncementService announcements, CancellationToken ct)
    {
        await announcements.SendAsync(context.User.GetUserId(), wraps.LaunchAt.Year, ct);
        return ApiResults.Ok(context, new { Sent = true },
            "Test Wrap announcement sent to you (in-app, push and email).");
    }

    private enum Access { None, Preview, Launched }

    private static async Task<Access> ResolveAccess(HttpContext context, WrapService wraps, MirageDbContext db,
        CancellationToken ct)
    {
        if (wraps.IsLaunched(DateTimeOffset.UtcNow)) return Access.Launched;
        if (context.User.IsInRole(MirageRoles.PlatformAdmin)) return Access.Preview;
        if (!wraps.HasPreviewers) return Access.None; // no DB hit for ordinary members before launch

        // The token carries the email; fall back to the DB only if it doesn't match (e.g. email changed).
        if (wraps.IsPreviewer(context.User.FindFirstValue(JwtRegisteredClaimNames.Email))) return Access.Preview;
        var userId = context.User.GetUserId();
        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        return wraps.IsPreviewer(email) ? Access.Preview : Access.None;
    }

    private static bool IsValidYear(int year) => year >= 2024 && year <= DateTimeOffset.UtcNow.Year;
}
