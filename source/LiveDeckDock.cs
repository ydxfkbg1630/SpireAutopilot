using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal partial class LiveDeckDock : CanvasLayer
{
    internal event Action? CloseRequested;
    private bool requested, attached, resizing;
    private Transform2D previous, applied;
    private Vector2I previousSize, gameSize, displaySize;
    private Window.ContentScaleAspectEnum previousAspect;
    private object? owner;
    private ulong checkAt;
    private readonly List<Slot> slots = new();
    private readonly List<Stacked> stacks = new();
    private readonly List<Stamp> stamps = new();
    private readonly List<Stamp> reading = new();
    private readonly record struct Stamp(CardModel Card, int Level, int Values);
    private sealed record Stacked(CardModel Card, string Key, int Count);
    private sealed record Slot(Control Hit, Control Face, Label Copies, string Key);
    private Slot? focused;
    private bool overClose, pressed, heldClose;
#if SPIRE_AUTOPILOT_ANDROID
    private int deckFinger = -1;
#endif
    private Panel rail = null!, shade = null!;
    private Label heading = null!, total = null!;
    private Button close = null!;
    private ColorRect divider = null!;
    private float faceWidth;
    private const float Top = 70, Margin = 10;
    private static readonly float Ratio = NCard.defaultSize.Y / NCard.defaultSize.X;
    private static readonly Color Sea = new("#a8d7cf"), Parchment = new("#f5e3b7");

    public override void _Ready()
    {
        Visible = false;
        rail = new Panel { Name = "DeckRail", Theme = AutopilotTheme.Create(),
            ClipContents = true, MouseForcePassScrollEvents = false };
        rail.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new("#171d23"), BorderColor = new("#ac9363"), BorderWidthLeft = 2
        });
        AddChild(rail);
        var wash = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Texture = new GradientTexture2D
            {
                Gradient = new Gradient { Colors = [new Color("#2b383c"), new Color("#14191f")] },
                FillFrom = Vector2.Zero, FillTo = new Vector2(.25f, .95f)
            }
        };
        rail.AddChild(wash);
        wash.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        wash.OffsetLeft = 2;
        heading = Text(rail, 25, Parchment);
        heading.Text = "牌组";
        total = Text(rail, 22, Sea);
        close = new Button { Name = "CollapseDeck", Text = "收起  ›", FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        close.AddThemeFontSizeOverride("font_size", 19);
        close.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        close.Pressed += () => CloseRequested?.Invoke();
        rail.AddChild(close);
        PaintClose(false);
        divider = new ColorRect { Color = new Color("#cdb58465"), MouseFilter = Control.MouseFilterEnum.Ignore };
        rail.AddChild(divider);
        shade = new Panel { Name = "HoverShade", Visible = false, ZIndex = 1, MouseFilter = Control.MouseFilterEnum.Ignore };
        shade.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color("#060c146e") });
        rail.AddChild(shade);
        GetWindow().SizeChanged += ResizeDock;
        GetWindow().MouseExited += LeaveDock;
    }

    private static Label Text(Control parent, int pt, Color color)
    {
        var label = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, ClipText = true,
            VerticalAlignment = VerticalAlignment.Center };
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", pt);
        parent.AddChild(label);
        return label;
    }

    private void PaintClose(bool hover)
    {
        overClose = hover;
        close.AddThemeColorOverride("font_color", hover ? Parchment : new Color("#c0cbc7"));
    }

    internal void SetOpen(bool value)
    {
        requested = value;
        checkAt = 0;
        if (!value) Release();
        SetProcess(value);
        SetProcessInput(value);
    }

    public override void _Process(double delta)
    {
        if (!requested || Time.GetTicksMsec() < checkAt) return;
        checkAt = Time.GetTicksMsec() + 300;
        try
        {
            var manager = RunManager.Instance;
            var run = manager.DebugOnlyGetState();
            if (CoopRun.Local(run) is not { } me || manager.HasRunEnded || manager.IsAbandoned ||
                NGame.Instance?.CurrentRunNode is not { } scene || !scene.IsVisibleInTree())
            {
                Release();
                return;
            }
            var deck = me.Deck;
            if (owner != deck) Release();
            var window = GetWindow();
            if (!attached)
            {
                previous = window.GlobalCanvasTransform;
                if (!previous.IsEqualApprox(Transform2D.Identity)) return;
                previousSize = gameSize = window.ContentScaleSize;
                previousAspect = window.ContentScaleAspect;
                applied = previous;
                owner = deck;
                attached = true;
                Visible = true;
                ResizeDock();
                if (!attached) return;
            }
            else if (!window.GlobalCanvasTransform.IsEqualApprox(applied))
            {
                Release();
                return;
            }
            else if (window.Size != displaySize || window.ContentScaleSize != gameSize ||
                     window.ContentScaleAspect != Window.ContentScaleAspectEnum.Ignore)
            {
                ResizeDock();
                if (!attached) return;
            }
            reading.Clear();
            foreach (var card in deck.Cards) reading.Add(Inspect(card));
            if (total.Text.Length > 0 && reading.SequenceEqual(stamps)) return;
            Refresh();
            stamps.Clear();
            stamps.AddRange(reading);
        }
        catch (Exception error)
        {
            Release();
            checkAt = Time.GetTicksMsec() + 3000;
            GD.PrintErr("[SpireAutopilot] Deck display: " + error.GetType().Name);
        }
    }

    private static Stamp Inspect(CardModel card)
    {
        var hash = new HashCode();
        hash.Add(card.Enchantment?.Id);
        hash.Add(card.Enchantment?.Amount);
        hash.Add(card.Affliction?.Id);
        hash.Add(card.CurrentStarCost);
        hash.Add(card.EnergyCost.GetWithModifiers(CostModifiers.Local));
        foreach (var item in card.DynamicVars) hash.Add(item.Value.BaseValue);
        foreach (var keyword in card.Keywords) hash.Add(keyword);
        return new Stamp(card, card.CurrentUpgradeLevel, hash.ToHashCode());
    }

    private void Refresh()
    {
        stacks.Clear();
        var byKey = new Dictionary<string, int>();
        foreach (var stamp in reading)
        {
            var card = stamp.Card;
            string name = card.Id.Entry, details = "";
            try
            {
                name = card.Title;
                details = card.GetDescriptionForPile(PileType.Deck);
            }
            catch (Exception) { /* A modded card can require its own view context. */ }
            string key = $"{card.Id}|{stamp.Level}|{stamp.Values}|{name}|{details}";
            if (byKey.TryGetValue(key, out int index))
                stacks[index] = stacks[index] with { Count = stacks[index].Count + 1 };
            else
            {
                byKey.Add(key, stacks.Count);
                stacks.Add(new Stacked(card, key, 1));
            }
        }
        total.Text = $"{reading.Count} 张";
        Arrange();
    }

    private static void Place(Control control, float x, float y, float w, float h)
    {
        control.Position = new Vector2(x, y).Round();
        control.Size = new Vector2(Math.Max(1, w), Math.Max(1, h)).Round();
    }

    // Give the run a genuine, narrower logical viewport. The window's stretch
    // fills the display and the canvas transform cancels just its extra X scale.
    // The final transform is uniform, including mouse input and the card rail.
    private void ResizeDock()
    {
        if (!attached || resizing) return;
        var window = GetWindow();
        if (!window.GlobalCanvasTransform.IsEqualApprox(applied))
        {
            Release();
            return;
        }
        if (window.Size.X < 1 || window.Size.Y < 1) return;
        resizing = true;
        try
        {
            if (window.ContentScaleSize != gameSize) previousSize = window.ContentScaleSize;
            if (window.ContentScaleAspect != Window.ContentScaleAspectEnum.Ignore) previousAspect = window.ContentScaleAspect;
            displaySize = window.Size;
            float aspect = (float)displaySize.X / displaySize.Y;
            // A 16:9 display fits the game's native 1680 x 1260 layout next to
            // the deck. On narrower displays reduce the rail before the board.
            float railRatio = Math.Min(4f / 9, Math.Max(aspect * .16f, aspect - 4f / 3));
            float boardRatio = aspect - railRatio;
            int height = Math.Max(1080, Mathf.RoundToInt(1680f / boardRatio));
            gameSize = new Vector2I(Math.Max(1680, Mathf.RoundToInt(height * boardRatio)), height);
            window.ContentScaleAspect = Window.ContentScaleAspectEnum.Ignore;
            window.ContentScaleSize = gameSize;
            var size = window.GetVisibleRect().Size;
            float fullWidth = size.Y * aspect;
            float width = fullWidth - size.X;
            applied = previous.Scaled(new Vector2(size.X / fullWidth, 1f));
            window.GlobalCanvasTransform = applied;
            Place(rail, size.X, 0, width, size.Y);
            Place(heading, 22, 6, 64, 49);
            Place(total, 90, 7, width - 194, 49);
            Place(close, width - 96, 7, 85, 48);
            Place(divider, 15, 61, width - 30, 1);
            Place(shade, 3, 62, width - 3, size.Y - 62);
            Arrange();
        }
        finally { resizing = false; }
    }

    private void Arrange()
    {
        Focus(null);
        int count = stacks.Count;
        while (slots.Count > count) RemoveSlot(slots.Count - 1);
        if (count == 0) return;
        float width = rail.Size.X - 2 * Margin;
        float height = rail.Size.Y - Top - Margin;
        int columns = 1;
        faceWidth = 0;
        // Keep the energy orb and outer glow inside each cell. Try all useful
        // column counts and keep the largest face that fits every row at once.
        for (int n = 1; n <= count; n++)
        {
            float byWidth = width / (n * 1.115f);
            if (byWidth <= faceWidth) break;
            int rows = (count + n - 1) / n;
            float candidate = Math.Min(byWidth, height / (rows * (Ratio + .10f)));
            if (candidate > faceWidth)
            {
                columns = n;
                faceWidth = candidate;
            }
        }
        faceWidth = Math.Min(320f, faceWidth);
        int rowCount = (count + columns - 1) / columns;
        float cell = Math.Min(width / columns, faceWidth * 1.23f);
        float cellHeight = Math.Min(height / rowCount, faceWidth * (Ratio + .22f));
        float top = Top + Math.Min(28f, (height - rowCount * cellHeight) / 2);
        for (int i = 0; i < count; i++)
        {
            var stack = stacks[i];
            if (i == slots.Count) slots.Add(MakeSlot(stack, i));
            else if (slots[i].Key != stack.Key)
            {
                FreeSlot(slots[i]);
                slots[i] = MakeSlot(stack, i);
            }
            var slot = slots[i];
            int row = i / columns, rowLength = Math.Min(columns, count - row * columns);
            float left = (rail.Size.X - rowLength * cell) / 2;
            Place(slot.Hit, left + i % columns * cell, top + row * cellHeight, cell, cellHeight);
            slot.Copies.Visible = stack.Count > 1;
            slot.Copies.Text = $"×{stack.Count}";
            PlaceFace(slot, false);
        }
    }

    private void PlaceFace(Slot slot, bool zoom)
    {
        float width = zoom ? Math.Min(390, (rail.Size.X - 2 * Margin) / 1.115f) : faceWidth;
        var extent = new Vector2(width, width * Ratio);
        var center = slot.Hit.Size / 2;
        if (zoom)
        {
            var inset = extent / 2 + new Vector2(width * .055f, width * .045f);
            center = (slot.Hit.Position + center).Clamp(new Vector2(Margin, Top) + inset,
                rail.Size - Vector2.One * Margin - inset) - slot.Hit.Position;
        }
        slot.Hit.ZIndex = zoom ? 2 : 0;
        var face = slot.Face;
        face.PivotOffset = face.Size / 2;
        face.Scale = Vector2.One * (width / NCard.defaultSize.X);
        face.Position = center - face.Size / 2;
        if (!slot.Copies.Visible) return;
        // The font's minimum height updates a frame after its point size changes.
        // Scale a fixed badge so reused slots shrink immediately with their cards.
        float badge = 26 * (slot.Copies.Text.Length * .68f + .72f);
        float scale = Math.Min(width / badge, Mathf.Clamp(width * .124f, 15, 26) / 26);
        slot.Copies.Scale = Vector2.One * scale;
        Place(slot.Copies, center.X + width / 2 - badge * scale + 2, center.Y - extent.Y / 2, badge, 38);
    }

    private void Focus(Slot? slot)
    {
        if (focused == slot) return;
        if (focused != null) PlaceFace(focused, false);
        focused = slot;
        shade.Visible = slot != null;
        if (slot != null) PlaceFace(slot, true);
    }

    private void LeaveDock()
    {
#if SPIRE_AUTOPILOT_ANDROID
        deckFinger = -1;
#endif
        pressed = heldClose = false;
        if (overClose) PaintClose(false);
        Focus(null);
    }

    // The rail is beyond the logical game rectangle, so GUI picking skips it.
    // Window input is already in the same coordinates as this canvas.
    public override void _Input(InputEvent input)
    {
        if (!attached || !Visible) return;
#if SPIRE_AUTOPILOT_ANDROID
        if (input is InputEventScreenTouch touch)
        {
            if (touch.Pressed && !touch.Canceled)
            {
                if (!rail.GetGlobalRect().HasPoint(touch.Position)) return;
                GetViewport().SetInputAsHandled();
                if (deckFinger >= 0) return;
                deckFinger = touch.Index;
                heldClose = close.GetGlobalRect().HasPoint(touch.Position);
                TouchAt(touch.Position);
            }
            else if (touch.Index == deckFinger)
            {
                bool collapseTouch = heldClose && !touch.Canceled && close.GetGlobalRect().HasPoint(touch.Position);
                GetViewport().SetInputAsHandled();
                LeaveDock();
                if (collapseTouch) close.EmitSignal(BaseButton.SignalName.Pressed);
            }
            return;
        }
        if (input is InputEventScreenDrag drag && drag.Index == deckFinger)
        {
            TouchAt(drag.Position);
            GetViewport().SetInputAsHandled();
            return;
        }
        if (deckFinger >= 0) return;
#endif
        if (input is not InputEventMouse mouse) return;
        var point = mouse.Position;
        bool inside = rail.GetGlobalRect().HasPoint(point);
        bool onClose = inside && close.GetGlobalRect().HasPoint(point);
        if (overClose != onClose) PaintClose(onClose);
        if (mouse is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } && pressed)
        {
            bool collapse = heldClose && onClose;
            pressed = heldClose = false;
            GetViewport().SetInputAsHandled();
            if (collapse) close.EmitSignal(BaseButton.SignalName.Pressed);
            return;
        }
        if (!inside || mouse is InputEventMouseMotion { ButtonMask: not 0 } || mouse is InputEventMouseButton { Pressed: false })
        {
            if (!inside) Focus(null);
            return;
        }
        GetViewport().SetInputAsHandled();
        if (mouse is InputEventMouseButton { ButtonIndex: MouseButton.Left })
        {
            pressed = true;
            heldClose = onClose;
        }
        var local = point - rail.Position;
        Focus(slots.FirstOrDefault(slot => slot.Hit.GetRect().HasPoint(local)));
    }

