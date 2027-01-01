using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace SpireAutopilot;

internal static class PartyNames
{
    // Three themed sets of 20 × 50. Keep the dictionary small even on mobile.
    internal static readonly string[] Library = new[] {
        ("海盐 蜂蜜 桃桃 椰奶 草莓 乌龙 抹茶 芝士 蓝莓 白桃 香草 栗子 牛乳 杏仁 麦芽 桂花 奶油 红豆 青提 焦糖",
        "布丁 汤圆 麻薯 泡芙 甜筒 牛角包 小饼 奶冻 糖球 小酥 松饼 奶昔 饭团 团子 软糖 夹心 云朵 果冻 糯米糍 蛋挞 可颂 舒芙蕾 奶盖 拿铁 方糖 馒头 糖霜 小丸子 司康 菠萝包 蛋卷 慕斯 芋圆 冰沙 软欧包 可丽饼 奶酪 糕糕 棉花糖 小曲奇 吐司 甜甜圈 铜锣烧 冰糕 年糕 果酱 甜心 小蛋糕 饼干 小圆面包"),
        ("抱抱 困困 贪吃 迷糊 圆滚滚 爱笑 偷懒 冲浪 吹泡泡的 摸鱼 赖床 软乎乎 暖暖 打盹儿的 戴帽子的 打滚的 乘风 摇尾巴的 爱唱歌的 慢吞吞",
        "虎鲸 海獭 鲸鱼 猫猫 水母 白鲸 河豚 海星 小企鹅 蓝鲸 小海豹 胖头鱼 小海豚 猫鲨 灰鲸 小螃蟹 小龙虾 小鱼干 小锦鲤 鳐鱼 章鱼 小海马 金鱼 小贝壳 小海龟 水豚 小熊 兔兔 柴犬 小狐狸 小浣熊 小刺猬 雪貂 海鸥 熊猫 小松鼠 布偶猫 龙猫 小鹿 小狗 小仓鼠 小鸭子 小象 小鲸鲨 猫头鹰 毛球 小棕熊 企鹅仔 小熊猫 小橘猫"),
        ("月下 海边 云间 林中 雨后 星海 暮色 晨雾 夏夜 春日 冬日 初秋 远山 南风 雪夜 浅海 湖畔 长夏 晚风 清晨",
        "寄信人 小船 星屑 风铃 白帆 萤火 潮声 旧梦 雨滴 青苔 月影 纸鸢 铃兰 汽水 琴声 信使 旅人 诗人 灯塔 星尘 小灯 泡影 飞鸟 纸船 花束 余晖 落叶 云雀 眠歌 浪花 贝壳 织梦人 渡船 薄荷 微光 夕照 小舟 旅店 风车 猫咪 渔火 书签 橘子 白鸽 云海 牧笛 雪花 旅伴 约定 回声")
    }.SelectMany(t => t.Item1.Split(' ').SelectMany(left => t.Item2.Split(' ').Select(right => left + right))).ToArray();

