# Cshubben – plan

A hub over **GitHub pull requests, Linear issues, error logs and Claude**, plus a place for **notes, ideas and files**.
Windows desktop, .NET 11 / C# 15, Microsoft.UI.Reactor. Sibling to My-hub (Rust/GPUI), which we ported the best parts of and improve.

Last checked against the code on `main` at `8621c07` plus the Do next queue branch (2026-11-30). Everything under "Built" exists in the code and has tests where it is logic.
Nothing here has been proven against a real account unless it says so: see "Not verified".

## Principles
1. **Glanceable, then drillable.** Open the app and know in seconds what needs you; one click to act.
2. **One obvious next step.** Every PR shows the single best action (`NextAction`) as the primary button.
3. **Silence means fine.** Colour is spent only on attention. Healthy states are quiet.
4. **Integrations are one click away**: Ask Claude, create/link a Linear issue, save to notes.
5. **Modern and native.** Win11 look via theme tokens (light/dark/contrast), real controls, keyboard friendly.
6. **UI-agnostic core, tested.** Logic lives in `Cshubben.Core`; UI is thin. CI is the compiler, test runner and camera.
7. **Claude is an assistant, the human decides.** Claude runs with built-in tools off, sees only what it is given (redacted), and nothing is posted without the user pressing a button.
   The one exception is **Automatic reviews** (below): off by default, switched on per person, comment-only and labelled as automatic.

## Architecture (as built)
- `src/Cshubben.Core` (net11.0, no UI): `Features/<Name>/` vertical slices: AutoReview, Cache, Claude, CommandPalette, Diagnostics, Digest, Errors, Feed, GitHub,
  Linear, Notes, Notifications, Pipeline, Review, Settings, Stats, Updates. Plus `Model` (records), `Logic` (NextAction, Overview, ReviewQueue, Age),
  `Data` (`IHubData`, `DemoData`), `Composition` (Claude settings, watch sources), `Shared` (small kernel).
- `src/Cshubben` (net11.0-windows, Reactor): `AppRoot` shell, `Ui/` (Pages, Inspector, Review, Claude, Pipeline, CommandPalette, Kit),
  `Services/` (composition and everything that touches Windows or the network: `AppServices`, `PageRegistry`, `BackgroundWatch`, `TrayHost`,
  `WindowsSecretStore`, `UpdatesVelopack`, the `Error*` loaders and tool host, real and demo data).
- Pages register in `PageRegistry` (one line plus a value in `Page`); `PageDef.Visible` is the generic switch (used by the Errors module).
- `tests/Cshubben.Core.Tests`: about 1300 test cases; `ArchitectureTests` enforce "Core never references UI" and the slice rules.
- Secrets: environment or Windows Credential Manager (`ISecretStore`). Never in the repo, settings.json, tests or logs.
- CI (`ci.yml`): Core tests on Linux, x64 build on Windows, 4 parallel screenshot shards (1920x1080, 1440x900, 1000x760, 640x900; dark theme in shard 4)
  published to the `ci-screenshots` branch. ARM64 only on manual runs and tags. `release.yml` (tags `v*`), `live-smoke.yml` (manual, see below).

## Pages (all exist)
Overview · Feed · Notifications · My PRs · Review queue · Code review · Drift · Errors (optional) · Linear · Notes · Stats · Claude · Settings.
Command palette (Ctrl+K), keyboard shortcut help, responsive icon rail, tray, autostart, toasts.


### Notifications page (`Features/Notifications/NotificationHistory.cs`, `Ui/Pages/NotificationsPage.cs`)
Every toast that was shown is also kept (`NotificationHistoryStore`, `notification-history.json`, newest 200, with when you last looked), so one that was dismissed or missed while the desktop was locked can be read again. The page lists them newest first grouped by day (Today, Yesterday, date), a dot marks those that arrived since the last visit, a row does what a click on the toast did (opens the PR, or the Errors page on that application), and Clear empties the list. The sidebar badge counts the unread ones. Demo: memory only, with four samples. Not built: filtering, muting a kind from a row.
### Start page cockpit (`Composition/StartBrief.cs`, `Features/Start/FlightLane.cs`, `Features/Notes/QuickCapture.cs`, `Ui/Pages/StartParts.cs`)
The Overview answers "what should I do now?" From the top: the date and a short summary the app writes itself (at most three facts, most urgent first; main is called green only after a background check saw it) with Claude's briefing headline under it when one exists, and a ring with the number that needs you; the top queue item as a "Do this first" card with one primary button (its edge takes the item's tone); "Up next" with the rest of the queue; "Your work in flight", your own PRs as chips on Draft · In review · Changes · Blocked · Ready (colour only on Changes, Blocked, Ready); three quiet health tiles (Main, Errors, Linear; grey when fine or not checked yet); and a capture bar (Enter saves a note, Save idea tags it `idea`, PR and Linear references become links). Claude's full briefing and the three PR lists follow below. Pure parts are tested.
### Overview "Do next" queue (`Composition/NeedsYouQueue.cs`, `Ui/Pages/QueueCard.cs`, `Services/WatchSignals.cs`)
One ranked list above the tiles: main red (100), error spike (95), failed deploy (90), your own PR that is blocked by CI or conflicts (80), a re-review (70), feedback
or open threads on your PR (65), a review request (60, +5 when requested from you personally), ready to merge (67), other own-PR steps (45), Linear out of sync (35);
each PR item gains a point per day it has waited, at most 10. Only 3 review requests are listed one by one; the rest are one "N more review requests" row (bots such as dependabot and renovate rank below people, so they end up there). A reason is the short action label plus "last activity N days ago" from 3 days. The top 6 are shown; a row opens the PR, or the Drift, Errors (on that application) or Linear page.
Drift, spike and Linear items come from what `BackgroundWatch` last saw (`WatchSignals`), so they exist only with notifications on and after a check has run (every 3-5 min,
shown at the next refresh); the demo shows a sample. Pure ranking, covered by tests. **Later** on a row hides it until tomorrow 08:00 local (`QueueSnoozeStore`, `queue-snoozes.json`; it comes back by itself or from "Show" under the list; memory only in the demo). The Claude briefing gets the non-PR items (main red, failed deploy, spike, Linear) as an "Outside pull requests" section (`NeedsYouBriefing`), so a spike can lead the briefing. The sidebar badge on Overview is the number of rows in this queue (snoozed ones left out), red when something in it is broken for others (`PageRegistry.OverviewBadge`). Not built: snoozing for a chosen time.

