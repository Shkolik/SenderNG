/*
 * GrblExchangeTests.cs - multi-line command exchange on the grbl service
 */

/*

Copyright (c) 2026 Andrew Shkolik
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using CNC.Core.Abstractions;
using CNC.Core.Services;

namespace SenderNG.Core.Tests;

/// <summary>
/// The multi-line exchange is what the SD module's listing/dump commands ride on:
/// it must collect every reply line, route interleaved status reports away from
/// the collection, keep the controller's terminal verdict, and keep polling.
/// </summary>
public class GrblExchangeTests
{
    [Fact]
    public async Task A_cancelled_bulk_exchange_drains_quietly_and_keeps_the_fifo_aligned()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var subscription = svc.ReceivedLines.Subscribe(received.Enqueue);

        using var cts = new CancellationTokenSource();
        var dump = svc.ExchangeAsync("$F<=/big.nc",
            line => line is "ok" or "error", TimeSpan.FromSeconds(30), cts.Token, quiet: true);
        await WaitUntil(() => transport.Sent.Contains("$F<=/big.nc"));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dump);

        // The controller keeps streaming: the tail and its terminal line arrive after
        // the caller gave up.
        transport.Enqueue("G1 X1");
        transport.Enqueue("G1 X2");
        transport.Enqueue("ok");

        // The next command must wait for that drain, then see only its own reply.
        var fi = svc.ExchangeAsync("$FI", line => line is "ok" or "error", TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$FI"));
        transport.Enqueue("[FS:FatFs@/ size 1 MB, free 1 MB]");
        transport.Enqueue("ok");

        var reply = await fi;
        Assert.Equal(["[FS:FatFs@/ size 1 MB, free 1 MB]"], reply.Lines);
        Assert.DoesNotContain(received, line => line.StartsWith("G1 X"));
    }

    [Fact]
    public async Task Collects_every_reply_line_until_the_terminal_ok()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        MachineState? latest = null;
        using var sub = svc.State.Subscribe(s => latest = s);
        await svc.ConnectAsync("fake");

        var exchange = svc.ExchangeAsync("$F", IsTerminal, TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$F"));

        // A status report in the middle must be parsed into the live state and
        // never land in the collected lines.
        transport.Enqueue("[FILE:a.nc|SIZE:10]");
        transport.Enqueue("<Run|MPos:7,0,0>");
        transport.Enqueue("[FILE:b.nc|SIZE:-1]");
        transport.Enqueue("ok");

        var result = await exchange;
        Assert.Equal(["[FILE:a.nc|SIZE:10]", "[FILE:b.nc|SIZE:-1]"], result.Lines);
        Assert.Equal("ok", result.Terminal);
        Assert.True(result.IsOk);
        Assert.Equal("Run", latest!.Status);
        Assert.Equal(7, latest.Positions[0]);
    }

    [Fact]
    public async Task Keeps_an_error_terminal_instead_of_throwing()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        var exchange = svc.ExchangeAsync("$F", IsTerminal, TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$F"));
        transport.Enqueue("error:64");

        var result = await exchange;
        Assert.Empty(result.Lines);
        Assert.True(result.IsError);
        Assert.Equal(64, result.ErrorCode);
    }

    [Fact]
    public async Task The_status_poll_keeps_running_during_an_exchange()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        transport.ClearWrittenRawBytes();
        var exchange = svc.ExchangeAsync("$F", IsTerminal, TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$F"));

        // Unlike the internal metadata dumps, a listing must not suspend the '?'
        // poll: the DRO has to stay live while a big directory is being read.
        await WaitUntil(() => transport.WrittenRawBytes.Contains("?"), timeoutMs: 3000);
        transport.Enqueue("ok");
        await exchange;
    }

    [Fact]
    public async Task A_never_terminating_reply_times_out()
    {
        var transport = new FakeGrblTransport(); // auto-replies 'ok' to everything
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        // No line ever satisfies the predicate, so the terminal is never seen and
        // the silence window expires.
        await Assert.ThrowsAsync<TimeoutException>(() =>
            svc.ExchangeAsync("$F", _ => false, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task The_proxy_forwards_the_exchange_to_the_active_service()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var inner = new RealGrblService(transport) { PollIntervalMs = 50 };
        var proxy = new GrblServiceProxy(inner);
        await proxy.ConnectAsync("fake");

        var exchange = proxy.ExchangeAsync("$F+", IsTerminal, TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$F+"));
        transport.Enqueue("[FILE:all.txt|SIZE:3]");
        transport.Enqueue("ok");

        var result = await exchange;
        Assert.Equal(["[FILE:all.txt|SIZE:3]"], result.Lines);
        Assert.True(result.IsOk);
    }

    [Fact]
    public async Task A_quiet_exchange_keeps_its_lines_out_of_the_raw_stream()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        var received = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var sub = svc.ReceivedLines.Subscribe(line => received.Add(line));

        // A directory listing can be thousands of lines: it must not flood the
        // console. A normal reply still shows.
        var quiet = svc.ExchangeAsync("$F", IsTerminal, TimeSpan.FromSeconds(5), default, quiet: true);
        await WaitUntil(() => transport.Sent.Contains("$F"));
        transport.Enqueue("[FILE:a.nc|SIZE:1]");
        transport.Enqueue("ok");
        await quiet;

        Assert.DoesNotContain(received, line => line.Contains("FILE:a.nc"));

        var audible = svc.ExchangeAsync("$FI", IsTerminal, TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$FI"));
        transport.Enqueue("[FS:FatFs@/ size 1 GB]");
        transport.Enqueue("ok");
        await audible;

        Assert.Contains(received, line => line.Contains("FS:FatFs"));
    }

    [Fact]
    public async Task Commands_are_refused_while_the_controller_runs_its_own_job()
    {
        var transport = new FakeGrblTransport();
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        MachineState? latest = null;
        using var sub = svc.State.Subscribe(state => latest = state);
        await svc.ConnectAsync("fake");

        transport.Enqueue("<Run|MPos:0,0,0|SD:10.0,job.nc>");
        await WaitUntil(() => latest?.SdStreamFile is not null);

        // grblHAL drops non-realtime bytes while it streams a file; the service
        // refuses locally instead of letting the caller hang on a reply that never
        // comes. Realtime bytes still reach the controller.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.SendAsync("G0 X1"));
        Assert.Contains("running its own file job", ex.Message);
        svc.SendRealtime(GrblRealtime.FeedHold);
    }

    private static bool IsTerminal(string line) =>
        line == "ok" || line == "error" || line.StartsWith("error:", StringComparison.OrdinalIgnoreCase);

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met within the test window");
            await Task.Delay(10);
        }
    }
}
