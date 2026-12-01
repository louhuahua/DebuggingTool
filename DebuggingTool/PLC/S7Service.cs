using DebuggingTool.Database.Entity;
using S7.Net;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DebuggingTool.PLC;

public sealed class S7Service : IAsyncDisposable
{
    private readonly SemaphoreSlim lifecycle = new(1);
    private readonly SemaphoreSlim writes = new(1);
    private CancellationTokenSource? stop;
    private Task worker = Task.CompletedTask;
    private sealed record Connection(Plc Client, Guid ConfigId, CancellationToken Token);
    private volatile Connection? active;

    public event Action<string>? LogReceived;
    public event Action<bool>? ConnectionStatusChanged;

    public bool IsConnectedTo(Guid configId) =>
        active is { } current && current.ConfigId == configId && !current.Token.IsCancellationRequested;

    public async Task StartAsync(PLCConfig config, IReadOnlyList<MonitorItem> items)
    {
        if (config.IntervalMs <= 0)
            throw new ArgumentException("轮询间隔必须大于零");
        if (items.Any(item => item.PLCConfigId != config.Id))
            throw new InvalidOperationException("点表与 PLC 配置不匹配");

        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopWorkerAsync().ConfigureAwait(false);
            stop = new CancellationTokenSource();
            var token = stop.Token;
            worker = RunAsync(config, items, token);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopWorkerAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private async Task StopWorkerAsync()
    {
        if (stop == null) return;
        stop.Cancel();
        await worker.ConfigureAwait(false);
        stop.Dispose();
        stop = null;
    }

    public async Task WriteAsync(Guid configId, MonitorItem point, string value)
    {
        var connection = active;
        if (connection == null || configId != connection.ConfigId || point.PLCConfigId != configId)
            throw new InvalidOperationException("写入点位与当前 PLC 连接不匹配");

        await writes.WaitAsync().ConfigureAwait(false);
        try
        {
            if (active != connection || connection.Token.IsCancellationRequested)
                throw new InvalidOperationException("PLC 连接已切换");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            timeout.CancelAfter(Plc.DefaultTimeout);
            await connection.Client.WriteValue(point, value, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            writes.Release();
        }
    }

    private async Task RunAsync(PLCConfig config, IReadOnlyList<MonitorItem> items, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var plc = new Plc(config.CpuType, config.IP, config.Port, config.Rack, config.Slot);
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        timeout.CancelAfter(Plc.DefaultTimeout);
                        await plc.OpenAsync(timeout.Token).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    var plan = S7PlcExtension.CreateReadPlan(items, plc.MaxPDUSize);
                    active = new Connection(plc, config.Id, token);
                    try
                    {
                        ConnectionStatusChanged?.Invoke(true);
                        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(config.IntervalMs));
                        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeout.CancelAfter(Plc.DefaultTimeout);
                            await plan.ReadAsync(plc, timeout.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        active = null;
                        await writes.WaitAsync().ConfigureAwait(false);
                        writes.Release();
                        ConnectionStatusChanged?.Invoke(false);
                    }
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogReceived?.Invoke($"PLC 通信失败，3 秒后重连：{ex.Message}");
                }
                await Task.Delay(3000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
