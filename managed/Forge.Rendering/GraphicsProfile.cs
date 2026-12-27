using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge;

/// <summary>Portable light switches. The host chooses radii, strength and materials.</summary>
public readonly record struct RayLightingSettings(RayShadowMode Shadows, bool Ambient, bool Indirect, bool Reflections);

public enum GraphicsProfileStatus { Missing, Loaded, Invalid, Unavailable }

/// <summary>Player choices only. Never load a module, asset or application ID
/// from preferences. Resolve against a fresh catalog on every device.</summary>
public readonly record struct GraphicsProfile(ReconstructionSettings Mode, RayLightingSettings Light)
{
    public bool IsValid => Mode.IsValid && Enum.IsDefined(Light.Shadows) &&
        (!Mode.RayReconstruction || Light.Reflections);

    // Keep the original API callable. Input scaling now follows the session range.
    public GraphicsProfile Resolve(ReconstructionCatalog catalog, bool rayTracing, bool hasReflectors,
        bool fixedResolution) => Resolve(catalog,rayTracing,hasReflectors);

    /// <summary>Keep the original choice on disk when hardware, content, resolution
    /// or modules change. First drop reflection guides, then try the same provider
    /// at Quality or another supported preset. Otherwise use built-in TAA.</summary>
    public GraphicsProfile Resolve(ReconstructionCatalog catalog, bool rayTracing, bool hasReflectors)
    {
        if (!IsValid) throw new InvalidOperationException("Invalid graphics preferences");
        var light=rayTracing ? Light with { Reflections=Light.Reflections && hasReflectors } : default;
        var mode=Mode;
        if (mode.RayReconstruction && (!light.Reflections || !catalog.Supports(mode)))
            mode=mode with { RayReconstruction=false };
        if (catalog.Supports(mode)) return new(mode,light);
        var quality=new ReconstructionSettings(mode.Method,ReconstructionPreset.Quality);
        if (catalog.Supports(quality)) return new(quality,light);
        foreach (var option in catalog.Options)
            if (option.Available && option.Settings.Method==mode.Method && !option.Settings.RayReconstruction)
                return new(option.Settings,light);
        return new(new(ReconstructionMethod.Taa),light);
    }

    // Version the filename so an older executable never replaces newer preferences.
    const string FileName="forge-graphics.v1.json";
    const int MaxBytes=4096;
    sealed record Data(ReconstructionMethod Method, ReconstructionPreset Preset, bool RayReconstruction,
        RayShadowMode Shadows, bool Ambient, bool Indirect, bool Reflections);
    static readonly JsonSerializerOptions json=new() {
        RespectRequiredConstructorParameters=true, AllowDuplicateProperties=false,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        Converters={new JsonStringEnumConverter(allowIntegerValues:false)}, WriteIndented=true
    };

    /// <summary>Read once at startup from a host-owned per-game user directory.
    /// Only use the out value on Loaded. No directory is created by a read.</summary>
    public static GraphicsProfileStatus Read(string directory,out GraphicsProfile value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        value=default;
        try
        {
            using var stream=new FileStream(Path.Combine(directory,FileName),FileMode.Open,FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            long length=stream.Length;
            if (length is not (>0 and <=MaxBytes)) return GraphicsProfileStatus.Invalid;
            var bytes=new byte[(int)length];
            stream.ReadExactly(bytes);
            var data=JsonSerializer.Deserialize<Data>(bytes,json);
            if (data==null) return GraphicsProfileStatus.Invalid;
            var profile=new GraphicsProfile(new(data.Method,data.Preset) { RayReconstruction=data.RayReconstruction },
                new(data.Shadows,data.Ambient,data.Indirect,data.Reflections));
            if (!profile.IsValid) return GraphicsProfileStatus.Invalid;
            value=profile;
            return GraphicsProfileStatus.Loaded;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return GraphicsProfileStatus.Missing; }
        catch (JsonException) { return GraphicsProfileStatus.Invalid; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return GraphicsProfileStatus.Unavailable; }
    }

    /// <summary>Atomically replace only this game's graphics preferences after a
    /// successful change. Serialize writes outside the rendering loop.</summary>
    public bool TrySave(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!IsValid) return false;
        string? temp=null;
        try
        {
            string path=Path.Combine(Directory.CreateDirectory(directory).FullName,FileName);
            var data=new Data(Mode.Method,Mode.Preset,Mode.RayReconstruction,Light.Shadows,
                Light.Ambient,Light.Indirect,Light.Reflections);
            string candidate=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            using (var stream=new FileStream(candidate,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                temp=candidate;
                JsonSerializer.Serialize(stream,data,json);
                stream.Flush(true);
            }
            File.Move(temp,path,true);
            temp=null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            if (temp!=null)
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