    private static Dictionary<ulong,string>? saved;
    private static readonly Dictionary<ulong,string> remote = [];
    private static string FileName => Path.Combine(OS.GetUserDataDir(), "spire_autopilot_companions.json");
    private static Dictionary<ulong,string> Local
    {
        get
        {
            if (saved != null) return saved;
            try { if (File.Exists(FileName)) saved = JsonSerializer.Deserialize<Dictionary<ulong,string>>(File.ReadAllText(FileName)); }
            catch { GD.PrintErr("[SpireAutopilot] nickname file unavailable"); }
            return saved ??= [];
        }
    }
    private static readonly Regex Tags = new(@"</?(?:size|color|b|i|u|s|font|alpha|mark|voffset|style|align|sub|sup|sprite|link|br|gradient|space|cspace|material|nobr|smallcaps|uppercase|lowercase|allcaps)(?:[= ][^<>]{1,128})?/?>|<#[\da-f]{3,8}>|\[/?(?:color|b|i|u|s|font|font_size|url|rainbow|outline_color)(?:=[^\[\]]{1,100})?\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static string Clean(string? value) => string.Join(" ", Tags.Replace(value ?? "", "").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
    internal static string Normalize(string? value) => string.Concat(Clean(value).Normalize().EnumerateRunes()
        .Where(r => !Rune.IsControl(r) && !"<[]>@".Contains(r.ToString()) && Rune.GetUnicodeCategory(r) != System.Globalization.UnicodeCategory.Format)
        .Take(12)).Trim();

    internal static string Name(ulong id)
    {
        if (remote.TryGetValue(id, out var alias)) return alias;
        if (Local.TryGetValue(id,out var existing) && Normalize(existing) is { Length: > 0 } name) return name;
        var next = Roll(id);
        Local[id] = next;
        Save();
        return next;
    }
    internal static string Roll(ulong id)
    {
        var taken = new HashSet<string>(Local.Values.Concat(remote.Values),StringComparer.OrdinalIgnoreCase);
        int start = Random.Shared.Next(Library.Length);
        for (int i=0;i<Library.Length;i++)
        {
            var next = Library[(start+i)%Library.Length];
            if (!taken.Contains(next)) return next;
        }
        return Library[start];
    }
    private static bool Save()
    {
        try
        {
            File.WriteAllText(FileName+".tmp",JsonSerializer.Serialize(Local));
            File.Move(FileName+".tmp",FileName,true);
            return true;
        }
        catch { return false; }
    }
    internal static string Change(ulong id, string input)
    {
        if (RunManager.Instance.NetService?.Type != NetGameType.Host || !PartyBot.IsBot(id)) return "请让房主为 AI 起名。";
        var name = Normalize(input);
        if (name.Length == 0 || name is "你" or "我" or "大家" or "全队" or "我的领航" or "队伍群聊" || Regex.IsMatch(name,@"^\d+号"))
            return "给它起个好认的名字吧。";
        if (Local.Any(e=>e.Key!=id && e.Value.Equals(name,StringComparison.OrdinalIgnoreCase))) return "已经有队友叫这个名字啦。";
        var old = Name(id);
        Local[id]=name;
        if (!Save()) {Local[id]=old; return "名字保存失败，请检查存档目录。";}
        Refresh();
        PartyLink.PublishNames();
        return "";
    }
    internal static void ClearRemote() => remote.Clear();
    internal static void SetRemote(ulong id,string name)
    {
        if (PartyBot.IsBot(id) && Normalize(name) is {Length:>0} text) remote[id]=text;
    }
    internal static void Install(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerNameRaw),[typeof(PlatformType),typeof(ulong)]),
                postfix: new HarmonyMethod(typeof(PartyNames),nameof(VisibleName)) { priority = Priority.Last });
            var method = AccessTools.Method(typeof(NMultiplayerPlayerState),"_Ready");
            if (method?.DeclaringType==typeof(NMultiplayerPlayerState))
                harmony.Patch(method,postfix:new HarmonyMethod(typeof(PartyNames),nameof(PlateReady)));
        }
        catch(Exception ex){GD.PrintErr("[SpireAutopilot] names "+ex.GetType().Name);}
    }
    private static void VisibleName(ulong __1,ref string __result)
    {
        if (PartyBot.IsBot(__1)) __result=Name(__1);
        else if (!string.IsNullOrEmpty(__result) && __result.IndexOfAny(['<','['])>=0)
            __result=Clean(__result) is {Length:>0} clean?clean:"玩家";
    }
    private static void PlateReady(NMultiplayerPlayerState __instance) => Callable.From(()=>Fix(__instance)).CallDeferred();
    private static void Fix(NMultiplayerPlayerState state)
    {
        if (!GodotObject.IsInstanceValid(state) || state.Player is not {} p ||
            state.GetNodeOrNull<MegaLabel>("%NameplateLabel") is not {} label) return;
        var name=PartyBot.IsBot(p.NetId)?Name(p.NetId):Clean(label.Text);
        if (name.Length>0 && name!=label.Text) label.SetTextAutoSize(name);
    }
    internal static void Refresh()
    {
        if (NRun.Instance is not {} root) return;
        foreach (var node in root.FindChildren("*", "",true,false).OfType<NMultiplayerPlayerState>()) Fix(node);
    }
}
