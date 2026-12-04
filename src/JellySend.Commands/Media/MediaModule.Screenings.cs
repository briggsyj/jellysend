using System.Collections.Concurrent;
using System.Globalization;
using JellySend.Commands.Interaction;
using JellySend.Commands.Routing;
using JellySend.Services.Jellyfin;
using Microsoft.Extensions.Logging;

namespace JellySend.Commands.Media;

/// <summary>
/// Spec 028: a Discord event's screenings. The event takes over the server's stream in the event's voice channel. Each
/// line is resolved like <c>!play</c>: a single match is used straight away, several are asked about in the channel's
/// chat (anyone allowed to <c>!play</c> answers, until shortly before that item is due; unanswered, the first is used).
/// The schedule (start of each item, and the end) is posted in that chat, and again after every pick. When the last
/// screening ends, the event is ended.
/// </summary>
public sealed partial class MediaModule
{
    /// <summary>The shortest wait for a pick, even when the item is due sooner (it is the first, or picks ran late).</summary>
    public static readonly TimeSpan MinPickWait = TimeSpan.FromMinutes(2);

    /// <summary>How long before an item is due its pick closes, so it can be queued in time.</summary>
    public static readonly TimeSpan PickLead = TimeSpan.FromMinutes(1);

    /// <summary>Posts to channels outside a command (the event's voice channel chat). Set by the host.</summary>
    public IMessageSender? Announcer { get; init; }

    private MessageHub? _hub;

    /// <summary>A screening request from the event scheduler.</summary>
    /// <param name="MayAnswer">Who may answer a pick in the channel's chat (when the creator can't be messaged).</param>
    /// <param name="EndEvent">Ends the Discord event (after the last screening).</param>
    /// <param name="OpenDm">Spec 031: the direct-message channel with the event's creator, or null.</param>
    public sealed record ScreeningRequest(
        ulong Guild, ulong Channel, string EventName, IReadOnlyList<string> Lines, ulong CreatorId,
        Func<ChatMessage, bool> MayAnswer, Func<Task> EndEvent)
    {
        public ulong EventId { get; init; }

        public Func<Task<ulong?>>? OpenDm { get; init; }
    }

    private sealed class Slot(string line)
    {
        public string Line { get; } = line;

        /// <summary>Resolved items (a range gives several); null while unsettled.</summary>
        public List<MediaItem>? Items { get; set; }

        /// <summary>Settled as left out (not found and not replaced, or skipped by the creator).</summary>
        public bool Missing { get; set; }

        /// <summary>Unsettled because nothing matched (else: several matched).</summary>
        public bool NotFound { get; set; }

        public bool Settled => Items is not null || Missing;
    }

    /// <summary>An event to pick in <c>!event subscribe</c> / <c>unsubscribe</c> (spec 038).</summary>
    public sealed record EventChoice(ulong Id, ulong Guild, string Name, DateTimeOffset Start);

    /// <summary>The event scheduler's side of <c>!event</c> (spec 038).</summary>
    public interface IEventControl
    {
        /// <summary>Upcoming events with a list, soonest first: subscribed ones, or opted-out ones.</summary>
        IReadOnlyList<EventChoice> Choices(bool subscribed);

        /// <summary>Subscribe again or opt out (saved); false when it couldn't be written to disk.</summary>
        bool SetSubscribed(ulong eventId, bool subscribed);
    }

    /// <summary>The event scheduler (spec 038: <c>!event</c>). Set by the host.</summary>
    public IEventControl? Events { get; set; }

