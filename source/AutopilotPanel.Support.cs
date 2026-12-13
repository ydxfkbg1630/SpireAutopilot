using Godot;
using System.Text.Json;

namespace SpireAutopilot;
public partial class AutopilotPanel
{
    private sealed record SupportPreferences(string Version, bool Enabled);
    private SupportPreferences preferences = new("", false);
    private CenterContainer support = null!;
    private Label supportTitle = null!, supportStatus = null!;
    private Button copyReport = null!;
    private string latestReport = "";
    private readonly Dictionary<string, long> recentFaults = new();
    private long nextSend;
    private string SupportPath => Path.Combine(OS.GetUserDataDir(), "spire_support.json");
    private void InitializeSupport()
    {
        try { if (File.Exists(SupportPath)) preferences = JsonSerializer.Deserialize<SupportPreferences>(File.ReadAllText(SupportPath)) ?? preferences; }
        catch (Exception ex) { GD.PrintErr("[SpireAutopilot] Support: " + ex.GetType().Name); }
        support = new CenterContainer { Name="Support", Theme=AutopilotTheme.Create(), Visible=false, MouseFilter=Control.MouseFilterEnum.Ignore };
        AddChild(support);
        support.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var card = new PanelContainer { CustomMinimumSize=new(478,0), MouseFilter=Control.MouseFilterEnum.Stop };
        card.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(18));
        support.AddChild(card);
        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 11);
        card.AddChild(stack);
        supportTitle = new Label();
        supportTitle.AddThemeColorOverride("font_color", AutopilotTheme.Amber);
        supportTitle.AddThemeFontSizeOverride("font_size",22);
        stack.AddChild(supportTitle);
        stack.AddChild(Wrap("两种模式都能在战斗中查看地图路线。顾问用金框标出手牌，红框标出目标。点击大肥鱼切换模式，在「设置 → 直播」调整大小。"));
        var contacts = new HBoxContainer();
        stack.AddChild(contacts);
        void Contact(string caption, string id)
        {
            var button = new Button { Text=caption+"  "+id, TooltipText="点击复制号码", SizeFlagsHorizontal=Control.SizeFlags.ExpandFill };
            button.Pressed += () => { DisplayServer.ClipboardSet(id); supportStatus.Text=caption+"已复制"; };
            contacts.AddChild(button);
        }
        Contact("官方 QQ 群", "1127575983");
        Contact("作者 QQ", "1786862434");
        stack.AddChild(new HSeparator());
        var opt = Check(stack,"发生故障时自动发送加密诊断摘要", preferences.Enabled);
        var privacy = Wrap("仅含版本、渠道、时间、场景、故障类别、异常类型和 HTTP 状态码。由 ntfy.sh 中转，作者在本机解密。可随时关闭。");
        privacy.AddThemeColorOverride("font_color",AutopilotTheme.Muted);
        privacy.AddThemeFontSizeOverride("font_size",15);
        stack.AddChild(privacy);
        supportStatus = Wrap("");
        supportStatus.AddThemeColorOverride("font_color",AutopilotTheme.Model);
        stack.AddChild(supportStatus);
        opt.Toggled += value => {
            if (!SavePreferences(preferences with { Enabled=value })) opt.SetPressedNoSignal(preferences.Enabled);
            else supportStatus.Text=value ? "已开启自动反馈" : "已关闭自动反馈";
        };
        var footer = new HBoxContainer();
        stack.AddChild(footer);
        copyReport = new Button { Text="复制诊断摘要" };
        copyReport.Pressed += () => { DisplayServer.ClipboardSet(latestReport); supportStatus.Text="已复制，可粘贴给作者或交流群"; };
        footer.AddChild(copyReport);
        var close = new Button { Text="知道了", Name="SupportClose", SizeFlagsHorizontal=Control.SizeFlags.ExpandFill };
        close.Pressed += () => { if (preferences.Version != FaultReport.Version) SavePreferences(preferences with { Version=FaultReport.Version }); support.Hide(); };
        footer.AddChild(close);
        if (preferences.Version != FaultReport.Version) OpenSupport();
    }
    private bool SavePreferences(SupportPreferences settings)
    {
        try {
            File.WriteAllText(SupportPath+".tmp", JsonSerializer.Serialize(settings));
            File.Move(SupportPath+".tmp",SupportPath,true);
            preferences=settings;
            return true;
        } catch (Exception ex) { supportStatus.Text="设置保存失败 · "+ex.GetType().Name; return false; }
    }
    private void OpenSupport(string? fault=null)
    {
        monitor.CloseMenu();
        supportTitle.Text=(fault ?? "尖塔全程领航")+"   ·   v"+FaultReport.Version;
        copyReport.Visible=latestReport.Length>0;
        supportStatus.Text=fault==null ? "点击上方号码即可复制" : "请联系作者 QQ 或加入官方群反馈，可复制诊断摘要。";
        support.MoveToFront();
        support.Show();
    }
    internal void ReportFault(string category, Exception? error=null, string? scene=null)
    {
        if (support==null || !IsInsideTree()) return;
        long now=System.Environment.TickCount64;
        if (recentFaults.TryGetValue(category,out long last) && now-last<300000) return;
        recentFaults[category]=now;
        latestReport=FaultReport.Create(category,error,scene);
        try { File.WriteAllText(Path.Combine(OS.GetUserDataDir(),"spire_last_fault.json"),latestReport); }
        catch (Exception ex) { GD.PrintErr("[SpireAutopilot] Diagnostic: "+ex.GetType().Name); }
        OpenSupport(category switch { "config"=>"配置保存异常", "combat"=>"战斗接管异常", "connection"=>"连接测试异常", "model"=>"模型请求异常", _=>"领航操作异常" });
        if (!preferences.Enabled || now<nextSend) return;
        nextSend=now+60000;
        _=SendReport(latestReport);
    }
    private async Task SendReport(string report)
    {
        string result;
        try { await FaultReport.SendAsync(report); result="加密摘要已提交至中转服务"; }
        catch (Exception) { result="发送失败，可复制诊断摘要联系作者"; }
        if (GodotObject.IsInstanceValid(this) && IsInsideTree() && latestReport==report && support.Visible) supportStatus.Text=result;
    }
}
