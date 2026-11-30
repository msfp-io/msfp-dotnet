using Msfp.Protocol;

namespace Msfp.Tests;

/// <summary>This server's calls to its peers: background calls back off, PanelOpen asks peers in state theirs.</summary>
public sealed class CallTests
{
    // After a call the peer didn't answer, calls made in the background hold
    // off (MSFP core section 8.3), 2 seconds give or take a quarter, then twice
    // as long each time; the operator's calls go all the same.
    [Fact]
    public async Task BackgroundCallsBackOff()
    {
        var net = new Network();
        var clock = new FakeTime(1800000000);
        var a = await TestServer.StartAsync(net, "https://a.example.org", clock: clock);
        var b = await TestServer.StartAsync(net, "https://b.example.org", clock: clock);
        var (bOnA, _) = await Kit.LinkAsync(a, b);
        net.Remove(b.Host);
        async Task<MsfpError> Background() =>
            (await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA, background: true, CancellationToken.None))).Code;

        Assert.Equal(MsfpError.Unreachable, await Background());
        Assert.Equal(MsfpError.BackingOff, await Background());
        Assert.Equal(MsfpError.Unreachable, (await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA))).Code);
        // Two unanswered: 4 seconds, give or take a quarter.
        clock.Advance(TimeSpan.FromSeconds(2.9));
        Assert.Equal(MsfpError.BackingOff, await Background());
        clock.Advance(TimeSpan.FromSeconds(2.2));
        Assert.Equal(MsfpError.Unreachable, await Background());
        // Three: 8 seconds.
        clock.Advance(TimeSpan.FromSeconds(5.9));
        Assert.Equal(MsfpError.BackingOff, await Background());
        clock.Advance(TimeSpan.FromSeconds(4.2));
        Assert.Equal(MsfpError.Unreachable, await Background());
        // Answered again: no holding off.
        net.Add(b.Host, b.Engine);
        await a.Engine.CheckAsync(bOnA);
        await a.Engine.CheckAsync(bOnA, background: true, CancellationToken.None);
    }

    // A request cancelled while it waits for the all-gate (the server full)
    // gives its peer's slot back: the peer's slots are as they were.
    [Fact]
    public async Task CancelledWaitForTheServerFreesThePeersSlot()
    {
        var l = new CallLimiter(new CallLimits { PeerAtOnce = 2, AllAtOnce = 2, QueueWait = TimeSpan.FromSeconds(30) }.WithDefaults());
        var (x, _) = await l.SlotsAsync("other", CancellationToken.None);
        var (y, _) = await l.SlotsAsync("other", CancellationToken.None);
        Assert.NotNull(x);
        Assert.NotNull(y);
        for (var i = 0; i < 2; i++)
        {
            using var cts = new CancellationTokenSource();
            var waiting = l.SlotsAsync("peer", cts.Token);
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        x!();
        y!();
        // Both of the peer's slots are free again: two at once go in, at once.
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.NotNull((await l.SlotsAsync("peer", soon.Token)).Free);
        Assert.NotNull((await l.SlotsAsync("peer", soon.Token)).Free);
    }

    // A refusal says which slots were full: rate-limited for the peer's
    // own, server-busy for all peers'.
    [Fact]
    public async Task SlotRefusalNamesTheGate()
    {
        var l = new CallLimiter(new CallLimits { PeerAtOnce = 1, AllAtOnce = 2, QueueWait = TimeSpan.FromMilliseconds(50) }.WithDefaults());
        var (own, _) = await l.SlotsAsync("peer", CancellationToken.None);
        Assert.NotNull(own);
        Assert.Equal(ProblemType.RateLimited, (await l.SlotsAsync("peer", CancellationToken.None)).Problem);
        var (other, _) = await l.SlotsAsync("other", CancellationToken.None);
        Assert.NotNull(other);
        Assert.Equal(ProblemType.ServerBusy, (await l.SlotsAsync("third", CancellationToken.None)).Problem);
    }

    // Strangers (key "") have no gate of their own, only all peers' (as
    // msfp-go): more of them at once than a peer's slots all get in.
    [Fact]
    public async Task StrangersShareOnlyTheServersSlots()
    {
        var l = new CallLimiter(new CallLimits { PeerAtOnce = 2, AllAtOnce = 10, QueueWait = TimeSpan.FromMilliseconds(50) }.WithDefaults());
        var frees = new List<Action>();
        for (var i = 0; i < 10; i++)
        {
            var (free, problem) = await l.SlotsAsync("", CancellationToken.None);
            Assert.NotNull(free);
            Assert.Null(problem);
            frees.Add(free!);
        }

        Assert.Equal(ProblemType.ServerBusy, (await l.SlotsAsync("", CancellationToken.None)).Problem);
        frees.ForEach(f => f());
        Assert.NotNull((await l.SlotsAsync("", CancellationToken.None)).Free);
    }

    // A call a later bucket refuses costs the earlier ones nothing: the
    // peer's and play's tokens are given back.
    [Fact]
    public void RefusedCallGivesTokensBack()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var l = new CallLimiter(new CallLimits { PeerRate = 0.001, PeerBurst = 2, PlayRate = 0.001, PlayBurst = 1, AllRate = 0.001, AllBurst = 1 }.WithDefaults());
        Assert.Null(l.Call("other", false, now));
        // All peers' bucket is empty: refused server-busy, again and again,
        // without emptying this peer's own or its play bucket.
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(ProblemType.ServerBusy, l.Call("peer", true, now)?.Problem);
        }

        // Play's bucket refuses: the peer's token comes back too.
        var l2 = new CallLimiter(new CallLimits { PeerRate = 0.001, PeerBurst = 2, PlayRate = 0.001, PlayBurst = 1 }.WithDefaults());
        Assert.Null(l2.Call("peer", true, now));
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(ProblemType.RateLimited, l2.Call("peer", true, now)?.Problem);
        }

        Assert.Null(l2.Call("peer", false, now));
    }

    [Fact]
    public void BackoffGrowsToAnHour()
    {
        for (var n = 1; n <= 30; n++)
        {
            var d = CallLimiter.Backoff(n);
            var full = Math.Min(2 * Math.Pow(2, Math.Min(n - 1, 20)), 3600);
            Assert.InRange(d.TotalSeconds, full * 0.75, Math.Min(full * 1.25, 3600));
        }
    }

    // A's operator accepts while B is down; B's panel open asks A, and B
    // shows the pairing.
    [Fact]
    public async Task PanelOpen()
    {
        var net = new Network();
        var a = await TestServer.StartAsync(net, "https://a.example.org");
        var b = await TestServer.StartAsync(net, "https://b.example.org");
        var (code, _) = await a.Engine.MakeCodeAsync(null);
        var onB = await b.Engine.RedeemCodeAsync(code);
        net.Remove(b.Host);
        await a.Engine.AcceptAsync(Assert.Single(await a.Engine.PeersAsync()).Id);
        net.Add(b.Host, b.Engine);
        Assert.Equal(PeerState.Theirs, (await b.Engine.PeerAsync(onB.Id)).State);
        b.Engine.PanelOpen();
        await b.WaitAsync();
        Assert.Equal(PeerState.Paired, (await b.Engine.PeerAsync(onB.Id)).State);
        // Again at once: no hello within 20 seconds.
        var hellos = net.SeenBy(a.Host).Count;
        b.Engine.PanelOpen();
        await b.WaitAsync();
        Assert.Equal(hellos, net.SeenBy(a.Host).Count);
    }

    // A peer over its limit is answered 429, signed, with retryAfter; this
    // server's calls to it then wait that long, the operator's too. Over the
    // limit by address, before any signature, even a peer gets the plain 404.
    [Fact]
    public async Task RateLimits()
    {
        var net = new Network();
        var a = await TestServer.StartAsync(net, "https://a.example.org", limits: new CallLimits { PeerRate = 0.001, PeerBurst = 2 });
        var b = await TestServer.StartAsync(net, "https://b.example.org");
        var (_, onB) = await Kit.LinkAsync(a, b); // A's hello to B, then B's none: A's accept hello was A's call
        await b.Engine.CheckAsync(onB);
        await b.Engine.CheckAsync(onB);
        Assert.Equal(MsfpError.RateLimited, (await Assert.ThrowsAsync<MsfpException>(() => b.Engine.CheckAsync(onB))).Code);
        var last = net.SeenBy(a.Host)[^1];
        Assert.True(last.Status == 429 && last.ResponseSignature is not null && last.ResponseBody.Contains("\"retryAfter\":", StringComparison.Ordinal));
        Assert.Equal(MsfpError.BackingOff, (await Assert.ThrowsAsync<MsfpException>(() => b.Engine.CheckAsync(onB))).Code);

        var c = await TestServer.StartAsync(net, "https://c.example.org", limits: new CallLimits { AddressRate = 0.001, AddressBurst = 1 });
        var d = await TestServer.StartAsync(net, "https://d.example.org");
        var (_, onD) = await Kit.LinkAsync(c, d);
        Assert.Equal(MsfpError.Unreachable, (await Assert.ThrowsAsync<MsfpException>(() => d.Engine.CheckAsync(onD))).Code);
        last = net.SeenBy(c.Host)[^1];
        Assert.True(last.Status == 404 && last.ResponseSignature is null);
    }

    // A peer that sends its answer's headers and then trickles the body
    // runs into the call's time in all, the body included: the call fails
    // as a timeout, and counts toward backing off.
    [Fact]
    public async Task TricklingAnswerTimesOut()
    {
        var net = new Network();
        var cut = new CutAnswers(net);
        var a = await TestServer.StartAsync(net, "https://a.example.org", transport: cut);
        var b = await TestServer.StartAsync(net, "https://b.example.org");
        var (bOnA, _) = await Kit.LinkAsync(a, b);
        a.Engine.CallTimeout = TimeSpan.FromMilliseconds(300);
        cut.Mode = CutAnswers.Trickle;
        var e = await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(MsfpError.Unreachable, e.Code);
        Assert.Equal(ReadFailure.Timeout, e.Failure);
        Assert.False(e.NoConnection);
        Assert.Equal(MsfpError.BackingOff,
            (await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA, background: true, CancellationToken.None))).Code);
    }

    // A connection reset in the middle of an answer's body is the
    // documented MsfpException (Unreachable), not a raw IOException, and
    // counts toward backing off.
    [Fact]
    public async Task AnswerCutOffIsUnreachable()
    {
        var net = new Network();
        var cut = new CutAnswers(net);
        var a = await TestServer.StartAsync(net, "https://a.example.org", transport: cut);
        var b = await TestServer.StartAsync(net, "https://b.example.org");
        var (bOnA, _) = await Kit.LinkAsync(a, b);
        cut.Mode = CutAnswers.Reset;
        var e = await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA));
        Assert.Equal(MsfpError.Unreachable, e.Code);
        Assert.False(e.NoConnection);
        Assert.Equal(MsfpError.BackingOff,
            (await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA, background: true, CancellationToken.None))).Code);
    }

    // Disposing the engine ends the calls under way (here a rotation's
    // call, held by a trickling answer) with an MsfpException, never an
    // ObjectDisposedException from a lock or a client the call still holds;
    // a call after it is refused the same way.
    [Fact]
    public async Task DisposeEndsTheCallsUnderWay()
    {
        var net = new Network();
        var cut = new CutAnswers(net);
        var a = await TestServer.StartAsync(net, "https://a.example.org", transport: cut);
        var b = await TestServer.StartAsync(net, "https://b.example.org");
        var (bOnA, _) = await Kit.LinkAsync(a, b);
        cut.Mode = CutAnswers.Trickle;
        var rotating = a.Engine.RotateAsync();
        await cut.Trickling.Task.WaitAsync(TimeSpan.FromSeconds(10));
        a.Dispose();
        var e = await Record.ExceptionAsync(() => rotating.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(e is null or MsfpException, e?.ToString());
        Assert.Equal(MsfpError.Unreachable, (await Assert.ThrowsAsync<MsfpException>(() => a.Engine.CheckAsync(bOnA))).Code);
    }

    // One client per set of pins, in any order; the hourly work lets go of
    // those for pins no peer has.
    [Fact]
    public async Task ClientsForOldPinsGo()
    {
        var net = new Network();
        using var a = await TestServer.StartAsync(net, "https://a.example.org");
        var old = a.Engine.ClientFor(["pin-b", "pin-a"], false);
        Assert.Same(old, a.Engine.ClientFor(["pin-a", "pin-b"], false));
        var none = a.Engine.ClientFor(null, false);
        var any = a.Engine.ClientFor(null, true);
        await a.Engine.RunOnceAsync();
        Assert.NotSame(old, a.Engine.ClientFor(["pin-a", "pin-b"], false));
        Assert.Same(none, a.Engine.ClientFor([], false));
        Assert.Same(any, a.Engine.ClientFor(null, true));
    }

    // Plain http is allowed while an engine opened for it is open, no
    // longer once it is disposed.
    [Fact]
    public async Task PlainHttpEndsWithItsEngine()
    {
        var net = new Network();
        var a = await TestServer.StartAsync(net, "http://a.example.org", with: c => c with { PlainHttpForTests = true });
        Assert.True(Address.Valid("http://b.example.org"));
        a.Dispose();
        a.Dispose();
        Assert.False(Address.Valid("http://b.example.org"));
    }

    // The network, with the answers' bodies trickled a byte every 100 ms,
    // or cut after their first byte, once Mode says so.
    private sealed class CutAnswers(Network net) : HttpMessageHandler
    {
        public const int Whole = 0, Trickle = 1, Reset = 2;

        public volatile int Mode;

        // Set when a first answer is trickled or cut.
        public readonly TaskCompletionSource Trickling = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var res = await net.RouteAsync(request, ct);
            if (Mode == Whole)
            {
                return res;
            }

            var body = await res.Content.ReadAsByteArrayAsync(ct);
            Trickling.TrySetResult();
            var content = new StreamContent(new Cut(body, Mode));
            foreach (var h in res.Content.Headers)
            {
                content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }

            res.Content = content;
            return res;
        }

        private sealed class Cut(byte[] body, int mode) : Stream
        {
            private int _at;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_at >= body.Length)
                {
                    return 0;
                }

                if (_at > 0)
                {
                    if (mode == Reset)
                    {
                        throw new IOException("connection reset");
                    }

                    await Task.Delay(100, ct);
                }

                buffer.Span[0] = body[_at++];
                return 1;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
