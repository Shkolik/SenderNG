/*
 * NetworkEndpointTests.cs - raw TCP/WebSocket endpoint parsing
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

using CNC.Core.Services;

namespace SenderNG.Core.Tests;

public class NetworkEndpointTests
{
    [Theory]
    [InlineData("192.168.5.1:23", "192.168.5.1", 23)]
    [InlineData("192.168.5.1", "192.168.5.1", 23)]
    [InlineData("cnc.local:5000", "cnc.local", 5000)]
    [InlineData("[::1]:23", "::1", 23)]
    [InlineData("[::1]", "::1", 23)]
    public void RawTcp_targets_parse_with_port_23_default(
        string target, string host, int port)
    {
        Assert.True(NetworkEndpoint.TryParse(target, out var transport, out var h, out var p, out var secure));
        Assert.Equal(NetworkTransport.RawTcp, transport);
        Assert.Equal(host, h);
        Assert.Equal(port, p);
        Assert.False(secure);
    }

    [Theory]
    [InlineData("ws://192.168.5.1", "192.168.5.1", 80, false)]
    [InlineData("ws://192.168.5.1/", "192.168.5.1", 80, false)]
    [InlineData("ws://192.168.5.1:8080", "192.168.5.1", 8080, false)]
    [InlineData("wss://cnc.local", "cnc.local", 443, true)]
    [InlineData("wss://cnc.local:8443/", "cnc.local", 8443, true)]
    [InlineData("WS://192.168.5.1:9000", "192.168.5.1", 9000, false)]
    public void WebSocket_targets_parse_with_their_scheme_default_port(
        string target, string host, int port, bool secure)
    {
        Assert.True(NetworkEndpoint.TryParse(target, out var transport, out var h, out var p, out var s));
        Assert.Equal(NetworkTransport.WebSocket, transport);
        Assert.Equal(host, h);
        Assert.Equal(port, p);
        Assert.Equal(secure, s);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host:")]
    [InlineData("host:abc")]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("ws://")]
    [InlineData("ws://host:")]
    [InlineData("wss://")]
    public void Invalid_targets_are_rejected(string target)
    {
        Assert.False(NetworkEndpoint.TryParse(target, out _, out _, out _, out _));
    }

    [Fact]
    public void Format_roundtrips_both_transports()
    {
        Assert.Equal("192.168.5.1:23",
            NetworkEndpoint.Format(NetworkTransport.RawTcp, "192.168.5.1", 23));
        Assert.Equal("ws://192.168.5.1:80",
            NetworkEndpoint.Format(NetworkTransport.WebSocket, "192.168.5.1", 80));
        Assert.Equal("wss://[::1]:443",
            NetworkEndpoint.Format(NetworkTransport.WebSocket, "::1", 443, secure: true));

        Assert.True(NetworkEndpoint.TryParse("wss://[::1]:443",
            out var transport, out var host, out var port, out var secure));
        Assert.Equal(NetworkTransport.WebSocket, transport);
        Assert.Equal("::1", host);
        Assert.Equal(443, port);
        Assert.True(secure);
    }
}
