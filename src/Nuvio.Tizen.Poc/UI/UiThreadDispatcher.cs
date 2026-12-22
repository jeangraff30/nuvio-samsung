using System.Collections.Concurrent;
using System.Diagnostics;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Marshals callbacks from background sockets, HttpClient, and Tizen.Multimedia.Player
/// safely onto the DALi/NUI main loop with a per-frame time budget (~8ms) to keep 60 FPS scrolling smooth.
/// </summary>
public static class UiThreadDispatcher
{
    private static readonly ConcurrentQueue<Action> Queue = new();
    private static global::Tizen.NUI.Timer? _timer;
    private static int _uiThreadId;

    public static void Initialize()
    {
        _uiThreadId = Environment.CurrentManagedThreadId;
        if (_timer is not null)
        {
            return;
        }

        _timer = new global::Tizen.NUI.Timer(16u);
        _timer.Tick += (_, _) =>
        {
            Drain();
            return true;
        };
        _timer.Start();
    }

    public static void Post(Action action)
    {
        if (Environment.CurrentManagedThreadId == _uiThreadId && _timer is not null)
        {
            try
            {
                action();
            }
            catch
            {
                // Keep UI loop alive if a callback throws.
            }
            return;
        }

        Queue.Enqueue(action);
    }

    public static void Shutdown()
    {
        try
        {
            _timer?.Stop();
            _timer?.Dispose();
        }
        catch
        {
            // Ignore shutdown errors.
        }
        _timer = null;
        while (Queue.TryDequeue(out _)) { }
    }

    private static void Drain()
    {
        if (Queue.IsEmpty)
        {
            return;
        }

        long startTicks = Stopwatch.GetTimestamp();
        long budgetTicks = (long)(Stopwatch.Frequency * 0.008); // ~8 ms max per frame
        int processed = 0;

        while (processed < 32 && Queue.TryDequeue(out var action))
        {
            processed++;
            try
            {
                action();
            }
            catch
            {
                // Keep UI loop resilient.
            }

            if (processed >= 4 && (Stopwatch.GetTimestamp() - startTicks) >= budgetTicks)
            {
                break;
            }
        }
    }
}