using System.Text.Json.Nodes;
using Msfp.Protocol;

namespace Msfp.Tests;

// What a copy of a group keeps at most, and the group fixes that go with
// it (msfp-go's groups_caps_test.go): caps on events and mail, the state
// kept while the events are the same, group-pair's admission a lookup,
// expired and handled mail, dates that follow seqs, codes checked at use,
// blocks kept until an operator accepts, unsettled pairings, group-sync's
// order and cursor.
public sealed class GroupCapsTests
{
    private static async Task<TestServer> ServerAsync(Network net, string name, FakeTime? clock = null) =>
        await TestServer.StartAsync(net, $"https://{name.ToLowerInvariant()}.example.org", name, clock: clock);

    private static async Task SettleAsync(params TestServer[] servers)
    {
        for (var i = 0; i < 8; i++)
        {
            foreach (var s in servers)
            {
                await s.WaitAsync();
            }

            await Task.Delay(20);
        }
    }

    private static async Task JoinGroupAsync(TestServer inviter, TestServer member, string group, params TestServer[] others)
    {
        var (code, _) = await inviter.Engine.MakeCodeWithAsync(new CodeOptions { Group = group });
        await member.Engine.RedeemCodeAsync(code);
        var ours = (await inviter.Engine.PeersAsync()).Single(p => p.State == PeerState.Ours);
        await inviter.Engine.AcceptAsync(ours.Id);
        await SettleAsync([inviter, member, .. others]);
    }

    private static async Task<(TestServer A, TestServer B, TestServer N, GroupView G)> TrioAsync(Network net, FakeTime? clock = null)
    {
        var a = await ServerAsync(net, "A", clock);
        var b = await ServerAsync(net, "B", clock);
        var n = await ServerAsync(net, "N", clock);
        var g = await a.Engine.CreateGroupAsync("Family");
        await JoinGroupAsync(a, b, g.Id);
        await JoinGroupAsync(a, n, g.Id, b);
        await SettleAsync(a, b, n);
        return (a, b, n, g);
    }

    private static async Task<PeerView?> PeerNamedAsync(TestServer s, string name) =>
        (await s.Engine.PeersAsync()).FirstOrDefault(p => p.Name == name);

    private static string MemberNamed(GroupView v, string name) => v.Members.First(m => m.Name == name).Id;

