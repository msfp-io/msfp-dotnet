using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Msfp.Protocol;

/// <summary>A checkpoint kept, signed by the owner at its ownerSeq (groups section 3.7).</summary>
/// <param name="Id">Its event's ID.</param>
/// <param name="OwnerSeq">Its ownerSeq.</param>
/// <param name="State">SHA-256 of its state document, base64url.</param>
/// <param name="Watermarks">Per member it raises, a seq of at least 1.</param>
public sealed record Checkpoint(string Id, long OwnerSeq, string State, IReadOnlyDictionary<string, long> Watermarks)
{
    /// <summary>The ID of the checkpoint it started from; "": founded.</summary>
    public string From { get; init; } = "";

    /// <summary>SHA-256 of the IDs of the events it covers, base64url.</summary>
    public string Covered { get; init; } = "";

    /// <summary>Whether this one is selected before other: the higher ownerSeq, then the lower ID.</summary>
    public bool Before(Checkpoint other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return OwnerSeq > other.OwnerSeq || (OwnerSeq == other.OwnerSeq && string.CompareOrdinal(Id, other.Id) < 0);
    }
}

/// <summary>
/// Two checkpoints that prove the owner misbehaved (groups section 3.7):
/// "equivocation" (one ownerSeq) or "regression" (a member lower in the one
/// of higher ownerSeq; a member a checkpoint leaves out is never lower).
/// </summary>
/// <param name="Kind">equivocation or regression.</param>
/// <param name="Ids">The two checkpoints' IDs, sorted.</param>
/// <param name="From">The lowest ownerSeq in the proof: the owner is frozen from it on.</param>
public sealed record OwnerProof(string Kind, IReadOnlyList<string> Ids, long From);

/// <summary>A member in a state document: its last replayed seq and date (0: none yet), the ownerSeq that named it admin (0: not), the joined that named it ("" for the founder).</summary>
public sealed record DocumentMember(string Id, long Seq, long Date, long Admin, string Joined);

/// <summary>A member out of the group by a proof: equivocation or overflow.</summary>
public sealed record DocumentOut(string Id, string Kind);

/// <summary>A checkpoint's state document (groups section 3.7).</summary>
public sealed record StateDocument(string Group, long OwnerSeq, string Owner, string Heir, string Name, GroupSettings Settings,
    IReadOnlyList<DocumentMember> Members, IReadOnlyList<string> Bans, IReadOnlyList<DocumentOut> Out)
{
    /// <summary>A state document's size at most, in bytes.</summary>
    public const int MaxBytes = 512 * 1024;

    /// <summary>Its bytes: the members in the order of section 3.7's table, lists sorted.</summary>
    public byte[] Bytes() => JsonOut.Object(o => o.String("group", Group).Integer("ownerSeq", OwnerSeq).String("owner", Owner)
        .String("heir", Heir.Length > 0 ? Heir : null).String("name", Name)
        .Object("settings", w => w.Integer("waitDays", Settings.WaitDays).Integer("capPerDay", Settings.CapPerDay))
        .Objects("members", Members, (w, m) => w.String("id", m.Id).Integer("seq", m.Seq).Integer("date", m.Date)
            .Integer("admin", m.Admin > 0 ? m.Admin : null).String("joined", m.Joined.Length > 0 ? m.Joined : null))
        .Strings("bans", Bans)
        .Objects("out", Out, (w, x) => w.String("id", x.Id).String("kind", x.Kind)));

    /// <summary>Reads a state document: at most 512 KiB, I-JSON, its group, owner and ownerSeq (at least 2) present.</summary>
    /// <exception cref="ProtocolException">It doesn't read.</exception>
    public static StateDocument Read(ReadOnlySpan<byte> b)
    {
        if (b.Length == 0 || b.Length > MaxBytes)
        {
            throw StrictJson.Bad();
        }

        var o = StrictJson.ParseObject(b, nulls: false);
        var s = o.GetObject("settings");
        var settings = new GroupSettings(s?.GetInteger("waitDays") ?? GroupSettings.Default.WaitDays,
            s?.GetInteger("capPerDay") ?? GroupSettings.Default.CapPerDay);
        var members = (o.GetArray("members") ?? []).Select(n => n as JsonObject ?? throw StrictJson.Bad())
            .Select(m => new DocumentMember(m.GetString("id") ?? throw StrictJson.Bad(), m.GetInteger("seq") ?? 0, m.GetInteger("date") ?? 0,
                m.GetInteger("admin") ?? 0, m.GetString("joined") ?? "")).ToList();
        var outs = (o.GetArray("out") ?? []).Select(n => n as JsonObject ?? throw StrictJson.Bad())
            .Select(x => new DocumentOut(x.GetString("id") ?? throw StrictJson.Bad(), x.GetString("kind") ?? "")).ToList();
        var doc = new StateDocument(o.GetString("group") ?? "", o.GetInteger("ownerSeq") ?? 0, o.GetString("owner") ?? "",
            o.GetString("heir") ?? "", o.GetString("name") ?? "", settings, members, o.GetStrings("bans") ?? [], outs);
        if (doc.Group.Length == 0 || doc.Owner.Length == 0 || doc.OwnerSeq < 2)
        {
            throw StrictJson.Bad();
        }

        return doc;
    }

    /// <summary>A state document's SHA-256, base64url: a checkpoint's state.</summary>
    public static string Hash(ReadOnlySpan<byte> doc) => Base64UrlText.Encode(SHA256.HashData(doc));
}