#if SPIRE_AUTOPILOT_ANDROID
    private void TouchAt(Vector2 point)
    {
        PaintClose(heldClose && close.GetGlobalRect().HasPoint(point));
        var local = point - rail.Position;
        Focus(heldClose ? null : slots.FirstOrDefault(slot => slot.Hit.GetRect().HasPoint(local)));
    }
#endif

    private Slot MakeSlot(Stacked stack, int index)
    {
        var root = new Control { Name = "Face" + index, MouseFilter = Control.MouseFilterEnum.Ignore,
            MouseBehaviorRecursive = Control.MouseBehaviorRecursiveEnum.Disabled };
        rail.AddChild(root);
        NCard? face = null;
        try
        {
            var original = stack.Card;
            var copy = original.IsMutable ? (CardModel)original.ClonePreservingMutability() : original.ToMutable();
            face = NCard.Create(copy);
            if (face != null)
            {
                root.AddChild(face);
                face.UpdateVisuals(PileType.Deck, CardPreviewMode.Normal);
            }
        }
        catch (Exception ex)
        {
            if (GodotObject.IsInstanceValid(face)) face!.QueueFreeSafely();
            face = null;
            GD.PrintErr($"[SpireAutopilot] Deck card {stack.Card.Id}: {ex.GetType().Name}");
        }
        Control visual;
        if (face != null) visual = face;
        else
        {
            var art = new TextureRect { Size = NCard.defaultSize, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, MouseFilter = Control.MouseFilterEnum.Ignore };
            root.AddChild(art);
            try { art.Texture = stack.Card.Portrait; } catch (Exception) { }
            visual = art;
        }
        var copies = Text(root, 26, Parchment);
        copies.AddThemeStyleboxOverride("normal", new StyleBoxFlat
        {
            BgColor = new("#151a22f5"), BorderColor = new("#c0a265"),
            BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1, BorderWidthLeft = 1,
            CornerRadiusTopLeft = 9, CornerRadiusTopRight = 9, CornerRadiusBottomLeft = 9, CornerRadiusBottomRight = 9
        });
        copies.HorizontalAlignment = HorizontalAlignment.Center;
        return new Slot(root, visual, copies, stack.Key);
    }

    private void RemoveSlot(int index)
    {
        var slot = slots[index];
        slots.RemoveAt(index);
        FreeSlot(slot);
    }

    private void FreeSlot(Slot slot)
    {
        if (slot.Face is NCard face && GodotObject.IsInstanceValid(face)) face.QueueFreeSafely();
        rail.RemoveChild(slot.Hit);
        slot.Hit.QueueFree();
    }

    private void Release()
    {
        if (!attached) return;
        attached = false;
        LeaveDock();
        Visible = false;
        var window = GetWindow();
        if (window != null)
        {
            if (window.GlobalCanvasTransform.IsEqualApprox(applied)) window.GlobalCanvasTransform = previous;
            if (window.ContentScaleSize == gameSize) window.ContentScaleSize = previousSize;
            if (window.ContentScaleAspect == Window.ContentScaleAspectEnum.Ignore) window.ContentScaleAspect = previousAspect;
        }
        owner = null;
        total.Text = "";
        stamps.Clear();
        reading.Clear();
        stacks.Clear();
        while (slots.Count > 0) RemoveSlot(slots.Count - 1);
    }

    public override void _ExitTree()
    {
        if (GetWindow() is { } window)
        {
            window.SizeChanged -= ResizeDock;
            window.MouseExited -= LeaveDock;
        }
        Release();
    }
}
