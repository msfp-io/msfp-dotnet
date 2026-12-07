using System.Collections.Concurrent;
using Msfp.Protocol;

namespace Msfp;

// Checkpoints (MSFP groups section 3.7): the owner's server sums its list
// up once it keeps more than 50,000 events above the line.
public sealed partial class MsfpEngine
{
    // How many events above the line make the owner's server sign a
    // checkpoint; lowered by the tests, per engine.
    internal int CheckpointAbove { get; set; } = 50_000;

    // What a checkpoint leaves out of each member's events, so that those
    // still on their way have time to arrive.
    private static readonly TimeSpan CheckpointLeaves = TimeSpan.FromDays(30);

    // How many members one checkpoint raises at most: an event is at most
    // 4,096 bytes.
    private const int CheckpointMembers = 50;

    // The groups this server signs a checkpoint of now.
    private readonly ConcurrentDictionary<string, bool> _checkpointing = new(StringComparer.Ordinal);

    // Per member, the ID of its left with the lowest seq among those not
    // replayed: it counts toward no cap, and waits for its joined as long as
    // it takes (groups section 3.2).
    private static Dictionary<string, string> LowestLefts(IReadOnlyDictionary<string, GroupEventResult> results)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, r) in results)
        {
            if (r.Event.Type != GroupEvents.Left || r.Verdict != GroupVerdict.Pending)
            {
                continue;
            }

            if (!output.TryGetValue(r.Event.Member, out var cur) || r.Event.Seq < results[cur].Event.Seq ||
                (r.Event.Seq == results[cur].Event.Seq && string.CompareOrdinal(id, cur) < 0))
            {
                output[r.Event.Member] = id;
            }
        }

        return output;
    }

    // A group's events kept above the line.
    private int AboveLine(GroupRecord g) =>
        Compute(g.Id, KeptEvents(g).Select(Envelope), DocOf(g), FrozenOf(g)).Results.Values.Count(r => r.Verdict is not (GroupVerdict.Retired or GroupVerdict.Forged));

    // The watermarks of this server's next checkpoint, the members in the
    // order they are raised: the owner first (after the targets it needs,
    // below), with all its events (its checkpoint takes the next ownerSeq,
    // so its document has every owner event before it), then the members
    // with the most events above their line. A member's watermark is its
    // last seq before a gap, an event not replayed, two at one seq, or one
    // dated within the last 30 days; a ban or an admin's removal below a
    // watermark raises its target up to its lastSeq, its last 30 days
    // included, and the target comes before it in the order (groups section
    // 3.7, decision 18): it is ready only once those events are replayed.
    // None when the owner's events aren't all replayed.
    private static (List<string> Order, Dictionary<string, long> Marks) CheckpointMarks(GroupState s, IReadOnlyDictionary<string, GroupEventResult> results,
        DateTimeOffset now)
    {
        var bySeq = results.Values.Where(r => r.Verdict is not (GroupVerdict.Forged or GroupVerdict.Retired))
            .ToLookup(r => (r.Event.Member, r.Event.Seq));
        var cutoff = (now - CheckpointLeaves).ToUnixTimeSeconds();
        var marks = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var m in results.Values.Select(r => r.Event.Member).Distinct(StringComparer.Ordinal))
        {
            var w = s.Line(m);
            while (bySeq[(m, w + 1)].ToList() is [var r] && r.Verdict is GroupVerdict.Counted or GroupVerdict.Refused &&
                (m == s.Owner || r.Event.Date <= cutoff))
            {
                w++;
            }

            if (w > s.Line(m))
            {
                marks[m] = w;
            }
        }

        // Whether a member's events above its line up to seq are all there,
        // one at each seq, and replayed.
        bool Reaches(string m, long seq)
        {
            for (var q = s.Line(m) + 1; q <= seq; q++)
            {
                if (bySeq[(m, q)].ToList() is not [{ Verdict: GroupVerdict.Counted or GroupVerdict.Refused }])
                {
                    return false;
                }
            }

            return true;
        }

        // Per raised member, the targets its cuts below its mark raise; a
        // target that can't be raised lowers the member's mark below the cut,
        // and caps it there for good (so that this ends).
        var needs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var capped = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var changed = true; changed;)
        {
            changed = false;
            needs.Clear();
            foreach (var m in marks.Keys.Order(StringComparer.Ordinal).ToList())
            {
                for (var q = s.Line(m) + 1; q <= marks[m] && !changed; q++)
                {
                    var ev = bySeq[(m, q)].First().Event;
                    if (!IsCut(ev) || ev.Target == m)
                    {
                        continue;
                    }

                    var target = ev.Target!;
                    var last = ev.LastSeq!.Value;
                    if (last > Math.Max(marks.GetValueOrDefault(target), s.Line(target)))
                    {
                        changed = true;
                        if ((!capped.TryGetValue(target, out var c) || last <= c) && Reaches(target, last))
                        {
                            marks[target] = last;
                        }
                        else
                        {
                            marks[m] = capped[m] = q - 1;
                            if (marks[m] <= s.Line(m))
                            {
                                marks.Remove(m);
                            }
                        }
                    }
                    else if (last > s.Line(target))
                    {
                        (needs.TryGetValue(m, out var l) ? l : needs[m] = []).Add(target);
                    }
                }

                if (changed)
                {
                    break;
                }
            }
        }

        if (s.Highest(s.Owner) > Math.Max(marks.GetValueOrDefault(s.Owner), s.Line(s.Owner)))
        {
            return ([], []);
        }

        var byRank = marks.Keys.OrderByDescending(m => m == s.Owner).ThenByDescending(m => marks[m] - s.Line(m))
            .ThenBy(m => m, StringComparer.Ordinal);
        // Each member after the targets it needs: a first part of the order
        // is a checkpoint whose cuts are all ready.
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string m)
        {
            if (!seen.Add(m))
            {
                return;
            }

            foreach (var t in needs.GetValueOrDefault(m) ?? [])
            {
                Visit(t);
            }

            order.Add(m);
        }

        foreach (var m in byRank)
        {
            Visit(m);
        }

        return (order.Take(CheckpointMembers).ToList(), marks);
    }

    // Whether an event takes away its target's events after its lastSeq,
    // and waits for them: a ban or an admin's removal (groups section 3.5).
    private static bool IsCut(GroupEvent ev) =>
        ev.LastSeq is not null && ev.Target is not null &&
        (ev.Type == GroupEvents.Banned || (ev.Type == GroupEvents.Admin && ev.On == false));

    // Signs this server's checkpoint of a group it owns, keeps it with its
    // state document, drops what it retires, and passes it on: the members
    // ask for the document with group-sync (groups section 3.7).
    // Errors: NotFound, NoRight.
    internal async Task CheckpointAsync(string id, CancellationToken ct)
    {
        if (!_checkpointing.TryAdd(id, true))
        {
            return;
        }

        try
        {
            var to = await GroupPeersAsync(id, "", ct).ConfigureAwait(false);
            StoredEvent? sent = null;
            var effects = new List<Action>();
            await _store.UpdateAsync(async tx =>
            {
                sent = null;
                effects.Clear();
                var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
                var doc = DocOf(g);
                var envs = KeptEvents(g).Select(Envelope).ToList();
                var (s, results) = Compute(id, envs, doc, FrozenOf(g));
                if (s.Owner != g.Me)
                {
                    throw new MsfpException(MsfpError.NoRight);
                }

                var (order, marks) = CheckpointMarks(s, results, Now());
                for (var n = order.Count; n > 0; n -= 10)
                {
                    var wm = order.Take(n).ToDictionary(m => m, m => marks[m], StringComparer.Ordinal);
                    byte[] state;
                    string covered;
                    try
                    {
                        (state, covered) = GroupState.CheckpointDocument(id, envs, doc, wm, s.OwnerSeq + 1);
                    }
                    catch (InvalidOperationException e)
                    {
                        throw new MsfpException(MsfpError.NoRight, e.Message);
                    }

                    var key = Current();
                    var ev = new GroupEvent
                    {
                        Group = id, Type = GroupEvents.Checkpoint, Signer = Base64UrlText.Encode(key.Public()), Member = g.Me,
                        Seq = s.Highest(g.Me) + 1, Date = Math.Max(Now().ToUnixTimeSeconds(), s.LastDate(g.Me)), OwnerSeq = s.OwnerSeq + 1,
                        Watermarks = wm, State = StateDocument.Hash(state), Covered = covered,
                        From = s.SelectedCheckpoint.Length > 0 ? s.SelectedCheckpoint : null,
                    };
                    GroupEnvelope env;
                    string eid;
                    try
                    {
                        (env, eid) = GroupEvents.Sign(key, ev);
                    }
                    catch (ArgumentException)
                    {
                        continue; // over 4,096 bytes: fewer members
                    }

                    var (next, res) = Compute(id, [.. envs, env], state, FrozenOf(g));
                    if (res.GetValueOrDefault(eid) is not { Verdict: GroupVerdict.Counted } || next.SelectedCheckpoint != eid)
                    {
                        throw new MsfpException(MsfpError.NoRight, "the checkpoint doesn't count: " + res.GetValueOrDefault(eid)?.Reason);
                    }

                    sent = new StoredEvent { Event = env.Event, Signature = env.Signature, Received = Now() };
                    g.Events.Add(sent);
                    g.Document = Base64UrlText.Encode(state);
                    KeepStanding(g, res);
                    await GroupsOf(tx).PutGroupAsync(g).ConfigureAwait(false);
                    await AfterEventsAsync(tx, g, next, effects).ConfigureAwait(false);
                    return;
                }
            }, ct).ConfigureAwait(false);
            if (sent is not null)
            {
                PushTo(to, id, [sent], []);
            }

            foreach (var f in effects)
            {
                f();
            }
        }
        finally
        {
            _checkpointing.TryRemove(id, out _);
        }
    }
}