// Overflow proofs and checkpoints (MSFP groups sections 3.2 and 3.7,
// proposal 20): a member over its day's cap is proved by its events; the
// owner's checkpoints retire what they cover, from a state document the
// replay starts from.
public sealed partial class GroupState
{
    /// <summary>What a member signs in one UTC day at most: more is overflow (groups section 3.2).</summary>
    public const int MaxEventsPerDay = 100, MaxProfilesPerDay = 10;

    // Where a replay starts from a checkpoint.
    private sealed class Baseline(StateDocument doc, Dictionary<string, long> lines, string selected)
    {
        public StateDocument Doc { get; } = doc;

        public Dictionary<string, long> Lines { get; } = lines;

        public string Selected { get; } = selected;

        public List<Entry> Retired { get; } = [];
    }

    // What proposal 20 adds to a replay.
    private sealed record ReplayRules(Baseline? Base, Dictionary<string, long> Overflow, long Frozen);

    /// <summary>A member's retirement line: 0 before any checkpoint (groups section 3.7).</summary>
    public long Line(string member) => _lines.GetValueOrDefault(member);

    /// <summary>The ID of the checkpoint the replay started from; "" for none.</summary>
    public string SelectedCheckpoint => _selected;

    /// <summary>
    /// <see cref="Compute(string, IEnumerable{GroupEnvelope})"/> with the
    /// selected checkpoint's state document (groups section 3.7): events at
    /// or below their member's line are <see cref="GroupVerdict.Retired"/>,
    /// and the replay starts from the document. Without the selected
    /// checkpoint's document, the replay starts from founded and every event
    /// counts as before a checkpoint.
    /// </summary>
    public static (GroupState State, IReadOnlyDictionary<string, GroupEventResult> Results) Compute(string group, IEnumerable<GroupEnvelope> envelopes, byte[]? doc) =>
        ComputeUpTo(group, envelopes, doc, null);

    /// <summary>
    /// <see cref="Compute(string, IEnumerable{GroupEnvelope}, byte[])"/>
    /// with the owner also frozen from ownerSeq frozen on (0: by the
    /// checkpoints' proofs only): a wrong document the copy holds (groups
    /// section 3.7).
    /// </summary>
    public static (GroupState State, IReadOnlyDictionary<string, GroupEventResult> Results) ComputeFrozen(string group, IEnumerable<GroupEnvelope> envelopes,
        byte[]? doc, long frozen) =>
        ComputeUpTo(group, envelopes, doc, null, null, frozen);

