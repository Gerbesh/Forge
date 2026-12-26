using System.Runtime.InteropServices;

namespace Forge;

// Audio is optional. Only the player thread writes samples. SDL owns the queue
// and copies interleaved signed 16-bit stereo before returning from QueueAudio.
internal sealed class WindowAudio : IDisposable
{
    const uint Audio = 0x10;
    const ushort S16LE = 0x8010;
    const int FrameBytes = 2 * sizeof(short);
    const int MaxBytes = GameAudio.Rate * FrameBytes * 2 / 5; // 400 ms, including one complete delivery burst

    [StructLayout(LayoutKind.Sequential)]
    struct Spec
    {
        public int Frequency;
        public ushort Format;
        public byte Channels, Silence;
        public ushort Samples, Padding;
        public uint Size;
        public nint Callback, UserData;
    }

    [DllImport("SDL2")] static extern int SDL_InitSubSystem(uint flags);
    [DllImport("SDL2")] static extern void SDL_QuitSubSystem(uint flags);
    [DllImport("SDL2")] static extern nint SDL_GetCurrentAudioDriver();
    [DllImport("SDL2")] static extern uint SDL_OpenAudioDevice(nint name, int capture, in Spec desired, out Spec obtained, int changes);
    [DllImport("SDL2")] static extern void SDL_PauseAudioDevice(uint device, int pause);
    [DllImport("SDL2")] static extern int SDL_QueueAudio(uint device, nint data, uint length);
    [DllImport("SDL2")] static extern uint SDL_GetQueuedAudioSize(uint device);
    [DllImport("SDL2")] static extern void SDL_ClearQueuedAudio(uint device);
    [DllImport("SDL2")] static extern void SDL_CloseAudioDevice(uint device);

    readonly GameAudio effects;
    uint device;
    bool initialized, playing, unavailable;
    int cues, dropped;
    long bytes;
    string? driver;

    internal WindowAudio(bool enabled)
    {
        effects = new GameAudio(Queue, Stop) { Enabled = enabled };
        if (effects.Enabled) Open();
    }

    void Open()
    {
        if (device != 0) return;
        try
        {
            if (!initialized) initialized = SDL_InitSubSystem(Audio) == 0;
            if (initialized)
            {
                driver = Marshal.PtrToStringUTF8(SDL_GetCurrentAudioDriver());
                var spec = new Spec { Frequency = GameAudio.Rate, Format = S16LE, Channels = 2, Samples = 512 };
                device = SDL_OpenAudioDevice(0, 0, in spec, out _, 0);
            }
        }
        catch (EntryPointNotFoundException) { }
        unavailable = device == 0;
        if (unavailable) effects.Enabled = false;
    }

    unsafe bool Queue(string action, float pan, short[] samples)
    {
        if (device == 0) return false;
        uint length = checked((uint)samples.Length * sizeof(short));
        if (PendingBytes + length > MaxBytes)
        {
            dropped++;
            return true;
        }
        fixed (short* p = samples)
            if (SDL_QueueAudio(device, (nint)p, length) != 0)
            {
                unavailable = true;
                return false;
            }
        if (!playing) SDL_PauseAudioDevice(device, 0);
        playing = true;
        cues++;
        bytes += length;
        return true;
    }

    internal void Stop()
    {
        if (device == 0 || !playing) return;
        SDL_PauseAudioDevice(device, 1);
        SDL_ClearQueuedAudio(device);
        playing = false;
    }

    internal void Observe(IGame game, string branch, bool emit)
    {
        if (effects.Enabled) effects.Observe(game, branch, emit);
        else Stop();
    }

    internal void Toggle(IGame game, string branch)
    {
        effects.Enabled = !effects.Enabled;
        if (!effects.Enabled) return;
        Open();
        Observe(game, branch, false);
    }

    internal uint PendingBytes => device == 0 ? 0 : SDL_GetQueuedAudioSize(device);

    internal object Report() => new { enabled = effects.Enabled, unavailable, driver, rate = GameAudio.Rate, cues, bytes, dropped };

    public void Dispose()
    {
        effects.Dispose();
        if (device != 0) SDL_CloseAudioDevice(device);
        if (initialized) SDL_QuitSubSystem(Audio);
        device = 0;
        initialized = false;
    }
}
