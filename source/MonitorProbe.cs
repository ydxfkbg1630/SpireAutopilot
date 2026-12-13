using System.Reflection;
using System.Text.Json;
using Godot;

namespace SpireAutopilot;

/// <summary>Native UI assertions scoped to the disposable native probe, with no gameplay actions.</summary>
public static class MonitorProbe
{
    public static async Task<object> RunAsync(AutopilotHost host, string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_PROBE")))
            throw new InvalidOperationException("Monitor assertions require the isolated native probe environment.");
        var results = new List<object>();
        var monitor = Walk(host).OfType<AutopilotMonitor>().Single();
        var originalVisible = monitor.Visible;
        var popup = monitor.GetNode<PanelContainer>("PetMenu");
        bool originalMenu = popup.Visible;
        var originalPosition = monitor.Position;
        try
        {
            monitor.ShowMonitor();
            await Settle();
            var viewport = monitor.GetViewportRect();
            var rect = monitor.GetGlobalRect();
            var scroll = Walk(monitor).OfType<ScrollContainer>().Single();
            var content = scroll.GetChild<Control>(0);
            var portrait = Walk(monitor).OfType<DshPetPortrait>().Single();
            if (!popup.Visible) monitor.ToggleMenu();
            await Settle();
            Assert("monitor_visible", monitor.IsVisibleInTree(), new { monitor.Visible });
            Assert("monitor_inside_viewport", viewport.Encloses(rect), new { viewport = Rect(viewport), monitor = Rect(rect) });
            Assert("native_mouse_isolation", monitor.MouseFilter == Control.MouseFilterEnum.Ignore && portrait.MouseFilter == Control.MouseFilterEnum.Stop && popup.MouseFilter == Control.MouseFilterEnum.Stop,
                new { rootMouseFilter = monitor.MouseFilter.ToString(), portraitMouseFilter = portrait.MouseFilter.ToString() });
            Assert("wrapped_scroll_content", scroll.HorizontalScrollMode == ScrollContainer.ScrollMode.Disabled
                && Walk(content).OfType<Label>().Where(l => l.CustomMinimumSize.X > 0).All(l => l.AutowrapMode == TextServer.AutowrapMode.WordSmart)
                && content.Size.X <= scroll.Size.X + 1,
                new { scroll = Rect(scroll.GetGlobalRect()), content = Rect(content.GetGlobalRect()), horizontalOverflow = content.Size.X - scroll.Size.X });

            using var f10 = new InputEventKey { Keycode = Key.F10, Pressed = true, Echo = false };
            host._Input(f10);
            Assert("f10_hides", !monitor.Visible, new { monitor.Visible });
            host._Input(f10);
            await Settle();
            Assert("f10_shows", monitor.IsVisibleInTree(), new { monitor.Visible });

            Assert("hide_resets_menu", !popup.Visible, new { popup.Visible });
            using var press = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = portrait.Size / 2 };
            using var release = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = portrait.GetGlobalRect().GetCenter() };
            portrait.EmitSignal(Control.SignalName.GuiInput, press);
            bool dragBegan = Field<bool>(monitor, "dragging");
            monitor._Input(release);
            await Settle();
            Assert("click_opens_menu", dragBegan && !Field<bool>(monitor, "dragging") && popup.Visible && viewport.Encloses(popup.GetGlobalRect()), new { dragBegan, bounds = Rect(popup.GetGlobalRect()) });
            Walk(popup).OfType<Button>().Single(b => b.Text == "收起").EmitSignal(BaseButton.SignalName.Pressed);
            Assert("close_keeps_pet", !popup.Visible && portrait.IsVisibleInTree(), new { popup.Visible });

            object report = new
            {
                success = true, nativeUi = true, gameplayActions = 0, isolatedProbe = true,
                display = DisplayServer.GetName(), viewport = Rect(viewport), assertions = results,
                controls = Walk(monitor).OfType<Control>().Select(c => new
                {
                    type = c.GetType().Name, name = c.Name.ToString(), c.Visible, visibleInTree = c.IsVisibleInTree(),
                    rect = Rect(c.GetGlobalRect()), minimum = new { x = c.GetCombinedMinimumSize().X, y = c.GetCombinedMinimumSize().Y },
                    filter = c.MouseFilter.ToString(), text = c is Label l ? l.Text : c is Button b ? b.Text : null
                }).ToArray(),
                scope = "Native visibility, layout, wrapping, scrolling, F10, pet and menu pointer input. Desktop pointer and run state stay intact."
            };
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(Path.Combine(outputDirectory, "monitor-ui.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return report;
        }
        catch (Exception ex)
        {
            object report = new { success = false, nativeUi = true, isolatedProbe = true, assertions = results, failure = ex.ToString() };
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(Path.Combine(outputDirectory, "monitor-ui.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            throw;
        }
        finally
        {
            if (originalMenu && !popup.Visible) monitor.ToggleMenu();
            else if (!originalMenu) monitor.CloseMenu();
            monitor.Position = originalPosition;
            monitor.Visible = originalVisible;
        }

        void Assert(string name, bool passed, object evidence)
        {
            results.Add(new { name, passed, evidence });
            if (!passed) throw new InvalidOperationException("Monitor UI assertion: " + name);
        }
        async Task Settle()
        {
            for (int i = 0; i < 4; i++) await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private static object Rect(Rect2 r) => new { x = r.Position.X, y = r.Position.Y, width = r.Size.X, height = r.Size.Y };
    private static T Field<T>(object source, string name) => (T)source.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!;
    private static IEnumerable<Node> Walk(Node node)
    {
        yield return node;
        foreach (var child in node.GetChildren()) foreach (var descendant in Walk(child)) yield return descendant;
    }
}