    // With upTo, each member's events only up to its seq there (or its
    // line): a checkpoint's replay, whose proofs and caps of a day count its
    // own events only (groups section 3.7, "Making one"). floor raises the
    // lines (a wrong document's check: the from document's seqs); frozen
    // freezes the owner from that ownerSeq on.
    private static (GroupState State, Dictionary<string, GroupEventResult> Results) ComputeUpTo(string group, IEnumerable<GroupEnvelope> envelopes, byte[]? doc,
        IReadOnlyDictionary<string, long>? upTo, IReadOnlyDictionary<string, long>? floor = null, long frozenFrom = 0)
    {
        var events = ReadEntries(group, envelopes);
        // Only events signed with one of their member's keys are kept
        // (section 3.2, item 4): the others are forged, set aside before
        // the cap, the replay and the members' highest seq, ready or not.
        var keys = MemberKeys(events);
        var forged = events.Where(k => !keys[k.Event.Member].Contains(k.Event.Signer)).ToList();
        events = events.Where(k => keys[k.Event.Member].Contains(k.Event.Signer)).ToList();

        var cps = CheckpointsOf(events, keys);
        Baseline? b = null;
        if (Selected(cps) is { } sel && doc is not null && StateDocument.Hash(doc) == sel.State && ReadDocument(doc) is { } d &&
            d.Group == group && d.OwnerSeq == sel.OwnerSeq)
        {
            b = new Baseline(d, Lines(cps), sel.Id);
            foreach (var (m, l) in floor ?? new Dictionary<string, long>())
            {
                b.Lines[m] = Math.Max(b.Lines.GetValueOrDefault(m), l);
            }
        }

        var frozen = frozenFrom;
        var live = events;
        if (upTo is not null)
        {
            live = events.Where(k => (b is not null && k.Event.Seq <= b.Lines.GetValueOrDefault(k.Event.Member)) ||
                k.Event.Seq <= upTo.GetValueOrDefault(k.Event.Member)).ToList();
        }

        if (b is not null)
        {
            foreach (var p in OwnerProofs(cps))
            {
                frozen = frozen == 0 ? p.From : Math.Min(frozen, p.From);
            }

            var all = live;
            live = [];
            foreach (var k in all)
            {
                (k.Event.Seq <= b.Lines.GetValueOrDefault(k.Event.Member) ? b.Retired : live).Add(k);
            }
        }

        // A checkpoint's replay counts its own events only toward the caps
        // of a day and the proofs: never a retired one, nor one above its
        // watermarks (groups section 3.7, "Making one").
        var proofEvents = upTo is null ? events : live;
        var capRank = CapRanks(proofEvents);

        // Overflow counts events under their member's key in force, not
        // taken away by a revoked: the replay's keys say which, so the
        // replay starts again with the overflow they give, as with the cuts.
        var rules = new ReplayRules(b, new Dictionary<string, long>(StringComparer.Ordinal), frozen);
        var cuts = new Cuts();
        var (s, results, next) = Replay(live, cuts, capRank, rules);
        for (var round = 1; round < MaxRounds; round++)
        {
            var over = OverflowDays(proofEvents, s.InForce);
            if (next.SameAs(cuts) && SameDays(over, rules.Overflow))
            {
                break;
            }

            cuts = next;
            rules = rules with { Overflow = over };
            (s, results, next) = Replay(live, cuts, capRank, rules);
        }

        foreach (var m in rules.Overflow.Keys)
        {
            s.Exclude(m, "overflow");
        }

        if (b is not null)
        {
            // A late proof of equivocation among retired events: the member
            // is out all the same (section 3.2, "Late proofs").
            var twice = new HashSet<(string, long)>();
            foreach (var g in b.Retired.Where(k => s.InForce(k.Event)).GroupBy(k => (k.Event.Member, k.Event.Seq)))
            {
                if (g.Count() > 1)
                {
                    twice.Add(g.Key);
                    if (upTo is null)
                    {
                        s.Exclude(g.Key.Member, "equivocation");
                    }
                }
            }

            var lineDay = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var k in b.Retired)
            {
                if (k.Event.Seq == b.Lines.GetValueOrDefault(k.Event.Member))
                {
                    lineDay[k.Event.Member] = DayStart(k.Event.Date);
                }
            }

            // For each member, a checkpoint that gives it its line, and the
            // proofs against the owner: kept, as any proof.
            var givers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (m, line) in b.Lines)
            {
                if (cps.Where(c => c.Watermarks.GetValueOrDefault(m) == line).Select(c => c.Id).Order(StringComparer.Ordinal).FirstOrDefault() is { } giver)
                {
                    givers.Add(giver);
                }
            }

            foreach (var p in OwnerProofs(cps))
            {
                givers.UnionWith(p.Ids);
            }

