using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    // One entry per contiguous mesh run, not per vertex. A second occurrence
    // of a key on either side makes the correspondence ambiguous.
    sealed class MeshHistory
    {
        readonly Dictionary<(uint Id,int Count),(int Before,int Now)> starts = new();
        public Vector4[] Prior = [];

        static int End(ReadOnlySpan<Vertex> vertices,int start)
        {
            uint id=vertices[start].Id;
            int end=start+1;
            while (end<vertices.Length && vertices[end].Id==id) end++;
            return end;
        }

        public int Match(ReadOnlySpan<Vertex> previous,ReadOnlySpan<Vertex> current)
        {
            if (Prior.Length<current.Length)
                Prior=new Vector4[Math.Min(MaxVertices,current.Length+Math.Max(4096,current.Length/8))];
            Prior.AsSpan(0,current.Length).Clear();
            starts.Clear();
            for (int i=0,end;i<previous.Length;i=end)
            {
                end=End(previous,i);
                var key=(previous[i].Id,end-i);
                if (key.Id==0 || i%3!=0 || end%3!=0) continue;
                if (!starts.TryAdd(key,(i,-1))) starts[key]=(-1,-1);
            }
            for (int i=0,end;i<current.Length;i=end)
            {
                end=End(current,i);
                var key=(current[i].Id,end-i);
                if (i%3!=0 || end%3!=0 || !starts.TryGetValue(key,out var start)) continue;
                starts[key]=start.Now<0 ? (start.Before,i) : (-1,-1);
            }
            int retained=0;
            foreach (var (key,start) in starts)
            {
                if (start.Before<0 || start.Now<0) continue;
                for (int j=0;j<key.Count;j++)
                {
                    Vector3 p=previous[start.Before+j].Position;
                    Prior[start.Now+j]=new(p,1);
                    if (p!=current[start.Now+j].Position) retained++;
                }
            }
            return retained;
        }
    }

    MeshHistory? meshHistory;
    ulong trackedToken;
    bool HasTrackedScene => canReplay && motionToken!=0 && motionToken==trackedToken;

    /// <summary>Number of moved vertices paired with a prior world position on
    /// the last tracked submission. Does not count camera motion.</summary>
    public int TrackedMovingVertices { get; private set; }

    /// <summary>Submit a complete triangle list with an immutable prefix and moving
    /// meshes. A contiguous run of vertices must retain its nonzero ID, vertex
    /// count and order between frames. Call ResetMotionHistory on a cut or ID
    /// reuse. Supply explicit PreviousPositions via Submit for arbitrary topology.</summary>
    public void SubmitTracked(int width,int height,Matrix4x4 viewProjection,ReadOnlySpan<Vertex> vertices,
        Vector3 worldOrigin=default,float renderScale=1)
    {
        Validate(vertices.Length);
        if (!MotionVectors || !PreviousPositions.IsEmpty || !Transforms.IsEmpty)
            throw new InvalidOperationException("Tracked scenes require motion vectors and no external poses");
        TrackedMovingVertices=0;
        if (!HasTrackedScene)
        {
            ResetMotionHistory();
            SetScene(vertices,worldOrigin,renderScale);
            Submit(width,height,viewProjection);
        }
        else
        {
            ReadOnlySpan<Vertex> previous=buffer.AsSpan(0,lastCount);
            int bytes=MemoryMarshal.AsBytes(previous).CommonPrefixLength(MemoryMarshal.AsBytes(vertices));
            int prefix=bytes/System.Runtime.CompilerServices.Unsafe.SizeOf<Vertex>();
            if (prefix==previous.Length && prefix==vertices.Length)
            {
                SetRenderSpace(worldOrigin,renderScale);
                HoldTracked(width,height,viewProjection);
                return;
            }
            // Never compare just a partial triangle or the moving half of a mesh.
            // Keep the resident prefix stable while different actors take turns moving.
            prefix=Math.Min(prefix,staticCount);
            prefix-=prefix%3;
            while (prefix>0 && (prefix<previous.Length && previous[prefix-1].Id==previous[prefix].Id ||
                                prefix<vertices.Length && vertices[prefix-1].Id==vertices[prefix].Id))
                prefix-=3;
            var stream=vertices[prefix..];
            meshHistory??=new();
            TrackedMovingVertices=meshHistory.Match(previous[prefix..],stream);
            SetRenderSpace(worldOrigin,renderScale);
            SetFixedCount(prefix);
            PreviousPositions=meshHistory.Prior.AsMemory(0,stream.Length);
            try { Submit(width,height,viewProjection,stream); }
            finally { PreviousPositions=default; }
        }
        trackedToken=motionToken;
    }

    /// <summary>Repeat the last tracked geometry with a new camera or jitter.
    /// No need to retain the source mesh. Object motion stops immediately.</summary>
    public void SubmitTracked(int width,int height,Matrix4x4 viewProjection)
    {
        if (!HasTrackedScene || !PreviousPositions.IsEmpty || !Transforms.IsEmpty)
            throw new InvalidOperationException("Submit a tracked scene first");
        HoldTracked(width,height,viewProjection);
    }

    void HoldTracked(int width,int height,Matrix4x4 viewProjection)
    {
        TrackedMovingVertices=0;
        SetFixedCount(lastCount);
        Submit(width,height,viewProjection);
        trackedToken=motionToken;
    }

    void SetFixedCount(int count)
    {
        if (staticCount==count) return;
        staticCount=count;
        revision=(ulong)Interlocked.Increment(ref nextRevision);
    }
}
