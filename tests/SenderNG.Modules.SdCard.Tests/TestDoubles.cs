/*
 * TestDoubles.cs - fake grbl service and program host for the SD-card module tests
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

using System.Reactive.Subjects;
using CNC.Core.Abstractions;
using CNC.Core.Services;

namespace SenderNG.Modules.SdCard.Tests;

/// <summary>
/// Minimal <see cref="IGrblService"/> for module tests: a scripted multi-line
/// exchange (the SD module's whole protocol rides on it), a pushable machine
/// state and a sent-command log.
/// </summary>
internal sealed class FakeGrblService : IGrblService
{
    private readonly BehaviorSubject<MachineState> _state = new(new MachineState());

    public bool IsConnected { get; set; } = true;

    public ControllerCapabilities Capabilities { get; set; } = new()
    {
        IsKnown = true,
        IsGrblHAL = true,
        HasFileSystem = true,
        HasSdCard = true,
        HasYModemUpload = true,
        Version = "1.1f",
        Build = 20261201,
    };

    public List<string> Sent { get; } = [];

    /// <summary>Quiet flag of each exchange, in call order (dumps/listings must be quiet).</summary>
    public List<(string Command, bool Quiet)> Exchanges { get; } = [];

    /// <summary>Answers a command; returning null means "no reply lines, ok".</summary>
    public Func<string, GrblExchangeResult?>? Responder { get; set; }

    /// <summary>The raw byte channel an upload will use (null = no byte mode).</summary>
    public IGrblByteChannel? ByteChannel { get; set; }

    public int ByteChannelsOpened { get; private set; }

    public Task ConnectAsync(string port)
    {
        IsConnected = true;
        return Task.CompletedTask;
    }

    public void Disconnect() => IsConnected = false;

    public Task SendAsync(string line)
    {
        Sent.Add(line);
        return Task.CompletedTask;
    }

    public void SendRealtime(byte code) { }

    public IObservable<MachineState> State => _state;

    public Task<IGrblByteChannel?> OpenByteChannelAsync(CancellationToken cancellationToken = default)
    {
        ByteChannelsOpened++;
        return Task.FromResult(ByteChannel);
    }

    public Task<GrblExchangeResult> ExchangeAsync(string command, Func<string, bool> isLast,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default, bool quiet = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Sent.Add(command);
        Exchanges.Add((command, quiet));
        var reply = Responder?.Invoke(command) ?? new GrblExchangeResult([], "ok");
        // Apply the caller's terminal predicate like the real service does, so a
        // reply streamed line by line can be simulated (e.g. a dump whose content
        // contains a line that looks like "ok").
        var collected = new List<string>();
        var terminal = reply.Terminal;
        foreach (var line in reply.Lines)
        {
            if (isLast(line))
            {
                terminal = line;
                break;
            }
            collected.Add(line);
        }
        return Task.FromResult(new GrblExchangeResult(collected, terminal));
    }

    /// <summary>Publishes a machine state (the module gates operations on it).</summary>
    public void PushState(Action<MachineState> mutate)
    {
        var state = new MachineState(_state.Value.NumAxes);
        Copy(_state.Value, state);
        mutate(state);
        _state.OnNext(state);
    }

    private static void Copy(MachineState from, MachineState to)
    {
        to.Status = from.Status;
        to.SdStreamFile = from.SdStreamFile;
        to.SdStreamProgress = from.SdStreamProgress;
        to.IsHomed = from.IsHomed;
    }
}

/// <summary>
/// Byte channel that hands out scripted reply bytes (ACK/NAK/CAN/'C') and records
/// everything written — enough to drive the YModem state machine without hardware.
/// </summary>
internal sealed class ScriptedByteChannel : IGrblByteChannel
{
    private readonly Queue<int> _replies = new();

    public List<byte> Written { get; } = [];

    /// <summary>When set, a read with no queued reply waits on this gate (to model
    /// the receiver taking its time to answer the header).</summary>
    public TaskCompletionSource<bool>? ReadGate { get; set; }

    public void EnqueueReply(params int[] bytes)
    {
        foreach (var value in bytes)
            _replies.Enqueue(value);
    }

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Written.AddRange(data.ToArray());
        return Task.CompletedTask;
    }

    public async Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_replies.Count == 0 && ReadGate is not null)
            await ReadGate.Task.WaitAsync(cancellationToken);
        return _replies.Count > 0 ? _replies.Dequeue() : -1;
    }

    public void DiscardInput() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Records the paths the module asks the user to pick.</summary>
internal sealed class FakeFileDialogs : IFileDialogService
{
    public string? OpenPath { get; set; }
    public string? SavePath { get; set; }
    public string? LastOpenTitle { get; private set; }
    public string? LastSaveTitle { get; private set; }

    public Task<string?> OpenFileAsync(string title, params string[] filters)
    {
        LastOpenTitle = title;
        return Task.FromResult(OpenPath);
    }

    public Task<string?> SaveFileAsync(string title, string suggestedFileName, params string[] filters)
    {
        LastSaveTitle = title;
        return Task.FromResult(SavePath);
    }

    public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
}

/// <summary>Records what the module asked the host to load.</summary>
internal sealed class FakeProgramHost : IProgramHost
{
    public string? LoadedText { get; private set; }
    public string? LoadedName { get; private set; }
    public bool Result { get; set; } = true;

    public Task<bool> LoadTextAsync(string text, string displayName,
        CancellationToken cancellationToken = default)
    {
        LoadedText = text;
        LoadedName = displayName;
        return Task.FromResult(Result);
    }
}