### Favourite people (`Features/Settings/FavoritePeople.cs`, `Services/Favorites.cs`, `Ui/Avatars.cs`)`AppSettings.FavoritePeople` holds GitHub logins (validated, case-insensitive, sorted, at most 60). Their avatar gets a thick accent ring everywhere an avatar is shown (review queue, My PRs, feed, inspector) and a ★ before their name in the PR rows. Add them in Settings, People (a login or a github.com address), or press the star next to the author in the inspector. The demo favours two reviewers so the screenshots show it. Not built: sorting favourites first, a notification only for favourites, a favourites filter.
### Review guides (`Features/Review/ReviewGuides.cs`, `Services/ReviewGuides.cs`, `Ui/Pages/ReviewGuidesCard.cs`)
The user's own notes per organisation ("acme") or repository ("acme/api"), kept in `review-guides.json` in the data folder (not in the repository,
so a pull request's author cannot change them). Every Claude review of that code, automatic ones too, gets the organisation's guide and then the
repository's in the system prompt (`<review_guide>`), and so does the second look; a point from a guide becomes a finding only when the diff breaks it.
Settings, Review guides: add a scope, write the guide (Markdown, at most 12 000 characters, empty removes it), or **Draft with Claude**: Claude reads the
local clones (Read, Grep, Glob; 40 steps, $2) and proposes a guide in four sections (what this is, check in every change, other repositories to check, do
not flag) that the user edits before Save. The card also shows the **base review prompt**, read-only.
**Other repositories**: a review with code may also read every repository in the clones folder (`ClaudeCodeAccess.ReadAlso`: `--add-dir` plus allow
rules for that folder), told they are local copies that can be behind. Secret files (`.env*`, `*.pfx`, `*.pem`, `secrets.json`, `.git/**` …) are refused
by deny rules in every folder Claude may read (checked with Claude Code 2.1.332). Not built: guides shared with the team, a guide per path in a repository.