    /// <summary>
    /// <c>!event subscribe</c> / <c>!event unsubscribe</c> (spec 038): pick an upcoming event (every server's) to run
    /// again, or to stop the bot running. Events with a list are subscribed on their own; this opts them out and in.
    /// </summary>
    private async Task EventAsync(CommandContext c)
    {
        var (word, _) = CommandRouter.SplitFirst(c.Rest);
        bool subscribe;
        switch (word.ToLowerInvariant())
        {
            case "subscribe" or "sub":
                subscribe = true;
                break;
            case "unsubscribe" or "unsub":
                subscribe = false;
                break;
            default:
                await c.ReplyAsync(CommandCatalog.Find("event")!.HelpText()).ConfigureAwait(false);
                return;
        }

        var choices = Events?.Choices(subscribed: !subscribe) ?? [];
        if (choices.Count == 0)
        {
            await c.ReplyAsync(subscribe
                ? "📭 No unsubscribed events — every upcoming event with a list is already subscribed."
                : "📭 No subscribed events — there are no upcoming events with a list (`!help events`).").ConfigureAwait(false);
            return;
        }

        var lines = new List<string>
        {
            subscribe
                ? "📅 **Subscribe to which event?** The bot will run it. Reply with a number:"
                : "📅 **Unsubscribe from which event?** The bot won't run it. Reply with a number:",
        };
        lines.AddRange(choices.Select((e, i) => string.Create(CultureInfo.InvariantCulture,
            $"`{i + 1}` **{Shorten(e.Name, 60)}** · {Shorten(_guildName(e.Guild) ?? "a server", 40)} — <t:{e.Start.ToUnixTimeSeconds()}:f>")));
        await c.ReplyAsync(Fit(lines)).ConfigureAwait(false);
        if (await NumberPrompt.AskAsync(c, choices.Count).ConfigureAwait(false) is not { } pick)
        {
            return;
        }

        var chosen = choices[pick - 1];
        var saved = Events!.SetSubscribed(chosen.Id, subscribe);
        var text = subscribe
            ? $"✅ Subscribed to **{Shorten(chosen.Name, 60)}** — the bot will run it, and shows as Interested on it."
            : $"🚫 Unsubscribed from **{Shorten(chosen.Name, 60)}** — the bot won't run it, and no longer shows as Interested.";
        await c.ReplyAsync(saved ? text : text + "\n-# Couldn't save it to disk, so it lasts until the bot restarts — an admin should check the data volume.").ConfigureAwait(false);
    }

    /// <summary>An upcoming event the bot will run (spec 036: <c>!schedule events</c>).</summary>
    public sealed record UpcomingScreening(
        ulong EventId, ulong Guild, string Name, DateTimeOffset Start, IReadOnlyList<string> Lines, ulong CreatorId, ulong Channel);

    /// <summary>The upcoming events the bot will run, from the event scheduler (spec 036). Set by the host.</summary>
    public Func<IReadOnlyList<UpcomingScreening>>? UpcomingEvents { get; set; }

