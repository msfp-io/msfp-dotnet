using System.Globalization;
using Microsoft.Extensions.Logging;
using Msfp.Protocol;

namespace Msfp;

/// <summary>
/// A proof of a wrong document a copy holds (MSFP groups section 3.7): the
/// checkpoint and its state document, the checkpoint its from names and that
/// one's document (none: it started from founded), and the events it covers,
/// sorted by member, seq, then ID.
/// </summary>
public sealed record WrongProof
{
    /// <summary>The checkpoint.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("checkpoint")]
    public StoredEvent Checkpoint { get; set; } = new();

    /// <summary>Its state document, base64url.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("state")]
    public string State { get; set; } = "";

    /// <summary>The checkpoint its from names; null: it started from founded.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("from"), OmitEmpty]
    public StoredEvent? From { get; set; }

    /// <summary>That one's state document, base64url.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("fromState"), OmitEmpty]
    public string? FromState { get; set; }

    /// <summary>The events the checkpoint covers.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("events")]
    public List<StoredEvent> Events { get; set; } = [];

    /// <summary>The checkpoint's ownerSeq: the owner is frozen from it on.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("ownerSeq")]
    public long OwnerSeq { get; set; }
}

// Wrong documents (MSFP groups sections 3.7, 6 and 8.5): a checkpoint whose
// state document the replay of its covered events doesn't give proves that
// the owner misbehaved. The copy that finds one keeps it whole, names it in
// proofs, and the others fetch it with group-proof, check it, and freeze the
// owner too.
public sealed partial class MsfpEngine
{
    internal const string CallGroupProof = "group-proof";

    private static readonly string[] GroupProofMembers = ["group", "checkpoint", "after"];

    // How many proofs a group-sync answer or a group-push may name.
    private const int MaxProofsNamed = 16;

    // A group-proof fetch's pages at most: 500 events a page, a checkpoint
    // covers far fewer than 500,000.
    private const int MaxProofPages = 1000;

    // The ownerSeq a group's owner is frozen from by the wrong document the
    // copy holds; 0: none.
    private static long FrozenOf(GroupRecord g) => g.Wrong?.OwnerSeq ?? 0;

    // The checkpoints a copy names in proofs.
    private static List<string> ProofIds(GroupRecord g) => g.Wrong is { } w ? [StoredId(w.Checkpoint)] : [];

    private static StoredEvent Stored(GroupEnvelope e) => new() { Event = e.Event, Signature = e.Signature };

    // Checks the checkpoint a copy selects now, with its document doc,
    // against the events it holds (pool) and the document it selected
    // before (oldDoc): a proof when the copy holds every event it covers and
    // the document it started from, and their replay doesn't give doc.
    private static WrongProof? FindWrong(string id, List<StoredEvent> pool, byte[]? oldDoc, byte[] doc)
    {
        var envs = pool.Select(Envelope).ToList();
        if (GroupState.Selected(GroupState.Checkpoints(id, envs)) is not { } cp || cp.State != StateDocument.Hash(doc))
        {
            return null;
        }

        var byId = new Dictionary<string, StoredEvent>(StringComparer.Ordinal);
        foreach (var e in pool)
        {
            byId[StoredId(e)] = e;
        }

        var floor = new Dictionary<string, long>(StringComparer.Ordinal);
        StoredEvent? from = null;
        byte[]? fromDoc = null;
        if (cp.From.Length > 0)
        {
            if (!byId.TryGetValue(cp.From, out var f) || GroupState.CheckpointOf(Envelope(f)) is not { } fc || oldDoc is null ||
                fc.State != StateDocument.Hash(oldDoc))
            {
                return null; // the copy doesn't hold the document it started from
            }

            StateDocument d;
            try
            {
                d = StateDocument.Read(oldDoc);
            }
            catch (ProtocolException)
            {
                return null;
            }

            foreach (var m in d.Members)
            {
                floor[m.Id] = m.Seq;
            }

            foreach (var (m, w) in fc.Watermarks)
            {
                floor[m] = Math.Max(floor.GetValueOrDefault(m), w);
            }

            (from, fromDoc) = (f, oldDoc);
        }

        var covered = pool.Where(e => HeadOf(e) is var h && cp.Watermarks.TryGetValue(h.Member, out var w) && h.Seq > floor.GetValueOrDefault(h.Member) &&
            h.Seq <= w && StoredId(e) != cp.Id).ToList();
        var wrong = GroupState.WrongDocument(id, envs, Envelope(byId[cp.Id]), doc, from is null ? null : Envelope(from), fromDoc,
            covered.Select(Envelope).ToList());
        if (wrong != true)
        {
            return null; // not all of them, or not wrong
        }

        return new WrongProof
        {
            Checkpoint = byId[cp.Id], State = Base64UrlText.Encode(doc), From = from, FromState = fromDoc is null ? null : Base64UrlText.Encode(fromDoc),
            Events = [.. covered.OrderBy(e => HeadOf(e).Member, StringComparer.Ordinal).ThenBy(e => HeadOf(e).Seq).ThenBy(StoredId, StringComparer.Ordinal)],
            OwnerSeq = cp.OwnerSeq,
        };
    }

