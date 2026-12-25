using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct DrawRange(int First,int Count);
    readonly List<DrawRange> ranges=[];
    readonly Dictionary<ReadOnlyMemory<Vertex>,int> resident=[];
    int shown, lastCount;

    void ForgetParts()
    {
        ranges.Clear();
        resident.Clear();
        shown=0;
    }

    /// <summary>Retain immutable slices across insertions, removals and visibility
    /// changes. Never edit a published slice in place. Pass a new array instead.
    /// Draw order is preserved for coplanar faces. Ordinary SetScene releases the cache.</summary>
    public void SetImmutableSceneParts(ReadOnlySpan<ReadOnlyMemory<Vertex>> parts,
        Vector3 worldOrigin=default, float renderScale=1)
    {
        int visible=0, extra=0;
        foreach(var part in parts)
        {
            Validate(part.Length);
            visible=checked(visible+part.Length);
            if(!resident.ContainsKey(part))extra+=part.Length;
        }
        Validate(visible);
        SetRenderSpace(worldOrigin,renderScale);
        if(visible==0) { SetScene([],worldOrigin,renderScale); return; }
        // Repack on major view changes. Limit stale storage and command count
        // without dropping geometry, even in a heavily fragmented scene.
        bool pack=resident.Count==0 || staticCount+extra>Math.Min(MaxVertices,visible+Math.Max(65536,visible/3));
        for(;;)
        {
            if(pack)
            {
                staticCount=0;
                resident.Clear();
                revision=(ulong)Interlocked.Increment(ref nextRevision);
            }
            Ensure(pack?visible:staticCount+extra);
            ranges.Clear();
            foreach(var part in parts)
            {
                if(part.IsEmpty)continue;
                if(pack || !resident.TryGetValue(part,out int at))
                {
                    at=staticCount;
                    resident[part]=at;
                    Copy(part.Span,at);
                    staticCount+=part.Length;
                }
                if(ranges.Count>0 && ranges[^1].First+ranges[^1].Count==at)
                    ranges[^1]=new(ranges[^1].First,ranges[^1].Count+part.Length);
                else ranges.Add(new(at,part.Length));
            }
            if(ranges.Count<=96)break;
            pack=true;
        }
        shown=visible;
    }

    void CompactParts()
    {
        var packed=new Vertex[shown];
        int offset=0;
        foreach(var range in ranges)
        {
            buffer.AsSpan(range.First,range.Count).CopyTo(packed.AsSpan(offset));
            offset+=range.Count;
        }
        SetScene(packed,origin,scale);
    }
}
