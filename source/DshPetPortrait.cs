using Godot;
using System.Reflection;
using System.Text.Json;

namespace SpireAutopilot;

public partial class DshPetPortrait : Control
{
    // The three search strips also fit this cache for an entire long solve.
    private const int CacheLimit = 3;
    private const int SettleFrames = 6;
    private static readonly string[] SearchClips = ["thinking", "result", "waiting"];
    private static readonly Lazy<MotionCatalog> Catalog = new(ReadCatalog);
    private static readonly Assembly Resources = typeof(DshPetPortrait).Assembly;
    private readonly List<(string Id, ImageTexture Texture)> textures = [];
    private readonly HashSet<string> failed = [];
    private Godot.Timer? clock;
    private ImageTexture? atlas;
    private string requested = "idle", target = "idle", loaded = "";
    private int searchClip = -1, settleTicks;
    private int columns, tileSize, frameCount, frame;
    private Task<Image>? decoding;
    private string decodingId = "";

    public string Motion => requested;
    public int Frame => frame;
    public string DisplayedMotion => loaded;
    public bool HasAtlas => atlas != null;

    public override void _Ready()
    {
        SetProcess(false);
        clock = new Godot.Timer { Name = "PetAnimationClock", IgnoreTimeScale = true };
        AddChild(clock);
        clock.Timeout += AdvanceFrame;
        VisibilityChanged += SyncVisibility;
        SyncVisibility();
    }

    public void SelectMotion(string motion)
    {
        if (requested == motion) return;
        requested = motion;
        // Short gaps between solver updates should continue the same gesture.
        if (motion == "idle" && searchClip >= 0 && IsVisibleInTree() && frameCount > 1)
        {
            settleTicks = SettleFrames;
            return;
        }
        settleTicks = 0;
        if (motion == "solving")
        {
            if (searchClip >= 0) return;
            NextSearchClip();
        }
        else
        {
            searchClip = -1;
            target = motion;
        }
        SyncVisibility();
    }

    private void NextSearchClip()
    {
        for (int i = 0; i < SearchClips.Length; i++)
        {
            searchClip = (searchClip + 1) % SearchClips.Length;
            target = SearchClips[searchClip];
            if (!failed.Contains(target)) return;
        }
        searchClip = -1;
        target = "idle";
    }

    private double FrameSeconds => 1d / (Catalog.Value.Fps * (searchClip >= 0 ? 1.5 : 1));

    private void SyncVisibility()
    {
        if (clock == null || !IsInsideTree()) return;
        if (!IsVisibleInTree())
        {
            clock.Stop();
            return;
        }
        if (loaded != target && !failed.Contains(target)) RequestAtlas();
        if (frameCount > 1)
        {
            clock.WaitTime = FrameSeconds;
            if (clock.IsStopped()) clock.Start();
        }
    }

    private void AdvanceFrame()
    {
        if (frameCount < 2) return;
        if (settleTicks > 0 && --settleTicks == 0)
        {
            searchClip = -1;
            target = "idle";
            SyncVisibility();
            return;
        }
        else if (searchClip >= 0 && settleTicks == 0 && loaded == target && frame == frameCount - 1)
        {
            NextSearchClip();
            if (loaded != target)
            {
                SyncVisibility();
                return;
            }
        }
        frame = (frame + 1) % frameCount;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (atlas == null || columns < 1) return;
        var region = new Rect2(frame % columns * tileSize, frame / columns * tileSize, tileSize, tileSize);
        float side = Math.Min(Size.X, Size.Y);
        // Transform only the draw commands. Menu hit testing and bubble layout stay fixed.
        Vector2 center = Size * .5f;
        if (searchClip >= 0 && loaded == target)
        {
            float t = frame / (float)(frameCount - 1);
            float wave = MathF.Sin(t * MathF.Tau * 2);
            float lift = MathF.Sin(t * MathF.Tau * 3);
            float gain = settleTicks == 0 ? 1 : (float)settleTicks / SettleFrames;
            (float x, float y, float tilt) = loaded switch
            {
                "thinking" => (.017f * wave, -.016f * lift * lift, -.048f * wave),
                "result" => (.008f * wave, -.019f * lift * lift, .032f * lift),
                _ => (.043f * wave, -.012f * lift * lift, .034f * wave)
            };
            DrawSetTransform(center + new Vector2(x, y) * (side * gain), tilt * gain);
            center = Vector2.Zero;
        }
        var dest = new Rect2(center - Vector2.One * (side * .5f), Vector2.One * side);
        DrawTextureRectRegion(atlas, dest, region);
    }

