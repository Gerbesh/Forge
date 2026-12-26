using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct MotionDescriptor
    {
        public Matrix4x4 Clip;
        public Vector4 Origin;
        public Matrix4x4* Models;
        public Vector4* Positions;
        public ulong Token;
        public uint Debug;
    }

    [DllImport("forge_renderer")]
    static extern unsafe int forge_renderer_read_motion(ulong token, int width, int height, Half* pixels);

    // History belongs to the view. Portraits, thumbnails and other views
    // can render between two submissions without changing the prior camera.
    sealed class MotionHistory
    {
        public Matrix4x4 Camera;
        public Vector4 Origin;
        public bool Reversed;
        public bool Keyed;
        public RigidTransform[] Poses=[];
        public int Count;
        public Dictionary<ulong,int> Slots=new(), Next=new();
        public Matrix4x4[] Models=[];
        public Half[] Download=[];

        public void Prepare(ReadOnlySpan<RigidTransform> current,ReadOnlySpan<ulong> keys,bool valid)
        {
            if(!keys.IsEmpty && keys.Length!=current.Length)
                throw new ArgumentException("Expected one motion key per transform",nameof(TransformKeys));
            if(Models.Length<current.Length) Array.Resize(ref Models,current.Length);
            Next.Clear();
            bool keyed=!keys.IsEmpty;
            for(int i=0;i<current.Length;i++)
            {
                int slot=i;
                Models[i]=default;
                if(keyed)
                {
                    if(keys[i]==0) continue;
                    if(!Next.TryAdd(keys[i],i))
                        throw new ArgumentException("Duplicate nonzero motion key",nameof(TransformKeys));
                    if(!Slots.TryGetValue(keys[i],out slot))continue;
                }
                if(valid && keyed==Keyed && slot<Count && current[i].Id==Poses[slot].Id)
                    Models[i]=Poses[slot].Model;
            }
        }

        public void Commit(Matrix4x4 camera, Vector4 origin, bool reversed, ReadOnlySpan<RigidTransform> poses,bool keyed)
        {
            Camera=camera;
            Origin=origin;
            Reversed=reversed;
            Keyed=keyed;
            if(Poses.Length<poses.Length)Array.Resize(ref Poses,poses.Length);
            poses.CopyTo(Poses);
            Count=poses.Length;
            (Slots,Next)=(Next,Slots);
        }
    }

    MotionHistory? history;
    bool motionRequested;
    ulong motionToken;
    static long nextMotionToken;

    void UpdateMotionMode()
    {
        if(motionRequested || temporal)history??=new();
        else { history=null; motionToken=0; }
    }

    /// <summary>Produce GPU-resident opaque motion in Draw and Submit.
    /// History advances on successful renders, never on a picking replay.</summary>
    public bool MotionVectors
    {
        get => history!=null;
        set
        {
            motionRequested=value;
            UpdateMotionMode();
        }
    }
    /// <summary>Display motion direction and speed in place of scene colour.</summary>
    public bool DebugMotion { get; set; }
    /// <summary>One stable key per joint or rigid transform. Zero discards its
    /// history. With no keys, slots and object IDs must be stable.</summary>
    public ReadOnlyMemory<ulong> TransformKeys { get; set; }
    /// <summary>Prior world position per streamed vertex (W=1 known, W=0 missing).
    /// The transform palette takes precedence. Untracked streamed vertices
    /// have no history. Static vertices default to camera motion.</summary>
    public ReadOnlyMemory<Vector4> PreviousPositions { get; set; }

    /// <summary>Call before rendering a cut, loading a different world or
    /// replacing an object without changing its identity.</summary>
    public void ResetMotionHistory()
    {
        motionToken=0;
        phase=0;
        if(history!=null)history.Origin=default;
    }

    /// <summary>Synchronously read the latest GPU plane. XY = previous minus
    /// current pixel centre, in scene pixels with Y down. Z = prior projected
    /// depth. W = 1 for known in-frustum coordinates, 0 otherwise. Visibility
    /// in the previous frame must be checked separately by temporal consumers.</summary>
    public unsafe void ReadMotion(Span<Vector4> destination)
    {
        if(history==null || motionToken==0)
            throw new InvalidOperationException("Render with MotionVectors enabled first");
        if(destination.Length!=Width*Height)
            throw new ArgumentException("Expected one motion sample per scene pixel",nameof(destination));
        if(history.Download.Length!=destination.Length*4)
            history.Download=new Half[destination.Length*4];
        var src=history.Download;
        fixed(Half* data=src)CheckWindow(forge_renderer_read_motion(motionToken,Width,Height,data));
        for(int i=0;i<destination.Length;i++)
        {
            int j=i*4;
            destination[i]=new((float)src[j],(float)src[j+1],(float)src[j+2],(float)src[j+3]);
        }
    }
}
