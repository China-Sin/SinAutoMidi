using System.IO;
using System.IO.Pipes;

namespace MidiAutoPlayer.Services;

/// <summary>
/// 单实例守卫：若程序已在运行，再次双击时直接通过命名管道唤醒并置顶已有主窗口，不会产生锁文件卡死。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\SinAutoMidi_SingleInstance_Mutex_v1";
    private const string PipeName = "SinAutoMidi_SingleInstance_Pipe_v1";

    private Mutex? _mutex;
    private CancellationTokenSource? _cts;
    private bool _isPrimary;

    public event Action? ActivateRequested;

    public bool TryAcquireOrNotifyExisting()
    {
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (createdNew)
        {
            _isPrimary = true;
            StartPipeListener();
            return true;
        }

        // Notify running primary instance to restore & come to front
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(800);
            using var writer = new StreamWriter(client);
            writer.WriteLine("ACTIVATE");
            writer.Flush();
        }
        catch { }

        _mutex.Dispose();
        _mutex = null;
        return false;
    }

    private void StartPipeListener()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server);
                    string? line = await reader.ReadLineAsync(ct);
                    if (string.Equals(line, "ACTIVATE", StringComparison.OrdinalIgnoreCase))
                    {
                        ActivateRequested?.Invoke();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(200, ct);
                }
            }
        }, ct);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;

        if (_isPrimary && _mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex?.Dispose();
        _mutex = null;
    }
}