    private void RequestAtlas()
    {
        if (decoding != null) return;
        int cached = textures.FindIndex(t => t.Id == target);
        if (cached >= 0)
        {
            var entry = textures[cached];
            textures.RemoveAt(cached);
            textures.Add(entry);
            ShowAtlas(entry.Id, entry.Texture);
            return;
        }
        decodingId = target;
        string id = target;
        decoding = Task.Run(() => Decode(id));
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        if (decoding is not { IsCompleted: true } job) return;
        decoding = null;
        SetProcess(false);
        try
        {
            using var image = job.GetAwaiter().GetResult();
            if (decodingId == target && IsVisibleInTree())
            {
                var texture = ImageTexture.CreateFromImage(image);
                textures.Add((target, texture));
                ShowAtlas(target, texture);
                if (textures.Count > CacheLimit)
                {
                    textures[0].Texture.Dispose();
                    textures.RemoveAt(0);
                }
            }
        }
        catch (Exception e)
        {
            failed.Add(decodingId);
            if (searchClip >= 0 && decodingId == target) NextSearchClip();
            GD.PushWarning($"SpireAutopilot pet '{decodingId}': {e.Message}");
        }
        SyncVisibility();
    }

    private void ShowAtlas(string id, ImageTexture texture)
    {
        var catalog = Catalog.Value;
        loaded = id;
        atlas = texture;
        frameCount = catalog.Frames[id];
        tileSize = catalog.TileSize;
        columns = catalog.Columns;
        frame = 0;
        clock!.Start(FrameSeconds);
        QueueRedraw();
    }

    private sealed record MotionCatalog(int TileSize, int Columns, int Fps, Dictionary<string, int> Frames);

    private static Stream OpenResource(string filename)
    {
        return Resources.GetManifestResourceStream("SpireAutopilot.DshPet." + filename)
            ?? throw new FileNotFoundException("Pet resource: " + filename);
    }

    private static MotionCatalog ReadCatalog()
    {
        using var stream = OpenResource("manifest.json");
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        var frames = root.GetProperty("motions").EnumerateArray().ToDictionary(
            motion => motion.GetProperty("id").GetString()!, motion => motion.GetProperty("frames").GetInt32());
        return new(root.GetProperty("tileSize").GetInt32(), root.GetProperty("columns").GetInt32(), root.GetProperty("fps").GetInt32(), frames);
    }

    private static Image Decode(string id)
    {
        var catalog = Catalog.Value;
        int count = catalog.Frames[id];
        using var source = OpenResource(id + ".webp");
        var data = new byte[checked((int)source.Length)];
        source.ReadExactly(data);
        var image = new Image();
        try
        {
            var error = image.LoadWebpFromBuffer(data);
            if (error != Error.Ok || image.GetWidth() != catalog.TileSize * catalog.Columns
                || image.GetHeight() != catalog.TileSize * ((count + catalog.Columns - 1) / catalog.Columns))
                throw new InvalidDataException($"Invalid atlas for {id}: {error}");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public override void _ExitTree()
    {
        VisibilityChanged -= SyncVisibility;
        clock?.Stop();
        atlas = null;
        foreach (var item in textures) item.Texture.Dispose();
        textures.Clear();
        loaded = "";
        frameCount = 0;
        if (decoding is {} job)
        {
            _ = job.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
                else _ = task.Exception;
            }, TaskScheduler.Default);
            decoding = null;
        }
    }
}
