using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Msfp.Protocol;

namespace Msfp;

// What a copy of a group keeps at most (MSFP groups sections 3.2 and 5),
// so that no member makes every copy grow without bound, and the state
// each group's events give, kept while they are the same.
public sealed partial class MsfpEngine
{
    // The caps on the events kept (groups section 3.2).
    private const int MaxMemberEventsPerDay = 100;
    private const int MaxMemberProfilesPerDay = 10;
    private const int MaxMemberEvents = 10_000;
    private const int MaxMemberPending = 100;
    private const int MaxGroupPending = 1_000;
    private const int MaxGroupEvents = 100_000;

    // The handled and used mail remembered at most, each.
    private const int MaxMailMarks = 1_000;

    // The state each group's events last gave, keyed by those events, and
    // its members' current keys: whether a key is a member's is a lookup
    // (groups section 8), never a replay. Under its own lock.
    private readonly Dictionary<string, GroupComputed> _groupStates = new(StringComparer.Ordinal);
    private bool _groupStatesBuilt;

    // The states this engine computed (not taken from what was kept), for
    // the tests: per engine, so tests running at once don't count each other's.
    private long _computes;

    internal long ComputesForTest => Interlocked.Read(ref _computes);

    private sealed record GroupComputed(byte[] Key, GroupState State, IReadOnlyDictionary<string, GroupEventResult> Results, HashSet<string> Keys);

