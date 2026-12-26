using System.Runtime.InteropServices;
using System.Text.Json;

namespace Forge;

// Presentation only. Observe on the player thread, with emit=false after replacing
// the timeline or seeking. Playback never owns a world clock or an event subscription.
internal sealed class GameAudio : IDisposable
{
    internal readonly record struct Cue(long Tick, int Order, string Action, float X, float Z)
    {
        internal float Pan => Math.Clamp(X / 8f, -1, 1);
        internal short[] Pcm() => Synthesize(Action, Pan);
    }
    internal const int Rate = 24000;
    static bool Silent => Environment.GetEnvironmentVariable("FORGE_QA_SILENT") != null;
    readonly Func<string, float, short[], bool> sink;
    readonly Action stop;
    bool enabled = true, disposed;
    IGame? source;
    string? branch;
    long tick;
    Cue[] previous = [];

    internal GameAudio(Func<string, float, short[], bool> sink, Action? stop = null)
    {
        this.sink = sink;
        this.stop = stop ?? (() => { });
    }

#if WINDOWS
    internal GameAudio()
    {
        var output = new WaveOut();
        sink = (_, _, pcm) => output.Play(pcm);
        stop = output.Stop;
    }
#endif

    public bool Enabled
    {
        get => enabled && !Silent && !disposed;
        set
        {
            enabled = value;
            if (!value) stop();
        }
    }

    public void Observe(IGame game, string branch, bool emit)
    {
        if (disposed) return;
        if (Silent)
        {
            stop();
            source = null;
            previous = [];
            return;
        }
        Cue[] next;
        try { next = History(game); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // Game plugins need not provide depot diagnostics.
            source = null;
            previous = [];
            return;
        }

        bool continuous = emit && ReferenceEquals(source, game) && this.branch == branch && game.Tick >= tick;
        source = game;
        this.branch = branch;
        tick = game.Tick;
        var last = previous;
        previous = next;
        if (!continuous) { stop(); return; }
        if (!Enabled) return;

        // A bounded queue can drop old decisions. Match its overlap, not just tick:
        // a paused player may move a crate several times at the same tick.
        int overlap = Math.Min(last.Length, next.Length);
        while (overlap > 0 && !last.AsSpan().EndsWith(next.AsSpan(0, overlap))) overlap--;
        foreach (var cue in next.AsSpan(overlap))
        {
            short[] samples = cue.Pcm();
            if (samples.Length == 0) continue;
            bool ok;
            try { ok = sink(cue.Action, cue.Pan, samples); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { ok = false; }
            if (!ok) { Enabled = false; return; }
        }
    }

    internal static Cue[] History(IGame game)
    {
        var world = JsonSerializer.SerializeToElement(game.Inspect(0), Wire.Json);
        if (world.ValueKind != JsonValueKind.Object || !world.TryGetProperty("history", out var history)
            || history.ValueKind != JsonValueKind.Array) return [];
        var cues = new List<Cue>(history.GetArrayLength());
        foreach (var item in history.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("action", out var action)
                || action.GetString() is not string name || !item.TryGetProperty("tick", out var time)
                || !time.TryGetInt64(out long tick) || !item.TryGetProperty("order", out var index)
                || !index.TryGetInt32(out int order) || !item.TryGetProperty(name == "CrateMoved" ? "crate" : "from", out var p)
                || p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 3
                || !p[0].TryGetSingle(out var x) || !float.IsFinite(x)
                || !p[2].TryGetSingle(out var z) || !float.IsFinite(z)) continue;
            cues.Add(new(tick, order, name, x, z));
        }
        return cues.ToArray();
    }

