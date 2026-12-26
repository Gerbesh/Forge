namespace Forge;

internal sealed partial class View
{
    public void Png(string file) => FrameArchive.WritePng(file, Width, Height, Bgra);
}
