using Forge;

internal sealed class DisplayLayerChecks(int w,int h)
{
    readonly byte[] scene=new byte[w*h*4], ui=new byte[w*h*4], final=new byte[w*h*4], raw=new byte[w*h*4];
    byte[]? view;

    // Half-transparent blue fills the entire viewport up to its last pixel.
    internal byte[] View(int width,int height)
    {
        if (view==null || view.Length!=width*height*4)
        {
            view=new byte[width*height*4];
            for(int j=0;j<view.Length;j+=4) view[j]=view[j+3]=128;
        }
        return view;
    }

    internal void Check(FrameRenderer renderer,int frame,int vw,int vh)
    {
        if(frame==21)
        {
            try { renderer.CaptureDisplayLayers(w,h,scene,scene); throw new Exception("Aliased outputs"); }
            catch(ArgumentException) { }
        }
        renderer.CaptureDisplayLayers(w,h,scene,ui);
        renderer.CaptureDisplay(w,h,final);
        if(vw==w) renderer.Capture(raw);
        else renderer.CaptureCanvas(raw);
        bool hasView=frame is 21 or 51 or 52 or 54 or 65 or 68 or 94;
        bool hasQuad=frame is 21 or 56 or 57 or 65 or 68 or 69;
        int left=vw==w ? 0 : w/16, top=vh==h ? 0 : h/16;
        int largest=0;
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            int j=4*(y*w+x);
            bool inside=x>=left && x<left+vw && y>=top && y<top+vh;
            bool centre=x==w/2 && y==h/2;
            bool marker=x is >=16 and <128 && y is >=16 and <64;
            bool red=hasQuad && x>=3*w/8 && x<5*w/8 && y>=3*h/8 && y<5*h/8;
            bool blue=hasView && inside;
            // Red sprite, viewport HUD, then the window overlay, all premultiplied.
            int r=red ? 128 : 0, g=0, b=0, a=r;
            if(blue) { r/=2; b=128; a=128+a/2; }
            if(centre) { r/=2; g=128; b/=2; a=128+a/2; }
            if(marker) { r=a=255; g=b=0; }
            if (Math.Abs(ui[j]-r)>1 || Math.Abs(ui[j+1]-g)>1 || Math.Abs(ui[j+2]-b)>1 ||
                Math.Abs(ui[j+3]-a)>1)
                throw new Exception($"Display UI at {frame} ({x},{y}) expected {r},{g},{b},{a} got {ui[j]},{ui[j+1]},{ui[j+2]},{ui[j+3]}");
            if(scene[j+3]!=255 || final[j+3]!=255) throw new Exception("Non-opaque presentation");
            for(int k=0;k<3;k++)
            {
                if(scene[j+k]!=raw[j+2-k]) throw new Exception("The scene input must match offscreen capture");
                int blend=ui[j+k]+(scene[j+k]*(255-ui[j+3])+127)/255;
                largest=Math.Max(largest,Math.Abs(final[j+k]-blend));
            }
        }
        // The post-filter must run before layer separation. On the next frame
        // regular offscreen compositing must include the same foreground.
        if (frame is 54 or 55 && Math.Abs(scene[0]-(frame==54 ? 32 : 16))>1)
            throw new Exception("Filter foreground was omitted or applied twice");
        if(largest>1) throw new Exception($"Recomposition differs by {largest} levels");
        Console.WriteLine($"Layers {frame} {w}x{h}: maximum error {largest}/255");
    }
}