    private static async Task<List<GroupEnvelope>> EnvelopesAsync(TestServer s, string id)
    {
        var g = await s.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(id), default);
        return g is null ? [] : g.Events.Concat(g.Held ?? []).Select(e => new GroupEnvelope { Event = e.Event, Signature = e.Signature }).ToList();
    }

    // A member flooding its neighbours' copies: 100 events of one member a
    // day, 10 of them profiles, and one more as the proof of its overflow;
    // 100 not ready per member (groups section 3.2). The state is computed once while the events are the same.
    [Fact]
    public async Task EventCaps()
    {
        var net = new Network();
        var clock = new FakeTime(1800000000);
        using var a = await ServerAsync(net, "A", clock);
        var g = await a.Engine.CreateGroupAsync("Family");
        var basis = await EnvelopesAsync(a, g.Id); // founded, A's profile
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        List<GroupEnvelope> Flood(long from, int n, string type) =>
            Enumerable.Range(0, n).Select(i => a.Engine.SignGroupEventForTest(g.Id, new GroupEvent { Type = type, Seq = from + i, Date = now, Name = "A" })).ToList();
        async Task<TestServer> CopyAsync(string name)
        {
            var c = await ServerAsync(net, name, clock);
            await c.Engine.SeedGroupAsync(g.Id);
            await c.Engine.ReceiveAsync(g.Id, basis, [], "", default);
            return c;
        }

        using var c = await CopyAsync("C");
        await c.Engine.ReceiveAsync(g.Id, Flood(3, 150, "x-note"), [], "", default);
        Assert.Equal(101, (await EnvelopesAsync(c, g.Id)).Count);
        using var d = await CopyAsync("D");
        await d.Engine.ReceiveAsync(g.Id, Flood(3, 20, GroupEvents.Profile), [], "", default);
        Assert.Equal(12, (await EnvelopesAsync(d, g.Id)).Count);
        using var f = await CopyAsync("F");
        clock.Advance(TimeSpan.FromDays(1));
        now = clock.GetUtcNow().ToUnixTimeSeconds();
        await f.Engine.ReceiveAsync(g.Id, Flood(1000, 150, "x-note"), [], "", default);
        Assert.Equal(102, (await EnvelopesAsync(f, g.Id)).Count);
        var before = f.Engine.ComputesForTest;
        for (var i = 0; i < 5; i++)
        {
            await f.Engine.GroupAsync(g.Id);
        }

        Assert.Equal(before, f.Engine.ComputesForTest);
    }

    // A member over its day's cap: the copy keeps one event more, the proof,
    // and the member is out of the group, whatever order the events came in
    // (groups section 3.2).
    [Fact]
    public async Task Overflow()
    {
        var net = new Network();
        var clock = new FakeTime(1800000000);
        var (a, b, n, g) = await TrioAsync(net, clock);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        var bId = MemberNamed(await b.Engine.GroupAsync(g.Id), "B");
        var (s, _) = GroupState.Compute(g.Id, await EnvelopesAsync(b, g.Id));
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var flood = Enumerable.Range(0, 110)
            .Select(i => b.Engine.SignGroupEventForTest(g.Id, new GroupEvent { Type = "x-note", Seq = s.Highest(bId) + 1 + i, Date = now + i })).ToList();
        var orders = new[] { flood, Enumerable.Reverse(flood).ToList() };
        for (var i = 0; i < orders.Length; i++)
        {
            var order = orders[i];
            using var c = await ServerAsync(net, $"C{i}", clock);
            await c.Engine.SeedGroupAsync(g.Id);
            await c.Engine.ReceiveAsync(g.Id, await EnvelopesAsync(a, g.Id), [], "", default);
            await c.Engine.ReceiveAsync(g.Id, order, [], "", default);
            var envs = await EnvelopesAsync(c, g.Id);
            Assert.Equal(now - (now % 86400), GroupState.OverflowDay(g.Id, bId, envs));
            var (st, _) = GroupState.Compute(g.Id, envs);
            Assert.DoesNotContain(bId, st.Members.Keys);
            Assert.Contains(bId, st.Excluded);
        }
    }

    // A recent ban of the owner's doesn't hold its checkpoint up (groups
    // section 3.7, decision 18): its target is raised up to the ban's
    // lastSeq, its last 30 days included, so that the ban is replayed in the
    // document.
    [Fact]
    public async Task CheckpointRecentBan()
    {
        var net = new Network();
        var clock = new FakeTime(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var (a, b, n, g) = await TrioAsync(net, clock);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        for (var i = 0; i < 20; i++)
        {
            await a.Engine.SetGroupSettingsAsync(g.Id, $"Family {i}", GroupSettings.Default);
        }

        await SettleAsync(a, b, n);
        clock.Advance(TimeSpan.FromDays(31));
        var bId = MemberNamed(await b.Engine.GroupAsync(g.Id), "B");
        var (s, _) = GroupState.Compute(g.Id, await EnvelopesAsync(b, g.Id));
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var notes = Enumerable.Range(0, 2)
            .Select(i => b.Engine.SignGroupEventForTest(g.Id, new GroupEvent { Type = "x-note", Seq = s.Highest(bId) + 1 + i, Date = now })).ToList();
        foreach (var c in new[] { a, n })
        {
            await c.Engine.ReceiveAsync(g.Id, notes, [], "", default);
        }

        a.Engine.CheckpointAbove = 10;
        await a.Engine.BanAsync(g.Id, bId);
        await SettleAsync(a, n);
        var sel = GroupState.Selected(GroupState.Checkpoints(g.Id, await EnvelopesAsync(a, g.Id)));
        Assert.NotNull(sel);
        Assert.Equal(s.Highest(bId) + 2, sel.Watermarks.GetValueOrDefault(bId));
        foreach (var c in new[] { a, n })
        {
            var r = await c.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
            Assert.Null(r!.Wrong);
            Assert.Equal(2, (await c.Engine.GroupAsync(g.Id)).Members.Count);
        }
    }

    // The owner sums the list up in a checkpoint once it keeps too many
    // events above the line: the members take it with its state document
    // from group-sync, keep of what it retires only what a copy keeps, and
    // the group goes on (groups section 3.7).
    [Fact]
    public async Task Checkpoint()
    {
        var net = new Network();
        var clock = new FakeTime(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var (a, b, n, g) = await TrioAsync(net, clock);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        for (var i = 0; i < 20; i++)
        {
            await a.Engine.SetGroupSettingsAsync(g.Id, $"Family {i}", GroupSettings.Default);
        }

        await SettleAsync(a, b, n);
        clock.Advance(TimeSpan.FromDays(31));
        a.Engine.CheckpointAbove = 10;
        await a.Engine.SetGroupSettingsAsync(g.Id, "Family, summed up", GroupSettings.Default);
        await SettleAsync(a, b, n);
        var docs = new List<string>();
        foreach (var c in new[] { a, b, n })
        {
            var r = await c.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
            Assert.False(string.IsNullOrEmpty(r!.Document), "no state document");
            docs.Add(r.Document);
            var (st, results) = GroupState.Compute(g.Id, await EnvelopesAsync(c, g.Id), Base64UrlText.Decode(r.Document));
            Assert.NotEqual("", st.SelectedCheckpoint);
            Assert.Equal(GroupVerdict.Counted, results[st.SelectedCheckpoint].Verdict);
            var retired = results.Values.Where(x => x.Verdict == GroupVerdict.Retired).ToList();
            Assert.True(retired.Count >= 20, $"{retired.Count} events retired");
            Assert.All(retired, x => Assert.True(x.Standing));
            var v = await c.Engine.GroupAsync(g.Id);
            Assert.Equal(("Family, summed up", 3), (v.Name, v.Members.Count));
            Assert.Null(r.Wrong); // an honest checkpoint proves nothing
        }

        Assert.Single(docs.Distinct());
        // After it: the owner's events count, and reach the members.
        await a.Engine.SetGroupSettingsAsync(g.Id, "Family, after", GroupSettings.Default);
        await SettleAsync(a, b, n);
        Assert.Equal("Family, after", (await b.Engine.GroupAsync(g.Id)).Name);
        Assert.Equal("Family, after", (await n.Engine.GroupAsync(g.Id)).Name);
        // A later checkpoint starts from the one selected before, which its
        // from names: the copies replay its covered events from that
        // document, and find nothing wrong.
        for (var i = 0; i < 20; i++)
        {
            await a.Engine.SetGroupSettingsAsync(g.Id, $"Family again {i}", GroupSettings.Default);
        }

        await SettleAsync(a, b, n);
        clock.Advance(TimeSpan.FromDays(31));
        await a.Engine.SetGroupSettingsAsync(g.Id, "Family, summed up twice", GroupSettings.Default);
        await SettleAsync(a, b, n);
        var sel = GroupState.Selected(GroupState.Checkpoints(g.Id, await EnvelopesAsync(a, g.Id)))!;
        Assert.NotEqual("", sel.From);
        Assert.NotEqual(sel.Id, sel.From);
        foreach (var c in new[] { a, b, n })
        {
            var r = await c.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
            Assert.Null(r!.Wrong);
            Assert.Equal("Family, summed up twice", (await c.Engine.GroupAsync(g.Id)).Name);
        }

        // A newcomer's copy, from nothing: group-sync gives it the checkpoint
        // and its document, and the same state.
        using var newcomer = await ServerAsync(net, "C", clock);
        await JoinGroupAsync(a, newcomer, g.Id, b, n);
        var vc = await newcomer.Engine.GroupAsync(g.Id);
        Assert.Equal(("Family, summed up twice", 4), (vc.Name, vc.Members.Count));
    }

    // A checkpoint over a wrong document (groups section 3.7): B, which
    // holds every event it covers, finds it and names it; N fetches it from B
    // with group-proof and checks it; A's own copy takes it too. Each freezes
    // the owner: its later events don't count.
    [Fact]
    public async Task WrongDocument()
    {
        var net = new Network();
        var clock = new FakeTime(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var (a, b, n, g) = await TrioAsync(net, clock);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        for (var i = 0; i < 5; i++)
        {
            await a.Engine.SetGroupSettingsAsync(g.Id, $"Family {i}", GroupSettings.Default);
        }

        await SettleAsync(a, b, n);
        clock.Advance(TimeSpan.FromDays(31));

        // A sums its own events up, then signs over a document renamed.
        var envs = await EnvelopesAsync(a, g.Id);
        var (s, _) = GroupState.Compute(g.Id, envs, null);
        var me = Base64UrlText.Encode(a.Engine.PublicKeyForTest);
        var wm = new Dictionary<string, long>(StringComparer.Ordinal) { [me] = s.Highest(me) };
        var (doc, covered) = GroupState.CheckpointDocument(g.Id, envs, null, wm, s.OwnerSeq + 1);
        var bad = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(doc)
            .Replace("\"name\":\"Family 4\"", "\"name\":\"Family, as A alone says\"", StringComparison.Ordinal));
        Assert.False(bad.AsSpan().SequenceEqual(doc));
        GroupEnvelope Cp(byte[] d) => a.Engine.SignGroupEventForTest(g.Id, new GroupEvent
        {
            Type = GroupEvents.Checkpoint, Seq = s.Highest(me) + 1, Date = clock.GetUtcNow().ToUnixTimeSeconds(), OwnerSeq = s.OwnerSeq + 1,
            Watermarks = wm, State = StateDocument.Hash(d), Covered = covered,
        });
        var mine = envs.Where(e => GroupEvents.Read(e) is var (ev, _, _) && ev.Member == me).ToList(); // what it covers
        Assert.False(GroupState.WrongDocument(g.Id, envs, Cp(doc), doc, null, null, mine)); // the honest one proves nothing
        Assert.True(GroupState.WrongDocument(g.Id, envs, Cp(bad), bad, null, null, mine));
        // The same checkpoint signed by B, a member: no proof against A.
        var forged = b.Engine.SignGroupEventForTest(g.Id, new GroupEvent
        {
            Type = GroupEvents.Checkpoint, Seq = 1000, Date = clock.GetUtcNow().ToUnixTimeSeconds(), OwnerSeq = s.OwnerSeq + 1,
            Watermarks = wm, State = StateDocument.Hash(bad), Covered = covered,
        });
        Assert.Null(GroupState.WrongDocument(g.Id, envs, forged, bad, null, null, mine));

        await b.Engine.ReceiveAsync(g.Id, [Cp(bad)], [], "", default, Base64UrlText.Encode(bad));
        await SettleAsync(a, b, n);
        foreach (var c in new[] { a, b, n })
        {
            var r = await c.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
            Assert.NotNull(r!.Wrong);
            Assert.Equal(s.OwnerSeq + 1, r.Wrong.OwnerSeq);
            Assert.NotEmpty(r.Wrong.Events);
        }

        // Frozen everywhere: A refuses its own owner event; one signed by
        // hand counts on no copy.
        await Assert.ThrowsAsync<MsfpException>(() => a.Engine.SetGroupSettingsAsync(g.Id, "Family, after", GroupSettings.Default));
        var after = a.Engine.SignGroupEventForTest(g.Id, new GroupEvent
        {
            Type = GroupEvents.Settings, Seq = s.Highest(me) + 2, Date = clock.GetUtcNow().ToUnixTimeSeconds(), OwnerSeq = s.OwnerSeq + 2,
            Name = "Family, after",
        });
        foreach (var c in new[] { b, n })
        {
            await c.Engine.ReceiveAsync(g.Id, [after], [], "", default);
            Assert.NotEqual("Family, after", (await c.Engine.GroupAsync(g.Id)).Name);
            // Unfrozen, the same events would rename it.
            var r = await c.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
            var (unfrozen, _) = GroupState.ComputeFrozen(g.Id, [.. await EnvelopesAsync(c, g.Id), after], Base64UrlText.Decode(r!.Document!), 0);
            Assert.Equal("Family, after", unfrozen.Name);
        }
    }

    // group-pair's admission is a lookup in the members' keys, never a
    // replay (groups section 8).
    [Fact]
    public async Task PairAdmissionLookup()
    {
        var net = new Network();
        var (a, b, n, g) = await TrioAsync(net);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        var ga = await a.Engine.GroupAsync(g.Id);
        Assert.True(await a.Engine.GroupMemberKeyForTestAsync(Base64UrlText.Decode(MemberNamed(ga, "B"))!));
        var before = a.Engine.ComputesForTest;
        for (var i = 0; i < 20; i++)
        {
            Assert.False(await a.Engine.GroupMemberKeyForTestAsync(MsfpKey.Generate().Public()));
        }

        Assert.Equal(before, a.Engine.ComputesForTest);
    }

    // Mail is capped per sender: twice the members (groups section 5). A
    // mail to this server it handled isn't kept again if it comes back
    // after being pushed out.
    [Fact]
    public async Task MailCaps()
    {
        var net = new Network();
        var (a, b, n, g) = await TrioAsync(net);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        var gb = await b.Engine.GroupAsync(g.Id);
        var nId = MemberNamed(gb, "N");
        for (var i = 0; i < 20; i++)
        {
            await b.Engine.SendMailForTestAsync(g.Id, nId, "request", null);
        }

        await SettleAsync(a, b, n);
        var fromB = (await a.Engine.GroupMailForTestAsync(g.Id)).Count(m => GroupEvents.PeekMail(m)?.From == MemberNamed(gb, "B"));
        Assert.InRange(fromB, 0, 6);

        gb = await b.Engine.GroupAsync(g.Id);
        var request = gb.Requests.Single(r => r.From == nId).Mail;
        var mail = await n.Engine.GroupMailForTestAsync(g.Id);
        await b.Engine.RefuseRequestAsync(g.Id, request);
        await b.Engine.LiftRefusalAsync(g.Id, nId);
        await b.Engine.DropGroupMailForTestAsync(g.Id);
        await b.Engine.ReceiveAsync(g.Id, [], mail, "", default);
        await SettleAsync(a, b, n);
        Assert.DoesNotContain((await b.Engine.GroupAsync(g.Id)).Requests, r => r.Mail == request);
    }

    // A request answered after it expired: its sender refuses the
    // group-pair (groups section 8.3), and the two aren't linked.
    [Fact]
    public async Task RequestExpired()
    {
        var net = new Network();
        var clock = new FakeTime(1800000000);
        var (a, b, n, g) = await TrioAsync(net, clock);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        var request = Assert.Single((await b.Engine.GroupAsync(g.Id)).Requests);
        clock.Advance(GroupEvents.MailLifetime + TimeSpan.FromHours(1));
        await Assert.ThrowsAsync<MsfpException>(() => b.Engine.AcceptRequestAsync(g.Id, request.Mail));
        await SettleAsync(a, b, n);
        Assert.NotEqual(PeerState.Paired, (await PeerNamedAsync(n, "B"))?.State);
    }

    // A member's clock set back: its next event is dated no earlier than
    // its last, and counts (groups section 3.5, dates follow seqs).
    [Fact]
    public async Task ClockBack()
    {
        var net = new Network();
        var clock = new FakeTime(1800000000);
        using var a = await ServerAsync(net, "A", clock);
        var g = await a.Engine.CreateGroupAsync("Family");
        clock.Advance(TimeSpan.FromHours(-48));
        await a.Engine.SetGroupSettingsAsync(g.Id, "Family, later", GroupSettings.Default);
        Assert.Equal("Family, later", (await a.Engine.GroupAsync(g.Id)).Name);
    }

    // A group code stops working when its maker loses the right to invite
    // (groups section 2): checked when it is used.
    [Fact]
    public async Task CodeAfterRoleLost()
    {
        var net = new Network();
        var (a, b, n, g) = await TrioAsync(net);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        var bId = MemberNamed(await a.Engine.GroupAsync(g.Id), "B");
        await a.Engine.SetAdminAsync(g.Id, bId, true);
        await SettleAsync(a, b, n);
        var (code, _) = await b.Engine.MakeCodeWithAsync(new CodeOptions { Group = g.Id });
        await a.Engine.SetAdminAsync(g.Id, bId, false);
        await SettleAsync(a, b, n);
        using var c = await ServerAsync(net, "C");
        await Assert.ThrowsAsync<MsfpException>(() => c.Engine.RedeemCodeAsync(code));
        Assert.Null(await PeerNamedAsync(b, "C"));
    }

    // Redeeming a code doesn't lift a block: only the operator's acceptance
    // does; a refusal leaves it (MSFP core section 7.4).
    [Fact]
    public async Task BlockKeptUntilAccepted()
    {
        var net = new Network();
        using var a = await ServerAsync(net, "A");
        using var x = await ServerAsync(net, "X");
        async Task<PeerView> RedeemAsync()
        {
            var (code, _) = await a.Engine.MakeCodeAsync("for X");
            await x.Engine.RedeemCodeAsync(code);
            await SettleAsync(a, x);
            return (await PeerNamedAsync(a, "X"))!;
        }

        await a.Engine.AcceptAsync((await RedeemAsync()).Id);
        await a.Engine.BlockPeerAsync((await PeerNamedAsync(a, "X"))!.Id);
        var key = x.Engine.PublicKeyForTest;
        Assert.True(await a.Engine.BlockedForTestAsync(key));
        var waiting = await RedeemAsync();
        Assert.True(await a.Engine.BlockedForTestAsync(key));
        await a.Engine.EndAsync(waiting.Id);
        Assert.True(await a.Engine.BlockedForTestAsync(key));
        waiting = await RedeemAsync();
        await a.Engine.AcceptAsync(waiting.Id);
        Assert.False(await a.Engine.BlockedForTestAsync(key));
    }

    // A request from a member this server holds in a pairing not settled
    // yet is dropped: the pairing doesn't gain the group (groups section
    // 4.1).
    [Fact]
    public async Task RequestFromUnsettled()
    {
        var net = new Network();
        var (a, b, n, g) = await TrioAsync(net);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        foreach (var r in (await b.Engine.GroupAsync(g.Id)).Requests)
        {
            await b.Engine.RefuseRequestAsync(g.Id, r.Mail);
            await b.Engine.LiftRefusalAsync(g.Id, r.From);
        }

        var (code, _) = await n.Engine.MakeCodeAsync("for B");
        await b.Engine.RedeemCodeAsync(code);
        await SettleAsync(b, n);
        await n.Engine.DropGroupMailForTestAsync(g.Id);
        var gn = await n.Engine.GroupAsync(g.Id);
        await n.Engine.SendMailForTestAsync(g.Id, MemberNamed(gn, "B"), "request", null);
        await SettleAsync(a, b, n);
        Assert.DoesNotContain(g.Id, (await PeerNamedAsync(b, "N"))?.Groups ?? []);
    }

    // group-sync's answer is sorted by member, then seq, before its cap
    // (groups section 8.1).
    [Fact]
    public async Task SyncSorted()
    {
        var net = new Network();
        var (a, b, n, g) = await TrioAsync(net);
        using var _a = a;
        using var _b = b;
        using var _n = n;
        var onA = (await PeerNamedAsync(b, "A"))!;
        var (status, body) = await b.Engine.CallForTestAsync(onA.Id, "group-sync",
            System.Text.Encoding.UTF8.GetBytes("{\"group\":\"" + g.Id + "\",\"have\":{}}"));
        Assert.Equal(200, status);
        var heads = JsonNode.Parse(body)!["events"]!.AsArray().Select(e =>
        {
            var p = JsonNode.Parse(Base64UrlText.Decode(e!["event"]!.GetValue<string>())!)!;
            return (Member: p["member"]!.GetValue<string>(), Seq: p["seq"]!.GetValue<long>());
        }).ToList();
        Assert.True(heads.Count >= 5);
        Assert.Equal(heads.OrderBy(h => h.Member, StringComparer.Ordinal).ThenBy(h => h.Seq).ToList(), heads);
    }

    // group-sync pages with a cursor (groups section 8.1): every event
    // once, the state document on the first page, and a copy from nothing
    // gets the whole list by group-sync alone.
    [Fact]
    public async Task GroupSyncCursor()
    {
        var net = new Network();
        var clock = new FakeTime(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // A alone signs more than a page of owner events (pages of 25
        // here), which a copy keeps once retired. B joins after.
        using var a = await ServerAsync(net, "A", clock);
        var g = await a.Engine.CreateGroupAsync("Family");
        a.Engine.SyncPage = 25;
        for (var i = 0; i < 60; i++)
        {
            await a.Engine.SetGroupSettingsAsync(g.Id, $"Family {i}", GroupSettings.Default);
        }

        clock.Advance(TimeSpan.FromDays(31));
        a.Engine.CheckpointAbove = 10;
        using var b = await ServerAsync(net, "B", clock);
        b.Engine.SyncPage = 25;
        await JoinGroupAsync(a, b, g.Id);
        await SettleAsync(a, b);
        var ra = await a.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
        Assert.False(string.IsNullOrEmpty(ra!.Document), "no state document");
        Assert.True(ra.Events.Count > 50, $"{ra.Events.Count} events kept");
        static List<string> Ids(IEnumerable<GroupEnvelope> envs) =>
            envs.Select(e => GroupEvents.Id(Base64UrlText.Decode(e.Event)!)).Order(StringComparer.Ordinal).ToList();
        var all = Ids(await EnvelopesAsync(a, g.Id));

        // Pages, by hand: every event once, the state document on the first.
        var onA = (await PeerNamedAsync(b, "A"))!;
        var got = new List<GroupEnvelope>();
        string? after = null;
        var pages = 0;
        while (true)
        {
            var req = new JsonObject { ["group"] = g.Id, ["have"] = new JsonObject(), ["checkpoint"] = "another" };
            if (after is not null)
            {
                req["after"] = after;
            }

            var (status, body) = await b.Engine.CallForTestAsync(onA.Id, "group-sync", System.Text.Encoding.UTF8.GetBytes(req.ToJsonString()));
            Assert.Equal(200, status);
            var ans = JsonNode.Parse(body)!;
            Assert.Equal(pages == 0, ans["state"] is not null);
            got.AddRange(ans["events"]!.AsArray().Select(e => new GroupEnvelope { Event = e!["event"]!.GetValue<string>(), Signature = e["signature"]!.GetValue<string>() }));
            pages++;
            if (ans["more"]?.GetValue<bool>() != true)
            {
                break;
            }

            after = ans["next"]?.GetValue<string>();
            Assert.False(string.IsNullOrEmpty(after) || pages > 10, $"page {pages}: more without next");
        }

        Assert.True(pages >= 2, $"{pages} pages");
        Assert.Equal(all, Ids(got));

        // B's copy from nothing, by group-sync alone: it takes the
        // checkpoint from the first page, and still gets the rest.
        await b.Engine.EmptyGroupForTestAsync(g.Id);
        await b.Engine.SyncWithForTestAsync(g.Id, onA.Id);
        ra = await a.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
        var rb = await b.Store.ReadAsync(async tx => await ((IGroupsTx)tx).GroupAsync(g.Id), default);
        Assert.Equal(Ids(await EnvelopesAsync(a, g.Id)), Ids(await EnvelopesAsync(b, g.Id)));
        Assert.Equal(ra!.Document, rb!.Document);
    }
}
