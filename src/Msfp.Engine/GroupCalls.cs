using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Msfp.Protocol;

namespace Msfp;

// Groups, what travels (MSFP groups sections 4 to 8): events and mail
// received and passed on, the calls group-sync, group-push, group-pair and
// group-join, joining, and what a change of this server's key tells its
// groups.
public sealed partial class MsfpEngine
{
    private static readonly string[] GroupSyncMembers = ["group", "have", "mail", "checkpoint", "after"];
    private static readonly string[] GroupPushMembers = ["group", "events", "mail", "proofs"];
    private static readonly string[] GroupPairMembers = ["group", "answers", "address", "nextCommitment", "inbound"];
    private static readonly string[] GroupJoinMembers = ["secretHash", "proof"];

    // A mail ID already used by a group-pair: its 409.
    private sealed class MailUsedException() : Exception("msfp: a mail already used");

    // ---- receiving events and mail ------------------------------------------

    // Keeps what a member passed on: events (in any order, counted or not:
    // the state is their replay) and mail, within the caps of groups
    // sections 3.2 and 5; what was new is passed on to the others, but from.
    // Gives how many events the caps left out. state is the state document
    // a group-sync answer carried (null: none): a checkpoint that would be
    // selected is kept with it, and waits for it otherwise (section 3.7).
    internal async Task<int> ReceiveAsync(string id, IReadOnlyList<GroupEnvelope> events, IReadOnlyList<GroupEnvelope> mail, string from, CancellationToken ct,
        string? state = null)
    {
        var newEvents = new List<StoredEvent>();
        var newMail = new List<StoredMail>();
        var effects = new List<Action>();
        var told = new List<MsfpEvent>();
        var dropped = 0;
        await _store.UpdateAsync(async tx =>
        {
            newEvents.Clear();
            newMail.Clear();
            effects.Clear();
            told.Clear();
            dropped = 0;
            var types = new List<string>();
            var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
            var wasMember = StateOf(g).Members.ContainsKey(g.Me);
            var now = Now();

            // Every event that passes section 3.2's checks is kept and
            // passed on, counted or not: the state is what they all give,
            // whatever order they came in (groups section 3.5). The caps of
            // section 3.2 count those kept first, then the new ones by member
            // and seq.
            var kept = KeptEvents(g).ToList();
            var known = kept.Select(StoredId).ToHashSet(StringComparer.Ordinal);
            var fresh = new List<(StoredEvent Event, EventHead Head)>();
            void Offer(GroupEnvelope e, DateTimeOffset received)
            {
                if (GroupEvents.Check(e, id, now) is { Kept: true, Event: { } ev } c && known.Add(c.Id))
                {
                    fresh.Add((new StoredEvent { Event = e.Event, Signature = e.Signature, Received = received }, new EventHead(ev.Member, ev.Type, ev.Seq, ev.Date)));
                }
            }

            foreach (var e in events)
            {
                Offer(e, now);
            }

            // The checkpoints that waited for their document are offered
            // again, for as long as an event waits for what it needs.
            var waiting = g.Waiting ?? [];
            g.Waiting = null;
            foreach (var w in waiting.Where(w => now - w.Received < GroupEvents.HeldFor))
            {
                Offer(Envelope(w), w.Received);
            }

            fresh = [.. fresh.OrderBy(f => f.Head, Comparer<EventHead>.Create(ByMemberSeq))];

            // A checkpoint that would be selected is kept with its state
            // document; until it comes, the copy takes no new checkpoint into
            // account (section 3.7), and asks the member that passed it on.
            // Who owns the group at each ownerSeq: from the events kept and
            // those that came with it.
            var doc = DocOf(g);
            var oldDoc = doc;
            var given = string.IsNullOrEmpty(state) ? null : Base64UrlText.Decode(state);
            if (given?.Length > StateDocument.MaxBytes)
            {
                given = null;
            }

            var withCps = kept.Select(Envelope).Concat(fresh.Where(f => f.Head.Type != GroupEvents.Checkpoint).Select(f => Envelope(f.Event))).ToList();
            var waits = false;
            fresh.RemoveAll(f =>
            {
                if (f.Head.Type != GroupEvents.Checkpoint)
                {
                    return false;
                }

                var env = Envelope(f.Event);
                var sel = GroupState.Selected(GroupState.Checkpoints(id, [.. withCps, env]));
                if (sel is not null && (doc is null || sel.State != StateDocument.Hash(doc)))
                {
                    if (given is not null && sel.State == StateDocument.Hash(given))
                    {
                        doc = given;
                    }
                    else
                    {
                        if ((g.Waiting?.Count ?? 0) < MaxWaiting)
                        {
                            (g.Waiting ??= []).Add(f.Event);
                        }

                        waits = true;
                        return true;
                    }
                }

                withCps.Add(env);
                return false;
            });
            if (doc is not null)
            {
                g.Document = Base64UrlText.Encode(doc);
            }

            // A checkpoint selected now, whose covered events and starting
            // document the copy holds: a wrong document is a proof against
            // the owner, kept and named (groups section 3.7).
            if (doc is not null && (oldDoc is null || !doc.AsSpan().SequenceEqual(oldDoc)) &&
                FindWrong(id, [.. kept, .. fresh.Select(f => f.Event)], oldDoc, doc) is { } wrong && (g.Wrong is null || wrong.OwnerSeq < g.Wrong.OwnerSeq))
            {
                g.Wrong = wrong;
                effects.Add(() => Background(c => AnnounceProofAsync(id, "", c)));
            }

            if (waits && state is null && from.Length > 0)
            {
                effects.Add(() => Background(async c =>
                {
                    PeerRecord? p = null;
                    await _store.ReadAsync(async t => p = await t.PeerAsync(from).ConfigureAwait(false), c).ConfigureAwait(false);
                    if (p is not null && p.State == PeerState.Paired)
                    {
                        await SyncWithAsync(id, p, c).ConfigureAwait(false);
                    }
                }));
            }

            // The caps count events of their member's: forged ones, which the
            // state sets aside, count for nobody.
            var (s, results) = Compute(id, kept.Concat(fresh.Select(f => f.Event)).Select(Envelope), doc, FrozenOf(g));
            var lowLeft = LowestLefts(results);
            var counts = new EventCounts(kept, s);
            var added = new List<StoredEvent>();
            foreach (var (e, head) in fresh)
            {
                var eid = StoredId(e);
                if (results.GetValueOrDefault(eid) is { Verdict: GroupVerdict.Forged } or { Verdict: GroupVerdict.Retired, Standing: false })
                {
                    continue;
                }

                if (!counts.Room(head, lowLeft.GetValueOrDefault(head.Member) == eid))
                {
                    dropped++;
                    continue;
                }

                counts.Add(head);
                added.Add(e);
            }

            if (dropped > 0)
            {
                (s, results) = Compute(id, kept.Concat(added).Select(Envelope), doc, FrozenOf(g));
                lowLeft = LowestLefts(results);
            }

            // Dropped: events not their member's, those that waited too long
            // for what they need, and events not ready past so many per member
            // and per group, those kept before first (section 3.2).
            var isNew = added.Select(StoredId).ToHashSet(StringComparer.Ordinal);
            var pending = 0;
            var pendingOf = new Dictionary<string, int>(StringComparer.Ordinal);
            g.Events = [];
            g.Held = null;
            foreach (var e in kept.Concat(added))
            {
                var eid = StoredId(e);
                var r = results.GetValueOrDefault(eid);
                if (r is { Verdict: GroupVerdict.Forged } or { Verdict: GroupVerdict.Retired, Standing: false })
                {
                    // Not its member's; or retired, and not what a copy
                    // keeps (section 3.7).
                    isNew.Remove(eid);
                    continue;
                }

                // A member's lowest left waits for its joined as long as it
                // takes, outside every cap (section 3.2).
                if (r?.Verdict == GroupVerdict.Pending && lowLeft.GetValueOrDefault(r.Event.Member) != eid)
                {
                    if (now - e.Received >= GroupEvents.HeldFor)
                    {
                        continue;
                    }

                    if (isNew.Contains(eid) && r.Event.Type != GroupEvents.Checkpoint &&
                        (pending >= MaxGroupPending || pendingOf.GetValueOrDefault(r.Event.Member) >= MaxMemberPending))
                    {
                        // A later sync brings it again.
                        isNew.Remove(eid);
                        dropped++;
                        continue;
                    }

                    pending++;
                    pendingOf[r.Event.Member] = pendingOf.GetValueOrDefault(r.Event.Member) + 1;
                }

                g.Events.Add(e);
            }

            foreach (var e in added)
            {
                var eid = StoredId(e);
                if (!isNew.Contains(eid))
                {
                    continue;
                }

                var r = results.GetValueOrDefault(eid);
                newEvents.Add(e);
                if (r?.Verdict == GroupVerdict.Counted && !types.Contains(r.Event.Type))
                {
                    types.Add(r.Event.Type);
                }
            }

            if (g.Events.Count != kept.Count + added.Count)
            {
                // Some left out after all: the state of what is kept.
                (s, _) = Compute(id, g.Events.Select(Envelope), doc, FrozenOf(g));
            }

            var senders = MailSenders(g.Mail ?? []);
            foreach (var env in mail)
            {
                if (KeepMail(g, s, env, senders) is { } m)
                {
                    newMail.Add(m);
                }
            }

            TidyMail(g, s, now);
            newMail.RemoveAll(m => g.Mail?.Exists(k => k.Id == m.Id) != true);
            foreach (var m in newMail)
            {
                if (MailTo(g, s, m) is { } mine)
                {
                    // Handled once (section 5): if it comes back, it isn't
                    // kept again.
                    (g.Handled ??= []).Add(new MailMark { Id = mine.Id, Expires = m.Expires });
                    effects.Add(() => Background(c => GotMailAsync(id, mine, c)));
                }
            }

            await GroupsOf(tx).PutGroupAsync(g).ConfigureAwait(false);
            await AfterEventsAsync(tx, g, s, effects).ConfigureAwait(false);
            if (types.Count > 0 && wasMember)
            {
                told.Add(new GroupChanged(id, s.Name, types));
            }

            if (!wasMember && s.Members.ContainsKey(g.Me))
            {
                told.Add(new GroupJoined(id, s.Name));
                // The list says this server joined: its profile, then its
                // requests (groups section 4, steps 5 and 6).
                effects.Add(() => Background(c => JoinedAsync(id, c)));
            }
        }, ct).ConfigureAwait(false);
        Notify([.. told]);
        // Passed on before anything else is done with it (section 6): who
        // to, before a ban or a dissolution drops the group here.
        if (newEvents.Count > 0 || newMail.Count > 0)
        {
            await PushSoonAsync(id, newEvents, newMail, from, ct).ConfigureAwait(false);
        }

        foreach (var f in effects)
        {
            f();
        }

        return dropped;
    }