            var ownerOf = OwnerAt(events, keys);
            foreach (var k in b.Retired)
            {
                results[k.Id] = new GroupEventResult(k.Event, GroupVerdict.Retired, "", s.Standing(k, ownerOf, lineDay, givers, rules.Overflow, twice));
            }
        }

        foreach (var k in forged)
        {
            results[k.Id] = new GroupEventResult(k.Event, GroupVerdict.Forged, "signer isn't one of its member's keys");
        }

        return (s, results);
    }

    private static bool SameDays(Dictionary<string, long> a, Dictionary<string, long> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static StateDocument? ReadDocument(byte[] doc)
    {
        try
        {
            return StateDocument.Read(doc);
        }
        catch (ProtocolException)
        {
            return null;
        }
    }

    // The start (Unix seconds) of the UTC day of a date.
    private static long DayStart(long unix) => unix - (((unix % 86400) + 86400) % 86400);

    // Whether an event is signed with its member's key in force at its seq,
    // not taken away by a revoked.
    private bool InForce(GroupEvent ev) =>
        SignedByMember(ev) && !(_revoked.TryGetValue(ev.Member, out var r) && ev.Signer == r.Key && ev.Seq > r.Seq && ev.Type != GroupEvents.Revoked);

    // Takes a member out by a proof, if it isn't already.
    private void Exclude(string member, string kind)
    {
        if (_excluded.Contains(member) || (!_members.ContainsKey(member) && !_everMember.Contains(member)))
        {
            return;
        }

        _excluded.Add(member);
        _outKind[member] = kind;
        Remove(member);
    }

    // Who owned the group at each ownerSeq, from the owner events kept: the
    // founder, changed by each owner event below it. At one ownerSeq, the
    // owner's event with the lowest ID takes it.
    private static Func<long, string> OwnerAt(List<Entry> events, Dictionary<string, HashSet<string>> keys)
    {
        var founder = events.FirstOrDefault(k => k.Event.Type == GroupEvents.Founded)?.Event.Member ?? "";
        var bySeq = events.Where(k => k.Event.Type != GroupEvents.Founded && IsOwnerEvent(k.Event.Type) && k.Event.OwnerSeq > 1 &&
                keys[k.Event.Member].Contains(k.Event.Signer))
            .GroupBy(k => k.Event.OwnerSeq!.Value).OrderBy(g => g.Key);
        var transfers = new List<(long At, string Owner)>();
        string At(long seq)
        {
            var o = founder;
            foreach (var t in transfers)
            {
                if (t.At < seq)
                {
                    o = t.Owner;
                }
            }

            return o;
        }

        foreach (var g in bySeq)
        {
            if (g.OrderBy(k => k.Id, StringComparer.Ordinal).FirstOrDefault(k => k.Event.Member == At(g.Key)) is { } w &&
                w.Event.Type == GroupEvents.Owner && !string.IsNullOrEmpty(w.Event.Target))
            {
                transfers.Add((g.Key, w.Event.Target));
            }
        }

        return At;
    }

    // The checkpoints kept that the owner at their ownerSeq signed, with one
    // of its keys.
    private static List<Checkpoint> CheckpointsOf(List<Entry> events, Dictionary<string, HashSet<string>> keys)
    {
        var at = OwnerAt(events, keys);
        var output = new List<Checkpoint>();
        foreach (var k in events)
        {
            var ev = k.Event;
            if (ev.Type != GroupEvents.Checkpoint || ev.OwnerSeq is not ({ } os and >= 2) || ev.Watermarks is not { } wm ||
                !keys[ev.Member].Contains(ev.Signer) || ev.Member != at(os))
            {
                continue;
            }

            output.Add(new Checkpoint(k.Id, os, ev.State ?? "",
                wm.Where(kv => kv.Value >= 1).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal))
            {
                From = ev.From ?? "", Covered = ev.Covered ?? "",
            });
        }

        return output;
    }

    /// <summary>Reads a checkpoint's envelope, without checking who signed it against the list; null when it isn't one.</summary>
    public static Checkpoint? CheckpointOf(GroupEnvelope e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (GroupEvents.Read(e) is not var (ev, _, id) || ev.Type != GroupEvents.Checkpoint || ev.Watermarks is not { } wm)
        {
            return null;
        }

        return new Checkpoint(id, ev.OwnerSeq ?? 0, ev.State ?? "", wm) { From = ev.From ?? "", Covered = ev.Covered ?? "" };
    }

    /// <summary>The checkpoints among a group's envelopes that the owner at their ownerSeq signed.</summary>
    public static List<Checkpoint> Checkpoints(string group, IEnumerable<GroupEnvelope> envelopes)
    {
        var events = ReadEntries(group, envelopes);
        return CheckpointsOf(events, MemberKeys(events));
    }

    /// <summary>Each member's retirement line: the highest seq any checkpoint gives it.</summary>
    public static Dictionary<string, long> Lines(IEnumerable<Checkpoint> cps)
    {
        ArgumentNullException.ThrowIfNull(cps);
        var lines = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var c in cps)
        {
            foreach (var (m, v) in c.Watermarks)
            {
                lines[m] = Math.Max(lines.GetValueOrDefault(m), v);
            }
        }

        return lines;
    }

    /// <summary>The checkpoint the replay starts from: the highest ownerSeq, then the lowest ID; null for none.</summary>
    public static Checkpoint? Selected(IEnumerable<Checkpoint> cps)
    {
        ArgumentNullException.ThrowIfNull(cps);
        Checkpoint? best = null;
        foreach (var c in cps)
        {
            if (best is null || c.Before(best))
            {
                best = c;
            }
        }

        return best;
    }

    /// <summary>The proofs against the owner the checkpoints hold, sorted by kind, then IDs.</summary>
    public static List<OwnerProof> OwnerProofs(IReadOnlyList<Checkpoint> cps)
    {
        ArgumentNullException.ThrowIfNull(cps);
        var output = new List<OwnerProof>();
        for (var i = 0; i < cps.Count; i++)
        {
            for (var j = i + 1; j < cps.Count; j++)
            {
                var (a, b) = (cps[i], cps[j]);
                var ids = new[] { a.Id, b.Id }.Order(StringComparer.Ordinal).ToList();
                if (a.OwnerSeq == b.OwnerSeq)
                {
                    output.Add(new OwnerProof("equivocation", ids, a.OwnerSeq));
                    continue;
                }

                var (lo, hi) = a.OwnerSeq < b.OwnerSeq ? (a, b) : (b, a);
                if (hi.Watermarks.Any(kv => lo.Watermarks.TryGetValue(kv.Key, out var w) && kv.Value < w))
                {
                    output.Add(new OwnerProof("regression", ids, lo.OwnerSeq));
                }
            }
        }

        return [.. output.OrderBy(p => p.Kind, StringComparer.Ordinal).ThenBy(p => p.Ids[0], StringComparer.Ordinal)
            .ThenBy(p => p.Ids[1], StringComparer.Ordinal)];
    }

    /// <summary>
    /// The start (Unix seconds) of the earliest UTC day a member's events
    /// prove overflow on: more than 100 of that day, or more than 10
    /// profiles, each signed with one of its keys, checkpoints and lefts
    /// left out (groups section 3.2); null when they prove none.
    /// </summary>
    public static long? OverflowDay(string group, string member, IEnumerable<GroupEnvelope> envelopes)
    {
        var events = ReadEntries(group, envelopes);
        var keys = MemberKeys(events);
        return OverflowDays(events, ev => keys[ev.Member].Contains(ev.Signer)).TryGetValue(member, out var d) ? d : null;
    }

    private static Dictionary<string, long> OverflowDays(List<Entry> events, Func<GroupEvent, bool> inForce)
    {
        var all = new Dictionary<(string, long), int>();
        var profiles = new Dictionary<(string, long), int>();
        foreach (var k in events)
        {
            var ev = k.Event;
            if (ev.Type is GroupEvents.Checkpoint or GroupEvents.Left || !inForce(ev))
            {
                continue;
            }

            var d = (ev.Member, DayStart(ev.Date));
            all[d] = all.GetValueOrDefault(d) + 1;
            if (ev.Type == GroupEvents.Profile)
            {
                profiles[d] = profiles.GetValueOrDefault(d) + 1;
            }
        }

        var output = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var ((member, day), n) in all)
        {
            if ((n > MaxEventsPerDay || profiles.GetValueOrDefault((member, day)) > MaxProfilesPerDay) &&
                (!output.TryGetValue(member, out var old) || day < old))
            {
                output[member] = day;
            }
        }

        return output;
    }

    /// <summary>A checkpoint's covered: SHA-256 of the IDs, 32 bytes each, in the order given, base64url.</summary>
    public static string CoveredHash(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var id in ids)
        {
            h.AppendData(Base64UrlText.Decode(id, 32) ?? []);
        }

        return Base64UrlText.Encode(h.GetHashAndReset());
    }

    // Sets a fresh state to the document's, with what the retired events it
    // keeps say of the members: their names, keys, joins and bans.
    private void Restore(Baseline b)
    {
        var d = b.Doc;
        (Id, Owner, Heir, OwnerSeq) = (d.Group, d.Owner, d.Heir, d.OwnerSeq);
        Name = Music.CleanText(d.Name, PairingCode.MaxGroupName);
        ApplySettings(d.Settings);
        _selected = b.Selected;
        _lines = new Dictionary<string, long>(b.Lines, StringComparer.Ordinal);
        foreach (var m in d.Members)
        {
            _members[m.Id] = new GroupMember { Id = m.Id, Key = m.Id, Admin = m.Admin > 0, AdminAt = m.Admin, JoinedId = m.Joined.Length > 0 ? m.Joined : d.Group };
            _everMember.Add(m.Id);
            if (m.Admin > 0)
            {
                // Judged as of the checkpoint: an asOf at or below it finds
                // the document's admins (section 3.5, item 1).
                _adminLog.Add((0, m.Id, true));
            }

            _dates[m.Id] = m.Date;
        }

        foreach (var o in d.Out)
        {
            if (!_excluded.Contains(o.Id))
            {
                _excluded.Add(o.Id);
                _outKind[o.Id] = o.Kind;
            }
        }

        foreach (var (m, line) in b.Lines)
        {
            _seq[m] = Math.Max(_seq.GetValueOrDefault(m), line);
            _highest[m] = Math.Max(_highest.GetValueOrDefault(m), line);
            _everMember.Add(m);
        }

        var bans = d.Bans.ToHashSet(StringComparer.Ordinal);
        var retired = b.Retired.OrderBy(k => k.Event.Member, StringComparer.Ordinal).ThenBy(k => k.Event.Seq).ThenBy(k => k.Id, StringComparer.Ordinal).ToList();
        foreach (var k in retired)
        {
            var ev = k.Event;
            switch (ev.Type)
            {
                case GroupEvents.Founded when _members.TryGetValue(ev.Member, out var f) && f.JoinedId == k.Id:
                    _members[ev.Member] = f with { Joined = ev.Date };
                    break;
                case GroupEvents.Joined:
                    foreach (var m in _members.Values.Where(m => m.JoinedId == k.Id).ToList())
                    {
                        _members[m.Id] = m with { Name = Music.CleanText(ev.Name ?? "", PairingCode.MaxGroupName), InvitedBy = ev.Member, Joined = ev.Date };
                    }

                    break;
                case GroupEvents.Rotated when ev.Statement is { } st && Text(st, "oldKey") == KeyAt(ev.Member, ev.Seq) &&
                    Text(st, "newKey") == ev.Signer && VerifiedRotation(st) is not null:
                    if (!_keys.TryGetValue(ev.Member, out var list))
                    {
                        _keys[ev.Member] = list = [];
                    }

                    list.Add((ev.Seq, ev.Signer));
                    if (_members.TryGetValue(ev.Member, out var rm))
                    {
                        rm.Key = ev.Signer;
                    }

                    break;
                case GroupEvents.Revoked when ev.Statement is { } st && ev.LastSeq is { } lastSeq && Text(st, "key") is { } key &&
                    (key == ev.Member || (_keys.GetValueOrDefault(ev.Member) ?? []).Exists(f => f.Key == key)):
                    if (!_revoked.TryGetValue(ev.Member, out var r) || lastSeq < r.Seq)
                    {
                        _revoked[ev.Member] = (lastSeq, key);
                    }

                    break;
                case GroupEvents.Banned when bans.Contains(k.Id) && ev.Target is { } target && ev.LastSeq is { } last:
                    _banned[target] = k.Id;
                    _reasons[target] = Music.CleanText(ev.Reason ?? "", GroupEvents.MaxReason);
                    _bannedAt[target] = last;
                    _wasBanned[target] = new GroupMember { Id = target, Key = KeyAt(target, long.MaxValue) };
                    break;
            }
        }

        // The latest profile at or below the line is in force (section
        // 3.3): its name, over its joined's, and its mail keys.
        foreach (var k in retired.Where(k => k.Event.Type == GroupEvents.Profile))
        {
            if (_members.TryGetValue(k.Event.Member, out var m))
            {
                _latestProfile[k.Event.Member] = k.Id;
                if (Music.CleanText(k.Event.Name ?? "", PairingCode.MaxGroupName) is { Length: > 0 } n)
                {
                    m.Name = n;
                }

                if (Base64UrlText.Decode(k.Event.EncryptionKey, 32) is { } key)
                {
                    m.EncryptionKey = key;
                }

                if (Base64UrlText.Decode(k.Event.NextCommitment, 32) is { } c)
                {
                    m.NextCommitment = c;
                }
            }
        }
    }

    // Whether a retired event is one a copy keeps (section 3.7, "What a copy
    // keeps").
    private bool Standing(Entry k, Func<long, string> ownerOf, Dictionary<string, long> lineDay, HashSet<string> givers,
        Dictionary<string, long> overflow, HashSet<(string, long)> twice)
    {
        var ev = k.Event;
        switch (ev.Type)
        {
            case GroupEvents.Checkpoint:
                return k.Id == _selected || givers.Contains(k.Id);
            case GroupEvents.Founded or GroupEvents.Rotated or GroupEvents.Revoked:
                return true;
            case GroupEvents.Banned when _banned.GetValueOrDefault(ev.Target ?? "") == k.Id:
                return true;
            case GroupEvents.Joined when _members.Values.Any(m => m.JoinedId == k.Id):
                return true;
            case GroupEvents.Profile when _latestProfile.GetValueOrDefault(ev.Member) == k.Id:
                return true;
        }

        // The owner events: who owned the group at each ownerSeq.
        if (IsOwnerEvent(ev.Type) && ev.OwnerSeq is { } os && os > 1 && ev.Member == ownerOf(os))
        {
            return true;
        }

        return (lineDay.TryGetValue(ev.Member, out var day) && ev.Date >= day) || // the line's day, counted by the caps of a day
            (overflow.TryGetValue(ev.Member, out var od) && DayStart(ev.Date) == od) || // the overflow proof
            twice.Contains((ev.Member, ev.Seq)); // an equivocation's proof
    }

    /// <summary>
    /// The state document of a state, at ownerSeq: its members at their last
    /// replayed seq, the bans in force, the members out by a proof.
    /// </summary>
    /// <exception cref="InvalidOperationException">Over 512 KiB.</exception>
    public byte[] Document(long ownerSeq)
    {
        var doc = new StateDocument(Id, ownerSeq, Owner, Heir, Name, Settings,
            [.. _members.Values.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => new DocumentMember(m.Id, Seq(m.Id), LastDate(m.Id),
                m.Admin ? Math.Max(m.AdminAt, 1) : 0, m.JoinedId != Id ? m.JoinedId : ""))],
            [.. _banned.Values.Order(StringComparer.Ordinal)],
            [.. _excluded.Order(StringComparer.Ordinal).Select(m => new DocumentOut(m, _outKind.GetValueOrDefault(m, "equivocation")))]);
        var b = doc.Bytes();
        return b.Length <= StateDocument.MaxBytes ? b : throw new InvalidOperationException("msfp: a state document over 512 KiB");
    }

    /// <summary>
    /// What the owner signs a checkpoint at ownerSeq with (groups section
    /// 3.7): the state document of a replay of each raised member up to its
    /// watermark, every other member up to its line, and covered, over the
    /// events between each raised member's line and its watermark. doc is
    /// the selected checkpoint's document (null: none). Each watermark is
    /// above its member's line, and its member's events up to it are all
    /// replayed.
    /// </summary>
    /// <exception cref="InvalidOperationException">It can't be made.</exception>
    public static (byte[] State, string Covered) CheckpointDocument(string group, IReadOnlyList<GroupEnvelope> envelopes, byte[]? doc,
        IReadOnlyDictionary<string, long> watermarks, long ownerSeq)
    {
        ArgumentNullException.ThrowIfNull(watermarks);
        if (watermarks.Count == 0)
        {
            throw new InvalidOperationException("msfp: a checkpoint raises at least one member");
        }

        var lines = new Dictionary<string, long>(StringComparer.Ordinal);
        var cps = Checkpoints(group, envelopes);
        if (cps.Count > 0)
        {
            if (doc is null || StateDocument.Hash(doc) != Selected(cps)!.State)
            {
                throw new InvalidOperationException("msfp: the selected checkpoint's document is missing");
            }

            lines = Lines(cps);
        }

        if (watermarks.Any(kv => kv.Value <= lines.GetValueOrDefault(kv.Key)))
        {
            throw new InvalidOperationException("msfp: a watermark at or below its member's line");
        }

        var (s, results) = ComputeUpTo(group, envelopes, doc, watermarks);
        var covered = new List<(string Member, long Seq, string Id)>();
        foreach (var (id, r) in results)
        {
            if (!watermarks.TryGetValue(r.Event.Member, out var w) || r.Event.Seq <= lines.GetValueOrDefault(r.Event.Member) || r.Event.Seq > w)
            {
                continue;
            }

            if (r.Verdict is not (GroupVerdict.Counted or GroupVerdict.Refused))
            {
                throw new InvalidOperationException("msfp: an event under a watermark isn't replayed");
            }

            covered.Add((r.Event.Member, r.Event.Seq, id));
        }

        if (watermarks.Any(kv => s.Seq(kv.Key) != kv.Value))
        {
            throw new InvalidOperationException("msfp: a member's events up to its watermark aren't all replayed");
        }

        var ids = covered.OrderBy(c => c.Member, StringComparer.Ordinal).ThenBy(c => c.Seq).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Id);
        return (s.Document(ownerSeq), CoveredHash(ids));
    }

    /// <summary>
    /// Checks a proof of a wrong document against the owner (groups section
    /// 3.7): cp and its state document doc; from, the checkpoint cp's from
    /// names, and its document fromDoc (null: cp has no from, it started from
    /// founded); covered, the envelopes cp's covered names. own are the
    /// copy's own events: it reads the members' keys there, and its events at
    /// or below their member's seq in the from document. True: the replay of
    /// the covered events alone, from fromDoc, doesn't give doc, or one of
    /// them is out of cp's range: the owner misbehaved. Null: these make no
    /// proof to check (a hash that isn't cp's, an event whose signature the
    /// copy can't check yet).
    /// </summary>
    public static bool? WrongDocument(string group, IReadOnlyList<GroupEnvelope> own, GroupEnvelope cp, byte[] doc, GroupEnvelope? from,
        byte[]? fromDoc, IReadOnlyList<GroupEnvelope> covered)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(cp);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(covered);
        if (GroupEvents.Read(cp) is not var (cev, _, _) || cev.Group != group || CheckpointOf(cp) is not { } c ||
            StateDocument.Hash(doc) != c.State || ReadDocument(doc) is null)
        {
            return null;
        }

        var floor = new Dictionary<string, long>(StringComparer.Ordinal);
        var envs = new List<GroupEnvelope>();
        if (c.From.Length == 0 && from is null)
        {
            fromDoc = null;
        }
        else if (c.From.Length > 0 && from is not null && fromDoc is not null)
        {
            if (CheckpointOf(from) is not { } f || f.Id != c.From || StateDocument.Hash(fromDoc) != f.State ||
                ReadDocument(fromDoc) is not { } d || d.Group != group || d.OwnerSeq != f.OwnerSeq)
            {
                return null;
            }

            foreach (var m in d.Members)
            {
                floor[m.Id] = m.Seq;
            }

            foreach (var (m, w) in f.Watermarks)
            {
                floor[m] = Math.Max(floor.GetValueOrDefault(m), w);
            }

            envs.Add(from);
        }
        else
        {
            return null;
        }

        var evs = ReadEntries(group, covered);
        if (evs.Count != covered.Count)
        {
            return null; // an event covered twice, of another group, or not well formed
        }

        var ids = evs.OrderBy(k => k.Event.Member, StringComparer.Ordinal).ThenBy(k => k.Event.Seq).ThenBy(k => k.Id, StringComparer.Ordinal)
            .Select(k => k.Id);
        if (CoveredHash(ids) != c.Covered)
        {
            return null;
        }

        // The owner's: signed by the owner at its ownerSeq with one of its
        // keys, as the copy's events and those covered say. Any member can
        // sign a checkpoint; only the owner's prove anything against it.
        if (!Checkpoints(group, [.. own, .. covered, cp]).Any(x => x.Id == c.Id))
        {
            return null;
        }

        // The copy's events at or below the from document's seqs: the keys,
        // and what the replay from that document reads of the members.
        foreach (var e in own)
        {
            if (GroupEvents.Read(e) is var (ev, _, _) && ev.Type != GroupEvents.Checkpoint && ev.Seq <= floor.GetValueOrDefault(ev.Member))
            {
                envs.Add(e);
            }
        }

        var keys = MemberKeys([.. ReadEntries(group, envs), .. evs]);
        if (evs.Any(k => !keys[k.Event.Member].Contains(k.Event.Signer)))
        {
            return null; // signed with a key the copy doesn't hold yet
        }

        if (evs.Any(k => !c.Watermarks.TryGetValue(k.Event.Member, out var w) || k.Event.Seq > w ||
            k.Event.Seq <= floor.GetValueOrDefault(k.Event.Member)))
        {
            return true;
        }

        var (s, _) = ComputeUpTo(group, [.. envs, .. covered], fromDoc, c.Watermarks, floor);
        byte[] got;
        try
        {
            got = s.Document(c.OwnerSeq);
        }
        catch (InvalidOperationException)
        {
            return true; // over 512 KiB: no document of theirs
        }

        return ReadDocument(got) is not { } a || ReadDocument(doc) is not { } b || !a.Bytes().AsSpan().SequenceEqual(b.Bytes());
    }
}
