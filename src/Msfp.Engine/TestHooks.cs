using Msfp.Protocol;

namespace Msfp;

// What the engine's tests reach (msfp-go's export_test.go).
public sealed partial class MsfpEngine
{
    // A call to a peer as the engine makes it, and the status answered.
    internal async Task<(int Status, byte[] Body)> CallForTestAsync(string id, string call, byte[] body, CancellationToken ct = default)
    {
        var p = await PeerRecordAsync(id, ct).ConfigureAwait(false);
        var r = await CallAsync(p, call, body, ct).ConfigureAwait(false);
        return (r.Status, r.Body);
    }

    // Seals and sends a group mail as the engine does, with any kind and
    // answers: for tests of what a receiver does with mail it never asked
    // for.
    internal Task SendMailForTestAsync(string id, string to, string kind, string? answers, CancellationToken ct = default) =>
        SendMailAsync(id, to, kind, answers, ct);

    // Notes a use of a peer's playback here, as a media request would.
    internal void TouchForTest(string id)
    {
        LivePlayback? pb;
        lock (_plays)
        {
            _plays.ById.TryGetValue(id, out pb);
        }

        if (pb is not null)
        {
            Used(pb);
        }
    }

    // Signs an event of this server's in a group as given (its seq and date
    // untouched, nothing checked): for tests of what a copy keeps from a
    // member that floods it.
    internal GroupEnvelope SignGroupEventForTest(string id, GroupEvent ev)
    {
        var me = Base64UrlText.Encode(Current().Public());
        return GroupEvents.Sign(Current(), ev with { Group = id, Signer = me, Member = me }).Envelope;
    }

    // Calls group-sync on a peer for a group, as the engine does.
    internal async Task SyncWithForTestAsync(string group, string id, CancellationToken ct = default) =>
        await SyncWithAsync(group, await PeerRecordAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    // Drops every event of this server's copy of a group, and its state
    // document, and keeps the rest (its keys among them).
    internal Task EmptyGroupForTestAsync(string id) => UpdateGroupAsync(id, g =>
    {
        g.Events = [];
        g.Held = null;
        g.Waiting = null;
        g.Document = null;
        g.Synced = null;
    }, default);

    // This server's current key.
    internal byte[] PublicKeyForTest => Current().Public();

    // The mail a group's copy keeps.
    internal async Task<List<GroupEnvelope>> GroupMailForTestAsync(string id)
    {
        GroupRecord? g = null;
        await _store.ReadAsync(async tx => g = await ((IGroupsTx)tx).GroupAsync(id).ConfigureAwait(false), default).ConfigureAwait(false);
        return (g?.Mail ?? []).Select(Envelope).ToList();
    }

    // Drops the mail a group's copy keeps, as if pushed out by others'.
    internal Task DropGroupMailForTestAsync(string id) => UpdateGroupAsync(id, g => g.Mail = null, default);

    // Whether a key is recorded blocked.
    internal async Task<bool> BlockedForTestAsync(byte[] key)
    {
        var blocked = false;
        await _store.ReadAsync(async tx => blocked = await tx.ForgottenAsync(System.Security.Cryptography.SHA256.HashData(key)).ConfigureAwait(false) is { Blocked: true }, default)
            .ConfigureAwait(false);
        return blocked;
    }
}