    // Checks a mail and keeps it when it is new (groups section 5): from a
    // member, to a member, signed by the sender's current key, not expired,
    // not handled before, and its sender has room; senders counts the mail
    // kept per sender.
    private StoredMail? KeepMail(GroupRecord g, GroupState s, GroupEnvelope env, Dictionary<string, int> senders)
    {
        if (GroupEvents.PeekMail(env) is not { } head)
        {
            return null;
        }

        var now = Now();
        if (!s.Members.TryGetValue(head.From, out var from) || head.Expires < now.ToUnixTimeSeconds() ||
            head.Expires > (now + GroupEvents.MailLifetime + TimeSpan.FromHours(1)).ToUnixTimeSeconds())
        {
            _log.LogDebug("msfp: a mail from a non-member or out of date: {From}", head.From);
            return null;
        }

        if (g.Mail?.Any(m => m.Id == head.Id) == true || HasMark(g.Handled, head.Id))
        {
            return null;
        }

        if (senders.GetValueOrDefault(head.From) >= MaxMailFrom(s))
        {
            _log.LogDebug("msfp: a mail refused: its sender has its share kept: {From}", head.From);
            return null;
        }

        if (Base64UrlText.Decode(from.Key, 32) is not { } key || GroupEvents.ReadMail(env, key) is not { } m ||
            m.Group != g.Id || m.From != head.From || !s.Members.ContainsKey(m.To))
        {
            _log.LogDebug("msfp: a mail refused");
            return null;
        }

        // Carried 30 days at most from now, whatever it says (section 5).
        var sm = new StoredMail
        {
            Id = m.Id, Mail = env.Mail, Signature = env.Signature, Expires = Math.Min(m.Expires, (now + GroupEvents.MailLifetime).ToUnixTimeSeconds()),
        };
        (g.Mail ??= []).Add(sm);
        senders[m.From] = senders.GetValueOrDefault(m.From) + 1;
        return sm;
    }

    // A kept mail read, when it is to this server; null otherwise.
    private static GroupMail? MailTo(GroupRecord g, GroupState s, StoredMail sm)
    {
        var env = Envelope(sm);
        if (GroupEvents.PeekMail(env) is not { } head || !s.Members.TryGetValue(head.From, out var from) ||
            Base64UrlText.Decode(from.Key, 32) is not { } key)
        {
            return null;
        }

        return GroupEvents.ReadMail(env, key) is { } m && m.To == g.Me ? m : null;
    }

