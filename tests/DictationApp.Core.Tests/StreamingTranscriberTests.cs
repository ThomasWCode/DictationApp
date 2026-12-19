using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Settings;
using DictationApp.Core.Transcription;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DictationApp.Core.Tests;

/// <summary>
/// The real transcriber against a scripted AssemblyAI over a local WebSocket. Each test sends 2 s of audio, so with the
/// 300 ms silence tail ForceEndpoint goes out at 2.3 s; the session asks for a 1 s min_turn_silence.
/// </summary>
public class StreamingTranscriberTests
{
    /// <summary>A Turn message; <paramref name="endMs"/> gives it one word ending there, as the server times words.</summary>
    private static string Turn(int order, string text, bool endOfTurn, bool formatted, int? endMs = null)
    {
        var words = endMs is { } end ? $$""","words":[{"text":"x","start":{{end - 100}},"end":{{end}},"confidence":0.9,"word_is_final":true}]""" : "";
        return $$"""{"type":"Turn","turn_order":{{order}},"turn_is_formatted":{{(formatted ? "true" : "false")}},"end_of_turn":{{(endOfTurn ? "true" : "false")}},"transcript":"{{text}}","utterance":"{{text}}"{{words}}}""";
    }

    [Fact]
    public async Task The_closing_turn_is_signalled_in_its_formatted_form_once_the_transcript_has_it()
    {
        await using var server = new ScriptedServer([Turn(0, "hello", false, false)], [Turn(0, "hello world", true, false, 1900), Turn(0, "Hello, world.", true, true, 1900)]);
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
            [Turn(0, "first part", true, false, 300), Turn(1, "and", false, false)],
            [Turn(0, "First part.", true, true, 300), Turn(1, "and the rest", true, false, 1900), Turn(1, "And the rest.", true, true, 1900)]);
        var (transcriber, assembler) = await ConnectedAsync(server, "first part and");

        string? atSignal = null;
        await transcriber.ShutdownAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None, () => atSignal = Text(assembler));

        Assert.Equal("First part. And the rest.", atSignal);
        await transcriber.DisposeAsync();
    }

    [Fact]
    public async Task A_turn_open_at_the_release_that_the_server_ended_by_itself_waits_for_the_summary()
    {
        // Turn 0 was open at the release, but the audio already held a pause after it and more words: the server ends
        // turn 0 by itself (its last word 2 s before the end of the audio) and only then reaches turn 1.
        await using var server = new ScriptedServer(
            [Turn(0, "first part", false, false)],
            [Turn(0, "first part", true, false, 300), Turn(0, "First part.", true, true, 300), Turn(1, "and", false, false), Turn(1, "And the rest.", true, true, 1900)],
            // Terminate goes out after turn 0's copy, and this server reads it only after its last reply: short pauses
            // keep that well inside the transcriber's 1 s wait for the summary on a busy CI runner.
            pauseMs: 30);
        var (transcriber, assembler) = await ConnectedAsync(server, "first part");

        string? atSignal = null;
        var termination = await transcriber.ShutdownAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None, () => atSignal = Text(assembler));

        Assert.Null(atSignal);
        Assert.NotNull(termination);
        Assert.Equal("First part. And the rest.", Text(assembler));
        await transcriber.DisposeAsync();
    }

    [Fact]
    public async Task With_no_turn_open_at_the_release_the_caller_waits_for_the_summary()
    {
        // The turn had closed (its formatted copy comes after the release): the client cannot tell a finished
        // transcript from a server still behind.
        await using var server = new ScriptedServer([Turn(0, "all said", true, false, 300)], [Turn(0, "All said.", true, true, 300)]);
        var (transcriber, _) = await ConnectedAsync(server, "all said");

        var signalled = false;
        var termination = await transcriber.ShutdownAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None, () => signalled = true);

        Assert.False(signalled);
        Assert.NotNull(termination);
        await transcriber.DisposeAsync();
    }

    [Fact]
    public async Task Replay_can_receive_a_summary_after_the_live_billing_timeout()
    {
        await using var server = new ScriptedServer([Turn(0, "hello", false, false)],
            [Turn(0, "Hello.", true, true, 1800)], pauseMs: 1150);
        var (t, _) = await ConnectedAsync(server, "hello", manual: true);
        await using var transcriber = t;
        Assert.NotNull(await t.ShutdownAsync(TimeSpan.FromSeconds(2.5), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_final_after_a_pause_starts_cleanup_even_if_no_partial_was_received(bool partial)
    {
        await using var server = new ScriptedServer(
            partial ? [Turn(0, "hello", false, false)] : [],
            [Turn(0, "Hello, world.", true, true, 300)]);
        var (t, assembler) = await ConnectedAsync(server, partial ? "hello" : "", manual: true);
        await using var transcriber = t;
        string? atSignal = null;
        var summary = await t.ShutdownAsync(TimeSpan.FromSeconds(2.5), default, () => atSignal = assembler.FinalText);
        Assert.Equal("Hello, world.", atSignal);
        Assert.NotNull(summary);
    }

    [Theory]
    [InlineData(11000, 500)]
    [InlineData(2000, null)]
    [InlineData(2000, 3000)]
    public async Task Manual_uncertain_final_waits_for_the_tail(int durationMs, int? firstEnd)
    {
        await using var server = new ScriptedServer([Turn(0, "start", false, false)],
            [Turn(0, "Start.", true, true, firstEnd), Turn(1, "Tail.", true, true, durationMs - 100)], pauseMs: 30);
        var (t, assembler) = await ConnectedAsync(server, "start", manual: true);
        await using var transcriber = t;
        for (var ms = 2000; ms < durationMs; ms += 1000)
        {
            await t.SendAudioAsync(new byte[32000], default);
        }

        var early = false;
        var summary = await t.ShutdownAsync(TimeSpan.FromSeconds(2.5), default, () => early = true);
        Assert.False(early);
        Assert.NotNull(summary);
        Assert.Equal("Start. Tail.", assembler.FinalText);
    }

    private static string Text(TranscriptAssembler assembler)
    {
        lock (assembler)
        {
            return assembler.FinalText;
        }
    }

    /// <summary>Connects, sends 2 s of audio and waits until the server's answer to it is in the transcript.</summary>
    private static async Task<(AssemblyAiStreamingTranscriber, TranscriptAssembler)> ConnectedAsync(ScriptedServer server, string heard, bool manual = false)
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
        await transcriber.ConnectAsync(new SessionOptions
        {
            SpeechModel = manual ? AppSettings.SpeechModelAgentManual : AppSettings.SpeechModelPro,
            MinTurnSilenceMs = 1000,
        }, CancellationToken.None);
        await transcriber.SendAudioAsync(new byte[64000], CancellationToken.None);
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

        private readonly int _pauseMs;

        public ScriptedServer(IReadOnlyList<string> onAudio, IReadOnlyList<string> onForceEndpoint, int pauseMs = 150)
        {
            _pauseMs = pauseMs;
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
                        await Task.Delay(_pauseMs, ct);
                    }
                }
                else if (text.Contains("Terminate"))
                {
                    await SendAsync(ws, """{"type":"Termination","audio_duration_seconds":2.3,"session_duration_seconds":3.0}""", ct);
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
