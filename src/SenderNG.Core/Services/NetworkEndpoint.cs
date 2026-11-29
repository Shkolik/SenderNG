/*
 * NetworkEndpoint.cs - parse grblHAL network targets (telnet or WebSocket)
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

namespace CNC.Core.Services;

/// <summary>How to reach a grblHAL network controller.</summary>
public enum NetworkTransport
{
    /// <summary>Raw TCP socket speaking the grbl line protocol (telnet, default port 23).</summary>
    Telnet,

    /// <summary>WebSocket carrying grbl frames (ws:// default port 80, wss:// 443).</summary>
    WebSocket,
}

/// <summary>
/// Parses and formats grblHAL network endpoints. The transport is carried by the
/// endpoint itself, matching ioSender's saved-port format: <c>ws://host:port</c>
/// (or <c>wss://</c>) selects WebSocket, anything else is telnet. This keeps
/// profiles and the "last successful endpoint" self-describing with no extra
/// settings field.
/// </summary>
public static class NetworkEndpoint
{
    public const int TelnetDefaultPort = 23;
    public const int WebSocketDefaultPort = 80;
    public const int SecureWebSocketDefaultPort = 443;

    /// <summary>
    /// Parse a telnet or WebSocket target. WebSocket targets must carry an
    /// explicit <c>ws://</c>/<c>wss://</c> scheme; a bare host defaults to telnet.
    /// </summary>
    public static bool TryParse(string? target, out NetworkTransport transport,
        out string host, out int port, out bool secure)
    {
        transport = NetworkTransport.Telnet;
        secure = false;
        host = string.Empty;
        port = TelnetDefaultPort;

        var t = target?.Trim() ?? string.Empty;
        if (t.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            transport = NetworkTransport.WebSocket;
            return TryParseHostPort(TrimTrailingSlash(t[5..]), WebSocketDefaultPort, out host, out port);
        }
        if (t.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            transport = NetworkTransport.WebSocket;
            secure = true;
            return TryParseHostPort(TrimTrailingSlash(t[6..]), SecureWebSocketDefaultPort, out host, out port);
        }

        return TryParseHostPort(t, TelnetDefaultPort, out host, out port);
    }

    /// <summary>Parse "host[:port]" ("host" alone defaults to <paramref name="defaultPort"/>). IPv6 hosts must be bracketed.</summary>
    public static bool TryParseHostPort(string? target, int defaultPort, out string host, out int port)
    {
        host = string.Empty;
        port = defaultPort;

        var t = target?.Trim() ?? string.Empty;
        if (t.Length == 0 || t.EndsWith(':'))
            return false;

        if (t.StartsWith('['))
        {
            // Bracketed IPv6: [::1] or [::1]:23
            var close = t.IndexOf(']');
            if (close <= 1)
                return false;
            host = t[1..close];
            var rest = t[(close + 1)..];
            if (rest.Length == 0)
                return host.Length > 0;
            return rest[0] == ':'
                && int.TryParse(rest[1..], out port) && port is > 0 and <= 65535;
        }

        var idx = t.LastIndexOf(':');
        if (idx > 0)
        {
            // host:port (the trailing-colon case was rejected above).
            host = t[..idx];
            return int.TryParse(t[(idx + 1)..], out port) && port is > 0 and <= 65535;
        }

        host = t;
        return host.Length > 0;
    }

    /// <summary>Render a target in the canonical form this app stores and displays.</summary>
    public static string Format(NetworkTransport transport, string host, int port, bool secure = false)
    {
        var h = host.Contains(':') ? $"[{host}]" : host;
        if (transport == NetworkTransport.Telnet)
            return $"{h}:{port}";
        return $"{(secure ? "wss" : "ws")}://{h}:{port}";
    }

    private static string TrimTrailingSlash(string value) => value.TrimEnd('/');
}