    // Checks a proof fetched against a copy's events, and says whether it is
    // one the copy keeps: wrong, and of a lower ownerSeq than the one it holds.
    private static bool CheckProof(GroupRecord g, WrongProof p)
    {
        if (g.Wrong is { } held && p.OwnerSeq >= held.OwnerSeq)
        {
            return false;
        }

        var doc = Base64UrlText.Decode(p.State);
        var fromDoc = p.From is null ? null : Base64UrlText.Decode(p.FromState ?? "");
        if (doc is null || (p.From is not null && fromDoc is null) || GroupState.CheckpointOf(Envelope(p.Checkpoint)) is not { } cp ||
            cp.OwnerSeq != p.OwnerSeq)
        {
            return false;
        }

        return GroupState.WrongDocument(g.Id, KeptEvents(g).Select(Envelope).ToList(), Envelope(p.Checkpoint), doc,
            p.From is null ? null : Envelope(p.From), fromDoc, p.Events.Select(Envelope).ToList()) == true;
    }

    // Names the copy's proof to its paired members but one (groups section 6).
    private async Task AnnounceProofAsync(string id, string except, CancellationToken ct)
    {
        List<string> ids = [];
        await _store.ReadAsync(async tx => ids = ProofIds(await GroupOfAsync(tx, id).ConfigureAwait(false)), ct).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return;
        }