### Automatic reviews (`Features/AutoReview`, `Composition/AutoReviewPlanner.cs`, `Services/AutoReviewService.cs`, `Ui/Pages/AutoReviewCard.cs`)
A favourite who is also **marked** (Settings, Automatic reviews, or "Let @x ask" in the inspector's Automatic review card) can get a Claude review without the user pressing anything.
Off by default (`AppSettings.AutoReview`); needs "Allow writes to GitHub" and Claude Code, and runs only while the app runs (once per refresh, one review at a time).
- **Who asked counts, not whose code it is**: the actor of the review request, or the author of the comment. Never the user's own pull request or a bot.
  A review request on a draft waits until the draft is ready; a comment that asks is answered on a draft too, because it is an explicit ask.
- **The user can ask for themself**: the same comment ("@me review, please") written by the user starts a review of any pull request, their own and drafts
  too, with nobody marked. It must be newer than the switch (`Since`). Setting oneself as reviewer starts nothing: that is also how a review is taken by hand.
  The posted review then ends "started by @me, who has not read it yet".
- **Trigger 1, review request**: a pending *personal* request in the review queue (`ReviewInfo.RequestedAt` / `RequestedBy`, from the newest `ReviewRequestedEvent`
  for the viewer; a team request does not count). A new request after new commits is a new trigger.
- **Trigger 2, comment**: a conversation comment that mentions the user and has a sentence that uses a word for reviewing, in English or Swedish, as a request
  (`ReviewAsk`: review, PTAL, feedback, take a look, granska, titta, kolla … with a question mark or "please", "can you", "kan du", "gärna", or the word nearly alone;
  not "no need to review", not "thanks for the review" or "your review comments"; quotes, code and HTML comments do not count). Found with its own search
  (`MentionSearch`: `is:pr is:open mentions:<login> updated:>=<since>` with the last 20 comments, at most every 2 min, 7 days back), because the feed keeps only the
  first line of a comment and only covers repositories that already have a listed pull request.
- **Nothing old**: only what was asked after the feature was switched on (`Since`) and after the person was marked (`AutoReviewPerson.Since`).
- **What is posted**: one review with verdict Comment (never Approve or Request changes): a first line that says the review is done and how many
  comments it has ("**Review done: 3 comments on the diff.**", or that the summary is the whole review), Claude's summary, the findings `FindingVerifier` could tie to a line as
  inline comments, what Claude did not see, and "*Automated review by Claude, asked for by @x. @you has not read it yet.*" If GitHub refuses the inline comments the same
  points go into the text. The run is the same as the button's (`Services/ClaudeReviewRun.cs`, shared with the review page): diff, pull request context, lookup tools,
  and the checked-out code when the repository has a local clone (falls back to the diff when the checkout fails). `ClaudeFeature.AutoReview` picks model and effort.
  The prompt is written for the author (`FindingsAudience.Author`: each comment stands on its own), and only findings that survived the second look are posted:
  when the second look fails, nothing is posted and the attempt counts as failed.
- **Guards** (`AutoReviewPlanner`, pure and tested): one review per pull request and pass, a posted review answers every earlier request on that pull request, at most
  `MaxPerDay` (10) in 24 h, two attempts per request, not posted when the head moved or the feature was switched off while Claude was reading. Every request is written to
  `auto-reviews.json` (`AutoReviewStore`, newest 200) *before* work starts, so one request cannot give two reviews; a write that fails stops the review.
- **Telling the user**: a toast and a Notifications row (`NotificationKind.AutoReview`: "Claude reviewed: acme/api #418", "3 comments for @priya"; a failure only
  after the second attempt), and "Recent automatic reviews" in the Settings card. A posted review removes the user from the requested reviewers on GitHub, so the
  pull request leaves the review queue: those lists are the way back.
- **While it runs** (`AutoReviewProgress`, `AutoReviewService.Running` / `Changed`; in memory only): a ring and "Reviewing acme/api #418" above the refresh row in
  the sidebar (only the ring on the icon rail; the tooltip says who asked, the step and the minutes; a click opens the pull request on GitHub), the same review as
  the top row of "Recent automatic reviews" with its step (Reading the pull request, Claude is reviewing, Checking the findings, Posting the review), and a line
  in the inspector of that pull request. A started review that is no longer running reads "Did not finish". The demo shows one running review.
- **Status per pull request** (`AutoReviewStatusOf` in Composition, `Ui/AutoReviewParts.cs`): the review queue shows a pill when there is something to say
  (Claude reviewing, Auto-review queued, Auto-review when ready, Asked before auto-review, blocked, daily limit, Auto-reviewed, failed, retrying, cut short), with
  the full sentence as its tooltip; the inspector shows the same as an "Automatic review" card under the next step, with "Let @x ask" when the person who asked
  is a favourite who is not marked. It follows the planner's rules, so the queue never promises a review the planner will not start. A request made before the
  person was marked (or before the feature was switched on) is not answered, and the card says how to get one anyway. The old ✦ toggle next to the author was
  removed: it looked like "review this now" but changed who may ask.
- **Log** (`Page.AutoReviews`, "Auto reviews" in the sidebar, `AutoReviewLog`): every record by local day, the running one on top, a 7-day summary, the full
  reason when a review was not posted, the commit it read, and buttons to the pull request in the app and on GitHub. Listed once the feature is on or there is a record.
- **Auto-review now** (`AutoReviewTriggerKind.Manual`, `AutoReviewService.RequestNow`, `AutoReviewNowButton`): a button in the inspector's card on any pull
  request that is not the user's own, in two steps (what will be posted in their name, then "Review and post"). The press is the request: it needs writes to
  GitHub and Claude Code, not the switch or a marked person, and not the daily limit. It is queued in memory, goes before planned reviews and starts at once
  when no other review runs; the queue and the card show it as queued until then. After a review the button reads "Auto-review again".
Not built: mentions in the description or in inline review comments, a custom word list, choosing the daily limit in the UI (it is in settings.json), a way to
clear the list. Not verified with a real account: the mention search (`mentions:` with a time, `actor` on the request event), the posted review, cost per review,
and how a prompt injection in a stranger's diff (a favourite can ask on anyone's pull request) shows in the posted summary.

### Inspector (right panel for a PR, full page with Back below 900 px)
Header → status strip → **NEXT STEP** card → quick actions (Approve / Request changes, Ask Claude, Linear issue, Save to notes, GitHub, copy link / Markdown)
→ tabs **Overview · Comments · Files · Pipeline**. Comments (conversation) and Pipeline (timeline, logs, merge with two-step confirm) are built.
**The Files tab is still a "Coming soon" placeholder**: file review happens on the separate **Code review** page, which the NEXT STEP "▶" button opens.

