using Godot;
using System.Reflection;
using System.Text.Json;

namespace SpireAutopilot;

public partial class DshPetPortrait : Control
{
    // Retain the current strip and the last two strips for the usual thinking/result/idle cycle.
    private const int CacheLimit = 3;
    private static readonly Lazy<MotionCatalog> Catalog = new(ReadCatalog);
    private static readonly Assembly Resources = typeof(DshPetPortrait).Assembly;
    private readonly List<(string Id, ImageTexture Texture)> textures = [];
    private readonly HashSet<string> failed = [];
    private Godot.Timer? clock;
    private ImageTexture? atlas;
    private string requested = "idle", loaded = "";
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
        SyncVisibility();
    }

    private void SyncVisibility()
    {
        if (clock == null || !IsInsideTree()) return;
        if (!IsVisibleInTree())
        {
            clock.Stop();
            return;
        }
        if (loaded != requested && !failed.Contains(requested)) RequestAtlas();
        if (frameCount > 1 && clock.IsStopped()) clock.Start();
    }

    private void AdvanceFrame()
    {
        if (frameCount < 2) return;
        frame = (frame + 1) % frameCount;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (atlas == null || columns < 1) return;
        var region = new Rect2(frame % columns * tileSize, frame / columns * tileSize, tileSize, tileSize);
        float side = Math.Min(Size.X, Size.Y);
        var dest = new Rect2((Size.X - side) / 2, (Size.Y - side) / 2, side, side);
        DrawTextureRectRegion(atlas, dest, region);
    }

    private void RequestAtlas()
    {
        if (decoding != null) return;
        int cached = textures.FindIndex(t => t.Id == requested);
        if (cached >= 0)
        {
            var entry = textures[cached];
            textures.RemoveAt(cached);
            textures.Add(entry);
            ShowAtlas(entry.Id, entry.Texture);
            return;
        }
        decodingId = requested;
        string id = requested;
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
            if (decodingId == requested && IsVisibleInTree())
            {
                var texture = ImageTexture.CreateFromImage(image);
                textures.Add((requested, texture));
                ShowAtlas(requested, texture);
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
        clock!.Start(1d / catalog.Fps);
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
