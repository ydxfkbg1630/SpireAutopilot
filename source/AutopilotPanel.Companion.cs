using Godot;
using MegaCrit.Sts2.Core.Modding;
using Environment = System.Environment;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private SpinBox bubbleWidth = null!, bubbleFont = null!, effectVolume = null!, voiceVolume = null!;
    private CheckBox petWander = null!, voiceEnabled = null!, readReplies = null!;
    private CheckBox voiceUseChatModel = null!;
    private OptionButton voiceChoice = null!;
    private Button mic = null!, silence = null!, audition = null!;
    private Label voiceFeedback = null!;
    private readonly Dictionary<string, AudioStreamWav> effects = [];
    private AudioStreamPlayer effectPlayer = null!, narrator = null!;
    private long nextEffect;
    private PetMicrophone? recording;
    private PartyChatThread? recordingThread;
    private Godot.Timer recordingLimit = null!;
    private CancellationTokenSource? speech;
    private bool recognizing, auditioning;
    private int voiceGeneration;

    internal void UpdateLobby()
    {
        PartyLink.Tick(this);
        monitor.SetLobby(PartyBot.LobbyVisible);
        RefreshChatRoster();
    }

    private void PacePresets(VBoxContainer parent)
    {
        var presets = Row(parent, "联机节奏");
        void Pace(string name, double play, double wait)
        {
            var button = new Button { Text = name, TooltipText = $"出牌间隔 {play} 秒，回合开始等队友 {wait} 秒" };
            AutopilotTheme.GhostButton(button);
            button.Pressed += () => { coopPlayInterval.Value = play; coopDecisionCooldown.Value = wait; };
            presets.AddChild(button);
        }
        Pace("默认", 1, 5);
        Pace("快速", .3, 1.5);
        Pace("原速直出", 0, 0);
        Note(parent, "房主在选人页点「＋ 添加 AI 队友」，AI 会自动选角并准备。想换角，点队友名字再点角色头像即可。F9 只暂停自己。想和队友聊天，点大肥鱼打开对话。超过 4 人请全队启用「多人上限解限」。");
    }

    private void BuildCompanionSettings(VBoxContainer page, AutopilotConfig c)
    {
        // Some launchers load mods from bytes and give their assemblies no file location.
        try
        {
            PetVoice.AndroidHost = OS.GetName() == "Android";
            var mod = ModManager.Mods.FirstOrDefault(m => m.manifest?.id == "SpireAutopilot" &&
                m.state is ModLoadState.None or ModLoadState.Loaded);
            if (!string.IsNullOrWhiteSpace(mod?.path))
                PetVoice.Locate(Path.Combine(ProjectSettings.GlobalizePath(mod.path), "voice"));
            if (!PetVoice.Ready) PetVoice.Locate(Path.Combine(OS.GetUserDataDir(), "mods", "SpireAutopilot", "voice"));
#if SPIRE_AUTOPILOT_ANDROID
            if (OS.GetName() == "Android" && PetVoice.Ready)
                PetVoice.AndroidPrivateDir = Path.Combine(AndroidCredential.Storage(Path.Combine(OS.GetUserDataDir(),
                    "spire_autopilot_android.json")), "voice-2.0.4");
#endif
        }
        catch (Exception ex) { GD.PrintErr($"[SpireAutopilot] voice location: {ex.GetType().Name}"); }
        effectPlayer = new AudioStreamPlayer { Name = "WhaleEffects" };
        narrator = new AudioStreamPlayer { Name = "WhaleVoice" };
        AddChild(effectPlayer);
        AddChild(narrator);
        narrator.Finished += RefreshVoiceControls;
        recordingLimit = new Godot.Timer { OneShot = true, WaitTime = PetMicrophone.Seconds, IgnoreTimeScale = true };
        recordingLimit.Timeout += () => { if (recording != null) _ = RecordOrSend(); };
        AddChild(recordingLimit);
        Section(page, "气泡与动作");
        bubbleWidth = Number(page, "气泡宽度", 70, 180, 5, c.BubbleWidthPercent);
        bubbleFont = Number(page, "文字大小", 75, 150, 5, c.BubbleFontPercent);
        bubbleWidth.Name = "BubbleWidthPercent";
        bubbleFont.Name = "BubbleFontPercent";
        bubbleWidth.Suffix = bubbleFont.Suffix = "%";
        petWander = Check(page, "让大肥鱼左右跑动", c.PetWander);
        void UpdateBubble() => monitor.SetBubbleOptions((int)bubbleWidth.Value, (int)bubbleFont.Value, petWander.ButtonPressed);
        bubbleWidth.ValueChanged += _ => UpdateBubble();
        bubbleFont.ValueChanged += _ => UpdateBubble();
        petWander.Toggled += _ => UpdateBubble();
        UpdateBubble();
        var preview = Row(page, "文字过挤时，可以加宽气泡");
        var reset = new Button { Text = "恢复默认" };
        AutopilotTheme.GhostButton(reset);
        preview.AddChild(reset);
        reset.Pressed += () => { bubbleWidth.Value = bubbleFont.Value = 100; };
        effectVolume = Number(page, "动作音效（0 关闭）", 0, 100, 1, c.PetSoundVolume);
        effectVolume.Suffix = "%";
        var hear = new Button { Text = "试听水滴声" };
        AutopilotTheme.GhostButton(hear);
        page.AddChild(hear);
        hear.Pressed += () => PlayActionCue("select_card", true);
        page.AddChild(AutopilotTheme.Divider());
        Section(page, "免费离线语音");
        voiceEnabled = Check(page, "在对话窗使用语音", c.VoiceEnabled);
        Note(page, "点「录音」说话，再点「发送」，最长 20 秒。对话窗顶部可选「我的领航」、队伍群聊或单独一位 AI。");
        var settings = new VBoxContainer { Visible = c.VoiceEnabled };
        page.AddChild(settings);
        var setup = Wrap("");
        setup.Visible = false;
        setup.AddThemeColorOverride("font_color", AutopilotTheme.Amber);
        settings.AddChild(setup);
        voiceChoice = Select(Row(settings, PetVoice.Voices[0].StartsWith("大肥鱼") ? "说话风格" : "中文声线"), PetVoice.Voices, VoiceIndex(c.VoiceName));
        voiceVolume = Number(settings, "说话音量", 0, 100, 5, c.VoiceVolume);
        voiceVolume.Suffix = "%";
        audition = new Button { Text = "试听声音" };
        AutopilotTheme.GhostButton(audition);
        settings.AddChild(audition);
        voiceFeedback = Wrap("");
        settings.AddChild(voiceFeedback);
        voiceUseChatModel = Check(page, "开放式问题交给聊天模型", c.VoiceUseChatModel);
        Note(page, "语音和领航接管的队友聊天会在本地回答战况、资源和最近建议。开启后，其他问题会以文字发给你配置的模型，费用取决于该模型。");
        void RefreshSetup()
        {
            if (!settings.IsVisibleInTree())
            {
                if (auditioning) StopVoice();
                return;
            }
            setup.Visible = !PetVoice.Ready;
            setup.Text = setup.Visible ? PetVoice.SetupHint : "";
            audition.Disabled = setup.Visible;
        }
        settings.VisibilityChanged += RefreshSetup;
        RefreshSetup();
        audition.Pressed += () =>
        {
            if (auditioning) StopVoice();
            else _ = SpeakAsync("我来啦！一起看看，下一站往哪儿走？", true);
        };
        voiceChoice.ItemSelected += _ => { if (auditioning) StopVoice(); else voiceFeedback.Text = ""; };
        voiceVolume.ValueChanged += volume =>
        {
            if (auditioning && volume == 0) StopVoice();
            else if (auditioning) narrator.VolumeDb = Mathf.LinearToDb((float)volume / 100);
            else voiceFeedback.Text = "";
        };
        voiceEnabled.Toggled += on => { settings.Visible = on; if (!on) StopVoice(); };
        body.Hidden += () => { if (speech != null || narrator.Playing) StopVoice(); };
    }

    // Earlier previews stored provider-specific names. Use the first local voice for those saves.
    private static int VoiceIndex(string? name) => PetVoice.VoiceIndex(name);

    private bool soundUnavailable;
    internal void PlayActionCue(string kind, bool preview = false)
    {
        if (soundUnavailable) return;
        try { PlayCue(kind, preview); }
        catch (Exception error)
        {
            // Sound runs after the native input. Audio failures must never cause a second click.
            soundUnavailable = true;
            GD.PrintErr($"[SpireAutopilot] pet audio disabled: {error.GetType().Name}");
        }
    }

    private void PlayCue(string kind, bool preview)
    {
        if (!IsInstanceValid(effectPlayer) || !IsInsideTree() || recording != null || recognizing ||
            narrator.Playing || (!preview && (!monitor.Visible || Environment.TickCount64 < nextEffect))) return;
        int volume = preview ? (int)effectVolume.Value : initial.PetSoundVolume;
        if (volume <= 0 || (!preview && kind is "continue" or "confirm" or "dialogue")) return;
        string id = kind switch { "travel" or "rest" => "hop", "select_card" or "relic" or "reward" => "splash", _ => "pluck" };
        if (!effects.TryGetValue(id, out var stream))
        {
            using var input = typeof(AutopilotPanel).Assembly.GetManifestResourceStream("SpireAutopilot.Sounds." + id + ".wav");
            if (input == null) return;
            using var bytes = new MemoryStream();
            input.CopyTo(bytes);
            stream = AudioStreamWav.LoadFromBuffer(bytes.ToArray());
            if (stream == null) return;
            effects[id] = stream;
        }
        effectPlayer.Stream = stream;
        effectPlayer.VolumeDb = Mathf.LinearToDb(volume / 100f);
        effectPlayer.PitchScale = preview ? 1 : Random.Shared.Next(96, 105) * .01f;
        effectPlayer.Play();
        nextEffect = Environment.TickCount64 + (kind == "play" ? 4500 : 1800);
    }

    private void AddVoiceButtons(HBoxContainer composer)
    {
        mic = new Button { Name = "RecordSpeech", Text = "录音", TooltipText = "点击开始说话，再点一次发送。收起对话窗可取消。" };
        silence = new Button { Name = "StopSpeech", Text = "停止", TooltipText = "取消录音、识别或朗读" };
        AutopilotTheme.GhostButton(mic);
        AutopilotTheme.GhostButton(silence);
        mic.Pressed += () => _ = RecordOrSend();
        silence.Pressed += StopVoice;
        composer.AddChild(mic);
        var controls = new HBoxContainer { Name = "VoiceActions" };
        chatScroll.GetParent().AddChild(controls);
        chatScroll.GetParent().MoveChild(controls, composer.GetIndex());
        readReplies = new CheckBox { Text = "文字回复也朗读", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        controls.AddChild(readReplies);
        controls.AddChild(silence);
        RefreshVoiceControls();
    }

    private void RefreshVoiceControls()
    {
        if (!IsInstanceValid(mic) || !IsInstanceValid(narrator) || !IsInstanceValid(readReplies) || !IsInstanceValid(chatInput)) return;
        recipient.Disabled = recording != null || recognizing;
        mic.Visible = initial.VoiceEnabled;
        readReplies.GetParent<Control>().Visible = initial.VoiceEnabled;
        mic.Disabled = recognizing || chatSend?.Disabled == true && recording == null;
        mic.Text = recording != null ? "发送" : recognizing ? "识别中" : "录音";
        chatInput.Editable = recording == null && !recognizing;
        if (chatSend != null) chatSend.Visible = recording == null && !recognizing;
        silence.Visible = recording != null || speech != null || narrator.Playing;
        audition.Text = auditioning ? "停止试听" : "试听声音";
    }

    internal void StopVoice()
    {
        voiceGeneration++;
        dictatingTo = null;
        auditioning = false;
        speech?.Cancel();
        speech = null;
        recognizing = false;
        if (IsInstanceValid(recordingLimit)) recordingLimit.Stop();
        recording?.Dispose();
        recording = null;
        recordingThread = null;
        if (IsInstanceValid(narrator)) narrator.Stop();
        if (IsInstanceValid(chatStatus) && IsInstanceValid(chatSend) && !chatSend.Disabled) chatStatus.Text = "";
        if (IsInstanceValid(voiceFeedback)) voiceFeedback.Text = "";
        if (IsInsideTree()) RefreshVoiceControls();
    }

    private static string SpeechMessage(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message,
        OperationCanceledException => "本次语音已停止。",
        FileNotFoundException or DirectoryNotFoundException or DllNotFoundException or BadImageFormatException => PetVoice.SetupHint,
        _ => "语音暂时不可用，可继续用文字聊天。"
    };

    private async Task RecordOrSend()
    {
        if (recognizing || chatSend.Disabled || !initial.VoiceEnabled) return;
        if (recording == null)
        {
            if (chatInput.Text.Trim().Length > 0) { chatStatus.Text = "请先发送或清空输入框中的文字。"; return; }
            if (!PetVoice.Ready) { chatStatus.Text = PetVoice.SetupHint; return; }
            StopVoice();
            try
            {
                effectPlayer.Stop();
                recording = PetMicrophone.Open(this);
                recordingThread = chatThread;
                recordingLimit.Start();
                chatStatus.Text = $"{chatThread.Target.Label}正在听，点发送结束录音";
            }
            catch (Exception ex) { chatStatus.Text = SpeechMessage(ex); }
            RefreshVoiceControls();
            return;
        }
        recordingLimit.Stop();
        var receiver = recordingThread;
        recordingThread = null;
        if (receiver == null || receiver != chatThread) { StopVoice(); return; }
        int turn = voiceGeneration;
        using var cancel = new CancellationTokenSource();
        speech = cancel;
        try
        {
            byte[] clip;
            using (var device = recording) { recording = null; clip = device.Finish(); }
            recognizing = true;
            chatStatus.Text = "正在识别…";
            RefreshVoiceControls();
            string question = await PetVoice.Shared.Recognize(clip, cancel.Token);
            if (turn != voiceGeneration || !IsInstanceValid(this) || !IsInsideTree() || receiver != chatThread) return;
            speech = null;
            recognizing = false;
            if (string.IsNullOrWhiteSpace(question)) { chatStatus.Text = "没听清楚，再说一次吧。"; return; }
            chatInput.Text = question;
            await SendChatAsync(true);
        }
        catch (Exception ex) { if (turn == voiceGeneration && IsInstanceValid(this) && IsInsideTree()) chatStatus.Text = SpeechMessage(ex); }
        finally
        {
            if (turn == voiceGeneration && IsInstanceValid(this) && IsInsideTree()) { recognizing = false; speech = null; RefreshVoiceControls(); }
        }
    }

    private async Task PlaySpeechStream(IAsyncEnumerable<byte[]> chunks, int volume, int turn, Label info, CancellationToken token)
    {
        AudioStreamGeneratorPlayback? player = null;
        int capacity = 0;
        bool Live() => !token.IsCancellationRequested && turn == voiceGeneration && IsInstanceValid(this) &&
                       IsInsideTree() && IsInstanceValid(narrator);
        try
        {
            await foreach (var chunk in chunks.WithCancellation(token))
            {
                if (!Live()) return;
                if (chunk.Length == 0) continue;
                if ((chunk.Length & 1) != 0) throw new InvalidDataException("本地合成的音频不完整，请重新试听。");
                if (player == null)
                {
                    narrator.Stream = new AudioStreamGenerator { MixRate = 24000, BufferLength = 1.0f };
                    narrator.VolumeDb = Mathf.LinearToDb((auditioning ? (float)voiceVolume.Value : volume) / 100f);
                    narrator.Play();
                    player = narrator.GetStreamPlayback() as AudioStreamGeneratorPlayback;
                    if (player == null) throw new InvalidDataException("请检查游戏的音频输出设备。");
                    capacity = player.GetFramesAvailable();
                    info.Text = "";
                }
                for (int offset = 0; offset < chunk.Length;)
                {
                    if (!Live() || !narrator.Playing) return;
                    int count = Math.Min((chunk.Length - offset) / 2, Math.Min(4096, player.GetFramesAvailable()));
                    if (count == 0)
                    {
                        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                        continue;
                    }
                    var frames = new Vector2[count];
                    for (int i = 0; i < count; i++)
                    {
                        var sample = BitConverter.ToInt16(chunk, offset + 2 * i) / 32768f;
                        frames[i] = new Vector2(sample, sample);
                    }
                    if (!player.PushBuffer(frames)) throw new InvalidDataException("声音播放中断，请再试一次。");
                    offset += count * 2;
                }
            }
            if (player == null && Live()) throw new InvalidDataException("语音为空，请换一句话试试。");
            // AudioStreamGenerator keeps playing silence after its buffer drains.
            while (player != null && Live() && narrator.Playing && player.GetFramesAvailable() < capacity)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        finally
        {
            if (turn == voiceGeneration && IsInstanceValid(narrator) && narrator.Playing) narrator.Stop();
        }
    }

    private async Task SpeakAsync(string text, bool preview = false, PartyChatSeat target = default)
    {
        int volume = preview ? (int)voiceVolume.Value : initial.VoiceVolume;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (volume == 0)
        {
            if (preview) voiceFeedback.Text = "请先调高说话音量。";
            return;
        }
        var info = preview ? voiceFeedback : chatStatus;
        if (!PetVoice.Ready) { info.Text = PetVoice.SetupHint; return; }
        StopVoice();
        int turn = voiceGeneration;
        using var cancel = new CancellationTokenSource();
        speech = cancel;
        auditioning = preview;
        info.Text = "正在准备语音…";
        RefreshVoiceControls();
        try
        {
            int index = preview ? voiceChoice.Selected : target.VoiceIndex(VoiceIndex(initial.VoiceName));
            if (!preview && target.BotId != null && !text.StartsWith($"我是 {target.Number} 号位"))
                text = $"{target.Nick}，{text}";
            var chunks = PetVoice.Shared.Speak(text, PetVoice.Voices[index], cancel.Token);
            await PlaySpeechStream(chunks, volume, turn, info, cancel.Token);
        }
        catch (Exception ex) { if (turn == voiceGeneration && IsInstanceValid(this) && IsInsideTree()) info.Text = SpeechMessage(ex); }
        finally
        {
            if (turn == voiceGeneration && IsInstanceValid(this) && IsInsideTree())
            {
                speech = null;
                auditioning = false;
                RefreshVoiceControls();
            }
        }
    }
}