    /// <summary>
    /// <c>!schedule events</c> (spec 036): every upcoming event with screenings — this server's, or every server's from a
    /// DM — soonest first, each with the start time of every item worked out from the event's start, and its end.
    /// Titles are looked up like the event will (answers the creator gave included); ones still open are marked.
    /// </summary>
    private async Task UpcomingEventsAsync(CommandContext c)
    {
        var events = (UpcomingEvents?.Invoke() ?? [])
            .Where(e => c.GuildId is not { } here || e.Guild == here)
            .OrderBy(e => e.Start)
            .ToList();
        if (events.Count == 0 || _library is null || _hub is null)
        {
            await c.ReplyAsync("📭 No upcoming events with screenings. `!help events` shows how to set one up.").ConfigureAwait(false);
            return;
        }

        static string At(DateTimeOffset t) => string.Create(CultureInfo.InvariantCulture, $"<t:{t.ToUnixTimeSeconds()}:t>");
        var blocks = new List<string>();
        foreach (var e in events)
        {
            var request = new ScreeningRequest(e.Guild, e.Channel, e.Name, e.Lines, e.CreatorId, _ => false, () => Task.CompletedTask) { EventId = e.EventId };
            var where = c.GuildId is null && _guildName(e.Guild) is { } server ? $" · {Shorten(server, 40)}" : "";
            var lines = new List<string>
            {
                string.Create(CultureInfo.InvariantCulture, $"🎬 **{Shorten(e.Name, 60)}**{where} — <t:{e.Start.ToUnixTimeSeconds()}:f> (<t:{e.Start.ToUnixTimeSeconds()}:R>)"),
            };
            DateTimeOffset? at = e.Start;
            var n = 0;
            foreach (var line in e.Lines)
            {
                var slot = await QuietResolveAsync(request, line, c.Cancellation).ConfigureAwait(false);
                if (slot.Items is { } items)
                {
                    foreach (var item in items)
                    {
                        lines.Add($"`{++n}` {(at is { } t ? At(t) : "—")} {MediaLabels.Format(item)}");
                        at = at is { } t2 && item.RuntimeSeconds is { } seconds ? t2 + TimeSpan.FromSeconds(seconds) : null;
                    }
                }
                else if (!slot.Missing)
                {
                    lines.Add($"`{++n}` {(at is { } t ? At(t) : "—")} `{Shorten(line)}` — {(slot.NotFound ? "🔎 not found yet" : "⏳ several matches, to be picked")}");
                    at = null; // its length isn't known yet
                }
            }

            lines.Add(at is { } end ? $"🏁 Ends around {At(end)}" : "🏁 End time to follow, once every title is settled.");
            blocks.Add(string.Join('\n', lines));
        }

        // One message, or several (a whole event per message) within Discord's limit.
        var header = "📅 **Upcoming events** (in your time zone):";
        var message = header;
        foreach (var block in blocks)
        {
            if (message.Length + block.Length + 2 > CommandCatalog.MessageLimit && message != header)
            {
                await c.ReplyAsync(message).ConfigureAwait(false);
                message = "📅 **Upcoming events** (continued):";
            }

            message += "\n\n" + (block.Length > CommandCatalog.MessageLimit - 60 ? block[..(CommandCatalog.MessageLimit - 60)] + "…" : block);
        }

        await c.ReplyAsync(message).ConfigureAwait(false);
    }

    /// <summary>
    /// Spec 031: what the event's creator settled in a DM ahead of time, per (event, line): the items, or an empty list
    /// for "skip". Kept until the bot restarts.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Event, string Line), List<MediaItem>> _eventAnswers = new();

