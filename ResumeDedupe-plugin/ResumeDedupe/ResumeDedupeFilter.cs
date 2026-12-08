using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using UserDataSaveReason = MediaBrowser.Model.Entities.UserDataSaveReason;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.ResumeDedupe;

/// <summary>
/// Continue Watching (/UserItems/Resume): one episode per series, most recent first.
/// Next Up (/Shows/NextUp): hides series that already have an episode in progress.
/// Abandoned episodes: an in-progress episode whose last play is OLDER than the last time the user finished another
/// episode of the same series is not "where the user is" any more. It is dropped from Continue Watching and does not
/// hide its series from Next Up (watch ep. 10 halfway, go back and finish ep. 6: Next Up offers ep. 7, ep. 10 is gone).
///
/// Design rule: touch a request only when there is something to remove (or, for Continue Watching, something that can collide).
///  - Singleton MVC filter working on objects, never bytes; other requests cost one character test.
///  - A request is handled only if the path matches AND the action behind it is the expected Jellyfin one
///    (returns QueryResult&lt;BaseItemDto&gt;, has startIndex/limit). Otherwise it is passed through untouched.
///  - No cap: the client's own limit/startIndex are respected, nothing is shortened on its own.
///  - Arguments are rewritten only when the client asked for a limit and there is something to remove: series to hide
///    (Next Up) or duplicates/abandoned episodes (Continue Watching), or a request that can return Series items
///    (the window must be fetched from the top and widened so the page stays full after filtering).
///  - Continue Watching is reshaped even with no known duplicate when the request can list Series/Season items
///    (Jellyfin 12.1+, only when the client sets no mediaTypes/includeItemTypes): such an item can collide with an
///    episode of the same series, and that cannot be known from the per-user query alone.
///  - Unknown user, user different from the token, failed lookup, nothing to remove (Next Up): request left untouched.
///  - Two light queries per user (in-progress, then finished episodes only back to the oldest in-progress one; no DTOs, at most <see cref="Scan"/> each), cached 2 s, shared by both rows.
///  - Relies on Jellyfin listing Continue Watching newest first (it does). Any failure keeps the original response.
/// </summary>
public sealed class ResumeDedupeFilter(ILogger<ResumeDedupeFilter> log, IServiceProvider services)
    : IAsyncActionFilter
{
    // Scan: how far back duplicates are looked for.
    private const int Scan = 150;
    private const long TtlMs = 2_000;
    private const int MaxCached = 256; // users kept in the cache; past this it is simply emptied (it refills on demand)

    // One-time log flags, one bit each. Bits 2 and 4 are the per-kind "Working" notices (1 << Kind).
    private const int NotExpected = 8, BadType = 16, LoadFail = 32, Failed = 64;

    private static readonly ConcurrentDictionary<Guid, Entry> Cache = new();
    private static int _once;

    private enum Kind : byte { None, Resume, NextUp }

    /// <summary>
    /// The window [Start, End) the client asked for, the series to hide, and (Next Up) the abandoned episodes that start
    /// over from the beginning when they are offered. Kind.None = leave untouched.
    /// </summary>
    private readonly record struct Plan(Kind Kind, int Start, int End, HashSet<Guid>? Hidden, HashSet<Guid>? Drop, HashSet<Guid>? Restart, Guid User);

    /// <summary>
    /// Series with a live in-progress episode, how many live episodes exceed one per series, and the ids of the
    /// abandoned in-progress episodes (older than the last finished episode of their series).
    /// </summary>
    private sealed record Info(HashSet<Guid> Series, int Extra, HashSet<Guid> Abandoned);

    private sealed record Entry(long At, Lazy<Info?> Value);

    // ------------------------------------------------------------------ FLOW

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var kind = Classify(context.HttpContext.Request);
        return kind == Kind.None ? next() : Run(context, next, kind);
    }

    private async Task Run(ActionExecutingContext context, ActionExecutionDelegate next, Kind kind)
    {
        Plan plan = default;
        try
        {
            plan = Prepare(context, kind);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }

        var executed = await next().ConfigureAwait(false);
        if (plan.Kind == Kind.None || executed.Exception is not null)
        {
            return;
        }

        try
        {
            if (executed.Result is ObjectResult { Value: QueryResult<BaseItemDto> result } holder)
            {
                Reshape(holder, result, plan);
            }
            else if (First(BadType))
            {
                log.LogWarning(
                    "ResumeDedupe: unexpected response ({Type}); nothing was changed",
                    (executed.Result as ObjectResult)?.Value?.GetType().FullName ?? executed.Result?.GetType().FullName);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    /// <summary>
    /// Decides whether the request needs any change. Returns the default plan (= leave everything untouched) unless
    /// there is something to remove. Arguments are rewritten at the very end, only on the "yes" path.
    /// </summary>
    private Plan Prepare(ActionExecutingContext context, Kind kind)
    {
        if (!IsExpectedAction(context))
        {
            if (First(NotExpected))
            {
                log.LogWarning("ResumeDedupe: a request matched the path but not the expected Jellyfin action; it was not touched");
            }

            return default;
        }

        var resume = kind == Kind.Resume;
        if (resume && !WantsVideo(context.HttpContext.Request.Query))
        {
            return default;
        }

        var args = context.ActionArguments;
        var start = Math.Max(0, Int(args, "startIndex") ?? 0);
        var asked = Int(args, "limit"); // null or <= 0 means "no limit" to Jellyfin
        int? limit = asked > 0 ? asked : null;
        var end = limit is null ? int.MaxValue : (int)Math.Min(int.MaxValue, (long)start + limit.Value);

        // Both rows need the per-user lookup: it tells which episodes are abandoned and how much there is to remove.
        if (!TryGetUser(context, out var user) || GetInfo(user) is not { } info)
        {
            return default;
        }

        var hidden = resume ? null : info.Series;
        var drop = resume && info.Abandoned.Count > 0 ? info.Abandoned : null;
        var extra = resume ? info.Extra + info.Abandoned.Count : info.Series.Count;

        // Jellyfin passes mediaTypes/includeItemTypes/excludeItemTypes straight into the Resume query, so a Series
        // (or Season) item only comes back when the client did not rule it out. Only then can it collide with an
        // episode of its own series without any duplicate episode existing.
        var seriesPossible = resume && CanListSeries(context.HttpContext.Request.Query);

        // Next Up: an abandoned episode (e.g. started, then you finished a later one) is the one Next Up should offer.
        // Jellyfin itself skips episodes that have a resume position when enableResumable=false (Moonfin sends that),
        // so turn it back on. Series that really are in progress are still hidden by the filter (no duplicates), and an
        // abandoned episode that is offered starts over from the beginning (see Reshape).
        var restart = !resume && info.Abandoned.Count > 0 ? info.Abandoned : null;
        var forceResumable = restart is not null
            && Declares(context.ActionDescriptor, "enableResumable")
            && args.TryGetValue("enableResumable", out var er)
            && er is false;

        if (extra == 0 && !seriesPossible && restart is null)
        {
            return default; // nothing to hide: Jellyfin's request runs exactly as the client sent it
        }

        if (forceResumable)
        {
            args["enableResumable"] = true;
        }

        // The window is fetched from the top (so duplicates are judged the same way on every page)
        // and widened by the most items that can be removed, so the page is still full afterwards.
        // Continue Watching can additionally lose one Series item per episode it shows (a Series item that
        // collides with an episode of the same series), so when such items can appear it is widened by the window end as well.
        if (limit is not null)
        {
            args["limit"] = (int)Math.Min(int.MaxValue, (long)end + extra + (seriesPossible ? end : 0));
        }

        if (start > 0)
        {
            args["startIndex"] = 0;
        }

        return new(kind, start, end, hidden, drop, restart, user);
    }

    private void Reshape(ObjectResult holder, QueryResult<BaseItemDto> result, in Plan plan)
    {
        var raw = result.Items as IReadOnlyList<BaseItemDto> ?? result.Items?.ToList() ?? new List<BaseItemDto>();
        var seen = plan.Kind == Kind.Resume ? new HashSet<Guid>() : null;

        // One pass builds the page. It is only allocated when the response will differ from Jellyfin's own:
        // the window is not the whole response, or an item is dropped (then it starts as a copy of what came before).
        var page = plan.Start > 0 || raw.Count > plan.End
            ? new List<BaseItemDto>(Math.Min(raw.Count, plan.End - plan.Start))
            : null;
        int kept = 0, removed = 0;
        List<BaseItemDto>? restart = null;

        for (var i = 0; i < raw.Count; i++)
        {
            var item = raw[i];
            var key = KeyOf(item);

            // Resume: the item is abandoned, or its series is already taken by an earlier (newer) item.
            // Next Up: the series is already in progress. An abandoned item must not take the series (checked first).
            if (plan.Drop?.Contains(item.Id) == true
                || (key != Guid.Empty && (seen is null ? plan.Hidden?.Contains(key) == true : !seen.Add(key))))
            {
                removed++;
                if (page is null)
                {
                    page = new List<BaseItemDto>(raw.Count); // here the window is the whole response: all earlier items belong in it
                    for (var j = 0; j < i; j++)
                    {
                        page.Add(raw[j]);
                    }
                }

                continue;
            }

            var inWindow = kept >= plan.Start && kept < plan.End;
            if (page is not null && inWindow)
            {
                page.Add(item);
            }

            // Next Up offers an abandoned episode: it starts over from the beginning.
            if (inWindow && plan.Restart?.Contains(item.Id) == true)
            {
                (restart ??= new List<BaseItemDto>()).Add(item);
            }

            kept++;
        }

        if (restart is not null)
        {
            Restart(plan.User, restart);
        }

        if (page is null)
        {
            return; // nothing dropped and the response already is the requested window: leave it as it is
        }

        // Estimated total: the server total minus what we removed (exact if we fetched everything).
        // Only what was really removed from the response counts: the per-user lookup covers the whole library, while
        // the client's own filters (parentId, searchTerm...) can make the response a subset, so using its counts here
        // could push the total BELOW the real one. Never below what the client has already been given.
        var total = result.TotalRecordCount;
        if (total > 0 && removed > 0) // 0 = the client turned the total off
        {
            total = Math.Max(total - removed, plan.Start + page.Count);
        }

        if (removed > 0 && First(1 << (int)plan.Kind))
        {
            log.LogInformation("ResumeDedupe: {Kind} filtered ({Before} -> {After} items). Working.", plan.Kind, raw.Count, page.Count);
        }

        holder.Value = new QueryResult<BaseItemDto>(plan.Start, total, page);
    }

    /// <summary>
    /// Resets the resume position of abandoned episodes that Next Up is offering, so they start from the beginning.
    /// Only reached for an in-progress episode that is older than a finished episode of the same series, and it happens
    /// once: afterwards the episode has no resume position any more. The response items are updated as well, so the
    /// client sees the reset straight away. A failure here never affects the response.
    /// </summary>
    private void Restart(Guid userId, List<BaseItemDto> items)
    {
        try
        {
            var user = services.GetService<IUserManager>()?.GetUserById(userId);
            if (user is null
                || services.GetService<ILibraryManager>() is not { } library
                || services.GetService<IUserDataManager>() is not { } data)
            {
                return;
            }

            foreach (var dto in items)
            {
                if (library.GetItemById(dto.Id) is { } item
                    && data.GetUserData(user, item) is { PlaybackPositionTicks: > 0 } userData)
                {
                    userData.PlaybackPositionTicks = 0;
                    data.SaveUserData(user, item, userData, UserDataSaveReason.UpdateUserData, CancellationToken.None);
                }

                if (dto.UserData is { } shown)
                {
                    shown.PlaybackPositionTicks = 0;
                    shown.PlayedPercentage = null;
                }
            }

            Cache.TryRemove(userId, out _); // the in-progress set changed
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // ------------------------------------------------------------ USER QUERY

    private Info? GetInfo(Guid user)
    {
        var now = Environment.TickCount64;
        if (Cache.TryGetValue(user, out var hit) && now - hit.At <= TtlMs)
        {
            return hit.Value.Value;
        }

        // Kept off the hit path so cache hits allocate no closures. One entry per user; the bound only matters
        // for callers that send made-up user ids (API keys), which would otherwise grow it without limit.
        if (Cache.Count > MaxCached)
        {
            Cache.Clear();
        }

        return Cache.AddOrUpdate(
            user,
            _ => Fresh(user, now),
            (_, old) => now - old.At > TtlMs ? Fresh(user, now) : old).Value.Value;
    }

    private Entry Fresh(Guid user, long now) => new(now, new(() => Load(user)));

    /// <summary>
    /// In-progress episodes (newest first, no DTOs) minus the abandoned ones: an episode last played before the
    /// series' most recent finished episode. Finished episodes are read newest first and only until they get older
    /// than the oldest in-progress one, so the second query stops early and costs almost nothing.
    /// </summary>
    private Info? Load(Guid userId)
    {
        try
        {
            var user = services.GetService<IUserManager>()?.GetUserById(userId);
            if (user is null
                || services.GetService<ILibraryManager>() is not { } library
                || services.GetService<IUserDataManager>() is not { } data)
            {
                return null;
            }

            var live = new List<(Guid Id, Guid Series, DateTime Played)>();
            var oldest = DateTime.MaxValue;
            foreach (var item in library.GetItemList(Episodes(user, inProgress: true)))
            {
                if (item is Episode { SeriesId: var id } && id != Guid.Empty)
                {
                    var played = data.GetUserData(user, item)?.LastPlayedDate ?? DateTime.MaxValue; // no date: never abandoned
                    live.Add((item.Id, id, played));
                    oldest = played < oldest ? played : oldest;
                }
            }

            var series = new HashSet<Guid>();
            var abandoned = new HashSet<Guid>();
            var extra = 0;
            if (live.Count == 0)
            {
                return new Info(series, 0, abandoned);
            }

            var finished = new Dictionary<Guid, DateTime>(); // newest first, so the first one seen per series is its latest
            foreach (var item in library.GetItemList(Episodes(user, inProgress: false)))
            {
                if (item is Episode { SeriesId: var id }
                    && data.GetUserData(user, item)?.LastPlayedDate is { } played)
                {
                    if (played < oldest)
                    {
                        break; // everything after this is older than every in-progress episode
                    }

                    finished.TryAdd(id, played);
                }
            }

            foreach (var (id, seriesId, played) in live)
            {
                if (finished.TryGetValue(seriesId, out var last) && played < last)
                {
                    abandoned.Add(id);
                }
                else if (!series.Add(seriesId))
                {
                    extra++;
                }
            }

            return new Info(series, extra, abandoned);
        }
        catch (Exception ex)
        {
            if (First(LoadFail))
            {
                log.LogWarning(ex, "ResumeDedupe: could not query in-progress episodes; requests are left untouched");
            }

            return null;
        }
    }

    /// <summary>Same query Continue Watching uses (in progress) or its finished-episodes mirror, newest first, no DTOs.</summary>
    private static InternalItemsQuery Episodes(User user, bool inProgress) => new(user)
    {
        IsResumable = inProgress ? true : null,
        IsPlayed = inProgress ? null : true,
        OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
        Recursive = true,
        IncludeItemTypes = [BaseItemKind.Episode],
        IsVirtualItem = false,
        CollapseBoxSetItems = false,
        IncludeOwnedItems = true,
        EnableTotalRecordCount = false,
        DtoOptions = new DtoOptions(false),
        Limit = Scan
    };

    // --------------------------------------------------------------- HELPERS

    private static Kind Classify(HttpRequest request)
    {
        var path = request.Path.Value;
        if (path is null || path.Length < 13)
        {
            return Kind.None;
        }

        // Almost every API request ends here: only routes ending in "e" (Resume) or "p" (NextUp) continue.
        return (path[^1] | 0x20) switch
        {
            'e' when Ends(path, "/Items/Resume") || Ends(path, "/UserItems/Resume") => Kind.Resume,
            'p' when Ends(path, "/Shows/NextUp") && !request.Query.ContainsKey("seriesId") => Kind.NextUp, // not a series page
            _ => Kind.None
        };
    }

    /// <summary>
    /// The path is not enough: the action behind it must be a controller action returning a
    /// QueryResult of BaseItemDto and taking startIndex and limit. Anything else is not ours to touch.
    /// </summary>
    private static bool IsExpectedAction(ActionExecutingContext context)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor { MethodInfo.ReturnType: var type })
        {
            return false;
        }

        return (type == typeof(ActionResult<QueryResult<BaseItemDto>>)
                || type == typeof(QueryResult<BaseItemDto>)
                || type == typeof(Task<ActionResult<QueryResult<BaseItemDto>>>))
            && Declares(context.ActionDescriptor, "startIndex")
            && Declares(context.ActionDescriptor, "limit");
    }

    // ActionArguments only holds parameters the client actually sent, so the action's declared parameters are checked instead.
    private static bool Declares(ActionDescriptor action, string name)
    {
        foreach (var parameter in action.Parameters)
        {
            if (string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The request's user. The token rules; if the request names another user (admin viewing another account)
    /// we leave it alone. With an API key (no user token) the request's userId applies.
    /// </summary>
    private static bool TryGetUser(ActionExecutingContext context, out Guid user)
    {
        var asked = context.ActionArguments.TryGetValue("userId", out var arg) && arg is Guid g ? g : Guid.Empty;
        if (Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var self) && self != Guid.Empty)
        {
            user = self;
            return asked == Guid.Empty || asked == self;
        }

        user = asked;
        return asked != Guid.Empty;
    }

    /// <summary>Continue Listening/Reading (mediaTypes without Video) has no episodes to deduplicate.</summary>
    private static bool WantsVideo(IQueryCollection query)
    {
        var any = false;
        foreach (var value in query["mediaTypes"])
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (value.Contains("Video", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            any = true;
        }

        return !any;
    }

    /// <summary>
    /// Can this Resume request return a Series or Season item? Jellyfin applies the request's own filters:
    /// a non-empty mediaTypes (Series/Season have no video media type) or an includeItemTypes without Series/Season
    /// or an excludeItemTypes naming both rules them out. The official web client sends mediaTypes=Video.
    /// When in doubt the answer is yes (the safe side: the page is widened).
    /// </summary>
    private static bool CanListSeries(IQueryCollection query)
    {
        if (HasValue(query["mediaTypes"]))
        {
            return false;
        }

        if (HasValue(query["includeItemTypes"]) && !Names(query["includeItemTypes"], "Series", "Season", any: true))
        {
            return false;
        }

        return !Names(query["excludeItemTypes"], "Series", "Season", any: false);
    }

    private static bool HasValue(Microsoft.Extensions.Primitives.StringValues values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Does the comma-separated list name <paramref name="a"/> or <paramref name="b"/> (any) / both (!any)?</summary>
    private static bool Names(Microsoft.Extensions.Primitives.StringValues values, string a, string b, bool any)
    {
        bool hasA = false, hasB = false;
        foreach (var value in values)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var part in value.Split(','))
            {
                var name = part.Trim();
                hasA |= name.Equals(a, StringComparison.OrdinalIgnoreCase);
                hasB |= name.Equals(b, StringComparison.OrdinalIgnoreCase);
            }
        }

        return any ? hasA || hasB : hasA && hasB;
    }

    /// <summary>Episodes/seasons count toward their series; a Series item (Jellyfin 12.2+) counts for itself.</summary>
    private static Guid KeyOf(BaseItemDto item) => item.Type switch
    {
        BaseItemKind.Episode or BaseItemKind.Season => item.SeriesId ?? Guid.Empty,
        BaseItemKind.Series => item.Id,
        _ => Guid.Empty
    };

    private static bool Ends(string path, string suffix) => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static int? Int(IDictionary<string, object?> args, string key) => args.TryGetValue(key, out var v) && v is int i ? i : null;

    /// <summary>True only the first time this flag is raised (for log-once messages).</summary>
    private static bool First(int bit) => (Volatile.Read(ref _once) & bit) == 0 && (Interlocked.Or(ref _once, bit) & bit) == 0;

    private void Fail(Exception ex)
    {
        if (First(Failed))
        {
            log.LogWarning(ex, "ResumeDedupe: failed to filter a request; the original response is kept (logged once per run)");
        }
    }
}
