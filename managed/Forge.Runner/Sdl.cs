using System.Runtime.InteropServices;
using Forge.UI;

namespace Forge;

// SDL2 is optional. No resolver, display connection or font is needed by other commands.
internal static class Sdl
{
    const string Video = "SDL2", Ttf = "SDL2_ttf";
    internal const uint Argb8888 = 0x16362004; // little endian BGRA

    internal static void Resolve()
    {
        if (!Environment.Is64BitProcess || !BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("play requires a little-endian 64-bit platform");
        if (OperatingSystem.IsLinux())
            NativeLibrary.SetDllImportResolver(typeof(Sdl).Assembly, (name, _, _) => name switch
            {
                Video => NativeLibrary.Load("libSDL2-2.0.so.0"),
                Ttf => NativeLibrary.Load("libSDL2_ttf-2.0.so.0"),
                _ => 0
            });
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Surface
    {
        public uint Flags;
        public nint Format;
        public int Width, Height, Pitch;
        public nint Pixels;
    }

    // SDL_Event is a union. Only read fields belonging to the current event type.
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    internal struct Event
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Timestamp;
        [FieldOffset(12)] public byte WindowEvent;
        [FieldOffset(13)] public byte Repeat;
        [FieldOffset(16)] public byte Button;
        [FieldOffset(16)] public int Scan;
        [FieldOffset(20)] public int X;
        [FieldOffset(24)] public int Y;
        [FieldOffset(24)] public ushort Modifiers;
        [FieldOffset(28)] public int DeltaX;
        [FieldOffset(20)] public int Wheel;
        [FieldOffset(24)] public uint Direction;
    }

    [DllImport(Video)] internal static extern int SDL_Init(uint flags);
    [DllImport(Video)] internal static extern void SDL_Quit();
    [DllImport(Video)] static extern nint SDL_GetError();
    [DllImport(Video)] internal static extern nint SDL_CreateWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        int x, int y, int width, int height, uint flags);
    [DllImport(Video)] internal static extern void SDL_SetWindowTitle(nint window, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Video)] internal static extern void SDL_GetWindowSize(nint window, out int width, out int height);
    [DllImport(Video)] internal static extern void SDL_SetWindowMinimumSize(nint window, int width, int height);
    [DllImport(Video)] internal static extern void SDL_DestroyWindow(nint window);
    [DllImport(Video)] internal static extern uint SDL_GetTicks();
    [DllImport(Video)] internal static extern int SDL_PollEvent(out Event ev);
    [DllImport(Video)] internal static extern int SDL_WaitEventTimeout(out Event ev, int ms);
    [DllImport(Video)] internal static extern nint SDL_CreateRenderer(nint window, int index, uint flags);
    [DllImport(Video)] internal static extern int SDL_GetRendererOutputSize(nint renderer, out int width, out int height);
    [DllImport(Video)] internal static extern void SDL_DestroyRenderer(nint renderer);
    [DllImport(Video)] internal static extern int SDL_SetRenderDrawColor(nint renderer, byte r, byte g, byte b, byte a);
    [DllImport(Video)] internal static extern int SDL_RenderClear(nint renderer);
    [DllImport(Video)] internal static extern int SDL_RenderReadPixels(nint renderer, nint rect, uint format, nint data, int pitch);
    [DllImport(Video)] internal static extern void SDL_RenderPresent(nint renderer);
    [DllImport(Video)] internal static extern nint SDL_CreateTexture(nint renderer, uint format, int access, int width, int height);
    [DllImport(Video)] internal static extern int SDL_LockTexture(nint texture, nint rect, out nint pixels, out int pitch);
    [DllImport(Video)] internal static extern void SDL_UnlockTexture(nint texture);
    [DllImport(Video)] internal static extern void SDL_DestroyTexture(nint texture);
    [DllImport(Video)] internal static extern int SDL_RenderCopy(nint renderer, nint texture, nint source, in UiRect target);
    [DllImport(Video)] internal static extern void SDL_FreeSurface(nint surface);
    [DllImport(Ttf)] internal static extern int TTF_Init();
    [DllImport(Ttf)] internal static extern void TTF_Quit();
    [DllImport(Ttf)] internal static extern nint TTF_OpenFont([MarshalAs(UnmanagedType.LPUTF8Str)] string file, int size);
    [DllImport(Ttf)] internal static extern void TTF_CloseFont(nint font);
    [DllImport(Ttf)] internal static extern nint TTF_RenderUTF8_Blended_Wrapped(nint font,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint color, uint wrap);

    static Exception Error() => new InvalidOperationException("SDL2: " + Marshal.PtrToStringUTF8(SDL_GetError()));
    internal static nint Require(nint value) => value != 0 ? value : throw Error();
    internal static void Check(int result) { if (result < 0) throw Error(); }
}

// Cache scene and UI separately. A camera drag must not rasterize all text.
internal sealed class StreamingLayer(nint renderer) : IDisposable
{
    nint texture;
    int width, height;

    internal unsafe void Upload(ReadOnlySpan<byte> pixels, int w, int h)
    {
        if (pixels.Length != checked(w * h * 4)) throw new ArgumentException("Expected BGRA");
        if (texture == 0 || w != width || h != height)
        {
            Dispose();
            texture = Sdl.Require(Sdl.SDL_CreateTexture(renderer, Sdl.Argb8888, 1, w, h));
            (width, height) = (w, h);
        }
        Sdl.Check(Sdl.SDL_LockTexture(texture, 0, out nint dest, out int pitch));
        try
        {
            int row = w * 4;
            if (pitch < row) throw new InvalidDataException("Short SDL texture row");
            if (pitch == row) pixels.CopyTo(new Span<byte>((void*)dest, pixels.Length));
            else for (int y = 0; y < h; y++)
                pixels.Slice(y * row, row).CopyTo(new Span<byte>((void*)(dest + pitch * y), row));
        }
        finally { Sdl.SDL_UnlockTexture(texture); }
    }

    internal void Draw(UiRect rect) => Sdl.Check(Sdl.SDL_RenderCopy(renderer, texture, 0, in rect));
    public void Dispose()
    {
        if (texture != 0) Sdl.SDL_DestroyTexture(texture);
        texture = 0;
    }
}
