using System.Text.Json;

namespace Forge;

/// <summary>Single-writer frame loop for hosts which supply an existing scene, game clock and save system.
/// Each command and time slice goes through the native scheduler, in call order. The host can run a slice on
/// a worker and must Join it before interacting with the world again. Only the owner thread calls the pump.</summary>
public sealed class FramePump<T> : IDisposable
{
    const int Window = 256;
    Kernel? kernel;
    Task<T>? pending;
    int tick;
    bool disposed;
    public long Sequence { get; private set; }
    public long Commands { get; private set; }
    public int Dispatched { get; private set; }
    public bool Pending => pending != null;
    public bool Busy => pending is { IsCompleted:false };

    void Idle()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Pending) throw new InvalidOperationException("Join the previous step before accessing the world");
    }

    // One slot per event. Duration is independent of slot number, so fractional frames and
    // pauses have the same ordering as inputs. Rotate the diagnostic window between events.
    JsonElement Schedule(string kind, object input)
    {
        Idle();
        if (kernel == null || tick == Window)
        {
            var next = new Kernel();
            try { next.Call(new {op="init", branch="live", data="live"}); }
            catch { next.Dispose(); throw; }
            kernel?.Dispose();
            kernel = next;
            tick = 0;
        }
        kernel.Call(new {op="submit", branch="live", at=tick+1, expected=2*tick,
            key="event_"+tick, input=new {kind, value=input}});
        var due = kernel.Call(new {op="advance", branch="live", steps=1});
        tick++;
        var events = due.GetProperty("commands");
        if (due.GetProperty("tick").GetInt32()!=tick || events.GetArrayLength()!=1)
            throw new InvalidDataException("Unexpected scheduler cursor");
        Sequence++;
        return events[0].GetProperty("input").GetProperty("value");
    }

    public TResult Dispatch<TResult>(string payload, Func<string,TResult> apply)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(apply);
        string value = Schedule("command",payload).GetString()!;
        Commands++;
        return apply(value);
    }

    long Duration(long microseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(microseconds);
        return Schedule("frame",microseconds).GetInt64();
    }

    public T Step(long microseconds, Func<long,T> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step(Duration(microseconds));
    }

    public void Start(long microseconds, Func<long,T> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var duration = Duration(microseconds);
        pending = Task.Run(() => step(duration));
        Dispatched++;
    }

    public T Join()
    {
        var task = pending ?? throw new InvalidOperationException("No step scheduled");
        try { return task.GetAwaiter().GetResult(); }
        finally { pending = null; }
    }

    public void Dispose()
    {
        if (disposed) return;
        try { if (Pending) Join(); }
        finally { kernel?.Dispose(); disposed=true; }
    }
}
