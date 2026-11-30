using Msfp.Protocol;
using Msfp.Stores;

namespace Msfp.Tests;

// The owner's decisions 21 to 23 of 2026-11-29 (MSFP playback 5, groups 9,
// music 5.1), the same cases as msfp-go's pools_internal_test.go.
public sealed class PoolsTests
{
    private static Task<MsfpEngine> EngineAsync() =>
        MsfpEngine.OpenAsync(new MsfpConfig { Address = "https://c.example.org", Store = new MemoryStore() });

    private static MsfpError Refusal(Action admit) => Assert.Throws<MsfpException>(admit).Code;

    // With audioStreams, an audio playback counts there only, never in
    // streams; a video one in streams only. Absent, audio counts in streams.
    [Fact]
    public async Task AudioCountedApart()
    {
        using var e = await EngineAsync();
        var apart = new Limits { Streams = 1, Transcodes = 1, Audio = true, AudioStreams = 1, AudioTranscodes = 1 };
        e.AdmitIn("apart", apart, Playback.PurposePlay, true, "transcode", null);
        // The film still has its stream and its transcode: the track took
        // neither.
        e.AdmitIn("apart", apart, Playback.PurposePlay, false, "transcode", null);
        Assert.Equal(MsfpError.StreamLimitReached, Refusal(() => e.AdmitIn("apart", apart, Playback.PurposePlay, true, "direct", null)));
        Assert.Equal(MsfpError.StreamLimitReached, Refusal(() => e.AdmitIn("apart", apart, Playback.PurposePlay, false, "direct", null)));
        // Without audioStreams, a track counts in streams.
        var together = new Limits { Streams = 1, Transcodes = 1 };
        e.AdmitIn("together", together, Playback.PurposePlay, true, "direct", null);
        Assert.Equal(MsfpError.StreamLimitReached, Refusal(() => e.AdmitIn("together", together, Playback.PurposePlay, false, "direct", null)));
    }

    // audioStreams 0 refuses music whatever streams says; streams 0 refuses
    // no music then.
    [Fact]
    public async Task AudioStreamsZeroRefusesMusic()
    {
        using var e = await EngineAsync();
        var p = new PeerRecord { Id = "p", Limits = new Limits { Streams = 5, Transcodes = 5, Audio = true, AudioStreams = 0 } };
        Assert.Equal((false, false), e.PoolRoom(p, Playback.PurposePlay, true, null));
        Assert.Equal(MsfpError.StreamLimitReached, Refusal(() => e.AdmitPools(p, Playback.PurposePlay, true, "direct", null)));
        e.AdmitPools(p, Playback.PurposePlay, false, "direct", null);
        var q = new PeerRecord { Id = "q", Limits = new Limits { Streams = 0, Audio = true, AudioStreams = 1 } };
        e.AdmitPools(q, Playback.PurposePlay, true, "direct", null);
        // A group's pool keeps audio apart too: a pool with audioStreams 0
        // lends music nothing, the next one takes it.
        var r = new PeerRecord
        {
            Id = "r", NotByHand = true,
            Pools =
            [
                new GroupPool { Group = "g1", Limits = new Limits { Streams = 5, Audio = true, AudioStreams = 0 } },
                new GroupPool { Group = "g2", Limits = new Limits { Streams = 0, Audio = true, AudioStreams = 1 } },
            ],
        };
        var s = e.AdmitPools(r, Playback.PurposePlay, true, "direct", null);
        Assert.Equal(("group:g2", true), (s.Pool, s.Audio));
    }

    // The most generous limits: the largest value of each member, a 0 that
    // means no limit (bitrateKbps, downloadKbps, downloadsPerDay among the
    // relations that allow downloads) the largest.
    [Fact]
    public void MostGenerousZeroMeansNone()
    {
        var a = new Limits { Streams = 1, Transcodes = 1, BitrateKbps = 0, Downloads = 1, DownloadsPerDay = 3, DownloadKbps = 8000 };
        var b = new Limits { Streams = 3, Transcodes = 0, BitrateKbps = 20000, Downloads = 2, DownloadsPerDay = 0, DownloadKbps = 0, ScansPerDay = 2 };
        var want = new Limits { Streams = 3, Transcodes = 1, BitrateKbps = 0, Downloads = 2, DownloadsPerDay = 0, DownloadKbps = 0, ScansPerDay = 2 };
        foreach (var (hand, pool) in new[] { (a, b), (b, a) })
        {
            var p = new PeerRecord { Id = "p", Limits = hand, Pools = [new GroupPool { Group = "g", Limits = pool }] };
            Assert.Equal(want, MsfpEngine.Generous(p));
        }

        // A daily cap of 0 from a relation with no downloads at all lends
        // nothing.
        var c = new Limits { Downloads = 0, DownloadsPerDay = 0 };
        var d = new Limits { Downloads = 1, DownloadsPerDay = 4 };
        Assert.Equal(4, MsfpEngine.Generous(new PeerRecord { Id = "p", Limits = c, Pools = [new GroupPool { Group = "g", Limits = d }] }).DownloadsPerDay);
    }

    // Pools are tried oldest group first, in the order this server made or
    // joined them, whatever the link's order; the first with room takes the
    // playback.
    [Fact]
    public async Task PoolsOldestFirst()
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var byId = new Dictionary<string, GroupRecord>(StringComparer.Ordinal)
        {
            ["new"] = new() { Id = "new", Since = t0.AddHours(2), Pool = new Limits { Streams = 1 } },
            ["old"] = new() { Id = "old", Since = t0, Pool = new Limits { Streams = 1 } },
            ["middle"] = new() { Id = "middle", Since = t0.AddHours(1), Pool = new Limits { Streams = 1 } },
            ["kept"] = new() { Id = "kept", Pool = new Limits { Streams = 1 } }, // a former version's: no Since, the oldest
        };
        var pools = MsfpEngine.LinkPools(["new", "gone", "middle", "old", "kept"], byId);
        Assert.Equal(["kept", "old", "middle", "new"], pools.Select(x => x.Group));
        using var e = await EngineAsync();
        var p = new PeerRecord { Id = "p", NotByHand = true, Pools = pools };
        foreach (var want in new[] { "group:kept", "group:old", "group:middle", "group:new" })
        {
            Assert.Equal(want, e.AdmitPools(p, Playback.PurposePlay, false, "direct", null).Pool);
        }

        Assert.Equal(MsfpError.StreamLimitReached, Refusal(() => e.AdmitPools(p, Playback.PurposePlay, false, "direct", null)));
        // Groups of the same age keep the link's order.
        var tie = new Dictionary<string, GroupRecord>(StringComparer.Ordinal)
        {
            ["b"] = new() { Id = "b", Since = t0, Pool = new Limits { Streams = 1 } },
            ["a"] = new() { Id = "a", Since = t0, Pool = new Limits { Streams = 1 } },
        };
        Assert.Equal(["b", "a"], MsfpEngine.LinkPools(["b", "a"], tie).Select(x => x.Group));
        // The link's own limits come before any pool: on an engine of its
        // own, where both its limits and a group's pool have room, the first
        // play takes its own limits, the next the pool.
        using var f = await EngineAsync();
        var q = new PeerRecord { Id = "q", Limits = new Limits { Streams = 1 }, Pools = [new GroupPool { Group = "fresh", Limits = new Limits { Streams = 1 } }] };
        foreach (var want in new[] { "q", "group:fresh" })
        {
            Assert.Equal(want, f.AdmitPools(q, Playback.PurposePlay, false, "direct", null).Pool);
        }
    }
}
