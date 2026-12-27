using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Forge;

/// <summary>Optional replacement for Triangles when a scene streams or reuses vertex buffers.
/// The returned buffer is valid until the next render on this instance.</summary>
public interface IStreamedScene
{
    GeometrySlice BuildFrame(uint selected, int lod, float span);
}

/// <summary>Optional presentation samples between fixed steps. Fraction is the
/// part of the current tick already elapsed, strictly between zero and one.
/// The whole-tick view uses IStreamedScene.BuildFrame. Sample only visual
/// state, never advance simulation or consume gameplay randomness. Keep IDs
/// consistent with the world at the last completed tick.</summary>
public interface ISampledScene : IStreamedScene
{
    Shot SampleCamera(Shot current, float fraction) => current;
    GeometrySlice SampleFrame(uint selected, int lod, float span, float fraction);
}

public readonly record struct GeometrySlice(Vertex[] Buffer, int Count, object Metrics);

/// <summary>Optional segmented progress bar. Progress is normalized over the entire track.</summary>
public interface IProgressTrack
{
    IReadOnlyList<string> Milestones { get; }
    float Progress { get; }
    string TrackCaption { get; }
}

/// <summary>Reusable staging buffer. Positions are translated relative to the camera before conversion to GPU vertices.</summary>
public sealed class SceneBuffer
{
    Vertex[] data = [];
    public int Count { get; private set; }
    public void Reset() => Count = 0;
    public void Append(ReadOnlySpan<Vertex> vertices, Vector3 offset = default)
    {
        int end = checked(Count + vertices.Length);
        if (end > 6_000_000 || vertices.Length % 3 != 0) throw new InvalidDataException("Invalid triangle batch");
        if (end > data.Length) Array.Resize(ref data, Math.Min(6_000_000, Math.Max(end, 2 * data.Length)));
        var target = data.AsSpan(Count, vertices.Length);
        if (offset == Vector3.Zero) vertices.CopyTo(target);
        else for (int i=0; i<vertices.Length; i++)
            target[i] = vertices[i] with { Position = vertices[i].Position + offset };
        Count = end;
    }
    public GeometrySlice Finish(object metrics) => new(data, Count, metrics);
}

/// <summary>Indexed immutable pages. Open only the required range, including for a cold seek.
/// The digest table captured at session start prevents mixing pages with later edits.</summary>
public sealed class PageArchive
{
    readonly string path;
    readonly byte[] hashes;
    readonly int size;
    public int Count { get; }
    public PageArchive(string file)
    {
        path = Path.GetFullPath(file);
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[16];
        stream.ReadExactly(header);
        Count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        size = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        if (!header[..8].SequenceEqual("FORGEP01"u8) || Count is < 1 or > 1_000_000 ||
            size is < 1 or > 16_777_216 || stream.Length != 16 + Count * (32L + size))
            throw new InvalidDataException("Invalid Forge page index");
        hashes = new byte[32*Count];
        stream.ReadExactly(hashes);
    }
    public byte[] Read(int page)
    {
        if ((uint)page >= Count) throw new ArgumentOutOfRangeException(nameof(page));
        using var stream = File.OpenRead(path);
        stream.Position = 16L + hashes.Length + (long)size*page;
        var data = new byte[size];
        stream.ReadExactly(data);
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(hashes.AsSpan(page*32,32)))
            throw new InvalidDataException($"Page {page} changed or damaged. Reload the project.");
        return data;
    }
}

/// <summary>Single render-thread owner. The loader must accept one concurrent speculative read.
/// At most capacity resident entries plus one pending entry. Prefetch failures surface only on use.</summary>
public sealed class PageCache<TKey,T> where TKey : notnull where T : class
{
    readonly int capacity;
    readonly Func<TKey,T> load;
    readonly Dictionary<TKey,(T Item, LinkedListNode<TKey> Link)> entries = new();
    readonly LinkedList<TKey> recent = new();
    (TKey Key,Task<T> Work)? pending;
    public int Count => entries.Count;
    public long Loads { get; private set; }
    public long Hits { get; private set; }
    public long PrefetchUses { get; private set; }
    public long Evictions { get; private set; }
    public PageCache(int capacity, Func<TKey,T> load)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity=capacity;
        this.load=load ?? throw new ArgumentNullException(nameof(load));
    }
    public void Prefetch(TKey key)
    {
        if (entries.ContainsKey(key)) return;
        if (pending is {} p && (!p.Work.IsCompleted || entries.Comparer.Equals(p.Key,key))) return;
        var task = Task.Run(() => load(key));
        _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        pending=(key,task);
    }
    public T Get(TKey key)
    {
        if (entries.TryGetValue(key,out var hit))
        {
            recent.Remove(hit.Link);
            recent.AddFirst(hit.Link);
            Hits++;
            return hit.Item;
        }
        T result;
        if (pending is {} p && entries.Comparer.Equals(p.Key,key))
        {
            pending=null;
            result=p.Work.GetAwaiter().GetResult();
            PrefetchUses++;
        }
        else result=load(key);
        if (entries.Count==capacity)
        {
            entries.Remove(recent.Last!.Value);
            recent.RemoveLast();
            Evictions++;
        }
        entries.Add(key,(result,recent.AddFirst(key)));
        Loads++;
        return result;
    }
}
