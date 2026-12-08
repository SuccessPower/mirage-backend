using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Mirage.Domain.Enums;
using Mirage.Domain.Services;
using Mirage.Infrastructure.Persistence;

namespace Mirage.Api.Services;

public sealed class WrapOptions
{
    // Members see their Wrap from this instant. Admins and PreviewEmails can see it earlier.
    public DateTimeOffset LaunchAt { get; set; } = new(2026, 12, 24, 0, 0, 0, TimeSpan.FromHours(1));
    // Members who can preview their own Wrap before launch (case-insensitive).
    public string[] PreviewEmails { get; set; } = [];
    // Same as PreviewEmails, as one string separated by commas, semicolons or spaces,
    // so a host like Render needs a single env var: Wrap__PreviewEmailList.
    public string? PreviewEmailList { get; set; }
    // How long a computed Wrap for the current year is cached per member.
    public int CacheMinutes { get; set; } = 15;
    // Past years no longer change, so they are cached much longer.
    public int PastYearCacheHours { get; set; } = 12;
    // Launch-day "your Wrap is here" notification + push + email (see WrapAnnouncementService).
    // Turn off on any environment that shares a database with another one that is announcing.
    public bool AnnounceEnabled { get; set; } = true;
    // Members who join after launch are still told about their Wrap, but only for this long.
    public int AnnounceForDays { get; set; } = 21;

