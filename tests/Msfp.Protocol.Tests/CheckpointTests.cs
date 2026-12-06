using System.Text.Json.Nodes;

namespace Msfp.Protocol.Tests;

/// <summary>
/// Proposal 20 against msfp-spec's vectors/v0/groups.json: overflow, the
/// checkpoint and its state document, lines, the selected checkpoint and the
/// proofs against the owner (msfp-go's wire/checkpoints_test.go).
/// </summary>
public sealed class CheckpointTests
{
    private static GroupEnvelope Env(JsonObject e) => new() { Event = e.Str("event"), Signature = e.Str("signature") };

    private static (JsonObject V, string Group, List<GroupEnvelope> Valid) Load()
    {
        var v = TestVectors.Load("msfp/v0/groups.json");
        var valid = v["events"]!.AsArray().Select(e => e!.AsObject()).Where(e => e.Valid()).Select(Env).ToList();
        return (v, v.Str("group"), valid);
    }

    [Fact]
    public void Overflow()
    {
        var (v, group, _) = Load();
        var cases = v["overflow"]!.AsArray().Select(c => c!.AsObject()).ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            var day = GroupState.OverflowDay(group, c.Str("member"), c["events"]!.AsArray().Select(e => Env(e!.AsObject())));
            var got = day is { } d ? DateTimeOffset.FromUnixTimeSeconds(d).UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "";
            Assert.True(day.HasValue == c["overflow"]!.GetValue<bool>() && got == c.Str("day"), $"{c.Str("name")}: overflow on {got}, want {c.Str("day")}");
        }
    }

    [Fact]
    public void Lines()
    {
        var (v, group, valid) = Load();
        foreach (var c in v["lines"]!.AsArray().Select(c => c!.AsObject()))
        {
            var cps = GroupState.Checkpoints(group, valid.Concat(c["checkpoints"]!.AsArray().Select(e => Env(e!.AsObject()))));
            var want = c["lines"]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<long>());
            Assert.Equal(want.OrderBy(kv => kv.Key, StringComparer.Ordinal), GroupState.Lines(cps).OrderBy(kv => kv.Key, StringComparer.Ordinal));
            Assert.Equal(c.Str("selected"), GroupState.Selected(cps)?.Id);
            var proofs = GroupState.OwnerProofs(cps).Select(p => p.Kind + " " + string.Join(" ", p.Ids));
            var wantProofs = c["proofs"]!.AsArray().Select(p => p!["kind"]!.GetValue<string>() + " " + string.Join(" ", p["ids"]!.AsArray().Select(i => i!.GetValue<string>())));
            Assert.Equal(wantProofs, proofs);
        }
    }

    // The vectors' checkpoint: its hashes, its document as the state of the
    // valid events gives it, the builder's, and a replay from it that gives
    // that state again.
    [Fact]
    public void CheckpointVector()
    {
        var (v, group, valid) = Load();
        var c = v["checkpoint"]!.AsObject();
        var doc = System.Text.Encoding.UTF8.GetBytes(c.Str("document"));
        Assert.Equal(c.Str("state"), StateDocument.Hash(doc));
        Assert.Equal(c.Str("covered"), GroupState.CoveredHash(c["coveredIds"]!.AsArray().Select(i => i!.GetValue<string>())));
        var want = StateDocument.Read(doc).Bytes();

        var (full, _) = GroupState.Compute(group, valid);
        Assert.Equal(want, StateDocument.Read(full.Document(StateDocument.Read(doc).OwnerSeq)).Bytes());

        var watermarks = c["watermarks"]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<long>(), StringComparer.Ordinal);
        var (built, covered) = GroupState.CheckpointDocument(group, valid, null, watermarks, 10);
        Assert.Equal(c.Str("covered"), covered);
        Assert.Equal(want, StateDocument.Read(built).Bytes());

        var cpEvent = c["event"]!.AsObject();
        var (from, results) = GroupState.Compute(group, [.. valid, Env(cpEvent)], doc);
        Assert.Equal(cpEvent.Str("id"), from.SelectedCheckpoint);
        Assert.Equal(GroupVerdict.Counted, results[cpEvent.Str("id")].Verdict);
        var retired = results.Values.Where(r => r.Verdict == GroupVerdict.Retired).ToList();
        Assert.NotEmpty(retired);
        Assert.All(retired, r => Assert.True(r.Event.Seq <= watermarks.GetValueOrDefault(r.Event.Member)));

        Assert.Equal(full.Owner, from.Owner);
        Assert.Equal(full.Heir, from.Heir);
        Assert.Equal(full.Name, from.Name);
        Assert.Equal(full.Settings, from.Settings);
        var settings = v["state"]!["settings"]!.AsObject();
        Assert.Equal(new GroupSettings(settings["waitDays"]!.GetValue<long>(), settings["capPerDay"]!.GetValue<long>()), from.Settings);
        Assert.Equal(full.Banned.Keys.Order(StringComparer.Ordinal), from.Banned.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(full.Excluded, from.Excluded);
        Assert.Equal(full.Members.Keys.Order(StringComparer.Ordinal), from.Members.Keys.Order(StringComparer.Ordinal));
        foreach (var (id, m) in full.Members)
        {
            var f = from.Members[id];
            // Invited again after its second profile: the full replay names
            // it as the joined does; from a checkpoint, its latest profile
            // is in force (section 3.3).
            var name = m.Name == "E" ? "E, again" : m.Name;
            Assert.Equal((m.Key, name, m.Admin, m.InvitedBy, m.Joined), (f.Key, f.Name, f.Admin, f.InvitedBy, f.Joined));
            Assert.Equal(m.EncryptionKey ?? [], f.EncryptionKey ?? []);
            if (id != from.Owner)
            {
                Assert.Equal(full.Seq(id), from.Seq(id)); // the owner's checkpoint is its next seq
            }
        }

        // Without the document, the checkpoint changes nothing.
        var (plain, _) = GroupState.Compute(group, [.. valid, Env(cpEvent)], null);
        Assert.Equal(full.Members.Keys.Order(StringComparer.Ordinal), plain.Members.Keys.Order(StringComparer.Ordinal));
    }
}
