using System.Reflection;
using System.Text.Json;
using Godot;

namespace SpireAutopilot;

/// <summary>Isolated native UI lifecycle assertions. Uses synthetic content and no provider/gameplay actions.</summary>
public static class BroadcastProbe
{
    public static async Task<object> RunAsync(AutopilotHost host, string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("SPIRE_AUTOPILOT_PROBE")))
            throw new InvalidOperationException("Broadcast assertions require the isolated native probe environment.");
        var results = new List<object>();
        var layouts = new List<object>();
        SubViewport? viewport = null;
        try
        {
            foreach (var resolution in new[] { new Vector2I(1920, 1080), new Vector2I(1280, 720) })
            {
                viewport = new SubViewport { Name = "BroadcastProbeViewport", Size = resolution, TransparentBg = true, RenderTargetUpdateMode = SubViewport.UpdateMode.Always };
                host.AddChild(viewport);
                var panel = new AutopilotPanel(); viewport.AddChild(panel);
                string preferences = Path.Combine(outputDirectory, $"preferences-{resolution.Y}.json");
                if (File.Exists(preferences)) File.Delete(preferences);
                var config = AutopilotConfig.Load(preferences);
                config.ApiKey = "synthetic-mask-marker";
                config.Model = "synthetic-probe-model";
                panel.Initialize(config, _ => { }, () => { }, () => Task.CompletedTask);
                panel.ShowMonitor();
                await Settle();
                var monitor = Walk(panel).OfType<AutopilotMonitor>().Single();
                var bubble = Walk(monitor).OfType<DshPetBubble>().Single();
                var portrait = Walk(bubble).OfType<DshPetPortrait>().Single();
                var prefix = resolution.Y + "p_";
                var entries = new DecisionEntry[] {
                    new(1, 2, "事件", "模型", "调查遗迹", "用生命交换遗物。", "实际选择：调查遗迹"),
                    new(2, 3, "地图", "模型", "前往休息点", "为下一场战斗恢复生命。", "实际选择：前往休息点"),
                    new(3, 4, "商店", "模型", "购买火焰药水", "留给下一场精英战。", "实际选择：购买火焰药水"),
                    new(4, 5, "战斗", "求解器", "打出防御", "", "已执行"),
                    new(5, 5, "战后奖励", "模型", "选择铁斩波", "同时获得格挡与伤害，适合当前牌组。", "等待选择")
                };
                panel.SetDecisionHistory(entries);
                Current(panel, "模型", "战后选牌", "reward-thinking");
                panel.SetCurrentDetails("正在比较三张候选牌…");
                await Settle();
                Assert(prefix + "thinking_in_pet_bubble", portrait.Motion == "thinking" && bubble.IsVisibleInTree()
                    && VisibleText(bubble).Contains("正在比较三张候选牌…"),
                    new { text = VisibleText(bubble), portrait.Motion, bounds = Rect(portrait.GetGlobalRect()) });
                if (!DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase))
                {
                    var frameHashes = new HashSet<string>();
                    for (int sample = 0; sample < 36 && frameHashes.Count < 2; sample++)
                    {
                        await host.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                        using var frame = viewport.GetTexture().GetImage();
                        var area = portrait.GetGlobalRect();
                        using var crop = frame.GetRegion(new Rect2I((Vector2I)area.Position, (Vector2I)area.Size));
                        frameHashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(crop.GetData())));
                    }
                    Assert(prefix + "thinking_animates_rendered_portrait", frameHashes.Count >= 2,
                        new { differentFrames = frameHashes.Count, hashes = frameHashes });
                    await Capture("thinking", monitor);
                }
                Current(panel, "模型", "选牌预览", "preview");
                panel.SetModelChoice(entries[^1].Action, entries[^1].Reason);
                panel.SetCurrentMetrics("2.4 秒后执行  ·  F9 暂停");
                await Settle();
                string text = VisibleText(monitor);
                var menu = monitor.GetNode<PanelContainer>("PetMenu");
                Assert(prefix + "only_pet_and_current_choice", !menu.Visible && !Walk(monitor).OfType<Button>().Any(b => b.IsVisibleInTree())
                    && text.Contains("选择铁斩波") && !text.Contains("购买火焰药水"), new { text });
                var viewportRect = new Rect2(Vector2.Zero, resolution);
                Assert(prefix + "compact_inside_viewport", viewportRect.Encloses(monitor.GetGlobalRect()), new { rect = Rect(monitor.GetGlobalRect()) });
                var visibleLabels = Walk(monitor).OfType<Label>().Where(l => l.IsVisibleInTree()).ToArray();
                var currentCard = entries[^1];
                Assert(prefix + "current_choice_appears_once_in_bubble", portrait.Motion == "result" && VisibleText(bubble).Contains(currentCard.Action)
                    && VisibleText(bubble).Contains(currentCard.Reason) && visibleLabels.Count(l => l.Text == currentCard.Action) == 1
                    && visibleLabels.Count(l => l.Text == currentCard.Reason) == 1, new { text });
                var speech = bubble.GetNode<Control>("PetSpeech");
                float speechWidth = speech.Size.X;
                Assert(prefix + "pet_default_125", portrait.Size == new Vector2(110, 110) && !portrait.GetGlobalRect().Intersects(speech.GetGlobalRect()), new { portrait = Rect(portrait.GetGlobalRect()), speech = Rect(speech.GetGlobalRect()) });
                await Capture("live", monitor);
                void Click(Control target)
                {
                    Vector2 point = target.GetGlobalRect().GetCenter();
                    using var hover = new InputEventMouseMotion { Position = point, GlobalPosition = point };
                    using var down = new InputEventMouseButton { ButtonIndex = MouseButton.Left, ButtonMask = MouseButtonMask.Left, Pressed = true, Position = point, GlobalPosition = point };
                    using var up = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = point, GlobalPosition = point };
                    viewport.PushInput(hover, true);
                    viewport.PushInput(down, true);
                    viewport.PushInput(up, true);
                }
                Click(portrait);
                await Settle();
                text = VisibleText(menu);
                Assert(prefix + "pet_opens_menu", menu.IsVisibleInTree() && viewportRect.Encloses(menu.GetGlobalRect()), new { text, menu = Rect(menu.GetGlobalRect()) });
                Assert(prefix + "recent_model_only", text.Contains("选择铁斩波") && text.Contains("购买火焰药水") && text.Contains("前往休息点") && !text.Contains("调查遗迹") && !text.Contains("打出防御"), new { text });
                Assert(prefix + "newest_first", text.IndexOf("选择铁斩波") < text.IndexOf("购买火焰药水") && text.IndexOf("购买火焰药水") < text.IndexOf("前往休息点"), new { text });
                await Capture("menu", menu);
                Click(Walk(menu).OfType<Button>().Single(b => b.Text == "公告"));
                await Settle();
                var support = panel.GetNode<CenterContainer>("Support");
                var card = support.GetChild<PanelContainer>(0);
                Assert(prefix + "support_visible", support.IsVisibleInTree() && viewportRect.Encloses(card.GetGlobalRect()) && !menu.Visible,
                    new { rect = Rect(card.GetGlobalRect()) });
                await Capture("support", card);
                Click(Walk(support).OfType<Button>().Single(b => b.Name == "SupportClose"));
                Assert(prefix + "support_dismissed", !support.Visible, new { support.Visible });
                Click(portrait);
                await Settle();
                bool? requested = null;
                panel.ModeRequested += selected => { requested = selected; panel.SetAdvisorMode(selected); };
                var change = Walk(menu).OfType<Button>().Single(b => b.Name == "SwitchMode");
                Click(change);
                Assert(prefix + "switch_to_manual", requested == true && panel.ReadConfig().AdvisorMode && !menu.Visible && VisibleText(bubble).Contains("顾问"), new { requested });
                Click(portrait);
                await Settle();
                Click(change);
                Assert(prefix + "switch_to_auto", requested == false && !panel.ReadConfig().AdvisorMode && !menu.Visible, new { requested });
                panel.SetPaused("F9 继续", false);
                await Settle();
                Assert(prefix + "pause_retains_choice", portrait.Motion == "paused" && VisibleText(bubble).Contains("已暂停") && VisibleText(bubble).Contains(entries[^1].Reason)
                    && VisibleText(bubble).Contains(entries[^1].Action), new { text = VisibleText(bubble) });
                panel.SetPaused("F9 继续", true);
                Assert(prefix + "cancel_preserves_prior", VisibleText(monitor).Contains("上一条建议") && VisibleText(monitor).Contains(entries[^1].Reason), new { text = VisibleText(monitor) });
                monitor.ToggleMenu();
                var journal = Walk(monitor).OfType<Button>().Single(b => b.Text == "本局记录");
                journal.EmitSignal(BaseButton.SignalName.Pressed);
                await Settle();
                Assert(prefix + "journal_includes_outcome_and_solver", VisibleText(monitor).Contains(entries[0].Action) && VisibleText(monitor).Contains(entries[0].Outcome) && VisibleText(monitor).Contains("打出防御"), new { text = VisibleText(monitor) });
                await Capture("journal", menu);
                journal.EmitSignal(BaseButton.SignalName.Pressed);
                var body = Field<PanelContainer>(panel, "body");
                var key = Field<LineEdit>(panel, "key");
                panel.ToggleVisible(); await Settle();
                Assert(prefix + "F8_settings_key_mask", body.Visible && key.Secret && key.Text == "synthetic-mask-marker", new { visible = body.Visible, secretMask = key.Secret });
                Assert(prefix + "settings_inside_viewport", viewportRect.Encloses(body.GetGlobalRect()), new { rect = Rect(body.GetGlobalRect()) });
                var mode = Field<OptionButton>(panel, "navigationMode");
                mode.Select(1); mode.EmitSignal(OptionButton.SignalName.ItemSelected, 1L);
                Assert(prefix + "advisor_selected", panel.ReadConfig().AdvisorMode, new { mode = mode.GetItemText(1) });
                await Capture("settings", body);
                var petSize = Field<SpinBox>(panel, "petSize");
                foreach (int percent in new[] { 75, 200 })
                {
                    petSize.Value = percent;
                    await Settle();
                    Assert(prefix + "pet_scale_" + percent, portrait.Size == Vector2.One * (percent * 88 / 100)
                        && speech.Size.X == speechWidth && !portrait.GetGlobalRect().Intersects(speech.GetGlobalRect())
                        && viewportRect.Encloses(monitor.GetGlobalRect()) && panel.ReadConfig().PetSizePercent == percent
                        && AutopilotConfig.Load(preferences).PetSizePercent == percent,
                        new { portrait = Rect(portrait.GetGlobalRect()), speech = Rect(speech.GetGlobalRect()) });
                }
                var roundCount = Field<SpinBox>(panel, "recentRounds");
                var format = Field<OptionButton>(panel, "decisionFormat");
                roundCount.Value = 2;
                format.Select(1); format.EmitSignal(OptionButton.SignalName.ItemSelected, 1L);
                await Settle();
                var saved = AutopilotConfig.Load(preferences);
                Assert(prefix + "preferences_apply_and_persist", !saved.ShowDecisionReasons && saved.RecentDecisionCount == 2 && !VisibleText(monitor).Contains(entries[^1].Reason) && !VisibleText(monitor).Contains(entries[1].Action) && VisibleText(monitor).Contains(entries[^1].Action), new { saved.RecentDecisionCount, saved.ShowDecisionReasons, text = VisibleText(monitor) });
                Current(panel, "战斗", "搜索", "battle-search");
                Solver(panel, "search", "搜索", 1.5, 1234567, 15, 0, 0, "", "正在比较路线");
                Assert(prefix + "search_replaces_choice", portrait.Motion == "solving" && VisibleText(bubble).Contains("正在比较路线")
                    && !VisibleText(monitor).Contains(entries[^1].Action), new { text = VisibleText(monitor), portrait.Motion });
                Current(panel, "战斗", "出牌", "battle-deploy");
                Solver(panel, "deployment", "出牌", .4, 0, 15, 1, 3, "打出重击", "");
                Assert(prefix + "deploy_replaces_progress", VisibleText(monitor).Contains("打出重击") && !VisibleText(monitor).Contains("正在比较路线"), new { text = VisibleText(monitor) });
                async Task Capture(string name, Control target)
                {
                    if (DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)) return;
                    await host.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                    using var frame = viewport!.GetTexture().GetImage();
                    Rect2 r = target.GetGlobalRect();
                    using var crop = frame.GetRegion(new Rect2I((Vector2I)r.Position, (Vector2I)r.Size));
                    Error result = crop.SavePng(Path.Combine(outputDirectory, prefix + name + ".png"));
                    if (result != Error.Ok) throw new IOException("Capture " + name + " returned " + result);
                }
                panel.ToggleVisible();
                bool prior = portrait.IsVisibleInTree();
                panel.ToggleMonitor();
                bool hidden = !monitor.Visible && !portrait.IsVisibleInTree() && !bubble.IsVisibleInTree()
                    && Walk(portrait).OfType<Godot.Timer>().Single().IsStopped();
                panel.ToggleMonitor();
                Assert(prefix + "F10_toggle", prior && hidden && portrait.IsVisibleInTree() && bubble.IsVisibleInTree(),
                    new { prior, hidden, shown = portrait.IsVisibleInTree() });
                var beforeDrag = monitor.Position;
                using var press = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = portrait.Size / 2 };
                using var release = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = portrait.GetGlobalRect().GetCenter() };
                using var drag = new InputEventMouseMotion { Position = new Vector2(resolution.X, resolution.Y) };
                portrait.EmitSignal(Control.SignalName.GuiInput, press);
                monitor._Input(drag);
                monitor._Input(release);
                await Settle();
                Assert(prefix + "drag_clamped_without_menu", !menu.Visible && beforeDrag != monitor.Position && viewportRect.Encloses(monitor.GetGlobalRect()), new { bounds = Rect(monitor.GetGlobalRect()) });
                monitor.ToggleMenu();
                await Settle();
                Assert(prefix + "bottom_right_menu", viewportRect.Encloses(menu.GetGlobalRect()) && !menu.GetGlobalRect().Intersects(portrait.GetGlobalRect()), new { bounds = Rect(menu.GetGlobalRect()) });
                monitor.CloseMenu();
                layouts.Add(new { resolution = new { width = resolution.X, height = resolution.Y }, rect = Rect(monitor.GetGlobalRect()), text = VisibleText(monitor) });
                viewport.QueueFree(); viewport = null; await Settle();
            }
            var report = new { success = true, nativeUi = true, isolatedSubViewports = true, providerApiCalls = 0, gameplayActions = 0, assertions = results, layouts };
            Write(report); return report;
        }
        catch (Exception ex) { Write(new { success = false, nativeUi = true, providerApiCalls = 0, gameplayActions = 0, assertions = results, failure = ex.ToString() }); throw; }
        finally { if (GodotObject.IsInstanceValid(viewport)) viewport!.QueueFree(); }
        void Assert(string name, bool passed, object evidence) { results.Add(new { name, passed, evidence }); if (!passed) throw new InvalidOperationException("Broadcast UI assertion: " + name); }
        void Write(object report) { Directory.CreateDirectory(outputDirectory); File.WriteAllText(Path.Combine(outputDirectory, "broadcast-ui.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })); }
        async Task Settle() { for (int i = 0; i < 4; i++) await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame); }
    }

    private static void Current(AutopilotPanel panel, string owner, string phase, string context) => panel.BeginCurrent(owner, phase, context);
    private static void Solver(AutopilotPanel panel, string mode, string phase, double seconds, long nodes, double budget, int completed, int total, string action, string detail)
    {
        panel.SetSolverProgress(new SolverProgressView(mode, phase, seconds, nodes, budget, completed, total, action, detail));
    }
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private static string VisibleText(Node root) => string.Join('\n', Walk(root).OfType<Label>().Where(l => l.IsVisibleInTree()).Select(l => l.Text));
    private static object Rect(Rect2 rect) => new { x = rect.Position.X, y = rect.Position.Y, width = rect.Size.X, height = rect.Size.Y };
    private static IEnumerable<Node> Walk(Node root) { yield return root; foreach (var child in root.GetChildren()) foreach (var item in Walk(child)) yield return item; }
}
