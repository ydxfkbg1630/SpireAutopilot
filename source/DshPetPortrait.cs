using Godot;
using System.Reflection;
using System.Text.Json;

namespace SpireAutopilot;

public partial class DshPetPortrait : Control
{
    // Bound GPU memory even as the animation catalog grows.
    private const int CacheLimit = 3;
    private const int SettleFrames = 6;
    private static readonly string[] SearchClips = ["thinking", "cube", "notes", "cards", "juggle", "waiting"];
    private static readonly string[] IdleClips = ["look", "stretch", "cat", "dance", "cards", "snack", "tail", "juggle", "yawn", "cube"];
    private static readonly string[] TapClips = ["wave", "giggle", "shy", "bounce", "pout"];
    private static readonly Lazy<MotionCatalog> Catalog = new(ReadCatalog);
    private static readonly Assembly Resources = typeof(DshPetPortrait).Assembly;
    private readonly List<(string Id, ImageTexture Texture)> textures = [];
    private readonly HashSet<string> failed = [];
    private Godot.Timer? clock;
    private ImageTexture? atlas;
    private string requested = "idle", status = "idle", loaded = "";
    private string? travel, reaction;
    private string target => travel ?? reaction ?? status;
    private bool facingRight;
    private int tapIndex, idleIndex;
    private int searchClip = -1, settleTicks;
    private int columns, tileSize, frameCount, frame;
    private Task<Image>? decoding;
    private string decodingId = "";

    public string Motion => requested;
    public int Frame => frame;
    public string DisplayedMotion => loaded;
    public bool HasAtlas => atlas != null;
    private float swimTilt;
    internal float SwimTilt
    {
        set
        {
            if (swimTilt == value) return;
            swimTilt = value;
            QueueRedraw();
        }
    }

    public override void _Ready()
    {
        SetProcess(false);
        clock = new Godot.Timer { Name = "PetAnimationClock", IgnoreTimeScale = true };
        AddChild(clock);
        clock.Timeout += AdvanceFrame;
        VisibilityChanged += SyncVisibility;
        SyncVisibility();
    }

    // Status, a single reaction, and locomotion have distinct lifetimes. Progress
    // updates may change the status while the avatar is still on its way home.
    public void SelectMotion(string motion)
    {
        if (requested == motion) return;
        var previous = requested;
        requested = motion;
        if (motion == "error") reaction = null;
        else if (motion == "paused") React("nap");
        else if (previous == "paused" && motion != "solving") React("wake");
        else if (reaction is "wake" or "nap") reaction = null;
        if (motion == "idle" && searchClip >= 0 && IsVisibleInTree() && frameCount > 1)
        {
            settleTicks = SettleFrames;
            return;
        }
        settleTicks = 0;
        if (motion == "solving")
        {
            if (searchClip < 0) NextSearchClip();
        }
        else
        {
            searchClip = -1;
            status = motion;
        }
        SyncVisibility();
    }

    internal void Tap() => React(TapClips[tapIndex++ % TapClips.Length]);
    internal void AfterRun() => React(IdleClips[idleIndex++ % IdleClips.Length]);

    internal void React(string clip)
    {
        if (failed.Contains(clip) || !IsVisibleInTree()) return;
        reaction = clip;
        if (target == loaded) frame = 0;
        SyncVisibility();
    }

    internal void Travel(string? clip, bool right = false)
    {
        if (travel == clip && facingRight == right) return;
        if (clip != null) reaction = null;
        travel = clip != null && !failed.Contains(clip) ? clip : null;
        facingRight = right;
        SyncVisibility();
        QueueRedraw();
    }

    private void NextSearchClip()
    {
        for (int i = 0; i < SearchClips.Length; i++)
        {
            searchClip = (searchClip + 1) % SearchClips.Length;
            status = SearchClips[searchClip];
            if (!failed.Contains(status)) return;
        }
        searchClip = -1;
        status = "idle";
    }

    private bool Searching => searchClip >= 0 && reaction == null && travel == null;
    private double FrameSeconds => 1d / (Catalog.Value.Fps * (Searching ? 1.35 : 1));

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
            status = "idle";
            SyncVisibility();
        }
        if (loaded == target && frame == frameCount - 1 && travel == null)
        {
            if (reaction != null)
                reaction = null;
            else if (Searching && settleTicks == 0)
                NextSearchClip();
            else if (requested is "idle" or "waiting" or "result")
            {
                status = status == requested ? IdleClips[idleIndex++ % IdleClips.Length] : requested;
                if (failed.Contains(status)) status = requested;
            }
            else if (requested is "working" or "thinking")
                status = status == requested && !failed.Contains("notes") ? "notes" : requested;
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
        if (facingRight && loaded is "run" or "crab")
        {
            DrawSetTransform(center, swimTilt, new Vector2(-1, 1));
            center = Vector2.Zero;
        }
        else if (Searching && loaded == target)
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
            DrawSetTransform(center + new Vector2(x, y) * (side * gain), tilt * gain + swimTilt);
            center = Vector2.Zero;
        }
        else if (swimTilt != 0)
        {
            DrawSetTransform(center, swimTilt);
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
            if (travel == decodingId) travel = null;
            if (reaction == decodingId) reaction = null;
            if (status == decodingId)
            {
                if (searchClip >= 0) NextSearchClip();
                else status = "idle";
            }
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
