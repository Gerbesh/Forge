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
    /// <summary>Request AMD FSR frame generation for this reconstruction mode.</summary>
    public bool FrameGeneration { get; init; }

    public bool IsValid => (!FrameGeneration || Mode.Method is ReconstructionMethod.Fsr or
        ReconstructionMethod.Dlss or ReconstructionMethod.Xess) && Mode.IsValid && Enum.IsDefined(Light.Shadows) &&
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
        bool generate=FrameGeneration;
        GraphicsProfile Effective(ReconstructionSettings setting)=>new(setting,light) {
            FrameGeneration=generate && catalog.SupportsFrameGeneration(setting)
        };
        var mode=Mode;
        if (mode.RayReconstruction && (!light.Reflections || !catalog.Supports(mode)))
            mode=mode with { RayReconstruction=false };
        if (catalog.Supports(mode)) return Effective(mode);
        var quality=new ReconstructionSettings(mode.Method,ReconstructionPreset.Quality);
        if (catalog.Supports(quality)) return Effective(quality);
        foreach (var option in catalog.Options)
            if (option.Available && option.Settings.Method==mode.Method && !option.Settings.RayReconstruction)
                return Effective(option.Settings);
        return new(new(ReconstructionMethod.Taa),light);
    }

    // Version the filename so an older executable never replaces newer preferences.
    const string LegacyFile="forge-graphics.v1.json";
    const string GenerationFile="forge-graphics.v2.json";
    const int MaxBytes=4096;
    sealed record Data(ReconstructionMethod Method, ReconstructionPreset Preset, bool RayReconstruction,
        RayShadowMode Shadows, bool Ambient, bool Indirect, bool Reflections,
        [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? FrameGeneration=null);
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
            FileStream Open(string file)=>new(Path.Combine(directory,file),FileMode.Open,FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            FileStream source;
            bool legacy=false;
            try { source=Open(GenerationFile); }
            catch (FileNotFoundException) { source=Open(LegacyFile); legacy=true; }
            using var stream=source;
            long length=stream.Length;
            if (length is not (>0 and <=MaxBytes)) return GraphicsProfileStatus.Invalid;
            var bytes=new byte[(int)length];
            stream.ReadExactly(bytes);
            var data=JsonSerializer.Deserialize<Data>(bytes,json);
            if (data==null || data.FrameGeneration.HasValue==legacy) return GraphicsProfileStatus.Invalid;
            var profile=new GraphicsProfile(new(data.Method,data.Preset) { RayReconstruction=data.RayReconstruction },
                new(data.Shadows,data.Ambient,data.Indirect,data.Reflections)) { FrameGeneration=data.FrameGeneration==true };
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
            string root=Directory.CreateDirectory(directory).FullName;
            // Keep writing the original format until the first opt-in. A downgrade
            // can still open the old settings without discarding the new choice.
            string path=Path.Combine(root,GenerationFile);
            bool v2=FrameGeneration || File.Exists(path);
            if (!v2) path=Path.Combine(root,LegacyFile);
            var data=new Data(Mode.Method,Mode.Preset,Mode.RayReconstruction,Light.Shadows,
                Light.Ambient,Light.Indirect,Light.Reflections,v2 ? FrameGeneration : null);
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
