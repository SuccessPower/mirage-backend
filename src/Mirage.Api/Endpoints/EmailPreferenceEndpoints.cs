using Microsoft.EntityFrameworkCore;
using Mirage.Api.Contracts;
using Mirage.Api.Security;
using Mirage.Api.Services;
using Mirage.Infrastructure.Persistence;

namespace Mirage.Api.Endpoints;

internal static class EmailPreferenceEndpoints
{
    public static RouteGroupBuilder MapEmailPreferenceEndpoints(this RouteGroupBuilder api)
    {
        var preferences = api.MapGroup("/email-preferences").WithTags("Email Preferences").RequireAuthorization();
        preferences.MapGet("/activity", GetActivitySubscription);
        preferences.MapPut("/activity", SetActivitySubscription);

        // Reached from the footer of an automated email, so the signed token stands in for a session.
        var anonymous = api.MapGroup("/email-preferences").WithTags("Email Preferences").AllowAnonymous();
        anonymous.MapPost("/unsubscribe", UnsubscribeByToken);
        return api;
    }

    private static async Task<IResult> GetActivitySubscription(HttpContext context, MirageDbContext db,
        CancellationToken ct) =>
        ApiResults.Ok(context, new
        {
            IsSubscribed = await db.Users.Where(x => x.Id == context.User.GetUserId())
                .Select(x => x.IsActivityEmailSubscribed).SingleAsync(ct)
        }, "Email preference retrieved.");

    private static async Task<IResult> SetActivitySubscription(ActivityEmailSubscriptionRequest request,
        HttpContext context, MirageDbContext db, CancellationToken ct)
    {
        var user = await db.Users.SingleAsync(x => x.Id == context.User.GetUserId(), ct);
        user.IsActivityEmailSubscribed = request.IsSubscribed;
        await db.SaveChangesAsync(ct);
        return ApiResults.Ok(context, new { request.IsSubscribed },
            request.IsSubscribed ? "Activity emails turned on." : "Activity emails turned off.");
    }

    private static async Task<IResult> UnsubscribeByToken(UnsubscribeActivityEmailRequest request,
        HttpContext context, MirageDbContext db, IConfiguration configuration, CancellationToken ct)
    {
        if (!ActivityEmailUnsubscribe.TryReadUserId(request.Token, configuration, out var userId))
            return EndpointHelpers.ValidationProblem(context, ("token", "This unsubscribe link is invalid or incomplete."));
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, ct);
        if (user is null) return EndpointHelpers.NotFound(context, "Account was not found.");
        user.IsActivityEmailSubscribed = false;
        await db.SaveChangesAsync(ct);
        return ApiResults.Ok(context, new { IsSubscribed = false, user.Email },
            "You have been unsubscribed from Mirage activity emails.");
    }
}