    // Short, non-musical mechanical cues. The seed belongs to this sound alone.
    static short[] Synthesize(string action, float pan)
    {
        int ms = action switch
        {
            "Dispatched" => 95,
            "CrateMoved" => 135,
            "Collected" => 85,
            "Delivered" => 165,
            "Blocked" => 190,
            _ => 0
        };
        if (ms == 0) return [];
        int frames = Rate * ms / 1000;
        short[] pcm = new short[frames * 2];
        float left = MathF.Sqrt((1 - pan) / 2), right = MathF.Sqrt((1 + pan) / 2);
        var random = new Random(7921);
        float wood = 0;
        for (int i = 0; i < frames; i++)
        {
            float t = (float)i / Rate;
            float noise = random.NextSingle() * 2 - 1;
            wood += (noise - wood) * 0.14f;
            float Wave(float hz) => MathF.Sin(MathF.Tau * hz * t);
            float sample = action switch
            {
                "Dispatched" => Wave(740 + 1350 * t) * 0.7f + noise * 0.2f,
                "CrateMoved" => Wave(140 - 280 * t) * 0.45f + wood * 1.4f,
                "Collected" => noise * 0.4f + Wave(430) * 0.28f,
                "Delivered" => Wave(1060) * 0.52f + Wave(2475) * 0.24f + wood * 0.28f,
                "Blocked" => Wave(240 - 260 * t) * 0.6f + Wave(257 - 260 * t) * 0.3f,
                _ => 0
            };
            float envelope = MathF.Min(1, t * 600) * MathF.Pow(1 - (float)i / frames, 2);
            float value = 7900 * sample * envelope;
            pcm[2 * i] = (short)(value * left);
            pcm[2 * i + 1] = (short)(value * right);
        }
        return pcm;
    }

    public void Dispose()
    {
        disposed = true;
        source = null;
        previous = [];
        stop();
    }

#if WINDOWS
    // WinMM borrows both header and sample memory until the buffer is returned.
    // Queue at most three effects so accelerated play cannot accumulate a backlog.
    sealed class WaveOut
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct Format
        {
            public ushort Tag, Channels;
            public uint Rate, BytesPerSecond;
            public ushort Block, Bits, Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public nint Data;
            public uint Length, Recorded;
            public nuint User;
            public uint Flags, Loops;
            public nint Next;
            public nuint Reserved;
        }
        [DllImport("winmm.dll")] static extern uint waveOutOpen(out nint device, uint id, ref Format format, nint callback, nint state, uint flags);
        [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(nint device, nint header, uint size);
        [DllImport("winmm.dll")] static extern uint waveOutWrite(nint device, nint header, uint size);
        [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(nint device, nint header, uint size);
        [DllImport("winmm.dll")] static extern uint waveOutReset(nint device);
        [DllImport("winmm.dll")] static extern uint waveOutClose(nint device);
        static readonly uint Size = (uint)Marshal.SizeOf<Header>();
        readonly Queue<nint> pending = new();
        nint device;

        public bool Play(short[] pcm)
        {
            if (device == 0)
            {
                if (!OperatingSystem.IsWindows()) return false;
                var format = new Format { Tag = 1, Channels = 2, Rate = Rate, BytesPerSecond = Rate * 4, Block = 4, Bits = 16 };
                if (waveOutOpen(out var handle, uint.MaxValue, ref format, 0, 0, 0) != 0) return false;
                device = handle;
            }
            Reclaim();
            if (pending.Count >= 3) return true;
            var ptr = Marshal.AllocHGlobal((int)Size + pcm.Length * 2);
            var header = new Header { Data = ptr + (int)Size, Length = (uint)pcm.Length * 2 };
            Marshal.StructureToPtr(header, ptr, false);
            Marshal.Copy(pcm, 0, header.Data, pcm.Length);
            if (waveOutPrepareHeader(device, ptr, Size) != 0) { Marshal.FreeHGlobal(ptr); return false; }
            pending.Enqueue(ptr);
            return waveOutWrite(device, ptr, Size) == 0;
        }

        void Reclaim()
        {
            while (pending.TryPeek(out var ptr) && waveOutUnprepareHeader(device, ptr, Size) == 0)
                Marshal.FreeHGlobal(pending.Dequeue());
        }

        public void Stop()
        {
            if (device == 0) return;
            waveOutReset(device);
            Reclaim();
            if (waveOutClose(device) == 0) device = 0;
        }
    }
#endif
}