    public HashSet<string> AllPreviewEmails() =>
        PreviewEmails
            .Concat((PreviewEmailList ?? string.Empty)
                .Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .Select(e => e.Trim())
            .Where(e => e.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

// --- Response shape. Counts only: never message content, never who liked/visited/blocked. ---

public sealed record WrapSummary(
    int Year,
    DateTimeOffset GeneratedAt,
    WrapMember Member,
    WrapMessages Messages,
    WrapSeen Seen,
    WrapConnections Connections,
    WrapDates Dates,
    WrapCommunity Community,
    WrapGrowth Growth,
    WrapMarriage? Marriage,
    WrapProfessional? Professional,
    IReadOnlyList<WrapMilestone> Milestones,
    WrapPersona Persona,
    int ActiveDays,
    int LongestStreakDays);

public sealed record WrapMember(string DisplayName, string? AvatarUrl, DateTimeOffset MemberSince,
    bool JoinedThisYear, bool IsMarried);

public sealed record WrapMessages(int Sent, int Received, int Conversations, int TopConversationMessages,
    int? BusiestMonth, int BusiestMonthCount, int? PeakHour, IReadOnlyList<int> Monthly,
    int Voice, int Photos, int Gifs, int Stickers, int ReactionsGiven, string? TopReaction);

public sealed record WrapSeen(int ProfileVisitors, int DiscoveryViews, int LikesReceived,
    int SuperLikesReceived, int ProfilesExplored, int LikesGiven);

public sealed record WrapConnections(int NewMatches, int ChatsOpened);

public sealed record WrapDates(int Posted, int Accepted, int Confirmed, int GatheringsJoined);

public sealed record WrapCommunity(int Joined, int Posts, int Comments, int ReactionsReceived,
    int ReactionsGiven, string? TopCommunity, WrapTopPost? TopPost);

public sealed record WrapTopPost(string Excerpt, string CommunityName, int Reactions, int Comments);

public sealed record WrapGrowth(int JournalEntries, int MentorsConnected, int CounsellingSessions);

public sealed record WrapMarriage(int CoupleFriendsMade, int CoupleMessagesSent, int WishesReceived);

public sealed record WrapProfessional(int MenteesWelcomed, int SessionsHeld);

public sealed record WrapMilestone(MilestoneType Type, DateTimeOffset Date);

public sealed record WrapPersona(string Key, string Title, string Description);

public sealed class WrapService(MirageDbContext db, IMemoryCache cache, IOptionsMonitor<WrapOptions> options)
{
    private const string PreviewSetKey = "wrap:preview-emails";

    public async Task<WrapSummary?> GetAsync(Guid userId, int year, CancellationToken ct)
    {
        var key = $"wrap:{userId}:{year}";
        if (cache.TryGetValue(key, out WrapSummary? cached)) return cached;
        var summary = await BuildAsync(userId, year, ct);
        if (summary is not null)
        {
            var o = options.CurrentValue;
            var ttl = year < DateTimeOffset.UtcNow.Year
                ? TimeSpan.FromHours(Math.Max(1, o.PastYearCacheHours))
                : TimeSpan.FromMinutes(Math.Max(1, o.CacheMinutes));
            cache.Set(key, summary, ttl);
        }
        return summary;
    }

    public bool IsLaunched(DateTimeOffset now) => now >= options.CurrentValue.LaunchAt;
    public DateTimeOffset LaunchAt => options.CurrentValue.LaunchAt;

    // Parsed once and cached briefly, instead of scanning and trimming the list on every request.
    private HashSet<string> PreviewSet => cache.GetOrCreate(PreviewSetKey, e =>
    {
        e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
        return options.CurrentValue.AllPreviewEmails();
    })!;

    public bool HasPreviewers => PreviewSet.Count > 0;

    public bool IsPreviewer(string? email) =>
        !string.IsNullOrWhiteSpace(email) && PreviewSet.Contains(email.Trim());

    private async Task<WrapSummary?> BuildAsync(Guid me, int year, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == me && !u.IsDeleted)
            .Select(u => new { u.CreatedAt })
            .FirstOrDefaultAsync(ct);
        if (user is null) return null;

        var profile = await db.Profiles.AsNoTracking()
            .Where(p => p.UserId == me)
            .Select(p => new { p.DisplayName, p.AvatarUrl, p.RelationshipStatus, p.TimeZoneId })
            .FirstOrDefaultAsync(ct);

        var from = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddYears(1);
        var zone = WrapCalculator.ResolveZone(profile?.TimeZoneId);

        // ---- Messages (1:1 chats). Only timestamps/types are read, never content. ----
        var myMessages = await db.Messages.AsNoTracking()
            .Where(m => m.SenderId == me && m.CreatedAt >= from && m.CreatedAt < to)
            .Select(m => new { m.CreatedAt, m.Type, m.MatchId })
            .ToListAsync(ct);
        var received = await db.Messages.AsNoTracking()
            .CountAsync(m => m.SenderId != me && m.CreatedAt >= from && m.CreatedAt < to &&
                             (m.Match.User1Id == me || m.Match.User2Id == me), ct);

        var coupleMessageTimes = await db.CoupleFriendMessages.AsNoTracking()
            .Where(m => m.SenderId == me && m.CreatedAt >= from && m.CreatedAt < to)
            .Select(m => m.CreatedAt)
            .ToListAsync(ct);

        var monthly = new int[12];
        var hourly = new int[24];
        foreach (var t in myMessages.Select(m => m.CreatedAt).Concat(coupleMessageTimes))
        {
            var local = WrapCalculator.ToLocal(t, zone);
            monthly[local.Month - 1]++;
            hourly[local.Hour]++;
        }
        var busiestMonth = WrapCalculator.PeakIndex(monthly);
        var peakHour = WrapCalculator.PeakIndex(hourly);
        var perConversation = myMessages.GroupBy(m => m.MatchId).Select(g => g.Count()).ToList();
        var byType = myMessages.GroupBy(m => m.Type).ToDictionary(g => g.Key, g => g.Count());

        var reactions = await db.ChatMessageReactions.AsNoTracking()
            .Where(r => r.UserId == me && r.CreatedAt >= from && r.CreatedAt < to)
            .GroupBy(r => r.Emoji)
            .Select(g => new { Emoji = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var messages = new WrapMessages(
            Sent: myMessages.Count + coupleMessageTimes.Count,
            Received: received,
            Conversations: perConversation.Count,
            TopConversationMessages: perConversation.DefaultIfEmpty(0).Max(),
            BusiestMonth: busiestMonth is null ? null : busiestMonth + 1,
            BusiestMonthCount: busiestMonth is null ? 0 : monthly[busiestMonth.Value],
            PeakHour: peakHour,
            Monthly: monthly,
            Voice: byType.GetValueOrDefault(MessageType.Voice),
            Photos: byType.GetValueOrDefault(MessageType.Image),
            Gifs: byType.GetValueOrDefault(MessageType.Gif),
            Stickers: byType.GetValueOrDefault(MessageType.Sticker),
            ReactionsGiven: reactions.Sum(r => r.Count),
            TopReaction: reactions.OrderByDescending(r => r.Count).Select(r => r.Emoji).FirstOrDefault());

        // ---- Being seen / exploring ----
        var likesReceived = await db.Likes.AsNoTracking()
            .Where(l => l.TargetUserId == me && l.CreatedAt >= from && l.CreatedAt < to)
            .GroupBy(l => l.Type)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var seen = new WrapSeen(
            ProfileVisitors: await db.ProfileVisits.AsNoTracking()
                .CountAsync(v => v.ProfileUserId == me && v.CreatedAt >= from && v.CreatedAt < to, ct),
            DiscoveryViews: await db.DiscoveryProfileViews.AsNoTracking()
                .CountAsync(v => v.ProfileUserId == me && v.CreatedAt >= from && v.CreatedAt < to, ct),
            LikesReceived: likesReceived.Sum(x => x.Count),
            SuperLikesReceived: likesReceived.Where(x => x.Type == LikeType.SuperLike).Sum(x => x.Count),
            ProfilesExplored: await db.DiscoveryProfileViews.AsNoTracking()
                .CountAsync(v => v.ViewerUserId == me && v.CreatedAt >= from && v.CreatedAt < to, ct),
            LikesGiven: await db.Likes.AsNoTracking()
                .CountAsync(l => l.SourceUserId == me && l.CreatedAt >= from && l.CreatedAt < to, ct));

        var connections = new WrapConnections(
            NewMatches: await db.Matches.AsNoTracking()
                .CountAsync(m => (m.User1Id == me || m.User2Id == me) && m.MatchedAt >= from && m.MatchedAt < to, ct),
            ChatsOpened: await db.AnalyticsEvents.AsNoTracking()
                .CountAsync(e => e.EventType == AnalyticsEventType.ChatApproved &&
                                 (e.ActorUserId == me || e.TargetUserId == me) &&
                                 e.CreatedAt >= from && e.CreatedAt < to, ct));

        // ---- Dates & gatherings ----
        var posted = await db.DateRequests.AsNoTracking()
            .Where(d => d.RequestorUserId == me && d.CreatedAt >= from && d.CreatedAt < to)
            .Select(d => new { d.Status, d.SelectedUserId })
            .ToListAsync(ct);
        var accepted = await db.DateRequestAcceptances.AsNoTracking()
            .Where(a => a.AcceptorUserId == me && a.CreatedAt >= from && a.CreatedAt < to)
            .Select(a => a.Status)
            .ToListAsync(ct);
        var dates = new WrapDates(
            Posted: posted.Count,
            Accepted: accepted.Count,
            Confirmed: posted.Count(d => d.SelectedUserId != null &&
                                         d.Status is DateRequestStatus.Confirmed or DateRequestStatus.Completed)
                       + accepted.Count(s => s == DateAcceptanceStatus.Selected),
            GatheringsJoined: await db.GatheringInvites.AsNoTracking()
                .CountAsync(g => g.InviteeUserId == me && g.Status == GatheringInviteStatus.Accepted &&
                                 g.CreatedAt >= from && g.CreatedAt < to, ct));

        // ---- Community ----
        var myPosts = await db.CommunityPosts.AsNoTracking()
            .Where(p => p.AuthorUserId == me && !p.IsHidden && p.CreatedAt >= from && p.CreatedAt < to)
            .Select(p => new
            {
                p.CreatedAt, p.CommunityId, CommunityName = p.Community.Name, p.Body,
                Reactions = p.Likes.Count(l => l.UserId != me),
                Comments = p.Comments.Count(c => !c.IsDeleted && !c.IsHidden),
            })
            .ToListAsync(ct);
        var myComments = await db.CommunityPostComments.AsNoTracking()
            .Where(c => c.AuthorUserId == me && !c.IsDeleted && c.CreatedAt >= from && c.CreatedAt < to)
            .Select(c => new { c.CreatedAt, c.Post.CommunityId, CommunityName = c.Post.Community.Name })
            .ToListAsync(ct);
        var postReactionsGiven = await db.CommunityPostLikes.AsNoTracking()
            .CountAsync(l => l.UserId == me && l.CreatedAt >= from && l.CreatedAt < to, ct);
        var postReactionsReceived = await db.CommunityPostLikes.AsNoTracking()
            .CountAsync(l => l.Post.AuthorUserId == me && l.UserId != me && l.CreatedAt >= from && l.CreatedAt < to, ct);

        var topCommunity = myPosts.Select(p => p.CommunityName)
            .Concat(myComments.Select(c => c.CommunityName))
            .GroupBy(n => n)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.Key)
            .FirstOrDefault();
        var topPost = myPosts
            .Where(p => p.Reactions + p.Comments > 0)
            .OrderByDescending(p => p.Reactions + p.Comments).ThenByDescending(p => p.CreatedAt)
            .Select(p => new WrapTopPost(Excerpt(p.Body), p.CommunityName, p.Reactions, p.Comments))
            .FirstOrDefault();

        var community = new WrapCommunity(
            Joined: await db.CommunityMembers.AsNoTracking()
                .CountAsync(m => m.UserId == me && m.Status == CommunityMemberStatus.Approved &&
                                 m.CreatedAt >= from && m.CreatedAt < to, ct),
            Posts: myPosts.Count,
            Comments: myComments.Count,
            ReactionsReceived: postReactionsReceived,
            ReactionsGiven: postReactionsGiven,
            TopCommunity: topCommunity,
            TopPost: topPost);

        // ---- Growth: journal, mentors, counselling (as the member being helped) ----
        var journalTimes = await db.CompanionEntries.AsNoTracking()
            .Where(e => e.AuthorUserId == me && e.CreatedAt >= from && e.CreatedAt < to)
            .Select(e => e.CreatedAt)
            .ToListAsync(ct);
        var growth = new WrapGrowth(
            JournalEntries: journalTimes.Count,
            MentorsConnected: await db.MentorRequests.AsNoTracking()
                .CountAsync(r => r.MenteeUserId == me && r.Status == MentorRequestStatus.Accepted &&
                                 r.CreatedAt >= from && r.CreatedAt < to, ct),
            CounsellingSessions: await db.CounsellingSessions.AsNoTracking()
                .CountAsync(s => (s.ClientUserId == me || s.PartnerUserId == me) && s.Status == SessionStatus.Completed &&
                                 s.ScheduledAt >= from && s.ScheduledAt < to, ct));

        // ---- Marriage (only for members in an approved couple) ----
        var coupleId = await db.Couples.AsNoTracking()
            .Where(c => (c.User1Id == me || c.User2Id == me) && c.Status == CoupleStatus.Approved)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct);
        var isMarried = coupleId is not null || profile?.RelationshipStatus == RelationshipStatus.Married;
        var wishesReceived = await db.CelebrationWishes.AsNoTracking()
            .CountAsync(w => w.AuthorUserId != me && w.CreatedAt >= from && w.CreatedAt < to &&
                             db.CelebrationEntries.Any(e => e.Id == w.CelebrationEntryId &&
                                                            (e.UserId == me || e.PartnerUserId == me)), ct);
        WrapMarriage? marriage = null;
        if (isMarried)
        {
            marriage = new WrapMarriage(
                CoupleFriendsMade: coupleId is null ? 0 : await db.CoupleFriendships.AsNoTracking()
                    .CountAsync(f => (f.Couple1Id == coupleId || f.Couple2Id == coupleId) &&
                                     f.CreatedAt >= from && f.CreatedAt < to, ct),
                CoupleMessagesSent: coupleMessageTimes.Count,
                WishesReceived: wishesReceived);
        }

        // ---- Professionals: impact as a mentor / counsellor ----
        var mentorProfileId = await db.Mentors.AsNoTracking()
            .Where(m => m.UserId == me).Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
        var counsellorProfileId = await db.Counsellors.AsNoTracking()
            .Where(c => c.UserId == me).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
        WrapProfessional? professional = null;
        if (mentorProfileId is not null || counsellorProfileId is not null)
        {
            professional = new WrapProfessional(
                MenteesWelcomed: mentorProfileId is null ? 0 : await db.MentorRequests.AsNoTracking()
                    .CountAsync(r => r.MentorProfileId == mentorProfileId && r.Status == MentorRequestStatus.Accepted &&
                                     r.CreatedAt >= from && r.CreatedAt < to, ct),
                SessionsHeld: counsellorProfileId is null ? 0 : await db.CounsellingSessions.AsNoTracking()
                    .CountAsync(s => s.CounsellorId == counsellorProfileId && s.Status == SessionStatus.Completed &&
                                     s.ScheduledAt >= from && s.ScheduledAt < to, ct));
        }

        // Separations are deliberately excluded — a Wrap is a celebration.
        var milestones = await db.MilestoneLogs.AsNoTracking()
            .Where(m => m.UserId == me && m.Type != MilestoneType.Separated && m.CreatedAt >= from && m.CreatedAt < to)
            .OrderBy(m => m.CreatedAt)
            .Select(m => new WrapMilestone(m.Type, m.CreatedAt))
            .ToListAsync(ct);

        // ---- Showing up: distinct local days with any authored activity ----
        var activeDays = myMessages.Select(m => m.CreatedAt)
            .Concat(coupleMessageTimes)
            .Concat(myPosts.Select(p => p.CreatedAt))
            .Concat(myComments.Select(c => c.CreatedAt))
            .Concat(journalTimes)
            .Select(t => DateOnly.FromDateTime(WrapCalculator.ToLocal(t, zone)))
            .ToHashSet();

        var persona = WrapCalculator.PickPersona(new WrapCalculator.PersonaSignals(
            MessagesSent: messages.Sent,
            NewMatches: connections.NewMatches,
            CommunityPosts: community.Posts,
            CommunityComments: community.Comments,
            ReactionsGiven: messages.ReactionsGiven + community.ReactionsGiven,
            JournalEntries: growth.JournalEntries,
            ProfilesExplored: seen.ProfilesExplored,
            GatheringsJoined: dates.GatheringsJoined,
            IsMarried: isMarried));

        return new WrapSummary(
            Year: year,
            GeneratedAt: DateTimeOffset.UtcNow,
            Member: new WrapMember(profile?.DisplayName ?? "Friend", profile?.AvatarUrl, user.CreatedAt,
                user.CreatedAt >= from, isMarried),
            Messages: messages,
            Seen: seen,
            Connections: connections,
            Dates: dates,
            Community: community,
            Growth: growth,
            Marriage: marriage,
            Professional: professional,
            Milestones: milestones,
            Persona: new WrapPersona(persona.Key, persona.Title, persona.Description),
            ActiveDays: activeDays.Count,
            LongestStreakDays: WrapCalculator.LongestStreak(activeDays));
    }

    private static string Excerpt(string body)
    {
        var text = (body ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return text.Length <= 140 ? text : text[..137].TrimEnd() + "…";
    }
}
