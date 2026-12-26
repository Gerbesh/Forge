#if !PLAYER
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Forge;

internal static partial class Trailer
{
    // One sample clock for the entire edit. Independent per-shot rounding would
    // accumulate drift, especially for frame rates that do not divide 24 kHz.
    static object Soundtrack(Plan plan, Timeline<IGame> recording, int frames, string file)
    {
        const int rate = GameAudio.Rate, channels = 2, stride = channels * sizeof(short);
        int At(int frame) => checked((int)(((long)frame * rate + plan.Fps / 2) / plan.Fps));
        int samples = At(frames);
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * stride);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)channels);
        writer.Write(rate);
        writer.Write(rate * stride);
        writer.Write((ushort)stride);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(samples * stride);

        int frame = 0, pending = 0;
        var mix = new int[channels * rate];
        var pcm = new short[channels * ((rate + plan.Fps - 1) / plan.Fps)];
        var events = new List<object>();
        string? branch = null;
        long cursor = -1;
        foreach (var shot in plan.Shots)
        {
            // A cut to another timeline or a discontinuous seek starts clean.
            // A hold or continuous camera cut never repeats its first cue.
            if (shot.Branch != branch || shot.From < cursor || shot.From > cursor + 1)
            {
                branch = shot.Branch;
                cursor = shot.From - 1;
                Array.Clear(mix, 0, pending);
                pending = 0;
            }
            for (int i = 0; i < shot.Frames; i++, frame++)
            {
                long tick = shot.Tick(i);
                if (tick > cursor)
                {
                    var game = recording.Read(shot.Branch, tick);
                    foreach (var cue in GameAudio.History(game))
                    {
                        if (cue.Tick <= cursor || cue.Tick > tick) continue;
                        var effect = cue.Pcm();
                        if (effect.Length == 0) continue;
                        events.Add(new { shot = shot.Id, shot.Branch, cue.Tick, cue.Action, cue.Pan, frame, sample = At(frame) });
                        for (int j = 0; j < effect.Length; j++) mix[j] = checked(mix[j] + effect[j]);
                        pending = Math.Max(pending, effect.Length);
                    }
                    cursor = tick;
                }
                int length = channels * (At(frame + 1) - At(frame));
                int used = Math.Min(pending, length);
                for (int j = 0; j < used; j++)
                    pcm[j] = (short)Math.Clamp(mix[j], short.MinValue, short.MaxValue);
                Array.Clear(pcm, used, length - used);
                writer.Write(MemoryMarshal.AsBytes(pcm.AsSpan(0, length)));
                pending -= used;
                Array.Copy(mix, used, mix, 0, pending);
                Array.Clear(mix, pending, used);
            }
        }
        writer.Flush();
        if (stream.Length != 44L + samples * stride) throw new InvalidDataException("Mismatched audio length");
        stream.Position = 0;
        string digest = Convert.ToHexString(SHA256.HashData(stream));
        return new { file = Path.GetFileName(file), rate, channels, samples, digest, events };
    }
}
#endif