    // A mail to this server: a request waits for the operator, or is
    // accepted by the server itself; an answer leads to group-pair with the
    // member that accepted (groups section 4).
    private async Task GotMailAsync(string id, GroupMail m, CancellationToken ct)
    {
        _log.LogDebug("msfp: a mail to this server: {Kind}", m.Kind);
        SealedContent? opened = null;
        var accept = false;
        GroupRequest? req = null;
        GroupRequestWaiting? waiting = null;
        try
        {
            await _store.UpdateAsync(async tx =>
            {
                waiting = null;
                accept = false;
                req = null;
                var gt = GroupsOf(tx);
                var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
                var s = StateOf(g);
                var priv = await _sealer.OpenAsync(g.MailKey, SealContext.MailKey, ct).ConfigureAwait(false);
                opened = GroupEvents.OpenMail(m, priv);
                if (opened is null || !Address.Valid(opened.Address))
                {
                    throw new MsfpException(MsfpError.NotFound);
                }

                if (!s.Members.TryGetValue(m.From, out var from) || Base64UrlText.Decode(from.Key, 32) is not { } key)
                {
                    throw new MsfpException(MsfpError.NotFound);
                }

                if (await tx.ForgottenAsync(SHA256.HashData(key)).ConfigureAwait(false) is { Blocked: true } || g.Refused?.Contains(m.From) == true)
                {
                    throw new MsfpException(MsfpError.NotFound); // blocked or refused: dropped (MSFP core section 7.4)
                }

                if (m.Kind == "answer")
                {
                    // Only an answer to a request this server sent that
                    // member, not expired (groups section 4.2): no member
                    // makes it pair by an answer it never asked for.
                    var now = Now();
                    if (string.IsNullOrEmpty(m.Answers) || g.Sent?.Any(x => x.Id == m.Answers && x.To == m.From && x.Kind == "request" && x.Expires > now) != true)
                    {
                        throw new MsfpException(MsfpError.NotFound);
                    }

                    return;
                }

                if (m.Kind != "request")
                {
                    return;
                }

                if (await tx.PeerByKeyAsync(key).ConfigureAwait(false) is { } p)
                {
                    // Already linked (paired, not suspended): the group is
                    // one more source. In any other state, dropped: it may
                    // come again once that is settled (section 4.1).
                    if (p.State == PeerState.Paired && p.Suspended is null && p.Groups?.Contains(id) != true)
                    {
                        (p.Groups ??= []).Add(id);
                        await tx.PutPeerAsync(p).ConfigureAwait(false);
                        await RefreshLinksAsync(tx).ConfigureAwait(false);
                    }

                    return;
                }

                var pins = Pins.Clean(opened.Certificates ?? []);
                req = new GroupRequest
                {
                    // The mail carries no name: the member's profile's (groups section 5).
                    Mail = m.Id, From = m.From, Name = Music.CleanText(s.Members.GetValueOrDefault(m.From)?.Name ?? "", PairingCode.MaxGroupName),
                    Address = opened.Address,
                    NextCommitment = Base64UrlText.Decode(opened.NextCommitment, 32), Inbound = opened.Inbound,
                    Pins = pins.Count > 0 ? pins : null, Received = Now(),
                };
                if (g.Accept && Waited(s, m.From))
                {
                    accept = true;
                    return;
                }

                if (g.Requests?.Any(r => r.Mail == m.Id) != true)
                {
                    (g.Requests ??= []).Add(req);
                    waiting = new GroupRequestWaiting(id, s.Name, m.Id, m.From, req.Name, Keys.Fingerprint(key));
                }

                await gt.PutGroupAsync(g).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (MsfpException e) when (e.Code == MsfpError.NotFound)
        {
            return;
        }

        if (waiting is not null)
        {
            Notify(waiting);
        }

        try
        {
            if (m.Kind == "request" && accept && req is not null)
            {
                await AnswerRequestAsync(id, req, ct).ConfigureAwait(false);
            }
            else if (m.Kind == "answer" && opened is not null)
            {
                await GroupPairAsync(id, m.From, m.Id, opened.Address, Base64UrlText.Decode(opened.NextCommitment, 32) ?? [], opened.Inbound,
                    Pins.Clean(opened.Certificates ?? []), ct).ConfigureAwait(false);
            }
        }
        catch (MsfpException e)
        {
            _log.LogInformation(e, "msfp: a group's mail couldn't be acted on: {Group} {Kind}", id, m.Kind);
        }
    }

    // ---- passing on (groups section 6) ---------------------------------------

    // The members of a group this server is paired with through it, but except.
    private async Task<List<PeerRecord>> GroupPeersAsync(string id, string except, CancellationToken ct)
    {
        var output = new List<PeerRecord>();
        await _store.ReadAsync(async tx =>
            output = (await tx.PeersAsync().ConfigureAwait(false))
                .Where(p => p.State == PeerState.Paired && p.Id != except && p.Groups?.Contains(id) == true && On(p, Versions.PartGroups))
                .ToList(), ct).ConfigureAwait(false);
        return output;
    }

    // Passes new events and mail on to the group's paired members, in the background.
    private async Task PushSoonAsync(string id, IReadOnlyList<StoredEvent> events, IReadOnlyList<StoredMail> mail, string except, CancellationToken ct)
    {
        if (events.Count == 0 && mail.Count == 0)
        {
            return;
        }

        PushTo(await GroupPeersAsync(id, except, ct).ConfigureAwait(false), id, events, mail);
    }

    private static byte[] PushBody(string id, IEnumerable<StoredEvent> events, IEnumerable<StoredMail> mail)
    {
        var evs = events.ToList();
        var ms = mail.ToList();
        return JsonOut.Object(o => o.String("group", id)
            .Objects("events", evs.Count > 0 ? evs : null, (w, e) => Envelope(e).WriteTo(w))
            .Objects("mail", ms.Count > 0 ? ms : null, (w, m) => Envelope(m).WriteTo(w)));
    }

    // Pushes events and mail to these peers, in the background; a peer
    // that can't be called is never pushed to (MSFP core section 7.5).
    private void PushTo(List<PeerRecord> to, string id, IReadOnlyList<StoredEvent> events, IReadOnlyList<StoredMail> mail)
    {
        if (events.Count == 0 && mail.Count == 0)
        {
            return;
        }

        var body = PushBody(id, events, mail);
        Background(ct => PushEachAsync(to, body, ct));
    }

    // Pushes body to each of these peers that can be called, now.
    private async Task PushEachAsync(List<PeerRecord> to, byte[] body, CancellationToken ct)
    {
        foreach (var p in to.Where(p => p.Inbound == Inbound.Yes))
        {
            try
            {
                await CallAsync(p, CallGroupPush, body, ct, background: true).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogDebug(e, "msfp: a group push failed: {Peer}", p.Id);
            }
        }
    }

    // Pushes a group's whole list and mail to one peer: the inviter to its
    // newcomer, once paired (groups section 4, step 4).
    private async Task PushAllAsync(string id, string peer, CancellationToken ct)
    {
        List<StoredEvent> events = [];
        List<StoredMail> mail = [];
        PeerRecord? p = null;
        try
        {
            await _store.ReadAsync(async tx =>
            {
                var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
                events = g.Events;
                mail = (g.Mail ?? []).Take(MaxPushMail).ToList();
                p = await tx.PeerAsync(peer).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (MsfpException)
        {
            return;
        }

        if (p is null || p.Inbound != Inbound.Yes)
        {
            return;
        }

        for (var i = 0; i < events.Count; i += MaxSyncEvents)
        {
            var body = PushBody(id, events.Skip(i).Take(MaxSyncEvents), i == 0 ? mail : []);
            try
            {
                await CallAsync(p, CallGroupPush, body, ct, background: true).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogInformation(e, "msfp: a newcomer couldn't be sent the group's list; it reads it itself: {Peer}", peer);
                return;
            }
        }
    }

    // Reads each group's list from one of its paired members, at random
    // (from the engine's loop), and accepts the requests that waited their
    // days where this server accepts members by itself.
    private Task SyncGroupsAsync(CancellationToken ct) => SyncGroupsNowAsync(false, ct);

    // SyncGroupsAsync, every group read now with force.
    internal async Task SyncGroupsNowAsync(bool force, CancellationToken ct)
    {
        IReadOnlyList<GroupRecord> groups = [];
        await _store.ReadAsync(async tx =>
        {
            if (tx is IGroupsTx gt)
            {
                groups = await gt.GroupsAsync().ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        var every = SaysUncallable() ? GroupSyncUncallable : GroupSyncEvery;
        foreach (var g in groups)
        {
            await AcceptWaitedAsync(g.Id, ct).ConfigureAwait(false);
            var wait = every - (every / 5) + TimeSpan.FromTicks(Random.Shared.NextInt64((every / 5 * 2).Ticks));
            if (!force && g.Synced is { } synced && Now() - synced < wait)
            {
                continue;
            }

            var peers = await GroupPeersAsync(g.Id, "", ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(g.Via))
            {
                PeerRecord? via = null;
                await _store.ReadAsync(async tx => via = await tx.PeerAsync(g.Via).ConfigureAwait(false), ct).ConfigureAwait(false);
                if (via is not null && via.State == PeerState.Paired)
                {
                    peers.Add(via);
                }
            }

            if (peers.Count == 0)
            {
                continue;
            }

            var p = peers[Random.Shared.Next(peers.Count)];
            try
            {
                await SyncWithAsync(g.Id, p, ct).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogDebug(e, "msfp: a group sync failed: {Group} {Peer}", g.Id, p.Id);
            }
        }
    }

    // The member and seq of a kept event, read without checking it again.
    private static (string Member, long Seq) Head(StoredEvent e)
    {
        try
        {
            var o = StrictJson.ParseObject(Base64UrlText.Decode(e.Event) ?? [], nulls: true);
            return (o.GetString("member") ?? "", o.GetInteger("seq") ?? 0);
        }
        catch (ProtocolException)
        {
            return ("", 0);
        }
    }

    private static List<GroupEnvelope> ReadEnvelopes(JsonArray? list) =>
        list?.Select(GroupEnvelope.Read).OfType<GroupEnvelope>().ToList() ?? [];

    private static Dictionary<string, long> ReadHave(JsonObject? have)
    {
        var output = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (member, seq) in have ?? [])
        {
            if (JsonMembers.AsInteger(seq) is { } n)
            {
                output[member] = n;
            }
        }

        return output;
    }

    private static Action<JsonOut> HaveOut(Dictionary<string, long> have) => w =>
    {
        foreach (var (member, seq) in have.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            w.Integer(member, seq);
        }
    };

    // Calls group-sync on a peer for a group, keeps what it lacked, and
    // pushes it what it lacks; again while it says there is more.
    //
    // While the answer says there is more, it goes on from the answer's
    // next, with the request it started with (groups section 8.1): its
    // state may have changed meanwhile (a checkpoint taken from the first
    // page), and the receiver's order must not.
    private async Task SyncWithAsync(string id, PeerRecord p, CancellationToken ct)
    {
        (Dictionary<string, long> Have, List<string> Mail, string Checkpoint)? first = null;
        string? after = null;
        for (var round = 0; round < 20; round++)
        {
            Dictionary<string, long> have = [];
            var selected = "";
            List<string> mailIds = [];
            List<StoredEvent> kept = [];
            List<StoredMail> keptMail = [];
            await _store.ReadAsync(async tx =>
            {
                var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
                var st = StateOf(g);
                have = st.Have();
                selected = st.SelectedCheckpoint;
                mailIds = (g.Mail ?? []).Select(m => m.Id).ToList();
                kept = g.Events;
                keptMail = g.Mail ?? [];
            }, ct).ConfigureAwait(false);
            if (after is null)
            {
                first = (have, mailIds, selected);
            }

            var (reqHave, reqMail, reqCheckpoint) = first!.Value;
            var body = JsonOut.Object(o => o.String("group", id).Object("have", HaveOut(reqHave)).Strings("mail", reqMail.Count > 0 ? reqMail : null)
                .String("checkpoint", reqCheckpoint.Length > 0 ? reqCheckpoint : null).String("after", after));
            var r = await CallAsync(p, CallGroupSync, body, ct, background: true).ConfigureAwait(false);
            if (r.Status != 200)
            {
                throw new MsfpException(MsfpError.Unreachable, r.Problem);
            }

            var ans = ReadAnswerBody(r.Body);
            List<GroupEnvelope> events, mail;
            Dictionary<string, long> theirs;
            bool more;
            string? state, next;
            List<string> proofs;
            try
            {
                proofs = ans.GetStrings("proofs") ?? [];
                state = ans.GetString("state");
                events = ReadEnvelopes(ans.GetArray("events"));
                mail = ReadEnvelopes(ans.GetArray("mail"));
                theirs = ReadHave(ans.GetObject("have"));
                more = ans.GetBool("more") == true;
                next = ans.GetString("next");
            }
            catch (ProtocolException e)
            {
                throw new MsfpException(MsfpError.Unreachable, e.Message, e);
            }

            var dropped = await ReceiveAsync(id, events, mail, p.Id, ct, state ?? "").ConfigureAwait(false);
            if (proofs.Count is > 0 and <= MaxProofsNamed)
            {
                await FetchProofsAsync(id, p, proofs, ct).ConfigureAwait(false);
            }

            // What it lacks: pushed back.
            var pushEvents = kept.Where(e => Head(e) is var (member, seq) && seq > theirs.GetValueOrDefault(member)).Take(MaxSyncEvents).ToList();
            if (pushEvents.Count > 0 && p.Inbound == Inbound.Yes)
            {
                try
                {
                    await CallAsync(p, CallGroupPush, PushBody(id, pushEvents, keptMail.Take(MaxPushMail)), ct, background: true).ConfigureAwait(false);
                }
                catch (MsfpException e)
                {
                    _log.LogDebug(e, "msfp: a group push after a sync failed: {Peer}", p.Id);
                }
            }

            await UpdateGroupAsync(id, g => g.Synced = Now(), ct).ConfigureAwait(false);
            if (more && !string.IsNullOrEmpty(next))
            {
                after = next;
                continue;
            }

            // Events the caps left out for now (not ready yet) come with the
            // next call, once what they wait for is kept (section 3.2): a new
            // request, from this copy's state now.
            after = null;
            if (!more && (dropped == 0 || events.Count == dropped))
            {
                return;
            }
        }
    }

    // ---- the calls served (groups section 8) ----------------------------------

    // A peer that is a member of a group this server is in, in its copy, or
    // the inviter of a newcomer that has no list yet; the group.
    private async Task<GroupRecord?> CoMemberAsync(CallRequest req, string? id, CancellationToken ct)
    {
        if (req.Peer is not { } peer || peer.State != PeerState.Paired || string.IsNullOrEmpty(id))
        {
            return null;
        }

        GroupRecord? g = null;
        await _store.ReadAsync(async tx => g = tx is IGroupsTx gt ? await gt.GroupAsync(id).ConfigureAwait(false) : null, ct)
            .ConfigureAwait(false);
        if (g is null)
        {
            return null;
        }

        return g.Via == peer.Id || StateOf(g).Members.Values.Any(m => IsMember(m, peer)) ? g : null;
    }

    // group-sync (groups section 8.1).
    private async Task<Answer> GroupSyncServedAsync(CallRequest req, CancellationToken ct)
    {
        string? id;
        Dictionary<string, long> have;
        List<string> mail;
        string checkpoint, after;
        try
        {
            var body = StrictJson.ReadRequest(req.Body, GroupSyncMembers);
            id = body.GetString("group");
            checkpoint = body.GetString("checkpoint") ?? "";
            after = body.GetString("after") ?? "";
            have = ReadHave(body.GetObject("have"));
            mail = body.GetStrings("mail") ?? [];
        }
        catch (ProtocolException)
        {
            return Answer.Refuse(ProblemType.Invalid);
        }

        if (mail.Count > MaxKeptMail)
        {
            return Answer.Refuse(ProblemType.Invalid);
        }

        var g = await CoMemberAsync(req, id, ct).ConfigureAwait(false);
        if (g is null || !On(req.Peer!, Versions.PartGroups))
        {
            return Answer.Refuse(ProblemType.NotFound);
        }

        // What the caller lacks, by member then seq, before the cap
        // (section 8.1): the cap never leaves a gap in a member's events. A
        // caller that selects another checkpoint gets this one's: its kept
        // checkpoints and retired events first, with its state document,
        // then each member's events from its line on. With after, it goes on
        // after the last event sent, in the same order.
        var st = StateOf(g);
        var selected = st.SelectedCheckpoint;
        var other = checkpoint != selected;
        var from = SyncPos.Read(after, selected);
        var lacks = new List<(StoredEvent Event, SyncPos Pos)>();
        foreach (var e in g.Events)
        {
            var h = HeadOf(e);
            int part;
            if (other && h.Type == GroupEvents.Checkpoint)
            {
                part = 0;
            }
            else if (other && h.Seq <= st.Line(h.Member))
            {
                part = 1;
            }
            else if (other || h.Seq > have.GetValueOrDefault(h.Member))
            {
                part = 2;
            }
            else
            {
                continue;
            }

            var pos = new SyncPos(part, h.Member, h.Seq, StoredId(e));
            if (from is null || pos.CompareTo(from.Value) > 0)
            {
                lacks.Add((e, pos));
            }
        }

        lacks.Sort((x, y) => x.Pos.CompareTo(y.Pos));
        var more = lacks.Count > SyncPage;
        var events = lacks.Take(SyncPage).Select(x => x.Event).ToList();
        var next = more ? lacks[SyncPage - 1].Pos.Cursor(selected) : null;

        var now = Now().ToUnixTimeSeconds();
        var lacking = (g.Mail ?? []).Where(m => !mail.Contains(m.Id) && m.Expires > now).ToList();
        var ours = st.Have();
        return Answer.Ok(JsonOut.Object(o => o
            .Objects("events", events, (w, e) => Envelope(e).WriteTo(w))
            .String("state", other && from is null && !string.IsNullOrEmpty(g.Document) ? g.Document : null)
            .Objects("mail", lacking, (w, m) => Envelope(m).WriteTo(w))
            .Object("have", HaveOut(ours))
            .Bool("more", more)
            .String("next", next)
            .Strings("proofs", g.Wrong is null ? null : ProofIds(g))));
    }

    // An event's place in a group-sync answer's order: its part (0 the
    // checkpoints, 1 the retired events, 2 the others), member, seq and ID.
    // A cursor (groups section 8.1, next) names the last one sent, with the
    // selected checkpoint it was sent under: the receiver keeps nothing
    // between calls.
    private readonly record struct SyncPos(int Part, string Member, long Seq, string Id) : IComparable<SyncPos>
    {
        public int CompareTo(SyncPos o)
        {
            var c = Part.CompareTo(o.Part);
            c = c != 0 ? c : string.CompareOrdinal(Member, o.Member);
            c = c != 0 ? c : Seq.CompareTo(o.Seq);
            return c != 0 ? c : string.CompareOrdinal(Id, o.Id);
        }

        public string Cursor(string selected) =>
            string.Join('.', Part.ToString(CultureInfo.InvariantCulture), Member, Seq.ToString(CultureInfo.InvariantCulture), Id, selected);

        // A cursor this server gave, under the checkpoint it selects now;
        // null when it can't go on from it.
        public static SyncPos? Read(string c, string selected)
        {
            var f = c.Split('.');
            if (f.Length != 5 || f[4] != selected ||
                !int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var part) || part > 2 ||
                !long.TryParse(f[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seq))
            {
                return null;
            }

            return new SyncPos(part, f[1], seq, f[3]);
        }
    }

    // group-push (groups section 8.2).
    private async Task<Answer> GroupPushServedAsync(CallRequest req, CancellationToken ct)
    {
        string? id;
        List<GroupEnvelope> events, mail;
        List<string> proofs;
        try
        {
            var body = StrictJson.ReadRequest(req.Body, GroupPushMembers);
            id = body.GetString("group");
            var e = body.GetArray("events");
            var m = body.GetArray("mail");
            proofs = body.GetStrings("proofs") ?? [];
            if (e?.Count > MaxSyncEvents || m?.Count > MaxPushMail || proofs.Count > MaxProofsNamed)
            {
                return Answer.Refuse(ProblemType.Invalid);
            }

            events = ReadEnvelopes(e);
            mail = ReadEnvelopes(m);
        }
        catch (ProtocolException)
        {
            return Answer.Refuse(ProblemType.Invalid);
        }

        var co = await CoMemberAsync(req, id, ct).ConfigureAwait(false);
        if (co is null || !On(req.Peer!, Versions.PartGroups))
        {
            return Answer.Refuse(ProblemType.NotFound);
        }

        try
        {
            await ReceiveAsync(id!, events, mail, req.Peer!.Id, ct).ConfigureAwait(false);
        }
        catch (MsfpException e) when (e.Code != MsfpError.Internal)
        {
            return Answer.Refuse(ProblemType.NotFound);
        }

        if (proofs.Count > 0)
        {
            var peer = req.Peer!;
            Background(c => FetchProofsAsync(id!, peer, proofs, c));
        }

        if (co.Via == req.Peer!.Id)
        {
            // Pushed by the maker this member used a code with: its yes
            // (groups section 2, "A member back in").
            await BackInIfMemberAsync(id!, ct).ConfigureAwait(false);
        }

        return Answer.Ok("{}"u8.ToArray());
    }

    // group-pair, served (groups section 8.3): the caller is a member
    // answering a request this server sent, or the member whose answer it
    // received.
    private async Task<Answer> GroupPairServedAsync(CallRequest req, CancellationToken ct)
    {
        string id, answers, address;
        byte[] commitment;
        bool inbound;
        try
        {
            var body = StrictJson.ReadRequest(req.Body, GroupPairMembers);
            id = body.GetString("group") ?? throw StrictJsonBad();
            answers = body.GetString("answers") ?? throw StrictJsonBad();
            address = body.GetString("address") ?? throw StrictJsonBad();
            Address.Check(address);
            commitment = body.GetBytes("nextCommitment", 32) ?? throw StrictJsonBad();
            inbound = body.GetBool("inbound") ?? true;
        }
        catch (ProtocolException)
        {
            return PairRefused(req);
        }

        var key = req.Verified!.Key;
        string member;
        try
        {
            member = await MatchSentAsync(id, key, answers, ct).ConfigureAwait(false);
        }
        catch (MailUsedException)
        {
            return new Answer(409, null, []);
        }
        catch (MsfpException)
        {
            return PairRefused(req);
        }

        // No name either way: each side knows the other's from its profile
        // (groups section 8.3).
        try
        {
            await LinkThroughAsync(id, key, address, await MemberNameAsync(id, member, ct).ConfigureAwait(false), commitment, inbound, [], ct)
                .ConfigureAwait(false);
        }
        catch (MsfpException e) when (e.Code == MsfpError.NotPaired)
        {
            return PairRefused(req);
        }

        return Answer.Ok(JsonOut.Object(o => o.Bytes("nextCommitment", OurKeys().Commitment).Bool("inbound", !SaysUncallable())));
    }

    // Finds, for a group-pair from key, the mail it answers: one this server
    // sent to that member, not used before; it is then used. The member.
    private async Task<string> MatchSentAsync(string id, byte[] key, string mailId, CancellationToken ct)
    {
        var member = "";
        await _store.UpdateAsync(async tx =>
        {
            var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
            var now = Now();
            if (g.Used?.Contains(mailId) == true || HasMark(g.Spent, mailId))
            {
                throw new MailUsedException();
            }

            var k = Base64UrlText.Encode(key);
            var s = StateOf(g);
            member = s.Members.Values.FirstOrDefault(m => m.Key == k)?.Id ?? throw new MsfpException(MsfpError.NotMember);
            if (await tx.ForgottenAsync(SHA256.HashData(key)).ConfigureAwait(false) is { Blocked: true })
            {
                throw new MsfpException(MsfpError.NotFound); // blocked: kept away from groups (MSFP core section 7.4)
            }

            // A link that exists only gains the group when it is paired and
            // not suspended (section 4.1).
            if (await tx.PeerByKeyAsync(key).ConfigureAwait(false) is { } p && (p.State != PeerState.Paired || p.Suspended is not null))
            {
                throw new MsfpException(MsfpError.NotFound);
            }

            // Sent to that member, and not expired (section 8.3).
            var sent = g.Sent?.FirstOrDefault(x => x.Id == mailId && x.To == member && x.Expires > now) ?? throw new MsfpException(MsfpError.NotFound);
            g.Sent!.Remove(sent);
            (g.Spent ??= []).Add(new MailMark { Id = mailId, Expires = sent.Expires.ToUnixTimeSeconds() });
            TidyMail(g, s, now);
            await GroupsOf(tx).PutGroupAsync(g).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return member;
    }

    // Whether key is the current key of a member of one of this server's
    // groups, not banned (groups section 8: who is heard on group-pair): a
    // lookup in the members' keys, never a replay.
    private ValueTask<bool> GroupMemberAsync(byte[] key, CancellationToken ct) => MemberKeyAsync(Base64UrlText.Encode(key), ct);

    // Makes (or adds the group to) the link with a member, paired at once
    // (groups section 4.2), and says hello to it.
    private async Task LinkThroughAsync(string id, byte[] key, string address, string? name, byte[] commitment, bool inbound,
        IReadOnlyList<string> pins, CancellationToken ct)
    {
        var pid = "";
        await _store.UpdateAsync(async tx =>
        {
            var p = await tx.PeerByKeyAsync(key).ConfigureAwait(false);
            if (p is not null && (p.State != PeerState.Paired || p.Suspended is not null))
            {
                // A pairing waiting for an operator, or suspended: it doesn't
                // gain the group (section 4.1).
                throw new MsfpException(MsfpError.NotPaired);
            }

            if (p is null)
            {
                // Linked again: an ended key comes off the forgotten list
                // (MSFP core section 7.4); a blocked one never gets this far.
                await tx.UnforgetAsync(SHA256.HashData(key)).ConfigureAwait(false);
                var now = NowSecond();
                p = new PeerRecord
                {
                    Id = NewId("p"), Key = key, Name = CleanName(name, address), Created = now, Seen = now, State = PeerState.Paired,
                    WasPaired = true, Paired = now, Address = address, OurAddress = OurHost(), Inbound = inbound ? Inbound.Yes : Inbound.No,
                    Commitment = commitment, CommitmentFrom = "pair", CommitmentTold = true, Limits = _cfg.NewPairing! with { }, NotByHand = true,
                    Pins = pins.Count > 0 ? [.. pins] : null,
                };
            }

            p.Groups ??= [];
            if (!p.Groups.Contains(id))
            {
                p.Groups.Add(id);
            }

            pid = p.Id;
            await tx.PutPeerAsync(p).ConfigureAwait(false);
            await RefreshLinksAsync(tx).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        Notify(new PeerPaired(pid, CleanName(name, address)));
        Background(async c =>
        {
            try
            {
                await CheckAsync(pid, background: true, c).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogInformation(e, "msfp: a member paired through a group couldn't be told hello yet: {Peer}", pid);
            }
        });
    }

    // Calls group-pair on a member at address, answering mailId, and makes
    // the link. Its certificate is checked as for any call after pairing:
    // trusted, or named by the pins its mail carried (groups section 8.3).
    private async Task GroupPairAsync(string id, string member, string mailId, string address, byte[] commitment, bool inbound,
        IReadOnlyList<string> pins, CancellationToken ct)
    {
        var key = await WithStateAsync(id, (_, s) =>
            s.Members.TryGetValue(member, out var m) && Base64UrlText.Decode(m.Key, 32) is { } k ? k : throw new MsfpException(MsfpError.NotMember), ct)
            .ConfigureAwait(false);
        PeerRecord? known = null;
        await _store.ReadAsync(async tx => known = await tx.PeerByKeyAsync(key).ConfigureAwait(false), ct).ConfigureAwait(false);
        if (known is not null && (known.State != PeerState.Paired || known.Suspended is not null))
        {
            throw new MsfpException(MsfpError.NotPaired); // settled first (section 4.1)
        }

        var body = JsonOut.Object(o => o.String("group", id).String("answers", mailId).String("address", Named())
            .Bytes("nextCommitment", OurKeys().Commitment).Bool("inbound", !SaysUncallable()));
        var tmp = new PeerRecord { Key = key, Address = address, Inbound = Inbound.Yes, Pins = [.. pins] };
        var r = await ExchangeAsync(tmp, CallGroupPair, body, Current(), ct).ConfigureAwait(false);
        if (r.Status != 200)
        {
            throw new MsfpException(MsfpError.Unreachable, $"group-pair: {r.Status} {r.Problem}");
        }

        try
        {
            ReadAnswerBody(r.Body);
        }
        catch (ProtocolException e)
        {
            throw new MsfpException(MsfpError.Unreachable, e.Message, e);
        }

        await LinkThroughAsync(id, key, address, await MemberNameAsync(id, member, ct).ConfigureAwait(false), commitment, inbound, pins, ct)
            .ConfigureAwait(false);
    }

    // A member's name in a group: its latest profile's, or its joined's
    // until its profile arrives (groups section 3.3); "" when not known.
    private Task<string> MemberNameAsync(string id, string member, CancellationToken ct) =>
        WithStateAsync(id, (_, s) => s.Members.GetValueOrDefault(member)?.Name ?? "", ct);

    // ---- joining (groups section 4) --------------------------------------------

    // Notes, on redeeming a group's code, the group this server joins
    // through the code's maker: a record without events until the list comes.
    private async ValueTask JoinViaAsync(IStoreTx tx, PairingCode c, string peer, CancellationToken ct)
    {
        if (tx is not IGroupsTx gt || c.Group is null)
        {
            return;
        }

        var id = Base64UrlText.Encode(c.Group);
        if (await gt.GroupAsync(id).ConfigureAwait(false) is { } known)
        {
            // A member back in (groups section 2): the link through the
            // maker gains the group once it's made.
            known.Via = peer;
            known.Joining = NowSecond();
            await gt.PutGroupAsync(known).ConfigureAwait(false);
            return;
        }

        var g = new GroupRecord { Id = id, Me = Base64UrlText.Encode(Current().Public()), Via = peer, Pool = _cfg.NewPairing! with { }, Since = Now() };
        await NewMailKeyAsync(g, ct).ConfigureAwait(false);
        await gt.PutGroupAsync(g).ConfigureAwait(false);
    }

    // A pairing that became paired: the inviter, accepting a newcomer that
    // used its group's code, signs joined; a newcomer reads the list from
    // its inviter.
    private async Task PairedAsync(PeerRecord p, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(p.JoiningGroup))
        {
            var id = p.JoiningGroup;
            var ok = true;
            try
            {
                // A member back in (groups section 2): the link gains the group, nobody signs joined.
                if (!(await GroupAsync(id, ct).ConfigureAwait(false)).Members.Any(m => m.Peer == p.Id))
                {
                    await ActAsync(id, new GroupEvent { Type = GroupEvents.Joined, NewMember = Base64UrlText.Encode(p.Key), Name = p.Name }, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (MsfpException e)
            {
                ok = false;
                _log.LogInformation(e, "msfp: a server couldn't be added to the group its code invited it to: {Peer}", p.Id);
            }

            await _store.UpdateAsync(async tx =>
            {
                if (await tx.PeerAsync(p.Id).ConfigureAwait(false) is not { } q)
                {
                    return;
                }

                q.JoiningGroup = null;
                if (ok && q.Groups?.Contains(id) != true)
                {
                    (q.Groups ??= []).Add(id);
                }

                if (!ok)
                {
                    // No relation: this side asks for the individual one
                    // (groups section 2), the other side's operator answers.
                    q.NotByHand = false;
                }

                await tx.PutPeerAsync(q).ConfigureAwait(false);
                await RefreshLinksAsync(tx).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            return;
        }

        var via = new List<string>();
        await _store.ReadAsync(async tx =>
        {
            if (tx is IGroupsTx gt)
            {
                via = (await gt.GroupsAsync().ConfigureAwait(false)).Where(g => g.Via == p.Id).Select(g => g.Id).ToList();
            }
        }, ct).ConfigureAwait(false);
        foreach (var id in via)
        {
            await _store.UpdateAsync(async tx =>
            {
                if (await tx.PeerAsync(p.Id).ConfigureAwait(false) is { } q && q.Groups?.Contains(id) != true)
                {
                    (q.Groups ??= []).Add(id);
                    await tx.PutPeerAsync(q).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
            await BackInIfMemberAsync(id, ct).ConfigureAwait(false);
            try
            {
                await SyncWithAsync(id, p, ct).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogInformation(e, "msfp: the group's list couldn't be read from the inviter yet: {Group}", id);
            }
        }
    }

    // Ends a member's way back in a group it was already in (groups section
    // 2, "A member back in"): the link through which it used the code gains
    // the group, as a newcomer's does when the list names it.
    private async Task BackInIfMemberAsync(string id, CancellationToken ct)
    {
        try
        {
            await _store.UpdateAsync(async tx =>
            {
                var gt = GroupsOf(tx);
                if (await gt.GroupAsync(id).ConfigureAwait(false) is not { Via: { } via } g || !StateOf(g).Members.ContainsKey(g.Me))
                {
                    return;
                }

                if (await tx.PeerAsync(via).ConfigureAwait(false) is { } p && p.Groups?.Contains(id) != true)
                {
                    (p.Groups ??= []).Add(id);
                    await tx.PutPeerAsync(p).ConfigureAwait(false);
                }

                g.Via = null;
                g.Joining = null;
                await gt.PutGroupAsync(g).ConfigureAwait(false);
                await RefreshLinksAsync(tx).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (MsfpException e)
        {
            _log.LogInformation(e, "msfp: back in a group: the link couldn't gain it: {Group}", id);
        }
    }

    // A newcomer's next steps, once the list names it: its profile, then
    // its requests.
    private async Task JoinedAsync(string id, CancellationToken ct)
    {
        if (LateJoinedForTest == 1)
        {
            return;
        }

        var sent = await OwnProfileAsync(id, ct).ConfigureAwait(false);
        if (sent is null || LateJoinedForTest == 2)
        {
            return; // made already (a leave made it first)
        }

        await PushSoonAsync(id, [sent], [], "", ct).ConfigureAwait(false);
        await SendRequestsAsync(id, null, ct).ConfigureAwait(false);
    }

    // A newcomer's next steps come late (the tests): 1 none run, 2 its
    // profile made but not pushed.
    internal int LateJoinedForTest { get; set; }

    // Signs and keeps this server's profile in a group whose list names it
    // (a newcomer's first step), the inviter's link gaining the group as a
    // source; null when it's made already, or this server isn't a member.
    private async Task<StoredEvent?> OwnProfileAsync(string id, CancellationToken ct)
    {
        StoredEvent? sent = null;
        await _store.UpdateAsync(async tx =>
        {
            sent = null;
            var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
            var s = StateOf(g);
            if (!s.Members.TryGetValue(g.Me, out var me) || me.EncryptionKey is not null)
            {
                return; // no profile to sign
            }

            sent = await ProfileAsync(g, s, ct).ConfigureAwait(false);
            g.Events.Add(sent);
            if (!string.IsNullOrEmpty(g.Via) && await tx.PeerAsync(g.Via).ConfigureAwait(false) is { } p && p.Groups?.Contains(id) != true)
            {
                // The inviter's link gains the group as a source (a peer
                // already, by group-join, or paired by its code).
                (p.Groups ??= []).Add(id);
                await tx.PutPeerAsync(p).ConfigureAwait(false);
            }

            g.Via = null;
            g.Joining = null;
            await GroupsOf(tx).PutGroupAsync(g).ConfigureAwait(false);
            await RefreshLinksAsync(tx).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return sent;
    }

    // This server's latest profile kept in the group; none when there is
    // none.
    private async Task<IReadOnlyList<StoredEvent>> KeptProfileAsync(string id, CancellationToken ct)
    {
        IReadOnlyList<StoredEvent> kept = [];
        await _store.ReadAsync(async tx =>
        {
            var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
            for (var i = g.Events.Count - 1; i >= 0; i--)
            {
                var h = HeadOf(g.Events[i]);
                if (h.Type == GroupEvents.Profile && h.Member == g.Me)
                {
                    kept = [g.Events[i]];
                    return;
                }
            }
        }, ct).ConfigureAwait(false);
        return kept;
    }

    // Accepts, where this server accepts members by itself, the requests
    // whose senders have now been in the group its days (groups section 4.1).
    private async Task AcceptWaitedAsync(string id, CancellationToken ct)
    {
        var ready = new List<GroupRequest>();
        await _store.UpdateAsync(async tx =>
        {
            ready.Clear();
            var g = await GroupsOf(tx).GroupAsync(id).ConfigureAwait(false);
            if (g is null || !g.Accept || g.Requests is not { Count: > 0 } requests)
            {
                return;
            }

            var s = StateOf(g);
            ready.AddRange(requests.Where(r => Waited(s, r.From)));
            if (ready.Count == 0)
            {
                return;
            }

            g.Requests = requests.Where(r => !ready.Contains(r)).ToList();
            await GroupsOf(tx).PutGroupAsync(g).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        foreach (var r in ready)
        {
            try
            {
                await AnswerRequestAsync(id, r, ct).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogInformation(e, "msfp: a request that waited its days couldn't be accepted: {Group}", id);
            }
        }
    }

    // ---- group-join (groups sections 2 and 8.4) ---------------------------------

    // Redeems a group's code from a peer already paired with this server:
    // group-join, through the pairing, instead of pair.
    private async Task<PeerView> JoinPairedAsync(PairingCode c, PeerRecord p, CancellationToken ct)
    {
        var id = Base64UrlText.Encode(c.Group);
        await _store.ReadAsync(async tx =>
        {
            // A member back in, through a link that isn't through the group
            // (groups section 2): only if this server can be called, for the
            // maker's push says yes.
            if (await GroupsOf(tx).GroupAsync(id).ConfigureAwait(false) is { } g &&
                (p.Groups?.Contains(id) == true || SaysUncallable() || !StateOf(g).Members.ContainsKey(g.Me)))
            {
                throw new MsfpException(MsfpError.AlreadyMember);
            }
        }, ct).ConfigureAwait(false);
        if (!On(p, Versions.PartGroups))
        {
            throw new MsfpException(MsfpError.NotSupported);
        }

        var body = JsonOut.Object(o => o.Bytes("secretHash", Signing.SecretHash(c.Secret))
            .String("proof", GroupEvents.JoinProof(c.Secret, Current().PublicSpan)));
        var r = await CallAsync(p, CallGroupJoin, body, ct).ConfigureAwait(false);
        if (r.Status == 409)
        {
            throw new MsfpException(MsfpError.AlreadyMember);
        }

        if (r.Status != 200)
        {
            throw new MsfpException(MsfpError.CodeRefused);
        }

        await _store.UpdateAsync(async tx =>
        {
            await JoinViaAsync(tx, c, p.Id, ct).ConfigureAwait(false);
            var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
            g.Joining = NowSecond();
            await GroupsOf(tx).PutGroupAsync(g).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        _log.LogInformation("msfp: a group's code used with a peer, waiting for its operator: {Peer} {Group}", p.Id, id);
        return View(p);
    }

    // group-join, served: a peer already paired with this server using its
    // code for a group (groups section 8.4).
    private async Task<Answer> GroupJoinServedAsync(CallRequest req, CancellationToken ct)
    {
        byte[]? hash;
        string proof;
        try
        {
            var body = StrictJson.ReadRequest(req.Body, GroupJoinMembers);
            hash = body.GetBytes("secretHash", 32);
            proof = body.GetString("proof") ?? "";
        }
        catch (ProtocolException)
        {
            return Answer.Refuse(ProblemType.Invalid);
        }

        if (hash is null || req.Peer is not { } peer || peer.State != PeerState.Paired || !On(peer, Versions.PartGroups))
        {
            return Answer.Refuse(ProblemType.NotFound);
        }

        GroupJoinWaiting? waiting = null;
        try
        {
            await _store.UpdateAsync(async tx =>
            {
                waiting = null;
                var gt = tx as IGroupsTx ?? throw new MsfpException(MsfpError.NotFound);
                // The code, the proof, then the right to invite.
                var c = await tx.CodeByHashAsync(hash).ConfigureAwait(false);
                if (c is null || string.IsNullOrEmpty(c.Group) || c.Expires <= Now() || c.Secret is null)
                {
                    throw new MsfpException(MsfpError.NotFound);
                }

                byte[] secret;
                try
                {
                    secret = await _sealer.OpenAsync(c.Secret, SealContext.Code, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    throw new MsfpException(MsfpError.NotFound, null, e);
                }

                if (!GroupEvents.CheckJoinProof(secret, req.Verified!.Key, proof))
                {
                    throw new MsfpException(MsfpError.NotFound);
                }

                var g = await gt.GroupAsync(c.Group).ConfigureAwait(false) ?? throw new MsfpException(MsfpError.NotFound);
                var s = StateOf(g);
                if (!s.Members.ContainsKey(g.Me) || Role(s, g.Me) == "member" || s.Dissolved)
                {
                    throw new MsfpException(MsfpError.NotFound);
                }

                // A member is back in through a link that isn't through the
                // group (section 2), if it can be called: it learns of the yes
                // from this server's push.
                var member = s.Members.Values.Any(m => IsMember(m, peer)) && (peer.Groups?.Contains(g.Id) == true || peer.Inbound != Inbound.Yes);
                // Banned under any of its keys (section 3.3): one that rotated
                // since is still banned.
                var banned = s.Banned.ContainsKey(Base64UrlText.Encode(peer.Key)) ||
                    HistoryKeys(peer).Any(k => s.MemberByKey(Base64UrlText.Encode(k)) is { Length: > 0 } who && s.Banned.ContainsKey(who));
                if (banned || member || g.Joins?.Any(j => j.Peer == peer.Id) == true)
                {
                    throw new MsfpException(MsfpError.AlreadyMember);
                }

                await SpendCodeAsync(tx, c).ConfigureAwait(false);
                (g.Joins ??= []).Add(new GroupJoin { Peer = peer.Id, Received = NowSecond() });
                waiting = new GroupJoinWaiting(g.Id, s.Name, peer.Id, peer.Name, Keys.Fingerprint(peer.Key));
                await gt.PutGroupAsync(g).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (MsfpException e) when (e.Code == MsfpError.NotFound)
        {
            return Answer.Refuse(ProblemType.NotFound);
        }
        catch (MsfpException e) when (e.Code == MsfpError.AlreadyMember)
        {
            return new Answer(409, null, []);
        }

        Notify(waiting!);
        return Answer.Ok("{}"u8.ToArray());
    }

    /// <summary>
    /// Accepts a peer waiting to join a group through this server
    /// (<see cref="GroupView.Joins"/>): it signs joined, and sends the peer
    /// the list (MSFP groups section 2).
    /// </summary>
    /// <exception cref="MsfpException"><see cref="MsfpError.NotFound"/> (no such group or peer waiting), <see cref="MsfpError.NoRight"/>,
    /// <see cref="MsfpError.NotPaired"/>.</exception>
    public async Task AcceptJoinAsync(string id, string peer, CancellationToken ct = default)
    {
        var g = await GroupAsync(id, ct).ConfigureAwait(false);
        if (g.Joins.All(j => j.Peer != peer))
        {
            throw new MsfpException(MsfpError.NotFound);
        }

        var p = await PeerRecordAsync(peer, ct).ConfigureAwait(false);
        if (p.State != PeerState.Paired)
        {
            throw new MsfpException(MsfpError.NotPaired);
        }

        // A member back in (groups section 2): nobody signs joined.
        if (g.Members.All(m => m.Peer != p.Id))
        {
            await ActAsync(id, new GroupEvent { Type = GroupEvents.Joined, NewMember = Base64UrlText.Encode(p.Key), Name = p.Name }, ct)
                .ConfigureAwait(false);
        }

        await _store.UpdateAsync(async tx =>
        {
            var gt = GroupsOf(tx);
            if (await gt.GroupAsync(id).ConfigureAwait(false) is { } gr)
            {
                gr.Joins?.RemoveAll(j => j.Peer == peer);
                await gt.PutGroupAsync(gr).ConfigureAwait(false);
            }

            if (await tx.PeerAsync(peer).ConfigureAwait(false) is not { } q)
            {
                return;
            }

            if (q.Groups?.Contains(id) != true)
            {
                (q.Groups ??= []).Add(id);
            }

            await tx.PutPeerAsync(q).ConfigureAwait(false);
            await RefreshLinksAsync(tx).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        Background(c => PushAllAsync(id, peer, c));
    }

    /// <summary>Refuses a peer waiting to join a group through this server: nothing is sent (MSFP groups section 2).</summary>
    /// <exception cref="MsfpException"><see cref="MsfpError.NotFound"/>.</exception>
    public async Task RefuseJoinAsync(string id, string peer, CancellationToken ct = default)
    {
        var found = false;
        await UpdateGroupAsync(id, g => found = g.Joins?.RemoveAll(j => j.Peer == peer) > 0, ct).ConfigureAwait(false);
        if (!found)
        {
            throw new MsfpException(MsfpError.NotFound);
        }
    }

    // Drops what waited too long for group-join: this server's own joins,
    // and peers' joins waiting for its operator.
    private async Task TidyGroupsAsync(CancellationToken ct)
    {
        var drop = new List<string>();
        var cutoff = Now() - JoinWait;
        await _store.UpdateAsync(async tx =>
        {
            drop.Clear();
            if (tx is not IGroupsTx gt)
            {
                return;
            }

            foreach (var g in await gt.GroupsAsync().ConfigureAwait(false))
            {
                if (g.Joining is { } joining && joining < cutoff && g.Events.Count == 0)
                {
                    drop.Add(g.Id);
                    continue;
                }

                if (g.Joins?.RemoveAll(j => j.Received < cutoff) > 0)
                {
                    await gt.PutGroupAsync(g).ConfigureAwait(false);
                }
            }
        }, ct).ConfigureAwait(false);
        foreach (var id in drop)
        {
            _log.LogInformation("msfp: gave up joining a group: its inviter's operator didn't accept within 30 days: {Group}", id);
            await DropGroupAsync(id, keep: false, "left", "", ct).ConfigureAwait(false);
        }
    }

    // ---- keys (groups section 3.3, rotated and revoked) ------------------------

    // The groups this server is a member of.
    private async Task<List<string>> GroupIdsAsync(CancellationToken ct)
    {
        var output = new List<string>();
        await _store.ReadAsync(async tx =>
        {
            if (tx is IGroupsTx gt)
            {
                output = (await gt.GroupsAsync().ConfigureAwait(false)).Where(g => StateOf(g).Members.ContainsKey(g.Me)).Select(g => g.Id).ToList();
            }
        }, ct).ConfigureAwait(false);
        return output;
    }

    // Tells this server's groups of its new key: a rotated event in each,
    // signed with it (MSFP core section 12, groups section 3.3).
    private async Task GroupsRotatedAsync(CancellationToken ct)
    {
        var k = OurKeys();
        if (k.Old is null)
        {
            return;
        }

        var rot = Rotations.SignRotation(k.Old, k.Current, k.Commitment, Now());
        var statement = new JsonObject
        {
            ["oldKey"] = Base64UrlText.Encode(rot.Old), ["newKey"] = Base64UrlText.Encode(rot.New),
        };
        if (rot.Next is not null)
        {
            statement["nextCommitment"] = Base64UrlText.Encode(rot.Next);
        }

        statement["date"] = rot.Date;
        statement["oldSignature"] = Base64UrlText.Encode(rot.OldSignature);
        statement["newSignature"] = Base64UrlText.Encode(rot.NewSignature);
        foreach (var id in await GroupIdsAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await ActAsync(id, new GroupEvent { Type = GroupEvents.Rotated, Statement = statement.DeepClone().AsObject() }, ct).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogWarning(e, "msfp: a group couldn't be told of this server's new key: {Group}", id);
            }
        }
    }

    // Tells this server's groups that its key was stolen: a revoked event
    // in each, signed with that key, its last good event the last before now.
    // A peer took this server's new key (its rotate answered rotated): a
    // group-sync with it, for each group they share, pushes the events it
    // lacks. Those signed for the change (rotated; revoked, after a stolen
    // key) were pushed while it still knew the old key, or held this server
    // suspended (MSFP core section 12.6), and may have been refused; without
    // this, they and every event after them would wait for the next round
    // of group-sync.
    private void SyncGroupsSoon(string peerId) => Background(async ct =>
    {
        PeerRecord? p = null;
        await _store.ReadAsync(async tx => p = await tx.PeerAsync(peerId).ConfigureAwait(false), ct).ConfigureAwait(false);
        if (p is null || p.State != PeerState.Paired)
        {
            return;
        }

        foreach (var id in p.Groups?.ToList() ?? [])
        {
            try
            {
                await SyncWithAsync(id, p, ct).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogDebug(e, "msfp: a group sync after a rotation failed: {Group} {Peer}", id, peerId);
            }
        }
    });

    private async Task GroupsRevokedAsync(Revocation r, CancellationToken ct)
    {
        var statement = new JsonObject
        {
            ["key"] = Base64UrlText.Encode(r.Key), ["date"] = r.Date, ["signature"] = Base64UrlText.Encode(r.Signature),
        };
        foreach (var id in await GroupIdsAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var last = await WithStateAsync(id, (g, s) => s.Seq(g.Me), ct).ConfigureAwait(false);
                await ActAsync(id, new GroupEvent { Type = GroupEvents.Revoked, Statement = statement.DeepClone().AsObject(), LastSeq = last }, ct)
                    .ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogWarning(e, "msfp: a group couldn't be told this server's key was stolen: {Group}", id);
            }
        }
    }
}