### Code review page (`Features/Review`, `Ui/Review`)
Built: file tree with counts, filter and per-file **Viewed** (synced to GitHub), unified and split diff (split only when wide enough), syntax highlighting
(TextMateSharp, grammar state across hunk lines, built-in fallback), word-level changes, expandable context, generated / lock / minified files collapsed
(`FileKind`), renames and binary / too-large fallback, virtualized rows, **"since my last review"** range with a toggle for the full diff, inline threads with
reply / resolve / unresolve / edit / delete, pending (batched) review comments with one **submit dialog** (Approve / Request changes / Comment), comment drafts
persisted locally, suggested changes with preview and apply (dry run unless writes are allowed), keymap (j/k, n/p, ]/[, s, v, c, a, r, /, `?` help), Ctrl+F search,
size and review-time estimate, and **marking lines (`m`) and asking Claude (`a`)** about only those lines.
**Claude review with checked findings** (`ReviewFindings.cs` in Core, `ReviewWorkspace.Findings.cs`; header button "✦ Claude review", `--findings` for screenshots):
Claude gets the title, description and the diff with a number on every line (`R12:` new file, `L9:` old file; lock, generated, binary and over-size files are named
but not sent) and answers with one JSON object (`summary`, up to 12 `findings` with path, line, side, severity, title, body and a `quote`). `FindingVerifier` then
checks each finding against the diff: the quote must be on the line it names, on that side; a line number that is a little off is moved to the line that has the
quote (the nearest when several do and one is clearly nearest); a quote that is nowhere in the file, a file that is not in the diff or a quote under 4 characters
drops the finding, and the panel lists what was dropped and why. Each surviving finding has **Add as comment** (a draft in the pending review, editable, posted only
on submit), **Go to line** and **Dismiss**. Uses `ClaudeFeature.Review` for model and effort. Like "Ask Claude" it also gets the PR context (`PrContext`: review threads, failing checks, linked issues, repository rules, commits; `Prompts.WithPrContext`) and the PR lookup tools (`PrTools` through `McpToolHost`, with `ToolStatus` under the panel saying whether they worked). What you do with a finding is kept (`FindingOutcomeStore`, `finding-outcomes.json`: used as a comment or dismissed, titles only) and up to 3 of each for the same repository go into the next review prompt as calibration; the panel shows the totals.
**The prompt** (`FindingsPrompts`) is in sections: *input* (everything is data; the description is the author's claim, to check against the diff; description lines
are prefixed with `| ` and cleaned of invisible characters, diff lines carry their marker, so nothing can end a section), *method* (state the premise, attack it,
read removed lines as closely as added ones, look for what is missing), *findings* (only what the change introduces or worsens; one line each, an omission is
anchored on the line that creates the need; the body is trigger, effect and fix; severity says how sure: bug = trigger and wrong result named from code that was
read, risk = depends on something unseen, question, suggestion), one *example* and the *answer* shape. The task is repeated after the data (`Closing`). With tools or
the checked-out code Claude is told to read before it claims (`Prompts.WithPrTools(forFindings: true)`, `CodeWorktree.ReviewPromptRules`), not to read as little as
possible. Links that are not to GitHub are removed from summary, title and body when the answer is read (not from the quote).
**The second look** (`FindingCheck.cs`): the quote check only proves that a finding points at a real line, not that it is true. So the findings that passed it go to a
second run (`FindingCheckPrompts`: the diff and the numbered findings, not the description; own lookup budget, same checkout) that did not write them and is asked to
show that each is wrong: `holds`, `refuted` or `unsure`. `FindingChecker.Apply` drops the refuted ones (the panel says which and why), and an unsettled `bug` becomes
a `risk` that says what could not be confirmed. When the second look fails the findings are shown under a "Not checked" banner. It costs a second run, about as
large as the first. Not built: a review guide per repository or organisation added to the prompt (the place for stack-specific checklists such as tenancy,
EF tracking and consumer retries), separate reviewers per axis (security, spec against the linked issue), feedback from automatic reviews into the calibration.
Not verified with a real review: answer quality, cost, how often the quote check drops a good finding, how often the second look drops a true one.
**Writes off** (the default): the live adapter refuses a write others would see (submit, reply, resolve, edit, delete) with a plain "Nothing was sent" message
instead of simulating it (`ReviewWrites`, `ReviewWritesOffException`, `IReviewData.RefusesWrites`); pending comments and the summary stay as drafts, the submit
dialog is disabled with the reason, and a strip under the header links to Settings. Viewed marks stay local. The demo adapter still simulates in memory.
Not seen in a screenshot yet (the demo never shows it).
Not built: markdown preview and @mentions in the composer, a risk-ordered file list, a way to see or clear the kept outcomes (
the file is plain JSON), a key for the Claude review, a single always-visible "next unresolved thread / unviewed file" button
(`NextUnviewedFile` exists in `ReviewSession`).
Every view should keep "Open on GitHub" one click away.

### Change map (`Features/ChangeMap`, `Ui/ChangeMap`, `Services/ChangeMapLoader.cs`; `--start changemap`)
Answers "which endpoint changed behaviour, and which line shows why?" for a pull request's C# changes, built from the local clone (Settings, Data).
Decisions: the range is the **merge base** of the base branch's tip and the head (GitHub's `baseRefOid` is only the tip; comparing against it blames the PR
for what landed on main later), pinned once and used for symbols, hunks (`git diff -U0`) and source peeks. Code is read from git objects, not a worktree:
`GitCli` frames `git cat-file --batch` output by **bytes** (`GitBatchReader`). Roslyn (`CSharpIndex`) indexes a scope of projects (changed projects, what they
reference, what references them; `ProjectScope`) with framework references only; NuGet types stay unresolved and ASP.NET routes and MassTransit consumers are
recognised by syntax (`EntryPoints`). Ids are project + documentation id, so overloads never merge; `DeclarationMatcher` pairs a changed signature only when it
is unambiguous. `FlowSlicer` walks callers (through interface members) up to the entry points and callees one step **on each side separately**, then overlays
them: an edge is Added or Removed only when the other snapshot has no such call at all, and keeps its call-site line per side. The index is keyed by commit and
exact scope, never by a diff (`SnapshotCache`), and binds call sites lazily by name. `GraphLayout` (pure) lays it out left to right. The page shows the reached
entry points, counts, the range and coverage (projects, files, unresolved call sites, files without an analyzer), the drawing (new calls green, removed calls red
and dashed, implementations dotted), and a side panel with signatures before/after and the source lines of the selected call or member from its pinned commit.
Proven by a git-fixture acceptance test (`ChangeMapAcceptanceTests`). Not built yet (next PRs): contract findings (breaking public API, interfaces, routes,
DTOs with input/output exposure and "no exposure found in analyzed projects" wording), Models and Contracts tabs and the inspector Files tab summary;
crossing reduction, project lanes and a node sheet; TypeScript via a Node analyzer; "Map with Claude" for other languages; minimal-API routes.
Not verified: speed and memory on a large real solution.