        var body = JsonOut.Object(o => o.String("group", id).Strings("proofs", ids));
        foreach (var p in (await GroupPeersAsync(id, except, ct).ConfigureAwait(false)).Where(p => p.Inbound == Inbound.Yes))
        {
            try
            {
                await CallAsync(p, CallGroupPush, body, ct, background: true).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogDebug(e, "msfp: naming a proof failed: {Peer}", p.Id);
            }
        }
    }

    // Fetches, with group-proof, the proofs a member named that this copy
    // lacks, keeps the first that holds, and names it in turn.
    private async Task FetchProofsAsync(string id, PeerRecord p, IReadOnlyList<string> named, CancellationToken ct)
    {
        foreach (var cpId in named)
        {
            List<string> held = [];
            long frozen = 0;
            Checkpoint? known = null;
            await _store.ReadAsync(async tx =>
            {
                var g = await GroupOfAsync(tx, id).ConfigureAwait(false);
                (held, frozen) = (ProofIds(g), FrozenOf(g));
                known = KeptEvents(g).Where(e => StoredId(e) == cpId).Select(e => GroupState.CheckpointOf(Envelope(e))).FirstOrDefault();
            }, ct).ConfigureAwait(false);
            if (held.Contains(cpId) || (known is not null && frozen > 0 && known.OwnerSeq >= frozen))
            {
                continue; // held, or the owner is frozen from as early already
            }

            WrongProof proof;
            try
            {
                proof = await FetchProofAsync(id, p, cpId, ct).ConfigureAwait(false);
            }
            catch (MsfpException e)
            {
                _log.LogDebug(e, "msfp: fetching a proof failed: {Peer}", p.Id);
                continue;
            }

            var kept = false;
            await UpdateGroupAsync(id, g =>
            {
                if (CheckProof(g, proof))
                {
                    (g.Wrong, kept) = (proof, true);
                }
            }, ct).ConfigureAwait(false);
            if (kept)
            {
                await AnnounceProofAsync(id, p.Id, ct).ConfigureAwait(false);
            }
        }
    }

    // Reads a proof by pages with group-proof (groups section 8.5).
    // Errors: Unreachable.
    private async Task<WrongProof> FetchProofAsync(string id, PeerRecord p, string cpId, CancellationToken ct)
    {
        WrongProof? proof = null;
        string? after = null;
        for (var page = 0; page < MaxProofPages; page++)
        {
            var body = JsonOut.Object(o => o.String("group", id).String("checkpoint", cpId).String("after", after));
            var r = await CallAsync(p, CallGroupProof, body, ct, background: true).ConfigureAwait(false);
            if (r.Status != 200)
            {
                throw new MsfpException(MsfpError.Unreachable, r.Problem);
            }

            try
            {
                var ans = ReadAnswerBody(r.Body);
                if (after is null)
                {
                    var cps = ReadEnvelopes(ans.GetArray("checkpoints"));
                    var state = ans.GetString("state");
                    if (cps.Count is 0 or > 2 || string.IsNullOrEmpty(state) || GroupState.CheckpointOf(cps[0]) is not { } c)
                    {
                        throw new MsfpException(MsfpError.Unreachable, "msfp: a group-proof answer without its checkpoint");
                    }

                    proof = new WrongProof { Checkpoint = Stored(cps[0]), State = state, OwnerSeq = c.OwnerSeq };
                    if (cps.Count == 2)
                    {
                        (proof.From, proof.FromState) = (Stored(cps[1]), ans.GetString("from"));
                    }
                }

                proof!.Events.AddRange(ReadEnvelopes(ans.GetArray("events")).Select(Stored));
                var next = ans.GetString("next");
                if (ans.GetBool("more") != true || string.IsNullOrEmpty(next))
                {
                    return proof;
                }

                after = next;
            }
            catch (ProtocolException e)
            {
                throw new MsfpException(MsfpError.Unreachable, e.Message, e);
            }
        }

        throw new MsfpException(MsfpError.Unreachable, "msfp: a proof of too many pages");
    }

    // group-proof (groups section 8.5): the proof this copy holds, the
    // checkpoints and documents first, then the covered events by pages. Its
    // cursor is the place of the next event, with the checkpoint's ID.
    private async Task<Answer> GroupProofServedAsync(CallRequest req, CancellationToken ct)
    {
        string? id;
        string checkpoint, after;
        try
        {
            var body = StrictJson.ReadRequest(req.Body, GroupProofMembers);
            id = body.GetString("group");
            checkpoint = body.GetString("checkpoint") ?? "";
            after = body.GetString("after") ?? "";
        }
        catch (ProtocolException)
        {
            return Answer.Refuse(ProblemType.Invalid);
        }

        var g = await CoMemberAsync(req, id, ct).ConfigureAwait(false);
        if (g is null || !On(req.Peer!, Versions.PartGroups) || g.Wrong is not { } p || StoredId(p.Checkpoint) != checkpoint)
        {
            return Answer.Refuse(ProblemType.NotFound);
        }

        var start = 0;
        if (after.Split('.') is [var n, var cp] && cp == checkpoint &&
            int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at > 0 && at <= p.Events.Count)
        {
            start = at;
        }

        var end = Math.Min(start + SyncPage, p.Events.Count);
        List<StoredEvent> cps = start > 0 ? [] : p.From is null ? [p.Checkpoint] : [p.Checkpoint, p.From];
        return Answer.Ok(JsonOut.Object(o => o
            .Objects("checkpoints", cps.Count > 0 ? cps : null, (w, e) => Envelope(e).WriteTo(w))
            .String("state", start == 0 ? p.State : null)
            .String("from", start == 0 ? p.FromState : null)
            .Objects("events", p.Events.GetRange(start, end - start), (w, e) => Envelope(e).WriteTo(w))
            .Bool("more", end < p.Events.Count)
            .String("next", end < p.Events.Count ? end.ToString(CultureInfo.InvariantCulture) + "." + checkpoint : null)));
    }
}
