using System.Text.Json.Nodes;

namespace Msfp.Protocol;

/// <summary>
/// What a group's kept events give (groups section 3.5): members, roles,
/// settings, bans. <see cref="Compute(string, IEnumerable{GroupEnvelope})"/> replays them in one order that
/// doesn't depend on how they arrived, so copies that kept the same events
/// have the same state.
/// </summary>
public sealed partial class GroupState
{
    // At most this many replays while the cuts change (section 3.5, rule 3).
    private const int MaxRounds = 8;

    private readonly Dictionary<string, long> _seq = new(StringComparer.Ordinal); // member -> last replayed seq
    private readonly Dictionary<string, long> _dates = new(StringComparer.Ordinal); // member -> the date of its event at that seq
    private readonly Dictionary<string, long> _banCut = new(StringComparer.Ordinal); // the bans' cuts this replay started with
    private readonly List<(long OwnerSeq, string Target, bool On)> _adminLog = [];
    private readonly Dictionary<string, long> _removedAt = new(StringComparer.Ordinal); // admin -> the last seq that counts
    private readonly Dictionary<string, long> _bannedAt = new(StringComparer.Ordinal);  // banned -> the last seq that counts
    private readonly Dictionary<string, (long Seq, string Key)> _revoked = new(StringComparer.Ordinal); // the key revoked, its last good seq
    private readonly Dictionary<string, List<(long Seq, string Key)>> _keys = new(StringComparer.Ordinal); // keys in force from a seq
    private readonly HashSet<string> _everMember = new(StringComparer.Ordinal); // named by a counted founded or joined
    private readonly Dictionary<string, long> _highest = new(StringComparer.Ordinal); // member -> its highest seq kept, whatever its verdict
    private Dictionary<string, int> _capRank = new(StringComparer.Ordinal); // joined event ID -> its rank in its inviter's UTC day
    private readonly Dictionary<string, string> _outKind = new(StringComparer.Ordinal); // excluded -> "equivocation" or "overflow"
    private readonly Dictionary<string, string> _latestProfile = new(StringComparer.Ordinal); // member -> its latest profile's ID
    private Dictionary<string, long> _lines = new(StringComparer.Ordinal); // member -> its retirement line
    private string _selected = ""; // the selected checkpoint's ID
    private ReplayRules _rules = new(null, new Dictionary<string, long>(StringComparer.Ordinal), 0);

    /// <summary>The group's ID: its founded event's; "" before it.</summary>
    public string Id { get; private set; } = "";

    /// <summary>The group's name.</summary>
    public string Name { get; private set; } = "";

    /// <summary>The settings in force.</summary>
    public GroupSettings Settings { get; private set; } = GroupSettings.Default;

    /// <summary>The owner's member ID.</summary>
    public string Owner { get; private set; } = "";

    /// <summary>The heir's member ID; "" for none.</summary>
    public string Heir { get; private set; } = "";

    private readonly Dictionary<string, GroupMember> _members = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _banned = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _reasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GroupMember> _wasBanned = new(StringComparer.Ordinal);
    private readonly List<string> _excluded = [];

    /// <summary>The members, by member ID.</summary>
    public IReadOnlyDictionary<string, GroupMember> Members => _members;

    /// <summary>The banned, by member ID: the banned event's ID.</summary>
    public IReadOnlyDictionary<string, string> Banned => _banned;

    /// <summary>The bans' reasons, by member ID.</summary>
    public IReadOnlyDictionary<string, string> Reasons => _reasons;

    /// <summary>A banned server as it was a member, for the panels.</summary>
    public IReadOnlyDictionary<string, GroupMember> WasBanned => _wasBanned;

    /// <summary>The members out of the group by a proof: equivocation or overflow (groups section 3.2).</summary>
    public IReadOnlyList<string> Excluded => _excluded;

    /// <summary>Whether the group is dissolved.</summary>
    public bool Dissolved { get; private set; }

    /// <summary>Dissolved with keepPairings.</summary>
    public bool Keep { get; private set; }

    /// <summary>The group's count of owner events.</summary>
    public long OwnerSeq { get; private set; }

    /// <summary>A member's last replayed seq (0 for none).</summary>
    public long Seq(string member) => _seq.GetValueOrDefault(member);

    /// <summary>
    /// The date of a member's event at its last replayed seq: its next event
    /// is dated no earlier (groups section 3.5, dates follow seqs).
    /// </summary>
    public long LastDate(string member) => _dates.GetValueOrDefault(member);

    /// <summary>
    /// The member ID a key is one of the keys of (its member ID, its current
    /// key, or a key a counted rotated moved it to), among the members, the
    /// banned and the excluded; "" for none (groups section 3.3).
    /// </summary>
    public string MemberByKey(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "";
        }