    /// <summary>
    /// Spec 031: check an event's screenings ahead of its start (when it's created or edited). Titles with no single
    /// match are taken up with the creator in a DM until <paramref name="until"/>; answers are kept for the start.
    /// </summary>
    public async Task CheckScreeningsAsync(ScreeningRequest request, DateTimeOffset until, CancellationToken ct)
    {
        if (_library is null || _hub is null || Announcer is null || request.OpenDm is null)
        {
            return;
        }

        try
        {
            ulong? dm = null;
            foreach (var line in request.Lines.Distinct())
            {
                if (_eventAnswers.ContainsKey((request.EventId, line)))
                {
                    continue;
                }

                var slot = await QuietResolveAsync(request, line, ct).ConfigureAwait(false);
                if (slot.Settled)
                {
                    continue; // a single match: resolved again at the start
                }

                dm ??= await request.OpenDm().ConfigureAwait(false);
                if (dm is not { } channel || until - _time.GetUtcNow() <= TimeSpan.Zero)
                {
                    return; // can't message the creator: dealt with at the start
                }

                var (items, _) = await ClarifyInDmAsync(request, channel, slot, until - _time.GetUtcNow(), ct).ConfigureAwait(false);
                if (items is not null)
                {
                    _eventAnswers[(request.EventId, line)] = items;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The event started (or changed): the run takes over.
        }
    }

    /// <summary>Resolve a line without asking anyone: items, or unsettled as several matches / nothing found.</summary>
    private async Task<Slot> QuietResolveAsync(ScreeningRequest request, string line, CancellationToken ct)
    {
        var slot = new Slot(line);
        if (_eventAnswers.TryGetValue((request.EventId, line), out var answered))
        {
            if (answered.Count > 0)
            {
                slot.Items = answered;
            }
            else
            {
                slot.Missing = true;
            }

            return slot;
        }

        var quiet = new CommandContext(new ChatMessage(request.Guild, request.Channel, request.CreatorId, line), "", Silent.Instance, _hub!, ct)
        {
            PromptTimeout = TimeSpan.Zero,
            Answerers = _ => false,
        };
        var more = new List<MediaItem>();
        var (item, _) = await ResolveWithFallbackAsync(quiet, PlayQuery.Parse(line, withTime: false), more).ConfigureAwait(false);
        if (item is not null)
        {
            slot.Items = [item, .. more];
        }
        else
        {
            slot.NotFound = !quiet.Prompts.Shown;
        }

        return slot;
    }

    /// <summary>
    /// Spec 031: settle one line with the event's creator in a DM within <paramref name="wait"/>. Several matches: a
    /// numbered pick (unanswered: the first). Nothing found: they reply with another title (searched like
    /// <c>!play</c>, asked again while nothing matches) or <c>skip</c>. Returns the items (empty: skipped), or null
    /// with no answer.
    /// </summary>
    private async Task<(List<MediaItem>? Items, bool Answered)> ClarifyInDmAsync(
        ScreeningRequest request, ulong dm, Slot slot, TimeSpan wait, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + wait;
        Task Dm(string text) => Announcer!.SendAsync(dm, text, CancellationToken.None);
        CommandContext Context(string text) =>
            new(new ChatMessage(null, dm, request.CreatorId, text), "", Announcer!, _hub!, ct)
            {
                Answerers = m => m.AuthorId == request.CreatorId,
                PromptTimeout = deadline - _time.GetUtcNow() is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero,
                PickFirstOnTimeout = true,
            };

        var where = $"**{Shorten(request.EventName, 60)}**" + (_guildName(request.Guild) is { } server ? $" in **{Shorten(server, 40)}**" : "");
        var line = slot.Line;
        if (!slot.NotFound)
        {
            await Dm($"🎬 {where}: the screening `{Shorten(line)}` matches several things — which one?").ConfigureAwait(false);
            var more = new List<MediaItem>();
            var (item, _) = await ResolveWithFallbackAsync(Context(line), PlayQuery.Parse(line, withTime: false), more).ConfigureAwait(false);
            if (item is null)
            {
                return (null, false);
            }

            await Dm($"✅ Got it: **{MediaLabels.Format(item)}**.").ConfigureAwait(false);
            return ([item, .. more], true);
        }

        await Dm($"🎬 {where}: the screening `{Shorten(line)}` isn't in the library. Reply with another title to search for, or `skip` to leave it out.").ConfigureAwait(false);
        while (deadline > _time.GetUtcNow())
        {
            if (await NumberPrompt.AskTextAsync(Context(line)).ConfigureAwait(false) is not { } reply)
            {
                return (null, false);
            }

            if (reply.Equals("skip", StringComparison.OrdinalIgnoreCase))
            {
                await Dm($"👍 `{Shorten(line)}` is left out.").ConfigureAwait(false);
                return ([], true);
            }

            var more = new List<MediaItem>();
            var (item, _) = await ResolveWithFallbackAsync(Context(reply), PlayQuery.Parse(reply, withTime: false), more).ConfigureAwait(false);
            if (item is not null)
            {
                await Dm($"✅ Got it: **{MediaLabels.Format(item)}** instead of `{Shorten(line)}`.").ConfigureAwait(false);
                return ([item, .. more], true);
            }

            await Dm("Try another title, or `skip`.").ConfigureAwait(false);
        }

        return (null, false);
    }

    private sealed class ScreeningRun(ScreeningRequest request, List<Slot> slots)
    {
        public ScreeningRequest Request { get; } = request;

        public List<Slot> Slots { get; } = slots;

        /// <summary>Slots before this index are in the playlist (or were skipped).</summary>
        public int Queued { get; set; }

        /// <summary>Screening items queued but not started yet.</summary>
        public HashSet<MediaItem> Waiting { get; } = new(ReferenceEqualityComparer.Instance);

        public DateTimeOffset? StartedAt { get; set; }

        public bool Ended { get; set; }

        /// <summary>
        /// Spec 030: someone changed the playlist (play, add, remove, order, skip) — the bot is under manual control:
        /// the empty-channel timeout applies again during the screenings.
        /// </summary>
        public bool Manual { get; set; }

        public bool AllSettled => Slots.TrueForAll(s => s.Settled);

        /// <summary>Spec 042: the opening message (starting + schedule + notes) has been posted.</summary>
        public bool Announced { get; set; }

        /// <summary>Spec 042: notes for the opening message (titles skipped), so the start is one message.</summary>
        public List<string> Notes { get; } = [];
    }

    /// <summary>Run an event's screenings (spec 028). Returns once every pick is settled.</summary>
    public async Task RunScreeningAsync(ScreeningRequest request, CancellationToken ct)
    {
        if (_library is null || _hub is null || Announcer is null)
        {
            _log.LogWarning("screenings for event {Name} skipped: Jellyfin or the announcer isn't set up", request.EventName);
            return;
        }

        Task Say(string text) => Announcer.SendAsync(request.Channel, text, CancellationToken.None);

        // Pass 1, quietly: everything with a single match, and what the creator settled ahead of time (spec 031).
        var slots = new List<Slot>();
        foreach (var line in request.Lines)
        {
            slots.Add(await QuietResolveAsync(request, line, ct).ConfigureAwait(false));
        }

        // Without a DM to the creator, nothing found is skipped and several matches go to the channel (spec 028).
        ulong? dm = null;
        if (request.OpenDm is { } openDm && slots.Any(s => !s.Settled))
        {
            try
            {
                dm = await openDm().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "could not open a DM with the creator of event {Name}", request.EventName);
            }
        }

        if (dm is null)
        {
            foreach (var slot in slots.Where(s => s is { Settled: false, NotFound: true }))
            {
                slot.Missing = true;
            }
        }

        // The event takes over: stop what's on, keep the rest of the playlist behind the screenings.
        await StopStreamAsync(request.Guild).ConfigureAwait(false);
        var state = State(request.Guild, Say);
        var run = new ScreeningRun(request, slots);
        state.Screening = run;
        foreach (var missing in slots.Where(s => s.Missing))
        {
            run.Notes.Add(_eventAnswers.ContainsKey((request.EventId, missing.Line))
                ? $"🎬 `{Shorten(missing.Line)}` is left out (the event's creator skipped it)."
                : $"🔎 `{Shorten(missing.Line)}` isn't in the library — skipped.");
        }

        await QueueSettledAsync(state, run).ConfigureAwait(false);

        // Pass 2, in order, until shortly before each is due: the creator in a DM (spec 031), else the channel's chat.
        foreach (var slot in slots.Where(s => !s.Settled).ToList())
        {
            if (!StillRunning(state, run))
            {
                return;
            }

            var due = DueTime(run, slot);
            var wait = due is { } d ? d - PickLead - _time.GetUtcNow() : MinPickWait;
            wait = wait < MinPickWait ? MinPickWait : wait;
            var number = slots.IndexOf(slot) + 1;
            if (dm is { } channel)
            {
                await Say($"🎬 Screening {number}, `{Shorten(slot.Line)}`, needs a word with the event's creator — asking them now.").ConfigureAwait(false);
                var (items, answered) = await ClarifyInDmAsync(request, channel, slot, wait, ct).ConfigureAwait(false);
                if (items is { Count: > 0 })
                {
                    slot.Items = items;
                }
                else
                {
                    slot.Missing = true;
                    await Say(answered
                        ? $"🎬 Screening {number}, `{Shorten(slot.Line)}`, is left out (the event's creator skipped it)."
                        : $"🎬 Screening {number}, `{Shorten(slot.Line)}`, is skipped — no answer from the event's creator.").ConfigureAwait(false);
                }
            }
            else
            {
                var context = new CommandContext(new ChatMessage(request.Guild, request.Channel, request.CreatorId, slot.Line), "", Announcer, _hub, ct)
                {
                    PromptTimeout = wait,
                    PickFirstOnTimeout = true,
                    Answerers = m => m.ChannelId == request.Channel && request.MayAnswer(m),
                };
                await Say($"🎬 Screening {number}, `{Shorten(slot.Line)}`, needs a pick — anyone can answer below.").ConfigureAwait(false);
                var more = new List<MediaItem>();
                var (item, _) = await ResolveWithFallbackAsync(context, PlayQuery.Parse(slot.Line, withTime: false), more).ConfigureAwait(false);
                if (item is not null)
                {
                    slot.Items = [item, .. more];
                }
                else
                {
                    slot.Missing = true;
                    await Say($"🎬 Screening {number} skipped.").ConfigureAwait(false);
                }
            }

            if (StillRunning(state, run))
            {
                await QueueSettledAsync(state, run).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The run is still this server's (not left, not replaced by another event).</summary>
    private bool StillRunning(GuildState state, ScreeningRun run) =>
        _states.TryGetValue(run.Request.Guild, out var current) && ReferenceEquals(current, state) && ReferenceEquals(state.Screening, run);

    /// <summary>
    /// Queue every settled slot from <see cref="ScreeningRun.Queued"/> up to the first still to be picked, ahead of the
    /// rest of the playlist; start them when nothing's on; then post the schedule.
    /// </summary>
    private async Task QueueSettledAsync(GuildState state, ScreeningRun run)
    {
        var guild = run.Request.Guild;
        var announced = false;
        await state.StartLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (run.Queued < run.Slots.Count && run.Slots[run.Queued].Settled)
            {
                foreach (var item in run.Slots[run.Queued].Items ?? [])
                {
                    var after = state.Queue.LastIndexOf(run.Waiting.Contains);
                    state.Queue.InsertAt(after + 1, item);
                    run.Waiting.Add(item);
                }

                run.Queued++;
            }

            if (state.Now is null && run.Waiting.Count > 0)
            {
                await _voice.EnsureAsync(guild, run.Request.Channel, CancellationToken.None).ConfigureAwait(false);
                run.StartedAt ??= _time.GetUtcNow();
                if (!run.Announced)
                {
                    // Spec 042: one opening message — starting, the schedule and any notes — then straight into the first.
                    await state.Send(ScheduleText(run)).ConfigureAwait(false);
                    announced = true;
                    state.QuietAdvance = true; // no "Coming up next" for the first: the schedule just said it
                }

                if (await AdvanceHoldingLockAsync(guild, state).ConfigureAwait(false))
                {
                    StartPlaytimeLimit(guild);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "screenings in guild {Guild} failed to start", guild);
            await state.Send("❌ We couldn't start the screenings. Try `!play` — if it keeps happening, ask an admin to check the logs.").ConfigureAwait(false);
        }
        finally
        {
            state.StartLock.Release();
        }

        if (!announced && (run.StartedAt is not null || run.Waiting.Count > 0 || !run.Announced))
        {
            await state.Send(ScheduleText(run)).ConfigureAwait(false);
        }
    }

    /// <summary>When <paramref name="slot"/> is due: the start plus every earlier settled item's runtime; null before the start.</summary>
    private static DateTimeOffset? DueTime(ScreeningRun run, Slot slot)
    {
        if (run.StartedAt is not { } at)
        {
            return null;
        }

        foreach (var earlier in run.Slots.TakeWhile(s => !ReferenceEquals(s, slot)))
        {
            at += TimeSpan.FromSeconds((earlier.Items ?? []).Sum(i => i.RuntimeSeconds ?? 0));
        }

        return at;
    }

    /// <summary>
    /// The schedule, in Discord timestamps (each reader sees their own time zone): each item's start, then the end. Times
    /// after a title still to be picked are not known yet.
    /// </summary>
    private static string ScheduleText(ScreeningRun run)
    {
        // Spec 042: the first one opens the event; later ones (after picks) are updates.
        var lines = new List<string>
        {
            run.Announced
                ? $"🎬 **{Shorten(run.Request.EventName, 80)}** — screening times (in your time zone):"
                : $"🎬 **{Shorten(run.Request.EventName, 80)}** — the screenings are starting! Screening times (in your time zone):",
        };
        var at = run.StartedAt;
        var n = 0;
        foreach (var slot in run.Slots)
        {
            if (slot.Missing)
            {
                continue;
            }

            if (slot.Items is not { } items)
            {
                lines.Add($"`{++n}` ⏳ `{Shorten(slot.Line)}` — waiting for a pick");
                at = null;
                continue;
            }

            foreach (var item in items)
            {
                lines.Add($"`{++n}` {(at is { } t ? Stamp(t) : "—")} {MediaLabels.Format(item)}");
                at = at is { } t2 && item.RuntimeSeconds is { } seconds ? t2 + TimeSpan.FromSeconds(seconds) : null;
            }
        }

        lines.Add(at is { } end ? $"🏁 Ends around {Stamp(end)}" : "🏁 End time to follow, once every pick is made.");
        if (!run.Announced)
        {
            lines.AddRange(run.Notes);
            run.Announced = true;
        }

        var text = string.Join('\n', lines);
        return text.Length <= CommandCatalog.MessageLimit ? text : text[..CommandCatalog.MessageLimit] + "…";
    }

    private static string Stamp(DateTimeOffset t) =>
        string.Create(CultureInfo.InvariantCulture, $"<t:{t.ToUnixTimeSeconds()}:t>");

    /// <summary>Spec 030: an untouched event run holds the channel (no empty-channel timeout).</summary>
    public bool HoldsChannel(ulong guildId) =>
        _states.TryGetValue(guildId, out var state) && state.Screening is { Ended: false, Manual: false };

    /// <summary>
    /// Spec 030: a user changed what plays during an event — from now on the bot is under manual control: the
    /// empty-channel timeout applies (starting now if nobody's there).
    /// </summary>
    private async Task MarkManualAsync(ulong guild, string what)
    {
        if (!_states.TryGetValue(guild, out var state) || state.Screening is not { Ended: false, Manual: false } run)
        {
            return;
        }

        run.Manual = true;
        _log.LogInformation("event screenings in guild {Guild} are now under manual control ({What})", guild, what);
        var timeout = _voiceModule?.EmptyChannelTimeout ?? TimeSpan.Zero;
        await state.Send(timeout > TimeSpan.Zero
            ? $"🎛️ The playlist's been changed, so you're at the controls now — the bot signs off if the channel stays empty for {timeout.TotalMinutes:0} minutes."
            : "🎛️ The playlist's been changed, so you're at the controls now.").ConfigureAwait(false);
        if (_voiceModule is { } voiceModule)
        {
            await voiceModule.WatchIfEmptyAsync(guild).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Called before each advance (spec 028) with the item about to play: marks a screening as started; once the last
    /// one has ended, ends the Discord event. Returns <see cref="ScreeningsEnd.Untouched"/> or
    /// <see cref="ScreeningsEnd.Changed"/> when the screenings have just finished (spec 043: the bot then counts down to
    /// signing off, unless more is queued — for an untouched run, what was queued before the event doesn't count).
    /// </summary>
    private async Task<ScreeningsEnd> ScreeningAdvanceAsync(GuildState state, MediaItem? next)
    {
        if (state.Screening is not { Ended: false } run)
        {
            return ScreeningsEnd.None;
        }

        if (next is not null && run.Waiting.Remove(next))
        {
            return ScreeningsEnd.None;
        }

        run.Waiting.IntersectWith(state.Queue.Snapshot()); // screenings removed from the playlist aren't still to come

        if (run.Waiting.Count > 0 || !run.AllSettled || run.Queued != run.Slots.Count)
        {
            return ScreeningsEnd.None;
        }

        run.Ended = true;
        state.Screening = null;
        await state.Send(ScreeningsOverText).ConfigureAwait(false);
        try
        {
            await run.Request.EndEvent().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "could not end the Discord event in guild {Guild}", run.Request.Guild);
        }

        return run.Manual ? ScreeningsEnd.Changed : ScreeningsEnd.Untouched;
    }

    private enum ScreeningsEnd
    {
        None,
        Untouched,
        Changed,
    }

    /// <summary>Posted when an event's last screening has finished.</summary>
    public const string ScreeningsOverText = "🎬 That's all the screenings — thanks for watching!";

    /// <summary>Spec 043: posted when nothing was queued after the screenings, as the bot leaves.</summary>
    public string AfterScreeningsSignOffText
    {
        get
        {
            var timeout = _voiceModule?.EmptyChannelTimeout ?? TimeSpan.Zero;
            return timeout > TimeSpan.Zero
                ? $"📴 Nothing's been queued in the {timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} minutes since the screenings ended — signing off. `!play` to start again."
                : "📴 Signing off. `!play` to start again.";
        }
    }

    /// <summary>The post-screenings countdown per guild (tests await it).</summary>
    internal ConcurrentDictionary<ulong, Task> AfterScreenings { get; } = new();

    /// <summary>
    /// Spec 043: the screenings are over and nothing more is queued — wait the empty-channel timeout (whoever is in the
    /// channel), then stop, drop the session and leave, unless something was played or queued meanwhile. Call it
    /// while holding the start lock, so the generation it reads is the one the screenings ended on.
    /// </summary>
    private void StartAfterScreeningsCountdown(ulong guild, GuildState state)
    {
        var generation = Volatile.Read(ref state.Generation);
        AfterScreenings[guild] = AfterScreeningsAsync(guild, state, generation, state.Queue.Count);
    }

    /// <param name="leftover">What's still in the playlist from before an untouched event (not "more queued").</param>
    private async Task AfterScreeningsAsync(ulong guild, GuildState state, long generation, int leftover)
    {
        await Task.Yield(); // off the caller's start lock
        var timeout = _voiceModule?.EmptyChannelTimeout ?? TimeSpan.Zero;
        if (timeout > TimeSpan.Zero)
        {
            _log.LogInformation("event screenings in guild {Guild} finished — signing off in {Minutes} min unless something's queued", guild, timeout.TotalMinutes);
            await Task.Delay(timeout, _time).ConfigureAwait(false);
            if (!StillCurrent(guild, state, generation) || state.Queue.Count > leftover || IsStarting(guild) || _engine.IsStreaming(guild) || _voice.Get(guild) is null)
            {
                _log.LogInformation("post-screenings countdown in guild {Guild} cancelled: something was played or queued", guild);
                return;
            }
        }

        _log.LogInformation("event screenings in guild {Guild} finished and nothing was queued — signing off", guild);
        await state.Send(AfterScreeningsSignOffText).ConfigureAwait(false);
        await StopAsync(guild, "screenings-ended").ConfigureAwait(false);
        await _voice.LeaveAsync(guild).ConfigureAwait(false);
    }

    /// <summary>Swallows messages (the quiet first pass).</summary>
    private sealed class Silent : IMessageSender
    {
        public static readonly Silent Instance = new();

        public Task SendAsync(ulong channelId, string content, CancellationToken ct) => Task.CompletedTask;
    }
}