    // A set of envelopes' identity, whatever their order.
    private static byte[] EventsKey(IEnumerable<GroupEnvelope> envs)
    {
        var sums = envs.Select(e => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(e.Event + "." + e.Signature))))
            .Order(StringComparer.Ordinal);
        return SHA256.HashData(Encoding.ASCII.GetBytes(string.Join("", sums)));
    }

    // GroupState.Compute for a group's envelopes, kept while they are the
    // same. The state and results are shared: only read.
    private (GroupState State, IReadOnlyDictionary<string, GroupEventResult> Results) Compute(string id, IEnumerable<GroupEnvelope> envelopes, byte[]? doc,
        long frozen)
    {
        var envs = envelopes.ToList();
        var key = EventsKey(envs);
        if (doc is not null)
        {
            key = SHA256.HashData([.. key, .. doc]);
        }

        if (frozen > 0)
        {
            key = SHA256.HashData([.. key, .. Encoding.ASCII.GetBytes(frozen.ToString(CultureInfo.InvariantCulture))]);
        }

        GroupComputed? c;
        lock (_groupStates)
        {
            _groupStates.TryGetValue(id, out c);
        }

        if (c is null || !c.Key.AsSpan().SequenceEqual(key))
        {
            Interlocked.Increment(ref _computes);
            var (s, results) = GroupState.ComputeFrozen(id, envs, doc, frozen);
            c = new GroupComputed(key, s, results, s.Members.Values.Select(m => m.Key).ToHashSet(StringComparer.Ordinal));
            lock (_groupStates)
            {
                _groupStates[id] = c;
            }
        }

        return (c.State, c.Results);
    }

    // The state a group's kept events give (groups section 3.5), whatever
    // order they came in: computed once while they are the same.
    private GroupState StateOf(GroupRecord g) => Compute(g.Id, KeptEvents(g).Select(Envelope), DocOf(g), FrozenOf(g)).State;

    // A group's selected checkpoint's state document; null for none.
    private static byte[]? DocOf(GroupRecord g) => string.IsNullOrEmpty(g.Document) ? null : Base64UrlText.Decode(g.Document);

    // Drops the retired events a copy doesn't keep (groups section 3.7,
    // "What a copy keeps").
    private static void KeepStanding(GroupRecord g, IReadOnlyDictionary<string, GroupEventResult> results)
    {
        bool Drop(StoredEvent e) => results.GetValueOrDefault(StoredId(e)) is { Verdict: GroupVerdict.Retired, Standing: false };
        g.Events.RemoveAll(Drop);
        g.Held?.RemoveAll(Drop);
    }

    // Drops what was kept of a group's state: it is no longer this server's.
    private void ForgetState(string id)
    {
        lock (_groupStates)
        {
            _groupStates.Remove(id);
        }
    }

    // Whether key is the current key of a member of one of this server's
    // groups, as their states last computed say (groups section 8: who is
    // heard on group-pair). The first call computes every stored group's
    // state once.
    private async ValueTask<bool> MemberKeyAsync(string key, CancellationToken ct)
    {
        bool built;
        lock (_groupStates)
        {
            built = _groupStatesBuilt;
        }

        if (!built)
        {
            await _store.ReadAsync(async tx =>
            {
                if (tx is IGroupsTx gt)
                {
                    foreach (var g in await gt.GroupsAsync().ConfigureAwait(false))
                    {
                        StateOf(g);
                    }
                }
            }, ct).ConfigureAwait(false);
            lock (_groupStates)
            {
                _groupStatesBuilt = true;
            }
        }

        lock (_groupStates)
        {
            return _groupStates.Values.Any(c => c.Keys.Contains(key));
        }
    }

    internal ValueTask<bool> GroupMemberKeyForTestAsync(byte[] key, CancellationToken ct = default) =>
        MemberKeyAsync(Base64UrlText.Encode(key), ct);

    // What the caps read of an event.
    private readonly record struct EventHead(string Member, string Type, long Seq, long Date)
    {
        // Its member and UTC day.
        public string Day => Member + " " + Math.Floor(Date / 86400.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static EventHead HeadOf(StoredEvent e)
    {
        try
        {
            var o = StrictJson.ParseObject(Base64UrlText.Decode(e.Event) ?? [], nulls: true);
            return new EventHead(o.GetString("member") ?? "", o.GetString("type") ?? "", o.GetInteger("seq") ?? 0, o.GetInteger("date") ?? 0);
        }
        catch (ProtocolException)
        {
            return new EventHead("", "", 0, 0);
        }
    }

    // A group's kept events counted for the caps of groups section 3.2.
    private sealed class EventCounts
    {
        private readonly Dictionary<string, int> _day = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _profiles = new(StringComparer.Ordinal);
        private readonly GroupState _s;
        private int _all; // above the line, the owner events left out

        public EventCounts(IEnumerable<StoredEvent> kept, GroupState s)
        {
            _s = s;
            foreach (var e in kept)
            {
                Add(HeadOf(e));
            }
        }

        private bool Owners(EventHead h) => h.Member == _s.Owner && GroupState.IsOwnerEventType(h.Type);

        public void Add(EventHead h)
        {
            if (h.Seq > _s.Line(h.Member) && !Owners(h))
            {
                _all++;
            }

            if (h.Type is not (GroupEvents.Checkpoint or GroupEvents.Left))
            {
                _day[h.Day] = _day.GetValueOrDefault(h.Day) + 1;
                if (h.Type == GroupEvents.Profile)
                {
                    _profiles[h.Day] = _profiles.GetValueOrDefault(h.Day) + 1;
                }
            }
        }

        // Whether one more event fits the caps: a member's seq at most
        // 10,000 above its line; the group's events above the line, owner
        // events left out; and of a member's day, one more than it may sign,
        // which keeps the proof of its overflow (groups section 3.2).
        // Checkpoints, and a member's lowest left not replayed (exempt),
        // count toward no cap.
        public bool Room(EventHead h, bool exempt) =>
            h.Type == GroupEvents.Checkpoint || exempt ||
            (h.Seq - _s.Line(h.Member) <= MaxMemberEvents && (_all < MaxGroupEvents || Owners(h)) &&
                (h.Type == GroupEvents.Left || (_day.GetValueOrDefault(h.Day) <= MaxMemberEventsPerDay &&
                    (h.Type != GroupEvents.Profile || _profiles.GetValueOrDefault(h.Day) <= MaxMemberProfilesPerDay))));
    }

    // Events by member ID, then seq: the order the caps take a batch in,
    // and group-sync's answer (groups sections 3.2 and 8.1).
    private static int ByMemberSeq(EventHead a, EventHead b)
    {
        var c = string.CompareOrdinal(a.Member, b.Member);
        return c != 0 ? c : a.Seq.CompareTo(b.Seq);
    }

    // ---- mail (groups section 5) --------------------------------------------

    // Who a stored mail is from and to.
    private static (string From, string To) MailHead(StoredMail sm) =>
        GroupEvents.PeekMail(Envelope(sm)) is { } h ? (h.From, h.To) : ("", "");

    // The mail kept per sender.
    private static Dictionary<string, int> MailSenders(IEnumerable<StoredMail> mail)
    {
        var output = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in mail)
        {
            var from = MailHead(m).From;
            output[from] = output.GetValueOrDefault(from) + 1;
        }

        return output;
    }

    // How many mails one sender may have kept: twice the group's members
    // (groups section 5).
    private static int MaxMailFrom(GroupState s) => 2 * s.Members.Count;

    // Drops the mail no longer carried: expired, or from or to a server no
    // longer a member; then, past 1,000, the soonest to expire of the
    // sender that has the most, so that no sender pushes the others' out.
    // Forgets what was sent, handled or used once expired (groups sections 5
    // and 8.3).
    private static void TidyMail(GroupRecord g, GroupState s, DateTimeOffset now)
    {
        var unix = now.ToUnixTimeSeconds();
        if (g.Mail is { } mail)
        {
            mail.RemoveAll(m => MailHead(m) is var (from, to) && (m.Expires < unix || !s.Members.ContainsKey(from) || !s.Members.ContainsKey(to)));
            if (mail.Count > MaxKeptMail)
            {
                var senders = MailSenders(mail);
                mail = [.. mail.OrderBy(m => m.Expires)];
                while (mail.Count > MaxKeptMail)
                {
                    var top = senders.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
                    mail.RemoveAt(mail.FindIndex(m => MailHead(m).From == top));
                    senders[top]--;
                }

                g.Mail = mail;
            }
        }

        g.Sent?.RemoveAll(x => x.Expires <= now);
        // What a former version remembered as used, without its expiry:
        // kept for as long as a mail lives.
        foreach (var id in g.Used ?? [])
        {
            (g.Spent ??= []).Add(new MailMark { Id = id, Expires = (now + GroupEvents.MailLifetime).ToUnixTimeSeconds() });
        }

        g.Used = null;
        g.Spent = TidyMarks(g.Spent, unix);
        g.Handled = TidyMarks(g.Handled, unix);
    }

    // The marks not expired, at most MaxMailMarks, those that expire
    // latest; null for none.
    private static List<MailMark>? TidyMarks(List<MailMark>? marks, long now)
    {
        var kept = (marks ?? []).Where(m => m.Expires >= now).ToList();
        if (kept.Count > MaxMailMarks)
        {
            kept = [.. kept.OrderByDescending(m => m.Expires).Take(MaxMailMarks)];
        }

        return kept.Count > 0 ? kept : null;
    }

    private static bool HasMark(List<MailMark>? marks, string id) => marks?.Exists(m => m.Id == id) == true;
}
