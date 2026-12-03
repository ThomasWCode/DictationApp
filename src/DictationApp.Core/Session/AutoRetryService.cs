using System.Net.NetworkInformation;
using System.Threading.Channels;
using DictationApp.Core.History;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DictationApp.Core.Session;

/// <summary>What an automatic retry came to: done, worth trying again later (busy, offline), or not worth trying again.</summary>
public enum RetryResult
{
    Done,
    TryLater,
    GiveUp,
}

/// <summary>Schedules the automatic retry of a dictation saved because the network let it down.</summary>
public interface IRetryScheduler
{
    void Schedule(long recordId);
}

/// <summary>The dictations waiting for an automatic retry, read by <see cref="AutoRetryService"/>.</summary>
public sealed class RetryQueue : IRetryScheduler
{
    private readonly Channel<long> _ids = Channel.CreateUnbounded<long>();

    public ChannelReader<long> Reader => _ids.Reader;

    public void Schedule(long recordId) => _ids.Writer.TryWrite(recordId);
}

/// <summary>
/// Transcribes a dictation the network let down again, by itself, once the PC is online: the same as Retry in History,
/// its text put on the clipboard with a toast. Tried again with a growing delay while busy or offline, up to
/// <see cref="MaxAttempts"/> times. Dictations an earlier run saved for a retry and did not finish (the app closed, the
/// PC slept) are picked up at start.
/// </summary>
public sealed class AutoRetryService(RetryQueue queue, DictationOrchestrator orchestrator, IHistoryRepository history, ILogger<AutoRetryService> logger, TimeProvider? time = null) : BackgroundService
{
    public const int MaxAttempts = 8;
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly HashSet<long> _running = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Every record, not History's 200 newest: an old pending one must not be forgotten.
            foreach (var r in await history.SearchAsync(null, int.MaxValue, stoppingToken).ConfigureAwait(false))
            {
                if (r.Status == RecordStatus.Failed && r.FailureReason?.StartsWith(DictationOrchestrator.OfflineReason, StringComparison.Ordinal) == true && r.AudioPath is not null)
                {
                    queue.Schedule(r.Id);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not look for dictations waiting for a retry");
        }

        await foreach (var id in queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            lock (_running)
            {
                if (!_running.Add(id))
                {
                    continue;
                }
            }

            _ = RunAsync(id, stoppingToken);
        }
    }

    private async Task RunAsync(long recordId, CancellationToken ct)
    {
        try
        {
            var delay = FirstDelay;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                while (!NetworkInterface.GetIsNetworkAvailable())
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), _time, ct).ConfigureAwait(false);
                }

                var result = await orchestrator.RetryAutomaticallyAsync(recordId, attempt == MaxAttempts, ct).ConfigureAwait(false);
                logger.LogInformation("Automatic retry of record {Id} (attempt {Attempt}): {Result}", recordId, attempt, result);
                if (result != RetryResult.TryLater)
                {
                    return;
                }

                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
                delay = delay * 2 < MaxDelay ? delay * 2 : MaxDelay;
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing: the record keeps its reason, and the next start picks it up again.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Automatic retry of record {Id} failed", recordId);
        }
        finally
        {
            lock (_running)
            {
                _running.Remove(recordId);
            }
        }
    }
}