        bool Known(string id) => Members.ContainsKey(id) || Banned.ContainsKey(id) || Excluded.Contains(id);
        if (Known(key))
        {
            return key;
        }

        foreach (var (id, m) in Members)
        {
            if (m.Key == key)
            {
                return id;
            }
        }

        foreach (var (id, m) in WasBanned)
        {
            if (m.Key == key)
            {
                return id;
            }
        }

        foreach (var (id, ks) in _keys)
        {
            if (Known(id) && ks.Exists(f => f.Key == key))
            {
                return id;
            }
        }

        return "";
    }

    /// <summary>
    /// A member's highest seq kept, counted or not: the member signs its
    /// next event with the one after it, never twice the same (section 3.2).
    /// </summary>
    public long Highest(string member) => Math.Max(_highest.GetValueOrDefault(member), Seq(member));

    /// <summary>Every member's last replayed seq, for group-sync.</summary>
    public Dictionary<string, long> Have() => new(_seq, StringComparer.Ordinal);

    /// <summary>Whether a member is the owner or an admin now.</summary>
    public bool IsAdmin(string member) => member == Owner || (Members.TryGetValue(member, out var m) && m.Admin);

    private bool AdminAsOf(string member, long k)
    {
        var on = false;
        foreach (var c in _adminLog)
        {
            if (c.Target == member && c.OwnerSeq <= k)
            {
                on = c.On;
            }
        }

        return on;
    }

    // The member's key in force at seq: its member ID, then each rotation's
    // new key from the seq of its rotated event on (section 3.4).
    private string KeyAt(string member, long seq)
    {
        var k = member;
        foreach (var f in _keys.GetValueOrDefault(member) ?? [])
        {
            if (f.Seq <= seq)
            {
                k = f.Key;
            }
        }

        return k;
    }

    // An event in a replay.
    private sealed class Entry(GroupEvent ev, string id)
    {
        public GroupEvent Event { get; } = ev;

        public string Id { get; } = id;

        public bool Done { get; set; }
    }

    // What bans, removals of admins and revocations take away from a
    // member's events after a seq: applied from the start of a replay, so
    // that the events a cut covers never count, whenever the cutting event
    // comes (section 3.5, rule 3).
    private sealed class Cuts
    {
        public Dictionary<string, long> Banned { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, long> Removed { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, (long Seq, string Key)> Revoked { get; } = new(StringComparer.Ordinal);

        public bool SameAs(Cuts o) => Same(Banned, o.Banned) && Same(Removed, o.Removed) && Same(Revoked, o.Revoked);

        private static bool Same<T>(Dictionary<string, T> a, Dictionary<string, T> b) =>
            a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && EqualityComparer<T>.Default.Equals(v, kv.Value));

        // The counted bans' cuts by the ban's ID, and the bans a counted
        // unbanned lifts, which make none (section 3.5, item 3): Banned
        // once Close runs.
        private readonly Dictionary<string, (string Target, long LastSeq)> _bans = new(StringComparer.Ordinal);
        private readonly HashSet<string> _lifted = new(StringComparer.Ordinal);

        // The cut a counted event makes, after it was replayed on s; with
        // two on one member, the lower lastSeq holds.
        public void Add(GroupEvent ev, string id, GroupState s)
        {
            switch (ev.Type)
            {
                case GroupEvents.Banned:
                    _bans[id] = (ev.Target!, ev.LastSeq!.Value);
                    break;
                case GroupEvents.Unbanned when ev.Ban is { } ban:
                    _lifted.Add(ban);
                    break;
                case GroupEvents.Admin when ev.On == false && ev.LastSeq is { } last:
                    Lower(Removed, ev.Target!, last);
                    break;
                case GroupEvents.Revoked:
                    Revoked[ev.Member] = s._revoked[ev.Member];
                    break;
            }
        }

        // The bans' cuts, but those of the bans lifted.
        public void Close()
        {
            foreach (var (id, b) in _bans)
            {
                if (!_lifted.Contains(id))
                {
                    Lower(Banned, b.Target, b.LastSeq);
                }
            }
        }

        private static void Lower(Dictionary<string, long> d, string member, long seq)
        {
            if (!d.TryGetValue(member, out var old) || seq < old)
            {
                d[member] = seq;
            }
        }
    }

    /// <summary>
    /// The state a set of kept events gives (groups section 3.5), the same
    /// whatever order they arrived in, with each event's verdict by its ID.
    /// group is the group's ID (its founded event's). Envelopes that don't
    /// read, or are another group's, are left out (<see cref="GroupEvents.Check"/>
    /// says why).
    /// </summary>
    /// <remarks>
    /// The events are replayed in one order: at each step, the ready event
    /// with the lowest ID whose rules hold counts; when none's hold, the
    /// ready one with the lowest ID is replayed without counting. An event
    /// is ready once its member's earlier events, the owner event it follows
    /// or names, its member's joined and, for a ban or an admin's removal,
    /// its target's events up to its lastSeq have been replayed. Bans,
    /// removals of admins and revocations take away events of their target
    /// after a seq whenever they come: the replay starts again with them
    /// applied from the start, until they no longer change.
    /// </remarks>
    public static (GroupState State, IReadOnlyDictionary<string, GroupEventResult> Results) Compute(string group, IEnumerable<GroupEnvelope> envelopes) =>
        Compute(group, envelopes, null);

    // The events of a group, read, once each, sorted by ID.
    private static List<Entry> ReadEntries(string group, IEnumerable<GroupEnvelope> envelopes)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(envelopes);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var events = new List<Entry>();
        foreach (var e in envelopes)
        {
            if (GroupEvents.Read(e) is not var (ev, _, id) || (ev.Type == GroupEvents.Founded ? id != group : ev.Group != group) || !seen.Add(id))
            {
                continue;
            }

            events.Add(new Entry(ev, id));
        }

        events.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return events;
    }

    // The daily cap: each inviter's joined events of a UTC day, in date
    // then ID order, among those kept (section 3.5); the ID order is the
    // list's, and OrderBy is stable.
    private static Dictionary<string, int> CapRanks(List<Entry> events)
    {
        var capRank = new Dictionary<string, int>(StringComparer.Ordinal);
        var days = events.Where(k => k.Event.Type == GroupEvents.Joined)
            .GroupBy(k => k.Event.Member + " " + GroupEvents.Day(k.Event.Date), StringComparer.Ordinal);
        foreach (var day in days)
        {
            var rank = 0;
            foreach (var k in day.OrderBy(k => k.Event.Date))
            {
                capRank[k.Id] = rank++;
            }
        }

        return capRank;
    }

    // Each member's keys among the events (section 3.2, item 4): its member
    // ID, and the new key of each of its rotated events whose statement
    // verifies under a key already its own. Worked out before any replay
    // and whatever their order: no event that claims another member can
    // extend it.
    private static Dictionary<string, HashSet<string>> MemberKeys(List<Entry> events)
    {
        var keys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var k in events)
        {
            if (!keys.ContainsKey(k.Event.Member))
            {
                keys[k.Event.Member] = new HashSet<string>(StringComparer.Ordinal) { k.Event.Member };
            }
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var k in events)
            {
                var ev = k.Event;
                if (ev.Type != GroupEvents.Rotated || keys[ev.Member].Contains(ev.Signer) || ev.Statement is not { } st)
                {
                    continue;
                }

                if (Text(st, "newKey") == ev.Signer && Text(st, "oldKey") is { } oldKey && keys[ev.Member].Contains(oldKey) && VerifiedRotation(st) is not null)
                {
                    keys[ev.Member].Add(ev.Signer);
                    changed = true;
                }
            }
        }

        return keys;
    }

    // Replays the events once, with the cuts applied from the start, and
    // gives the cuts its counted events make.
    private static (GroupState State, Dictionary<string, GroupEventResult> Results, Cuts Next) Replay(List<Entry> events, Cuts cuts, Dictionary<string, int> capRank, ReplayRules rules)
    {
        var s = new GroupState { _capRank = capRank, _rules = rules };
        if (rules.Base is { } b)
        {
            s.Restore(b);
        }

        foreach (var (m, seq) in cuts.Banned)
        {
            s._bannedAt[m] = seq;
        }

        foreach (var (m, seq) in s._bannedAt)
        {
            s._banCut[m] = seq;
        }

        foreach (var (m, seq) in cuts.Removed)
        {
            s._removedAt[m] = seq;
        }

        foreach (var (m, r) in cuts.Revoked)
        {
            s._revoked[m] = r;
        }

        var next = new Cuts();
        var bySeq = events.ToLookup(k => (k.Event.Member, k.Event.Seq));
        foreach (var k in events)
        {
            k.Done = false;
        }

        var results = new Dictionary<string, GroupEventResult>(StringComparer.Ordinal);
        // The events are in ID order, and each round replays the lowest ready
        // one. One that waits for founded, for its member's previous seq or
        // for its member's joined is set aside until that is replayed: nothing
        // else makes it ready, and nothing before those checks in Step can
        // change meanwhile. The others still waiting are tried again each
        // round. Before, each round tried every event again from the first, a
        // cost in the square of the list.
        var tried = Enumerable.Range(0, events.Count).ToList(); // again each round, in order
        var woken = new PriorityQueue<int, int>(); // set aside, now ready to try
        var forFounded = new List<int>();
        var forSeq = new Dictionary<(string, long), List<int>>();
        var forJoined = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var final = false; ;)
        {
            var progressed = false;
            var again = new List<int>();
            var j = 0;
            while (j < tried.Count || woken.Count > 0)
            {
                int i;
                if (woken.TryPeek(out var w0, out _) && (j == tried.Count || w0 < tried[j]))
                {
                    i = woken.Dequeue();
                }
                else
                {
                    i = tried[j++];
                }

                var k = events[i];
                var before = s.Seq(k.Event.Member);
                if (s.Step(k, bySeq, final) is not { } r)
                {
                    switch (s._wait)
                    {
                        case Wait.Founded:
                            forFounded.Add(i);
                            break;
                        case Wait.Seq:
                            Add(forSeq, (k.Event.Member, k.Event.Seq), i);
                            break;
                        case Wait.Joined:
                            Add(forJoined, k.Event.Member, i);
                            break;
                        default:
                            again.Add(i);
                            break;
                    }

                    continue;
                }

                final = false;
                k.Done = progressed = true;
                results[k.Id] = new GroupEventResult(k.Event, r.Verdict, r.Reason);
                if (r.Verdict == GroupVerdict.Counted)
                {
                    next.Add(k.Event, k.Id, s);
                }

                // What this replay makes ready.
                if (s.Id.Length > 0)
                {
                    forFounded.ForEach(x => woken.Enqueue(x, x));
                    forFounded.Clear();
                }

                for (var q = before + 2; q <= s.Seq(k.Event.Member) + 1; q++)
                {
                    if (forSeq.Remove((k.Event.Member, q), out var l))
                    {
                        l.ForEach(x => woken.Enqueue(x, x));
                    }
                }

                foreach (var m in new[] { k.Event.Member, k.Event.NewMember })
                {
                    if (m is not null && s._everMember.Contains(m) && forJoined.Remove(m, out var l))
                    {
                        l.ForEach(x => woken.Enqueue(x, x));
                    }
                }

                break; // again from the lowest ID
            }

            tried = [.. again, .. tried.Skip(j)];
            if (!progressed)
            {
                if (final)
                {
                    break;
                }

                // No ready event can count: the lowest ready one is refused.
                final = true;
            }
        }

        next.Close();
        foreach (var k in events)
        {
            if (!k.Done)
            {
                results[k.Id] = new GroupEventResult(k.Event, GroupVerdict.Pending, "waiting for events it needs");
            }

            if (results[k.Id].Verdict != GroupVerdict.Forged && k.Event.Seq > s._highest.GetValueOrDefault(k.Event.Member))
            {
                s._highest[k.Event.Member] = k.Event.Seq;
            }
        }

        return (s, results, next);
    }

    // Whether an event is its member's: signed with the member's key in
    // force at its seq, or, for rotated, a statement from that key to the
    // signer that verifies (section 3.2).
    private bool SignedByMember(GroupEvent ev)
    {
        var cur = KeyAt(ev.Member, ev.Seq);
        if (ev.Type != GroupEvents.Rotated)
        {
            return ev.Signer == cur;
        }

        return ev.Statement is { } st && Text(st, "oldKey") == cur && Text(st, "newKey") == ev.Signer && VerifiedRotation(st) is not null;
    }

    private static void Add<TKey>(Dictionary<TKey, List<int>> d, TKey key, int i)
        where TKey : notnull
    {
        if (!d.TryGetValue(key, out var l))
        {
            d[key] = l = [];
        }

        l.Add(i);
    }

    // What the last Step that gave null waited for, when Replay sets the
    // event aside for it: founded, its member's event at its seq - 1, or its
    // member's joined.
    private enum Wait
    {
        None,
        Founded,
        Seq,
        Joined,
    }

    private Wait _wait;

    // Replays one event: null when it isn't replayed at this turn, because
    // it isn't ready, or its rules don't hold now while other events may
    // count (with final, it is refused instead).
    private (GroupVerdict Verdict, string Reason)? Step(Entry k, ILookup<(string, long), Entry> bySeq, bool final)
    {
        var (ev, id) = (k.Event, k.Id);
        _wait = Wait.None;
        if (ev.Type == GroupEvents.Founded)
        {
            if (Id.Length > 0)
            {
                return (GroupVerdict.Refused, "a second founded event");
            }

            if (ev.Seq != 1 || ev.Member != ev.Signer || ev.OwnerSeq != 1 || !string.IsNullOrEmpty(ev.Group))
            {
                return (GroupVerdict.Forged, "founded: seq 1, ownerSeq 1, by the founder's own key");
            }

            Id = id;
            Owner = ev.Member;
            OwnerSeq = 1;
            Name = Music.CleanText(ev.Name ?? "", PairingCode.MaxGroupName);
            ApplySettings(ev.Settings);
            _members[ev.Member] = new GroupMember { Id = ev.Member, Key = ev.Member, Joined = ev.Date, JoinedId = id };
            _everMember.Add(ev.Member);
            KeepEvent(ev);
            return (GroupVerdict.Counted, "");
        }

        if (Id.Length == 0 || ev.Seq > Seq(ev.Member) + 1)
        {
            _wait = Id.Length == 0 ? Wait.Founded : Wait.Seq;
            return null; // pending: the founded event, or the member's earlier events
        }

        if (!SignedByMember(ev))
        {
            return (GroupVerdict.Forged, "not signed by its member's key in force at its seq");
        }

        if (ev.Seq <= Seq(ev.Member))
        {
            // Its seq was replayed: another payload of the member's with
            // that seq, met below.
            return (GroupVerdict.Refused, "equivocation: two events with one seq");
        }

        if (!_everMember.Contains(ev.Member))
        {
            _wait = Wait.Joined;
            return null; // pending: its joined hasn't counted yet
        }

        if (ev.Type == GroupEvents.Checkpoint && id == _selected)
        {
            // The checkpoint the replay starts from: it changes nothing.
            KeepEvent(ev);
            return (GroupVerdict.Counted, "");
        }

        (GroupVerdict, string)? Refuse(string why)
        {
            KeepEvent(ev);
            // An owner event replayed without counting takes its ownerSeq
            // all the same, as any replayed event its seq (section 3.5): the
            // owner's next one is ready after it.
            if (ev.Member == Owner && IsOwnerEvent(ev.Type) && ev.OwnerSeq is { } os && os == OwnerSeq + 1)
            {
                OwnerSeq = os;
            }

            return (GroupVerdict.Refused, why);
        }

        // What may hold later: the event waits while others can count.
        (GroupVerdict, string)? Fail(string why) => final ? Refuse(why) : null;

        // Equivocation (section 3.2): another payload of the member's own
        // with this seq: neither counts, the member is excluded.
        foreach (var other in bySeq[(ev.Member, ev.Seq)])
        {
            if (other.Id != id && SignedByMember(other.Event))
            {
                Exclude(ev.Member, "equivocation");
                return Refuse("equivocation: two events with one seq");
            }
        }

        // Overflow (section 3.2): from the proof's day on, none of the
        // member's events counts, and it is out as if banned.
        if (_rules.Overflow.TryGetValue(ev.Member, out var day) && ev.Date >= day)
        {
            Exclude(ev.Member, "overflow");
            return Refuse("overflow: more events in a day than a member signs");
        }

        if (Dissolved)
        {
            return Refuse("the group is dissolved");
        }

        if (Excluded.Contains(ev.Member))
        {
            return Refuse("its member was excluded");
        }

        if (!Members.ContainsKey(ev.Member) && ev.Type != GroupEvents.Left)
        {
            return Fail("its signer isn't a member");
        }

        if (_removedAt.TryGetValue(ev.Member, out var removed) && ev.Seq > removed && ev.Type is GroupEvents.Joined or GroupEvents.Banned)
        {
            return Refuse("signed after its signer's role was removed");
        }

        if (_bannedAt.TryGetValue(ev.Member, out var banned) && ev.Seq > banned)
        {
            return Refuse("signed after its signer was banned");
        }

        // A revoked event is exempt from its own key's cut: it is how the
        // member says the key is gone.
        if (_revoked.TryGetValue(ev.Member, out var r) && ev.Signer == r.Key && ev.Seq > r.Seq && ev.Type != GroupEvents.Revoked)
        {
            return Refuse("signed with a revoked key after its last good event");
        }

        var owner = ev.Member == Owner;
        var ownerEvent = owner && IsOwnerEvent(ev.Type);
        if (ownerEvent)
        {
            var ownerSeq = ev.OwnerSeq ?? 0;
            if (ownerSeq > OwnerSeq + 1)
            {
                return null; // pending: the owner event before it
            }

            if (ownerSeq != OwnerSeq + 1)
            {
                return Refuse("an owner event whose ownerSeq was taken");
            }

            if (_rules.Frozen > 0 && ownerSeq >= _rules.Frozen && ev.Type != GroupEvents.Checkpoint)
            {
                return Refuse("the owner is frozen: a proof against its checkpoints");
            }
        }

        var asOf = ev.AsOf ?? 0;
        if (!owner && asOf > OwnerSeq)
        {
            return null; // pending: the owner event its asOf names
        }

        // A ban and the removal of an admin wait for their target's events
        // up to their lastSeq: those count (section 3.5).
        if ((ev.Type == GroupEvents.Banned || (ev.Type == GroupEvents.Admin && ev.On == false)) && ev.LastSeq is { } upTo && Seq(ev.Target ?? "") < upTo)
        {
            return null;
        }

        // Dates follow seqs (section 3.5): an event dated before its member's
        // event at seq - 1 never counts.
        if (ev.Date < _dates.GetValueOrDefault(ev.Member))
        {
            return Refuse("dated before its member's previous event");
        }

        var admin = !owner && asOf > 0 && asOf <= OwnerSeq && AdminAsOf(ev.Member, asOf);
        if (ApplyType(ev, id, owner, admin) is { } why)
        {
            return Fail(why);
        }

        if (ownerEvent)
        {
            OwnerSeq = ev.OwnerSeq!.Value;
        }

        KeepEvent(ev);
        return (GroupVerdict.Counted, "");
    }

    /// <summary>Whether an event of the owner's of this type is an owner event: one with an ownerSeq.</summary>
    public static bool IsOwnerEventType(string type) => IsOwnerEvent(type);

    private static bool IsOwnerEvent(string type) =>
        type is not (GroupEvents.Profile or GroupEvents.Rotated or GroupEvents.Revoked or GroupEvents.Left);

    private void KeepEvent(GroupEvent ev)
    {
        _seq[ev.Member] = ev.Seq;
        _dates[ev.Member] = ev.Date;
    }

    private void Remove(string member)
    {
        _members.Remove(member);
        if (Heir == member)
        {
            Heir = "";
        }
    }

    // Each setting in its range replaces the one in force; one out of it
    // is ignored.
    private void ApplySettings(GroupSettings? s)
    {
        if (s is null)
        {
            return;
        }

        Settings = new GroupSettings(s.WaitDays is >= 0 and <= 30 ? s.WaitDays : Settings.WaitDays,
            s.CapPerDay is >= 1 and <= 100 ? s.CapPerDay : Settings.CapPerDay);
    }

    // The type's rules (section 3.3) on the state so far; null when they
    // hold (and the state changed), why not otherwise.
    private string? ApplyType(GroupEvent ev, string id, bool owner, bool admin)
    {
        bool Member(string? m) => m is not null && Members.ContainsKey(m);
        switch (ev.Type)
        {
            case GroupEvents.Checkpoint:
                // It changes nothing, and takes its ownerSeq (section 3.7).
                return owner ? null : "checkpoints are the owner's";

            case GroupEvents.Profile:
            {
                _latestProfile[ev.Member] = id;
                var m = Members[ev.Member];
                m.Name = Music.CleanText(ev.Name ?? "", PairingCode.MaxGroupName);
                if (Base64UrlText.Decode(ev.EncryptionKey, 32) is { } k)
                {
                    m.EncryptionKey = k;
                }

                if (Base64UrlText.Decode(ev.NextCommitment, 32) is { } c)
                {
                    m.NextCommitment = c;
                }

                return null;
            }

            case GroupEvents.Joined:
            {
                if (!owner && !admin)
                {
                    return "joined by a member without the right to invite";
                }

                if (Base64UrlText.Decode(ev.NewMember, 32) is not { } k || !Ed25519Strict.ValidKey(k))
                {
                    return "newMember isn't a key";
                }

                // Under any of its keys (section 3.3): a banned member that
                // rotated isn't let back in by its new key, nor a member
                // named twice.
                var who = MemberByKey(ev.NewMember!);
                if (who.Length == 0)
                {
                    who = ev.NewMember!;
                }

                if (Banned.ContainsKey(who) || Excluded.Contains(who))
                {
                    return "the newcomer is banned, or excluded";
                }

                if (Member(who))
                {
                    return "the newcomer is a member already";
                }

                // The inviter's joined events of a UTC day beyond the cap,
                // by date then ID, don't count (section 3.5).
                if (_capRank.GetValueOrDefault(id) >= Settings.CapPerDay)
                {
                    return "over the inviter's daily cap";
                }

                _everMember.Add(ev.NewMember!);
                _members[ev.NewMember!] = new GroupMember
                {
                    Id = ev.NewMember!, Key = ev.NewMember!, Name = Music.CleanText(ev.Name ?? "", PairingCode.MaxGroupName),
                    InvitedBy = ev.Member, Joined = ev.Date, JoinedId = id,
                };
                // A member that left and comes back keeps counting from its seq.
                _removedAt.Remove(ev.NewMember!);
                return null;
            }

            case GroupEvents.Admin:
            {
                if (!owner)
                {
                    return "admin events are the owner's";
                }

                if (!Member(ev.Target) || ev.On is not { } on)
                {
                    return "the target isn't a member";
                }

                _adminLog.Add((ev.OwnerSeq ?? 0, ev.Target!, on));
                var m = Members[ev.Target!];
                m.Admin = on;
                if (on)
                {
                    m.AdminAt = ev.OwnerSeq ?? 0;
                    _removedAt.Remove(ev.Target!);
                }
                else if (ev.LastSeq is { } lastSeq)
                {
                    _removedAt[ev.Target!] = lastSeq;
                }

                return null;
            }

            case GroupEvents.Heir:
                if (!owner)
                {
                    return "heir events are the owner's";
                }

                if (!string.IsNullOrEmpty(ev.Target) && !Member(ev.Target))
                {
                    return "the target isn't a member";
                }

                Heir = ev.Target ?? "";
                return null;

            case GroupEvents.Owner:
                if (!owner)
                {
                    return "owner events are the owner's";
                }

                if (!Member(ev.Target))
                {
                    return "the target isn't a member";
                }

                Owner = ev.Target!;
                if (Heir == ev.Target)
                {
                    Heir = "";
                }

                return null;

            case GroupEvents.Settings:
            {
                if (!owner)
                {
                    return "settings are the owner's";
                }

                if (Music.CleanText(ev.Name ?? "", PairingCode.MaxGroupName) is { Length: > 0 } n)
                {
                    Name = n;
                }

                ApplySettings(ev.Settings);
                return null;
            }

            case GroupEvents.Banned:
            {
                if (!owner && !admin)
                {
                    return "banned by a member without the right to ban";
                }

                if (ev.Target == Owner)
                {
                    return "the owner can't be banned";
                }

                if (!owner && ev.Target is not null && (AdminAsOf(ev.Target, ev.AsOf ?? 0) || (Members.TryGetValue(ev.Target, out var t) && t.Admin)))
                {
                    return "an admin can't ban an admin";
                }

                if (!Member(ev.Target) || ev.LastSeq is not { } lastSeq)
                {
                    return "the target isn't a member";
                }

                if ((ev.Reason ?? "").EnumerateRunes().Count() > GroupEvents.MaxReason)
                {
                    return "a reason over 280 code points";
                }

                _banned[ev.Target!] = id;
                _reasons[ev.Target!] = Music.CleanText(ev.Reason ?? "", GroupEvents.MaxReason);
                _bannedAt[ev.Target!] = lastSeq;
                _wasBanned[ev.Target!] = Members[ev.Target!] with { };
                Remove(ev.Target!);
                return null;
            }

            case GroupEvents.Unbanned:
                if (!owner)
                {
                    return "unbanned is the owner's";
                }

                foreach (var (m, ban) in Banned)
                {
                    if (ban == ev.Ban)
                    {
                        _banned.Remove(m);
                        _reasons.Remove(m);
                        _wasBanned.Remove(m);
                        // Its cut is lifted too (section 3.5): the member's
                        // later events count once a joined names it again.
                        if (_banCut.TryGetValue(m, out var cut))
                        {
                            _bannedAt[m] = cut;
                        }
                        else
                        {
                            _bannedAt.Remove(m);
                        }

                        return null;
                    }
                }

                return "no such ban";

            case GroupEvents.Left:
                if (owner)
                {
                    return "the owner gives the group away before leaving";
                }

                if (!Member(ev.Member))
                {
                    return "not a member";
                }

                Remove(ev.Member);
                return null;

            case GroupEvents.Dissolved:
                if (!owner)
                {
                    return "dissolved is the owner's";
                }

                Dissolved = true;
                Keep = ev.KeepPairings == true;
                return null;

            case GroupEvents.Rotated:
                return ApplyRotated(ev);

            case GroupEvents.Revoked:
                return ApplyRevoked(ev);

            default:
                // A type of a later version: kept and passed on, changing nothing.
                return null;
        }
    }

    private static string? Text(JsonObject o, string name)
    {
        try
        {
            return o.GetString(name);
        }
        catch (ProtocolException)
        {
            return null;
        }
    }

    private static long? Integer(JsonObject o, string name)
    {
        try
        {
            return o.GetInteger(name);
        }
        catch (ProtocolException)
        {
            return null;
        }
    }

    // rotated (section 3.3): the statement verifies as MSFP core section 12.2
    // says, from the member's current key to the signer; when its profile
    // holds a commitment, the new key matches it.
    private string? ApplyRotated(GroupEvent ev)
    {
        if (ev.Statement is not { } st)
        {
            return "not a rotation statement";
        }

        var cur = KeyAt(ev.Member, ev.Seq);
        var oldText = Text(st, "oldKey");
        var newText = Text(st, "newKey");
        if (oldText != cur || newText != ev.Signer)
        {
            return "the rotation isn't from the member's key to the signer";
        }

        if (VerifiedRotation(st) is not var (nu, commitment))
        {
            return "the rotation statement doesn't verify";
        }

        if (Members.TryGetValue(ev.Member, out var m) && m.NextCommitment is not null)
        {
            if (!Keys.Commitment(nu).AsSpan().SequenceEqual(m.NextCommitment))
            {
                return "the new key isn't the committed one";
            }

            m.NextCommitment = commitment;
        }

        if (!_keys.TryGetValue(ev.Member, out var list))
        {
            _keys[ev.Member] = list = [];
        }

        list.Add((ev.Seq, newText!));
        if (m is not null)
        {
            m.Key = newText;
        }

        return null;
    }

    // A rotation statement that verifies as MSFP core section 12.2 says: its new
    // key and next commitment; null when it doesn't.
    private static (byte[] NewKey, byte[]? Commitment)? VerifiedRotation(JsonObject st)
    {
        var old = Base64UrlText.Decode(Text(st, "oldKey"), 32);
        var nu = Base64UrlText.Decode(Text(st, "newKey"), 32);
        var commitmentText = Text(st, "nextCommitment");
        var commitment = string.IsNullOrEmpty(commitmentText) ? null : Base64UrlText.Decode(commitmentText, 32);
        var os = Base64UrlText.Decode(Text(st, "oldSignature"), 64);
        var ns = Base64UrlText.Decode(Text(st, "newSignature"), 64);
        if (old is null || nu is null || os is null || ns is null || Integer(st, "date") is not { } date || !Ed25519Strict.ValidKey(nu))
        {
            return null;
        }

        var msg = Rotations.RotationStatement(old, nu, commitment, date);
        return Ed25519Strict.Verify(old, msg, os) && Ed25519Strict.Verify(nu, msg, ns) ? (nu, commitment) : null;
    }

    // revoked (section 3.3): the statement verifies as MSFP core section 12.6
    // says, and its key is one of the member's; the member's events signed
    // with the revoked key after lastSeq don't count. With two, the lower
    // lastSeq holds.
    private string? ApplyRevoked(GroupEvent ev)
    {
        if (ev.Statement is not { } st || ev.LastSeq is not { } lastSeq)
        {
            return "not a revocation statement";
        }

        var keyText = Text(st, "key");
        var k = Base64UrlText.Decode(keyText, 32);
        var sig = Base64UrlText.Decode(Text(st, "signature"), 64);
        if (k is null || sig is null || Integer(st, "date") is not { } date || !Ed25519Strict.Verify(k, Rotations.RevocationStatement(k, date), sig))
        {
            return "the revocation statement doesn't verify";
        }

        // Only one of the member's own keys: the one it joined with, or
        // one it rotated to.
        if (keyText != ev.Member && !(_keys.GetValueOrDefault(ev.Member) ?? []).Exists(f => f.Key == keyText))
        {
            return "the revoked key isn't one of the member's keys";
        }

        if (!_revoked.TryGetValue(ev.Member, out var r) || lastSeq < r.Seq)
        {
            _revoked[ev.Member] = (lastSeq, keyText!);
        }

        return null;
    }

    /// <summary>
    /// Who an owner stepping down names (groups section 3.3): its heir if
    /// still a member, else the oldest admin (named at the lowest ownerSeq),
    /// else the oldest member (the lowest joined date, then the lowest event
    /// ID); "" when the owner is alone.
    /// </summary>
    public string Successor()
    {
        if (Heir.Length > 0 && Members.ContainsKey(Heir))
        {
            return Heir;
        }

        var others = Members.Values.Where(m => m.Id != Owner).ToList();
        var admin = others.Where(m => m.Admin).OrderBy(m => m.AdminAt).ThenBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
        if (admin is not null)
        {
            return admin.Id;
        }

        return others.OrderBy(m => m.Joined).ThenBy(m => m.JoinedId, StringComparer.Ordinal).FirstOrDefault()?.Id ?? "";
    }
}
