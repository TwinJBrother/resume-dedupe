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

namespace Jellyfin.Plugin.ResumeDedupe;

/// <summary>
/// Continue Watching (/UserItems/Resume): one episode per series, most recent first.
/// Next Up (/Shows/NextUp): hides series that already have an episode in progress.
///
/// Design rule: touch a request only when there is something to remove.
///  - Singleton MVC filter working on objects, never bytes; other requests cost one character test.
///  - A request is handled only if the path matches AND the action behind it is the expected Jellyfin one
///    (returns QueryResult&lt;BaseItemDto&gt;, has startIndex/limit). Otherwise it is passed through untouched.
///  - No cap: the client's own limit/startIndex are respected, nothing is shortened on its own.
///  - Arguments are rewritten only when duplicates/hidden series exist and the client asked for a limit
///    (the window must be fetched from the top and widened so the page stays full after filtering).
///  - Continue Watching without a limit and without a startIndex is deduplicated as is: no extra query, no argument change.
///  - Unknown user, user different from the token, failed lookup, nothing to remove: request left untouched.
///  - One light query per user (no DTOs, at most <see cref="Scan"/> episodes), cached 2 s, shared by both rows.
///  - Relies on Jellyfin listing Continue Watching newest first (it does). Any failure keeps the original response.
/// </summary>
public sealed class ResumeDedupeFilter(ILogger<ResumeDedupeFilter> log, IServiceProvider services)
    : IAsyncActionFilter
{
    // Scan: how far back duplicates are looked for. Pad: headroom for Series items in Continue Watching.
    private const int Scan = 150, Pad = 10;
    private const long TtlMs = 2_000;
    private const int MaxCached = 256; // users kept in the cache; past this it is simply emptied (it refills on demand)

    // One-time log flags, one bit each. Bits 2 and 4 are the per-kind "Working" notices (1 << Kind).
    private const int NotExpected = 8, BadType = 16, LoadFail = 32, Failed = 64;

    private static readonly ConcurrentDictionary<Guid, Entry> Cache = new();
    private static int _once;

    private enum Kind : byte { None, Resume, NextUp }

    /// <summary>The window [Start, End) the client asked for and the series to hide. Kind.None = leave untouched.</summary>
    private readonly record struct Plan(Kind Kind, int Start, int End, HashSet<Guid>? Hidden);

    /// <summary>Series with an episode in progress, and how many episodes exceed one per series.</summary>
    private sealed record Info(HashSet<Guid> Series, int Extra);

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

        HashSet<Guid>? hidden = null;
        var extra = 0;

        // Continue Watching without a limit and starting at the top already returns the whole list: it can be
        // deduplicated as is, with no lookup. Everything else needs to know how much there is to remove.
        if (!resume || limit is not null || start > 0)
        {
            if (!TryGetUser(context, out var user) || GetInfo(user) is not { } info)
            {
                return default;
            }

            hidden = resume ? null : info.Series;
            extra = resume ? info.Extra : info.Series.Count;
            if (extra == 0)
            {
                return default; // nothing to remove: Jellyfin's request runs exactly as the client sent it
            }
        }

        // The window is fetched from the top (so duplicates are judged the same way on every page)
        // and widened by the most items that can be removed, so the page is still full afterwards.
        if (limit is not null)
        {
            args["limit"] = (int)Math.Min(int.MaxValue, (long)end + extra + (resume ? Pad : 0));
        }

        if (start > 0)
        {
            args["startIndex"] = 0;
        }

        return new(kind, start, end, hidden);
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

        for (var i = 0; i < raw.Count; i++)
        {
            var item = raw[i];
            var key = KeyOf(item);

            // Resume: the series is already taken by an earlier (newer) item. Next Up: the series is already in progress.
            if (key != Guid.Empty && (seen is null ? plan.Hidden?.Contains(key) == true : !seen.Add(key)))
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

            if (page is not null && kept >= plan.Start && kept < plan.End)
            {
                page.Add(item);
            }

            kept++;
        }

        if (page is null)
        {
            return; // nothing dropped and the response already is the requested window: leave it as it is
        }

        // Estimated total: the server total minus what we removed (exact if we fetched everything).
        // Never below what the client has already been given.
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

    /// <summary>Same query as Continue Watching, but without DTOs: only the series and the count.</summary>
    private Info? Load(Guid userId)
    {
        try
        {
            var user = services.GetService<IUserManager>()?.GetUserById(userId);
            if (services.GetService<ILibraryManager>() is not { } library || user is null)
            {
                return null;
            }

            var query = new InternalItemsQuery(user)
            {
                IsResumable = true,
                OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)], // the same order Continue Watching uses: newest first
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Episode],
                IsVirtualItem = false,
                CollapseBoxSetItems = false,
                IncludeOwnedItems = true,
                EnableTotalRecordCount = false,
                DtoOptions = new DtoOptions(false),
                Limit = Scan
            };

            var series = new HashSet<Guid>();
            var extra = 0;
            foreach (var item in library.GetItemList(query))
            {
                if (item is Episode { SeriesId: var id } && id != Guid.Empty && !series.Add(id))
                {
                    extra++;
                }
            }

            return new Info(series, extra);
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
