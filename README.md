# Resume Dedupe

[![build](https://github.com/TwinJBrother/resume-dedupe/actions/workflows/main.yml/badge.svg)](https://github.com/TwinJBrother/resume-dedupe/actions/workflows/main.yml)
![Version](https://img.shields.io/badge/version-3.2.4-blue)
![Jellyfin](https://img.shields.io/badge/Jellyfin-12.x-00a4dc)
![.NET](https://img.shields.io/badge/.NET-10.0-512bd4)

**A server-side Jellyfin plugin that shows only one episode per series in *Continue Watching* and removes already-in-progress series from *Next Up*.**

Because the filtering happens on the server, it works in every client that uses the standard Jellyfin endpoints, including **Moonfin**, **Wholphin**, **AFinity**, and others. There is nothing to configure and nothing to install on the client side.

---

## Table of Contents

- [The problem](#the-problem)
- [What the plugin does](#what-the-plugin-does)
- [Compatibility](#compatibility)
- [Installation](#installation)
  - [Option 1: Jellyfin plugin repository (recommended)](#option-1-jellyfin-plugin-repository-recommended)
  - [Option 2: Manual installation](#option-2-manual-installation)
- [Verifying it works](#verifying-it-works)
- [Behavior in detail](#behavior-in-detail)
- [Known limitations](#known-limitations)
- [Troubleshooting](#troubleshooting)
- [How it works (technical overview)](#how-it-works-technical-overview)
- [Building from source](#building-from-source)
- [Releasing a new version](#releasing-a-new-version)
- [Project structure](#project-structure)
- [Contributing](#contributing)

---

## The problem

Jellyfin's default behavior has two annoyances for people who binge TV shows:

1. **Continue Watching** can list several partially watched episodes of the *same* series, which clutters the row.
2. **Next Up** can suggest the next episode of a series you are *already* in the middle of, duplicating what Continue Watching already shows.

Resume Dedupe fixes both without touching your library, your watch data, or your clients.

## What the plugin does

| Row | Endpoint(s) | Behavior |
|---|---|---|
| **Continue Watching** | `/UserItems/Resume`, `/Items/Resume` | Keeps **one episode per series**: the most recently played one. |
| **Next Up** | `/Shows/NextUp` (without `seriesId`) | Hides every series that already has an episode in progress. |

Additional guarantees:

- **Minimal footprint.** A request is only changed when there is something to remove. If there is nothing to hide, the request, its arguments and the response are left exactly as Jellyfin produced them. The one extra case is a Continue Watching request that can list `Series` items (see below): it is widened, but its response is only replaced when an item is actually dropped.
- **Strictly scoped.** A request is handled only if its path matches *and* the action behind it is the expected Jellyfin one (it returns a `QueryResult<BaseItemDto>` and takes `startIndex` and `limit`). Anything else is passed through untouched.
- **No cap.** The client's own `limit` and `startIndex` are respected. The plugin never shortens a list on its own.
- Movies and other non-episode items are left untouched.
- Pagination keeps working: pages stay full after duplicates are removed.
- If anything goes wrong, the **original, unmodified response** is returned. The plugin never breaks the Jellyfin API.
- Non-matching API requests are passed through with essentially zero overhead.

## Compatibility

| Requirement | Value |
|---|---|
| Jellyfin server | **12.0 or newer** (`targetAbi` `12.0.0.0`) |
| Runtime | .NET 10 |
| Clients | Any client that uses `/UserItems/Resume`, `/Items/Resume` and `/Shows/NextUp` (Moonfin, Wholphin, AFinity, the official web client, and others) |

> Items of type `Series` (and `Season`) appearing in Continue Watching (Jellyfin 12.1+) are also handled: each counts as its own series. Jellyfin only lists them when the client does not restrict the request with `mediaTypes` or `includeItemTypes`; the official web client sends `mediaTypes=Video`, so it never receives them.

## Installation

### Option 1: Jellyfin plugin repository (recommended)

> The GitHub repository must be **public** for Jellyfin to download the manifest and the plugin zip.

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add a new repository:

   ```
   https://github.com/TwinJBrother/resume-dedupe/releases/latest/download/manifest.json
   ```

2. Go to **Dashboard → Plugins → Catalog**, find **Resume Dedupe**, and click **Install**.
3. **Restart Jellyfin.** (On a seedbox, restart the app slot.)

If you previously installed an older version manually, uninstall it first (or delete its folder under `<config>/plugins/`) before installing from the repository.

### Option 2: Manual installation

1. Download `ResumeDedupe_<version>.zip` from the [Releases](https://github.com/TwinJBrother/resume-dedupe/releases) page.
2. Extract it into a new folder inside your Jellyfin plugins directory, e.g.:

   ```
   <config>/plugins/ResumeDedupe_3.2.4.0/
   ├── Jellyfin.Plugin.ResumeDedupe.dll
   └── meta.json
   ```

3. Restart Jellyfin.

## Verifying it works

Check the Jellyfin log and search for `ResumeDedupe`. On first use you should see:

```
ResumeDedupe: Resume filtered (N -> M items). Working.
ResumeDedupe: NextUp filtered (N -> M items). Working.
```

These lines are logged **once per server run, per endpoint**, the first time something is actually filtered.

## Behavior in detail

### Continue Watching

- Only requests that include video are processed. Requests whose `mediaTypes` contain no `Video` (e.g. *Continue Listening* / *Continue Reading*) are ignored.
- For each series, the **first** episode in Jellyfin's own order is kept, and Jellyfin lists Continue Watching most recently played first. The other in-progress episodes of that series are dropped.
- Episodes and seasons are grouped by their `SeriesId`. Movies and other item types are never removed.
- A request **without a `limit`** already returns the whole list, so it is deduplicated as is: its arguments are not widened (if a `startIndex` was given, the window is cut from the filtered list).
- A request **with a `limit`** is widened when there is something to remove, and also whenever the request can return `Series` or `Season` items (no `mediaTypes`, and `includeItemTypes`/`excludeItemTypes` do not rule them out). Such an item can collide with an episode of the same series even when the user has no duplicate episodes, and that cannot be known beforehand. If the client rules them out (for example `mediaTypes=Video`) and nothing is duplicated or abandoned, the request is not touched at all. If nothing ends up being dropped, the response is left exactly as Jellyfin produced it.
- Both cases use the per-user lookup (cached for 2 seconds) to find abandoned episodes.

### Next Up

- Series that currently have an in-progress episode are hidden from the row. If there are none, the request is not changed.
- Requests for a **specific series** (`seriesId` present, e.g. a series detail page) are left alone.

### Which user

- The user is identified from the access token. With an API key (no user token), the `userId` from the request is used.
- If the request names a *different* user than the token (e.g. an admin viewing another account), or no user can be identified, the request is **left completely untouched**, for both rows. Nothing is logged for this: it is normal.

### Pagination

Clients like Wholphin and Moonfin page through lists with `startIndex` + `limit`. When there is something to remove, the plugin works on the window `[startIndex, startIndex + limit)`:

1. Jellyfin is asked for the list from the top, up to the window end plus the known duplicates. When the request can list `Series`/`Season` items, the window end is added once more for Continue Watching, which covers the worst case in which every shown episode also has a `Series` item twin.
2. That head is deduplicated and the requested window is cut from it, with an adjusted `TotalRecordCount`.

For Next Up, hidden series are an exact upper bound on removed items (one per series), so no extra headroom is used. This avoids extra cost, since computing "next episode" per series is the expensive part.

When the request has no `limit`, the limit is not widened: Jellyfin's full list is filtered and, if a `startIndex` was given, the window is cut from it.

## Known limitations

- **Home Screen Sections plugin:** rows produced by that plugin are *not* filtered.
- **Abandoned episodes:** an in-progress episode last played *before* the most recent episode you finished in the same series (e.g. you stopped ep. 10 halfway, then went back and finished ep. 6) is treated as abandoned: it leaves Continue Watching and no longer keeps the series out of Next Up. An in-progress episode that is your latest activity still behaves as before.
- **Abandoned episode offered in Next Up starts over:** when Next Up offers an abandoned episode (you started it, then finished a later episode of the same series), its resume position is reset to 0 so it plays from the beginning. This is the only place where the plugin writes watch data. It happens once per episode, and only when the episode is really offered in a Next Up page.
- **Abandoned episodes in Next Up:** when abandoned episodes exist, a Next Up request that sent `enableResumable=false` is changed to `true`, so Jellyfin can offer the abandoned episode as the next one (it skips episodes with a resume position otherwise). Series with a live in-progress episode are still hidden.
- **Hiding on the client:** if you "Hide" the most recent episode of a series in your client, the series disappears from that row.
- **Other filtering plugins:** do not use Resume Dedupe together with another plugin that also filters Continue Watching or Next Up.
- **Other users:** an admin viewing another account sees Jellyfin's unmodified rows.
- **Rows that Continue Watching does not show:** the set of "in-progress" series used by Next Up comes from the plugin's own query, not from the Continue Watching request the client made. If the client filters Continue Watching differently (`excludeActiveSessions`, `parentId`, `includeItemTypes`, `searchTerm`), a series can be hidden from Next Up without appearing in Continue Watching.
- **Estimated totals:** `TotalRecordCount` is the server total minus the items removed from the fetched head (only what was really removed counts, never the lookup's own counts, because the client's filters can make the response a subset of what the lookup sees). It is exact when the whole list was fetched; otherwise it can be high (in simulations, in roughly one request in six, usually by a few items), which at worst gives some empty trailing pages. It is never lower than what the client has already received.
- **Scan range:** at most **150** (`Scan`) in-progress episodes per user are inspected when computing duplicates and the hidden-series set. If a user has more than that, duplicates older than the 150th are not anticipated, so a duplicate can still appear in Continue Watching (or a series stay in Next Up), and a page can come up a few items short. The same limit applies to finished episodes when detecting abandoned ones: if more than 150 episodes were finished after an abandoned one, it is not detected (it behaves as before).
- **Abandoned detection is a heuristic:** any episode of the series finished (or marked as watched) after the in-progress one makes it "abandoned", including a rewatch or "Mark as played" of an older episode.
- **Next Up cost:** a Next Up request that has a `limit` is widened by the number of series in progress, so users with many in-progress series make Jellyfin compute more next episodes than it normally would.
- **Series items and Next Up:** the per-user lookup only reads episodes, so a `Series` item that is in progress on its own (with no in-progress episode of that series) is deduplicated in Continue Watching but does not hide its series from Next Up. This is deliberate. In Jellyfin 12.x a series counts as "resumable" when it has both a played and an unplayed episode, not because of a playback position, so hiding every such series from Next Up would empty that row for clients that never show `Series` items in Continue Watching. Next Up cannot know which client made the Continue Watching request, so the plugin only hides series that have an episode in progress.
- **Lookup failure:** if the per-user query of in-progress episodes fails, requests that need it are left untouched (no deduplication) until it works again.
- **No settings page:** version 3.x intentionally has no configuration UI.

## Troubleshooting

Look for these messages in the Jellyfin log (search for `ResumeDedupe`):

| Log message | Meaning |
|---|---|
| *"unexpected response"* | The endpoint returned something other than the expected result type. Nothing was changed. |
| *"could not query in-progress episodes"* | The per-user lookup of in-progress episodes failed; requests are left untouched. |
| *"matched the path but not the expected Jellyfin action"* | A route ending in one of the three paths is not the Jellyfin action the plugin knows (another plugin's route, or Jellyfin changed it). It was not touched. |
| *"failed to filter a request"* | An unexpected error happened while filtering. The original response was returned, so the Jellyfin API keeps working normally. Logged once per run. |

If you see "unexpected response", "could not query", "matched the path but not the expected Jellyfin action", or "failed to filter", please [open an issue](https://github.com/TwinJBrother/resume-dedupe/issues) and include the log line.

**Plugin not appearing after install?** Confirm you are running Jellyfin 12.x and that you restarted the server.

**Nothing seems filtered?** Make sure the client actually calls the standard endpoints (rows from other plugins are not covered), that no other plugin is also modifying these rows, and that the request is for the logged-in user.

## How it works (technical overview)

Resume Dedupe registers a single **MVC action filter** (`IAsyncActionFilter`) as a singleton through `PluginServiceRegistrator`:

```csharp
services.AddSingleton<ResumeDedupeFilter>();
services.Configure<MvcOptions>(o =>
    o.Filters.Add(new ServiceFilterAttribute(typeof(ResumeDedupeFilter)) { IsReusable = true }));
```

The filter is marked reusable, so MVC caches it per action instead of rebuilding the filter pipeline on every request.

Because it works on the controller's result *objects* (`QueryResult<BaseItemDto>`) rather than on response bytes, gzip compression and reverse proxies cannot interfere with it.

**Request flow**

1. **Classify.** A cheap, synchronous check on the request path decides whether this is Resume, Next Up, or neither. Most API requests exit here with a single character test and a call to `next()`.
2. **Verify.** The action behind the path must be a controller action returning `QueryResult<BaseItemDto>` with `startIndex` and `limit` arguments. Otherwise the request is passed through.
3. **Prepare (before the action).** Decide whether there is anything to remove (or, for Continue Watching, whether the request can list `Series`/`Season` items). If not, stop: nothing is changed. If so, widen `limit` and reset `startIndex` to 0 so the final window is still full.
4. **Execute.** The normal Jellyfin action runs.
5. **Reshape (after the action).** Remove duplicates (Resume) or hidden series (Next Up), slice the requested window, and recompute the total.

**Design details**

- **One light query per user, only when needed.** In-progress episodes (at most `Scan`) are loaded without DTOs (`DtoOptions(false)`) via `ILibraryManager`. The result is cached for **2 seconds** per user (one small entry per user) and shared between both endpoints. Concurrent requests share one load through `Lazy<T>`.
- **Order assumption.** Continue Watching is deduplicated by keeping the first item of each series, which relies on Jellyfin listing it most recently played first (it does, and the per-user query asks for the same order).
- **Fail-safe.** Arguments are rewritten only at the end of `Prepare`. Any exception results in the original response being returned (logged once per run), so the Jellyfin API keeps working.
- **Light state.** One log-once flag word (`Interlocked`) and a tiny per-user cache; no timers and no background work.

**Key constants** (`ResumeDedupeFilter.cs`)

| Constant | Value | Purpose |
|---|---|---|
| `Scan` | 150 | How far back duplicates are looked for; also the most episodes read per user |
| `TtlMs` | 2000 | Per-user cache lifetime (ms) |

## Building from source

**Prerequisites:** [.NET 10 SDK](https://dotnet.microsoft.com/download)

```bash
git clone https://github.com/TwinJBrother/resume-dedupe.git
cd resume-dedupe

dotnet publish ResumeDedupe-plugin/ResumeDedupe/ResumeDedupe.csproj \
  -c Release -o out --nologo -p:DebugType=none
```

The output is `out/Jellyfin.Plugin.ResumeDedupe.dll`. For a manual install, prefer the zip from the Releases page: its `meta.json` carries the version, which the copy in the repository does not.

The project references `Jellyfin.Controller` `12.0.0` with `ExcludeAssets="runtime"`, so Jellyfin's own assemblies are not copied to the output.

## Releasing a new version

Releases are fully automated by the GitHub Actions workflow in `.github/workflows/main.yml`. It runs on every push to `main` and can also be triggered manually (`workflow_dispatch`).

The workflow:

1. Sets up .NET 10 and publishes the project.
2. Reads the version from `ResumeDedupe.csproj` and writes it (with a timestamp) into the `meta.json` that goes inside `ResumeDedupe_<version>.zip`, next to `Jellyfin.Plugin.ResumeDedupe.dll`.
3. Computes the zip's **MD5 checksum** and generates a Jellyfin-compatible `manifest.json` (GUID, name, description, category, `targetAbi`, `sourceUrl`, checksum, timestamp).
4. Publishes a GitHub Release tagged `v<version>` with both files attached.

Because the repository URL points at `releases/latest/download/manifest.json`, Jellyfin always sees the newest release.

**To ship a new version, change `<Version>` in `ResumeDedupe-plugin/ResumeDedupe/ResumeDedupe.csproj` and push to `main`.** That is the only place the version lives.

## Project structure

```
resume-dedupe/
├── .github/
│   └── workflows/
│       └── main.yml                 # Build, package, manifest, and release automation
├── ResumeDedupe-plugin/
│   └── ResumeDedupe/
│       ├── Plugin.cs                # Plugin identity (name, GUID, description)
│       ├── PluginServiceRegistrator.cs  # Registers the filter in the DI container / MVC pipeline
│       ├── ResumeDedupeFilter.cs    # All of the filtering logic
│       ├── ResumeDedupe.csproj      # net10.0 project, Jellyfin.Controller 12.0.0, the plugin <Version>
│       └── meta.json                # Plugin metadata (the version is injected at build time)
└── README.md
```

## Contributing

Issues and pull requests are welcome. When reporting a problem, please include:

- Your Jellyfin version and the client you use
- The relevant `ResumeDedupe` lines from the Jellyfin log
- What you expected to see versus what you got
