using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Transcription;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DictationApp.Core.Tests;

/// <summary>The real transcriber against a scripted AssemblyAI over a local WebSocket.</summary>
public class StreamingTranscriberTests
{
    private static string Turn(int order, string text, bool endOfTurn, bool formatted) =>
        $$"""{"type":"Turn","turn_order":{{order}},"turn_is_formatted":{{(formatted ? "true" : "false")}},"end_of_turn":{{(endOfTurn ? "true" : "false")}},"transcript":"{{text}}","utterance":"{{text}}"}""";

    [Fact]
    public async Task The_closing_turn_is_signalled_in_its_formatted_form_once_the_transcript_has_it()
    {
        await using var server = new ScriptedServer([Turn(0, "hello", false, false)], [Turn(0, "hello world", true, false), Turn(0, "Hello, world.", true, true)]);
        var (transcriber, assembler) = await ConnectedAsync(server, "hello");

        string? atSignal = null;
        var termination = await transcriber.ShutdownAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None, () => atSignal = Text(assembler));

        // Not at the unformatted turn, and not before the transcript holds the turn that closed it.
        Assert.Equal("Hello, world.", atSignal);
        Assert.NotNull(termination);
        await transcriber.DisposeAsync();
    }

    [Fact]
    public async Task An_earlier_turns_late_formatted_copy_does_not_close_the_turn_still_open()
    {
        // Turn 0 ended at a pause (its formatted copy still on the way) and turn 1 is being spoken at the release.
        await using var server = new ScriptedServer(
            [Turn(0, "first part", true, false), Turn(1, "and", false, false)],
            [Turn(0, "First part.", true, true), Turn(1, "and the rest", true, false), Turn(1, "And the rest.", true, true)]);
        var (transcriber, assembler) = await ConnectedAsync(server, "first part and");

        string? atSignal = null;
        await transcriber.ShutdownAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None, () => atSignal = Text(assembler));

        Assert.Equal("First part. And the rest.", atSignal);
        await transcriber.DisposeAsync();
    }

    [Fact]
    public async Task With_no_turn_open_at_the_release_the_caller_waits_for_the_summary()
    {
        // The turn had closed (its formatted copy comes after the release): the client cannot tell a finished
        // transcript from a server still behind.
        await using var server = new ScriptedServer([Turn(0, "all said", true, false)], [Turn(0, "All said.", true, true)]);
        var (transcriber, _) = await ConnectedAsync(server, "all said");

        var signalled = false;
        var termination = await transcriber.ShutdownAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None, () => signalled = true);

        Assert.False(signalled);
        Assert.NotNull(termination);
        await transcriber.DisposeAsync();
    }

    private static string Text(TranscriptAssembler assembler)
    {
        lock (assembler)
        {
            return assembler.FinalText;
        }
    }

    /// <summary>Connects, sends a frame and waits until the server's answer to it is in the transcript.</summary>
    private static async Task<(AssemblyAiStreamingTranscriber, TranscriptAssembler)> ConnectedAsync(ScriptedServer server, string heard)
    {
        var keys = Substitute.For<IApiKeyProvider>();
        keys.GetApiKey().Returns("test-key");
        var transcriber = new AssemblyAiStreamingTranscriber(keys, NullLogger<AssemblyAiStreamingTranscriber>.Instance, server.Endpoint);
        var assembler = new TranscriptAssembler();
        transcriber.TurnReceived += turn =>
        {
            lock (assembler)
            {
                assembler.Ingest(turn);
            }
        };
        await transcriber.ConnectAsync(new SessionOptions(), CancellationToken.None);
        await transcriber.SendAudioAsync(new byte[3200], CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (Text(assembler) != heard)
        {
            Assert.True(DateTime.UtcNow < deadline, "the server's first turns never arrived");
            await Task.Delay(10);
        }

        return (transcriber, assembler);
    }

    /// <summary>
    /// One WebSocket client on a local port: answers the first audio with <c>onAudio</c>'s turns and ForceEndpoint with
    /// <c>onForceEndpoint</c>'s (a pause between each), then Terminate with the summary.
    /// </summary>
    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serving;

        public ScriptedServer(IReadOnlyList<string> onAudio, IReadOnlyList<string> onForceEndpoint)
        {
            _listener.Start();
            Endpoint = new Uri($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v3/ws");
            _serving = Task.Run(() => ServeAsync(onAudio, onForceEndpoint, _cts.Token));
        }

        public Uri Endpoint { get; }

        private async Task ServeAsync(IReadOnlyList<string> onAudio, IReadOnlyList<string> onForceEndpoint, CancellationToken ct)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            var request = await ReadHeadersAsync(stream, ct);
            var key = request.Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))["Sec-WebSocket-Key:".Length..].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var response = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);

            using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
            await SendAsync(ws, """{"type":"Begin","id":"s1","expires_at":0}""", ct);
            var heard = false;
            var buffer = new byte[64 * 1024];
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (!heard)
                    {
                        heard = true;
                        foreach (var m in onAudio)
                        {
                            await SendAsync(ws, m, ct);
                        }
                    }

                    continue;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (text.Contains("ForceEndpoint"))
                {
                    foreach (var m in onForceEndpoint)
                    {
                        await SendAsync(ws, m, ct);
                        await Task.Delay(150, ct);
                    }
                }
                else if (text.Contains("Terminate"))
                {
                    await SendAsync(ws, """{"type":"Termination","audio_duration_seconds":1.0,"session_duration_seconds":2.0}""", ct);
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
                }
            }
        }

        private static Task SendAsync(WebSocket ws, string text, CancellationToken ct) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, ct);

        private static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken ct)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (!(bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n'))
            {
                if (await stream.ReadAsync(one, ct) == 0)
                {
                    break;
                }

                bytes.Add(one[0]);
            }

            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _serving;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or WebSocketException or ObjectDisposedException)
            {
                // The client went away or the test ended: nothing left to serve.
            }

            _cts.Dispose();
        }
    }
}