## Integrations (all wired to the UI)
- **GitHub** (`Features/GitHub`): GraphQL + REST client, token from env or `gh auth token` (read again after a 401 and by Test connection, on the same
  connection: `GitHubHubData.ReconnectAsync`, so `gh auth login` works without a restart; not tried with a really expired token), feed, PR lists, review data, write actions (merge, approve, comments,
  suggestions) behind "Allow writes to GitHub" in Settings (dry run otherwise), Actions and deployments (Drift), repository directory with watch and Important flags.
- **Linear** (`Features/Linear`): client, page and detail panel, PR↔issue reconciliation, create/link issue from a PR, note or error group.
  Not built: team board / cycle progress view.
- **Claude** (`Features/Claude`; the last Today's briefing is kept in `briefing.json` per GitHub user and shown again after a restart: `BriefingStore`): `claude -p` runner, locator, prompts with untrusted-data framing,
  the system prompt and the MCP configuration in private temp files (`ClaudeRunFiles`; nothing free-form on the command line, because the npm `claude.cmd`
  launcher cut every option after the first line break, limits included; a launcher that would still mangle an option is refused, `UnsafeForLauncher`),
  `--setting-sources user` so a `.claude/settings.json` in the working directory never loads (checked with Claude Code 2.1.332: a project SessionStart hook
  ran in `-p` mode without it, and did not with it; this matters for "Review with code", whose directory is the pull request's own files), model and effort per function (`ClaudeFeature`,
  `AppSettings.ClaudeProfiles`; order: user choice, function default, general setting). Used for the overview briefing, PR summary / explain / questions,
  review draft, code questions, the **Claude page** (`Features/Digest`: summaries of merged PRs for yesterday / 7 / 30 days / this year, free question,
  per-run override; runs only on a button press) and Errors analysis.
- **Notes** (`Features/Notes`): file-backed markdown store with attachments, search, links to PRs and issues, Notes page; Claude answers and drafts can be saved to notes.
  The editor saves by itself (`NoteDraft`: after 1.2 s without typing, when another note is opened and when the page is left; a failed save keeps the note open).
  Delete moves the note and its attachments to `.trash/` in the notes folder for 30 days (`FileNoteStore.TrashDays`) and the list offers Undo (`RestoreAsync`).
  Not built: a view of the trash; autosave and Undo have not been seen in a screenshot.
  `FileNoteStore` keeps the list in memory (the page asks for it on every render): read again after a change through the store, and when the
  folder's names, times or sizes differ, checked at most once a second. Not measured with a real folder of several hundred notes.
  **Diff highlighting:** a hunk of 200 lines or more (`HunkHighlighter.BackgroundFromLines`) is coloured on the thread pool; its rows are drawn
  plain first and again when the colours are ready. Smaller hunks are coloured at once.
- **Notifications** (`Features/Notifications` + `BackgroundWatch`): CI failed, changes requested, re-review, review requested, mention, ready to merge, approved,
  new PR in an important repo, main red, deploy failed, Linear assigned / out of sync, error spike. Mute, quiet hours, digest, seen-set; the first check is a baseline.
  Drift (important repos) every 5 min, Linear every 3 min, errors every 5 min, at every refresh attempt and only while the app runs (the tray keeps it alive).
  Errors and Linear are still checked while GitHub is down, rate limited or rejects the token (`WatchSchedule`; Linear uses the last snapshot); only Drift waits.
  A repo that could not be read keeps its last known state (`WatchDiff.KeepUnread`), so main turning red during an unreadable check is still reported.
- **Stats**: merged PRs by the viewer and reviews given over 12 weeks (GraphQL search); demo data only in `--demo` or without a connection (with a banner).
- **Cache** (`Features/Cache`): disk snapshot cache plus in-memory page caches (`SnapshotCache`, `StaleCache`, `PageCaches`).
- **Diagnostics**: Settings card and `Cshubben.exe --smoke` (read-only report to `smoke-report.txt`); failure classifier with calm error and empty states.
- **GitHub API budget** (`Features/GitHub/ApiBudget.cs`, `GitHubRest`): Drift and check reads use `GetCachedAsync`, which remembers the answer and
  its ETag and asks "changed since?" the next time; a 304 comes back from memory and does not count against the hourly budget (checked against
  GitHub: three conditional reads, 304 each, used count unchanged). When GitHub refuses a request because of a limit, `RateLimitGate` holds every
  later request of that kind until the reset (a secondary limit holds everything for Retry-After, or a minute), so nothing keeps asking; the
  refusal carries the time (`RetryAt`). Background work (the Drift check, prefetch of Drift and Stats) also stands back when under a tenth of the
  hour's budget is left (`ApiBudget.Low`). Not verified: a real rate limit in the running app.
- **Robust start** (`Program.cs`): one app per data folder (`SingleInstance`: named mutex; a second start asks the first to show its window and
  ends, waiting 3 s first so a restart after an update still works; `--demo` and `--smoke` are exempt). A settings file that cannot be used is
  never saved over without a copy (`FileSettingsStore.LoadIssue`: `settings.damaged-<time>.json` at load, `settings.unread-<time>.json` before
  the first save; 5 of each kept) and the shell says so. Errors nothing caught are saved to `logs/crash-<time>.txt` in the data folder
  (`CrashLog`, tokens removed, 10 kept; also a check in the diagnostics report). One error on the UI thread is survived with a notice, three
  within 10 s end the app (`CrashPolicy`).
  Not verified: the real app started twice (the guard was run with real processes in a test harness only), a real crash in the running app, and the
  buttons of the two notices (the strips themselves were seen in a local screenshot).

## Errors module (optional, off by default: `AppSettings.Errors.Enabled`)
Goal: see when errors spike per application, tie the spike to the deploy that probably caused it, and let Claude analyse it. Off means no sidebar or palette
entry, no background work and no token.

Built:
- **Sources**: Grafana/Loki through Grafana's datasource proxy (`GrafanaClient`, token only in the credential store, plain http only for localhost) and Azure
  Monitor through an MCP server with OAuth (`AzureLogs`, `McpClient`, `McpOAuth*`). `--demo` uses `DemoErrorSource`.
- **Detection**: `SpikeDetector` (latest hour vs the app's own 24 h: median + 4 robust deviations, at least one error per bucket), trend arrow, `SpikeOnset`,
  `DeployCorrelation` (deployment just before the spike or before an error's first sighting), same-time-last-week comparison with a retention probe
  (`WeeklyBaseline`, `LastWeekLogs`; informational, never changes what is a spike).
- **Groups**: fingerprint = exception type + logger + top app frame, never the message (`ErrorFingerprints`, `ErrorGrouping`); status new / rising / fading /
  stopped / ongoing (`GroupStatuses`); four sort orders. Groups come from the newest lines only (Loki 1000, Azure 400, `IErrorSource.LineLimit`); when that cut
  off older ones, "new" and "first seen after deploy" are hidden and the page says so.
- **Signatures counted by the service** (Azure Monitor only; `AzureKql.Signatures.cs`, `ErrorSignatures.cs`): the groups are counted in KQL over the whole
  window instead of from the newest 400 lines, so a rare error is never pushed out by a noisy one. Key: `ProblemId` for exceptions, the message template
  (`OriginalFormat`) for traces, else the text with numbers and ids replaced; the app merges keys with the same fingerprint (`SignatureGrouping`), and the
  newest lines still give the samples. The same query looks 14 days back (`GroupHistory`, how far the logs really reach is read from the oldest error):
  **New** = not seen in those days (stays new all day, also after it stopped), **Back** (`GroupStatus.Returned`) = away 3 days or more; "first seen after
  deploy" is dropped for an error that was there before. Claude's analysis and first look get the history as a sentence. When the counting query fails the
  groups come from the lines as before. **New-error toast** (`NotificationKind.NewError`, on by default): every errors check asks for signatures of any
  application first seen in the latest hour and not in the 14 days before (exceptions and templated traces only, not text keys; needs 2 days of logs),
  merged per application and fingerprint; first check is a baseline. Demo: binders-api has a new error since its deploy, the riser's error is back.
- **Mappings** (`RepoBindings`): `appname → owner/repo` and namespace prefix → repo, shareable as one line of JSON (no address, token or local folder in it).
- **Deployments** of the bound repo are marked on the charts; "Open as deployed" links the file at the deployed commit (assumes a leading `src/` was lost
  from the log path, which is wrong for repos without `src`).
- **Redaction** (`LogRedactor`): credentials, well-known token shapes, e-mail, personal identity numbers (Luhn), IPv4/IPv6 are removed before anything goes to
  Claude, into copied summaries or into issues.
- **Actions**: copy summary (app or error), create Linear issue from an error group (`ErrorIssue`), save an analysis to notes (`ErrorNote`), spike toast that opens the Errors page on that app
  (`cshubben://errors/<app>`).
- **Claude analysis**: the prompt holds the spike timeline, rate against normal and last week, deployments, the app's other errors, earlier lines of this error and
  the same pod's lines 90 s before to 30 s after (`ErrorEvidence`, `ErrorEvidenceText`, `LogContextWindow`). **Lookup tools** (PR #20, `ErrorTools`,
  `ErrorToolProtocol`, `ErrorToolBackend`, `ErrorToolHost`): during an analysis the app runs a small MCP server on 127.0.0.1 (random port and bearer token, Host
  check, stops when done) and starts Claude with `--mcp-config` for only that server, `--allowedTools` for only its tools, built-ins off and `--max-turns`.
  Tools: `get_log_lines`, `get_file`, `list_files`, `get_diff`, `search_code`; they run with the app's own access so Claude never holds credentials.
  Limits: 12 lookups, 12 000 characters per answer, 60 000 in total; only bound apps and repos; no `..`. The panel lists what Claude looked up, or says why it did not (`ToolStatus`): the tool server could not start (with the reason), Claude Code never connected to it (`McpToolHost.Connections` is 0), or it connected and chose not to look.

- **Closing the loop** (`SuspectCommits.cs`, `KnownIssues.cs`, `ReleaseHealth.cs`, `OperationTrace.cs` in Core; `Services/ErrorLoop.cs`, `ErrorSuspectsPanel`, `ErrorOperationPanel`):
  - **Suspect changes**: for an error that is new, back, first seen after a deploy, or rising with a spike, the commits between the deployment before and
    the one it came with (GitHub compare, then each commit, at most 15) are scored against the application frames of its stack trace: the top frame's
    file +5, another frame's file +3, a changed line within 3 lines of the frame's line +4, a file in the same folder +1; the PR number comes from the
    message ("(#123)" or "Merge pull request #123"). Shown in the error's details with Open pull request / Open commit, and given to Claude's analysis and first look.
  - **Known issue**: an issue made from an error ends with "Error fingerprint: `cshubben-error-<12 hex>`" (a hash of app and group key, no log text);
    the page looks up all groups of an app in one Linear query (`issues(filter: { or: [{ description: { contains } }] })`) and shows "API-257 · In Progress"
    on the error; an open issue replaces "Create Linear issue", a closed one is shown in warning colour ("closed, but the error is still happening").
  - **Release health**: under the app chart, per deploy of the window: errors per hour in the 2 h before and after (cut at neighbouring deploys), Worse
    (twice the expected count, at least 3, above 3 Poisson σ) / Better (halved, at least 6 before) / No change / Too early (under 20 min), and how many new
    or returned errors came with it. Also one line per deploy in Claude's evidence.
  - **The whole request**: log lines from Azure carry `OperationId`; "Show the whole request" lists requests, calls, exceptions and log lines of that
    operation across apps (±1 h) with offsets; Claude's lookup tool `get_operation` (bound apps only).
  - **Slower than a week ago**: calls (normalised text) and endpoints whose p95 grew by 25 % and 50 ms (calls) / 100 ms (endpoints) against the same 24 h a
    week before, both sides at least 20 calls, ranked by (average now - average then) × calls; in the Slow calls card and `get_slow_queries section=slower`.
  - Without a known deployment, suspects come from the default branch's commits that touched the stack's files (top 3) in the 14 days before
    the error (`GET /commits?path=&since=&until=`). Workspace times are read from `UnixMs` (the tool can print `TimeGenerated` without milliseconds).
  - **Expected rejections** (`ExpectedErrors`, `ErrorKind.Expected`): exceptions named DomainRule-, BusinessRule-, Domain-, Validation-, NotFound-,
    EntityNotFound- or ConflictException (namespace ignored) get a muted "Expected" badge and a hint (log as warning, reject without retry, find
    the sender), a neutral chart, sort after real errors in "Most frequent" and "Trending up", Linear priority low, no new-error toast, not counted as
    new errors of a deploy, not picked for a first look while a real error exists; Claude is told it is an expected rejection.
  - **Toasts at start**: the first errors check reports spikes that began in the last 30 min, and new errors (the seen-set prevents repeats).
- **Local clones** are one setting for the app (`AppSettings.ClonesFolder`, Settings → Data; read from the older `Errors.RepoRoot` once). "Analyse with code" (Errors, slow calls) and **"Review with code"** (Claude review panel, after a first review) check a commit out of them into a temporary worktree (`CodeCheckout`); a review checks out the head of the pull request and fetches `refs/pull/<n>/head` when the clone lacks it (forks).
- **Slow calls** (Azure Monitor only; `AzureKql.Performance.cs`, `PerformanceText`, `ErrorPerformanceCard`): a collapsed card per application, read on open (three queries: `AppDependencies` by normalised text with p50/p95/total, `AppRequests` by endpoint, and the same call made 10+ times inside one request = loop / N+1). Also the Claude lookup tool `get_slow_queries`. Not verified against a real workspace: whether the MCP tool restricts `table`, and whether the apps send dependency telemetry.

- **Automatic first look** (`ErrorTriage.cs` in Core, `ErrorTriageService`, `ErrorTriageCard`; off by default: `ErrorsSettings.AutoTriage`, a switch in the Errors
  settings card). When `BackgroundWatch` finds a new spike it gathers the same evidence as the page (`ErrorEvidence`, the main error picked by
  `ErrorTriageSelection`: new, then rising, then busiest ongoing), asks Claude (`ClaudeFeature.ErrorTriage`, default haiku/low, no tools, 90 s) for one JSON object
  (`headline`, `cause`, `confidence`, `deploy`, `next_step`; `ErrorTriageParser` refuses anything else and drops a commit id that is not hex) and adds the headline to
  the spike toast. The toast waits at most 60 s for it and at most 2 spikes per check are looked at. Once per application, error and deployment (`ErrorTriageKey`).
  The answer is kept in `error-triage.json` (`ErrorTriageStore`, newest 300) and shown as a card on the application's Errors detail for 24 h with **Right / Wrong**
  buttons; those verdicts are the set of known answers: the next first look gets up to 3 right and 2 wrong ones as calibration examples in its prompt (`ErrorTriageStore.Examples`, the same application first; redacted, marked as other errors, copy depth not conclusions), and the Errors settings card shows how many were right, wrong and not rated. Log text is redacted as for the analysis. Demo shows a sample card.
  Not verified with a real spike: the quality of the answers, the cost, the 60 s toast wait.

- **Analysis with code** (`CodeWorktree.cs` in Core, `Services/CodeCheckout.cs`, the "Analyse with code" button next to "Ask Claude to analyse", shown when the bound repository has a local clone under the "local clones folder" setting; without a known deployment it checks out the latest commit of the default branch and tells Claude and the reader so): the deployed commit is checked out into a separate worktree in the temp folder (`git worktree add --detach`, fetching just that commit when the clone lacks it; the clone itself is never changed; the worktree is removed afterwards), and Claude runs in it with only the built-in Read, Grep and Glob, permission mode `dontAsk`, at most 25 steps and $1.00 (`ClaudeCodeAccess`). The allow rules are limited to the working directory (`Read(/**)` and so on): checked by hand that a bare `Read` lets Claude read any file (it read C:/Windows/win.ini), while the scoped rules refuse that for Read, Grep and Glob. The prompt tells Claude the files are data (a CLAUDE.md in the repository is still loaded by Claude Code). The answer says which commit it could read. Not verified on a real clone with the Azure/Grafana flow: what it costs and whether it improves answers.
Not built, in this order: (1) a way to export the rated triages (the score and examples are built, see above)
; (2) trace or operation id on
`LogEntry` to follow one request across pods; (4) rule-based classes: `backend_role` and expected rejections are built in; a settings list for more names is not built; (5) done: a spike that began up to 30 min before the first check is reported; (6) the narrow (640 px) detail view and the issue button have not
been photographed.

## Claude on a pull request (PR #22, landed with #23: `PrContext`, `PrTools`, `PrAssist`)
"Ask Claude" on a PR gets context built by the app (`PrContext`): the repository's own rules file, up to 3 linked issues, the changed files (150), commits (30),
open threads (20) and the failing checks with a log excerpt (5), each capped. It can also look things up while it answers, through the same local MCP mechanism as the
Errors analysis (`Shared/McpTools`, `McpToolHost`): `get_file` and `list_files` at the head or base commit, the patch of one changed file, and `search_code`; only this
repository, 10 lookups, 14 000 characters per answer, 70 000 in total. Not built: findings that must cite file, line and a quote checked against the diff, and a full
review from the Code review page. Not verified with a real run (same questions as the Errors lookup tools).

## Distribution
- **Velopack** (`vpk`) with GitHub Releases as the update feed. `release.yml` runs on tags `v*` (tag `v1.2.3` → package version `1.2.3`), publishes x64 and ARM64,
  one channel per platform (`win-x64`, `win-arm64`), one Release with the Setup.exe files and update packages.
- In the app: `IUpdateService` (Core, `Features/Updates`), implementation `Services/UpdatesVelopack.cs`, About card in Settings; checks only on a button click,
  off in `--demo` / `--smoke` / screenshots and unpackaged dev builds. Needs a public repo (or a token) for the feed.
- Publish size is pruned (`scripts/prune-languages.ps1`: en and sv only, current architecture, no ONNX/DirectML).
- No tag has been pushed yet; the first should be `v0.1.0`.

## Accessibility
Done (static review, not checked with Narrator): `AutomationName` on icon-only buttons, decorative glyphs hidden, rail items announce counts, copy-link announces
"Copied" (`UseAnnounce`), palette and review keys respect typing, status never by colour alone, charts have text descriptions.
Remaining: announce other confirmations and errors with `UseAnnounce`; the Linear priority icon has no text of its own; contrast of `Kit.Muted` and tinted pills
is unmeasured (check dark and high contrast); some 12 px SubtleButtons are under 32 px tall; the Notes page and tab order are not audited.

## Not verified (first things to try on the owner's machine)
No real token existed in the sandbox, so none of these have been seen working:
- `Cshubben.exe --smoke`, or the manual `live-smoke` workflow (environment `live-smoke`, secrets `SMOKE_GITHUB_TOKEN`, `SMOKE_LINEAR_KEY`), for live GitHub,
  Linear and Claude CLI discovery.
- Writes to GitHub (merge, review submit, suggestions), tray, toasts, autostart, the Velopack release and update flow.
- Closing the loop: the Linear `IssueFilter` with `or` and `description.contains`; the GitHub compare and commit reads against a real repository
  (rate limits with 15 commit reads); whether workspace rows carry `OperationId` and the four-table operation query; the 8-day regression queries.
- Errors signatures: whether the MCP tool accepts `let`, `materialize`, `make-series`, `arg_max` next to other aggregates and 14 days of `hours`; whether
  dynamic columns come back as arrays or strings (both are read); whether the apps send `OriginalFormat`; what the 14 day query costs every 5 minutes.
- Errors: the Loki and KQL queries for lines around an error, Azure's 170 h lookback and the retention probe, deployments that went `inactive`, the spike toast.
- Errors lookup tools: does the installed Claude Code connect to the server in the `--mcp-config` file (`type: http` and a header; 2.1.332 accepts the file and
  the other options and answers, checked by hand without a server behind it), do `--allowedTools` and `--max-turns` behave as assumed in `-p` mode, does `HttpListener` on 127.0.0.1 start without admin rights (if not, the analysis silently runs without tools), what an
  analysis costs.
- Speed of the caches against a real account; the Settings repository list (Important toggle) and dark Settings/Notes have not been seen in a screenshot.

## Next (suggested order)
1. Run the "Not verified" list against real accounts and fix what breaks.
2. Errors: export the rated first looks; trace or operation id on log lines.
3. Review: a risk-ordered file list; fill the inspector Files tab (or remove it).
4. Notifications page: filter by kind, mute a kind from a row; the accessibility remainder.
5. Linear team board and cycle progress; the accessibility remainder.
