using HyperVWorkstation.Models;

namespace HyperVWorkstation.Services;

public sealed class VmMonitorService : IAsyncDisposable
{
    private readonly HyperVWmiService _wmi;
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event Action<IReadOnlyList<VmSnapshot>>? SnapshotsUpdated;
    public event Action<Exception>? PollError;

    public VmMonitorService(HyperVWmiService wmi)
    {
        _wmi = wmi;
    }

    public void Start(TimeSpan? interval = null)
    {
        if (_loopTask is not null) return;

        var period = interval ?? TimeSpan.FromSeconds(3);
        _cts = new CancellationTokenSource();
        _loopTask = RunLoopAsync(period, _cts.Token);
    }

    public async Task RefreshNowAsync(CancellationToken cancellationToken = default)
    {
        if (!await _pollGate.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var snapshots = await _wmi.GetClusterVmsAsync(cancellationToken).ConfigureAwait(false);
            SnapshotsUpdated?.Invoke(snapshots);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
        catch (Exception ex)
        {
            PollError?.Invoke(ex);
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task RunLoopAsync(TimeSpan period, CancellationToken cancellationToken)
    {
        // Initial fetch immediately in background
        await RefreshNowAsync(cancellationToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(period);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                // Skip tick if previous poll is still running (never pile up)
                if (!_pollGate.Wait(0))
                {
                    continue;
                }

                try
                {
                    var snapshots = await _wmi.GetClusterVmsAsync(cancellationToken).ConfigureAwait(false);
                    SnapshotsUpdated?.Invoke(snapshots);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    PollError?.Invoke(ex);
                }
                finally
                {
                    _pollGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
        }
        _pollGate.Dispose();
    }
}
