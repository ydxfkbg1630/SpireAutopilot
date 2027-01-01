using System.Net;
using System.Text;
using System.Text.Json;
using SpireAutopilot;

var passed = 0;
var failures = new List<string>();
async Task Test(string name, Func<Task> body)
{
    try { await body(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures.Add(name + ": " + ex.GetType().Name + " " + ex.Message); Console.WriteLine("FAIL " + name); }
}
void Check(bool value, string message) { if (!value) throw new Exception(message); }
async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
AutopilotConfig Config() => new() { BaseUrl = "https://example.test/v1", Model = "configured-model", ApiKey = "test-secret-456", ApiMode = "ChatCompletions" };
DecisionFrame Frame() => new("token-123", "Map", new { hp = 30 }, new[] { new LegalAction("map:1", "Campfire", "travel"), new LegalAction("map:2", "Elite", "travel") });
HttpResponseMessage JsonResponse(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
HttpResponseMessage Chat(string text) => JsonResponse(new { choices = new[] { new { message = new { content = text } } } });

await Test("fault summaries preserve protocol stage and status within RSA OAEP capacity and exclude private fields", () =>
{
    const string secret = "secretToken123";
    string diagnostic = $"https://example.test/{secret} sk-{secret} private dialog";
    foreach (string stage in new[] { "outer_response", "model_content", secret })
    {
        var ex = new ProviderFormatException(stage, diagnostic) { HttpStatusCode = 200 };
        var summary = FaultReport.Create(secret, ex, secret);
        Check(!summary.Contains(secret) && !summary.Contains("private") && !summary.Contains("example.test"), "diagnostic leaked");
        using var json = JsonDocument.Parse(summary);
        var data = json.RootElement;
        Check(data.GetProperty("stage").GetString() == (stage == secret ? "unknown" : stage)
            && data.GetProperty("http").GetInt32() == 200 && data.GetProperty("reason").GetString() == "invalid_json", "stage or status");
    }
    var failure = FaultReport.Create("connection", new ProviderTransientException(diagnostic, 429), "NChooseABundleSelectionScreen");
    using var status = JsonDocument.Parse(failure);
    Check(status.RootElement.GetProperty("http").GetInt32() == 429 && !failure.Contains(secret), "transient status");
    Check(Encoding.UTF8.GetByteCount(failure) <= 318, "RSA-3072 OAEP-SHA256 capacity");
    return Task.CompletedTask;
});

await Test("invalid action diagnostics use a fixed reason and preserve scene without the action value", () =>
{
    try { ProviderClient.ParseDecision("""{"actionId":"privateAction"}""", Frame().Actions); }
    catch (ModelProtocolException ex)
    {
        var report = FaultReport.Create("model", ex, "NMapScreen");
        using var json = JsonDocument.Parse(report);
        Check(json.RootElement.GetProperty("reason").GetString() == "invalid_action"
            && json.RootElement.GetProperty("scene").GetString() == "NMapScreen" && !report.Contains("privateAction"), report);
        return Task.CompletedTask;
    }
    throw new Exception("Invalid action accepted");
});

await Test("voice recording contains only the microphone PCM and silence is rejected", async () =>
{
    await Throws<InvalidDataException>(() => Task.FromResult(PetVoice.Wav(new byte[32000], 16000)));
    await Throws<InvalidDataException>(() => Task.FromResult(PetVoice.Wav([0x10, 0x2], 16000)));
    var pcm = new byte[32000];
    pcm[1] = 3;
    var wav = PetVoice.Wav(pcm, 16000);
    Check(wav.Length == 32044 && wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) && wav.AsSpan(8, 4).SequenceEqual("WAVE"u8)
        && BitConverter.ToInt16(wav, 22) == 1 && BitConverter.ToInt32(wav, 24) == 16000
        && BitConverter.ToInt16(wav, 34) == 16 && wav.AsSpan(44).SequenceEqual(pcm), "WAV format");
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    await Throws<OperationCanceledException>(() => PetVoice.Shared.Recognize(wav, cancel.Token));
    await Throws<InvalidDataException>(() => PetVoice.Shared.Recognize([0, 1], default));
});

await Test("local character voice retains pitch, duration and anti-aliasing", () =>
{
    static short[] Tone(double hz, int rate)
    {
        var wave = Enumerable.Range(0, rate).Select(i => .8f * (float)Math.Sin(2 * Math.PI * hz * i/rate)).ToArray();
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(PetVoiceNative.ToPcm(wave, rate)).ToArray();
    }
    var speech = Tone(1000, 22050);
    Check(speech.Length == 24000 && speech.Max() > 24500, "Piper amplitude and length");
    Check(Enumerable.Range(1, speech.Length-1).Count(i => speech[i-1] <= 0 && speech[i] > 0) is >= 999 and <= 1001, "pitch");
    Check(Tone(16000, 44100).Skip(24).Take(23952).Max(x => Math.Abs((int)x)) < 300, "suppress aliases");
    return Task.CompletedTask;
});

await Test("offline voice separates player, AI teammate and remembered advice", () =>
{
    var player = ChatContext.Snapshot(new { player = new { creature = new { hp = 43, maxHp = 77 }, gold = 118, energy = 2 } });
    var bot = ChatContext.Snapshot(new { seat = 3, character = "铁甲战士", hp = 20, maxHp = 70, hand = new[] { "A", "B" } });
    string? Ask(string q) => ChatContext.AnswerLocalVoice(q, player, bot, "去火堆", "先回复生命。");
    Check(Ask("你们好！")?.Contains("3 号位") == true &&
        ChatContext.AnswerLocalVoice("大家好", player, null, null, null)?.Contains("大肥鱼") == true, "group greetings stay local");
    Check(Ask("大肥鱼我现在还剩多少血") == "当前生命值 43/77。", "player ASR");
    Check(Ask("你还剩多少血？") == "我是 3 号位，当前生命值 20/70。", "AI seat");
    Check(Ask("大飞鱼，你还有几张手牌？") == "我是 3 号位，手牌有 2 张。", "AI hand");
    Check(Ask("你还有多少些") == "我是 3 号位，当前生命值 20/70。" &&
        Ask("我还有多少轩") == "当前生命值 43/77。", "speech HP homophones");
    Check(Ask("你知道哪些") == null, "ordinary words stay intact");
    Check(Ask("我还有多少金币啊") == "当前金币 118。", "gold");
    Check(Ask("大肥鱼，刚才建议做什么")?.Contains("去火堆") == true, "recent recommendation");
    Check(Ask("你好")?.Contains("铁甲战士") == true && Ask("帮我写一首诗") == null, "local scope");
    Check(ChatContext.AnswerLocalVoice("你还剩多少血", player, null, null, null) == null, "unavailable AI seat");
    return Task.CompletedTask;
});

await Test("speech expands HP and percentages for Chinese playback and strips links", () =>
{
    var parts = PetVoice.Sentences("**生命值 43/77。** 胜率 87.5%！ https://example.invalid").ToArray();
    Check(parts.Length == 2 && parts[0] == "生命值 43，上限77。" && parts[1] == "胜率 百分之87.5！", "normalize");
    Check(PetVoice.Sentences(new string('好', 600)).All(x => x.Length <= 72), "speech batch limit");
    return Task.CompletedTask;
});

if (OperatingSystem.IsWindows())
await Test("free voice needs no key and model handoff is opt-in across saves", () =>
{
    string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var c = AutopilotConfig.Load(path);
        Check(!c.VoiceUseChatModel, "local-only default");
        c.ApiKey = Config().ApiKey;
        c.VoiceEnabled = true;
        c.VoiceName = PetVoice.Voices[1];
        c.BubbleWidthPercent = 130;
        c.Save(path);
        string raw = File.ReadAllText(path);
        Check(!raw.Contains("VoiceKey") && !raw.Contains(c.ApiKey), "stored credentials");
        var loaded = AutopilotConfig.Load(path);
        Check(!loaded.VoiceUseChatModel && loaded.ApiKey == c.ApiKey && loaded.VoiceEnabled &&
            loaded.VoiceName == c.VoiceName && loaded.BubbleWidthPercent == 130, "voice reload");
        loaded.VoiceUseChatModel = true;
        loaded.Save(path);
        Check(AutopilotConfig.Load(path).VoiceUseChatModel, "explicit opt-in");
        return Task.CompletedTask;
    }
    finally { File.Delete(path); }
});

await Test("pilot chat exact questions use the current native snapshot", () =>
{
    var current = ChatContext.Snapshot(new { TotalFloor = 5, controls = new[] { 12 }, player = new
    {
        creature = new { hp = 37, maxHp = 70, Block = 11 },
        Gold = 88, Energy = 2, potions = new object?[] { null, new { potion = new { name = "火焰药水", description = "造成[red]20[/red]点伤害。" } }, null }
    }, Hand = new[] { new { name = "打击", description = "造成[gold]8[/gold]点伤害。" } } });
    Check(current?["controls"] == null && current?["totalFloor"]?.ToString() == "5", "native snapshot keeps game facts");
    Check(ChatContext.AnswerNative("我现在还剩多少血？", current) == "当前生命值 37/70。", "live HP");
    Check(ChatContext.AnswerNative("我有多少金币？", current) == "当前金币 88。", "live gold");
    Check(ChatContext.AnswerNative("我有几瓶药水？", current) == "当前持有 1 瓶药水。", "count only occupied slots");
    Check(ChatContext.AnswerNative("「打击」有什么效果？", current) == "打击：造成8点伤害。", "exact current card damage without game tags");
    Check(ChatContext.AnswerNative("我有多少血，应该用药吗？", current) == null, "preserve advice request");
    return Task.CompletedTask;
});

await Test("default playbook routes by current character, mode and task while keeping custom prompts intact", async () =>
{
    var config = Config();
    config.ApiMode = "Responses";
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(JsonResponse(new
        { output_text = """{"actionId":"map:1","reason":"ok"}""" }))));
    using var client = new ProviderClient(http);
    string? sent = null;
    int messages = 0;
    client.RequestPrepared += request =>
    {
        var input = request["httpBody"]!["input"]!.AsArray();
        messages = input.Count;
        using var first = JsonDocument.Parse(input[0]!["content"]!.GetValue<string>());
        sent = first.RootElement.GetProperty("strategy").GetString();
    };
    var player = new { character = new { id = "CHARACTER.REGENT" } };
    var frame = Frame() with { State = new { updateType = "patch" }, FullState = new { game = new { player, dread = new { mode = "Dread" } } } };
    await client.DecideAsync(config, frame, default);
    Check(sent!.Contains("【储君】") && sent.Contains("【恐惧】") && !sent.Contains("【出牌】") && !sent.Contains("【愚者】"), "patch uses full observation");
    await client.DecideAsync(config, frame with { Token = "second" }, default);
    Check(messages > 2, "same-role turn shares the prefix");
    var battle = new { snapshot = new { Player = new { character = new { id = "CHARACTER.FOOL" } } } };
    await client.DecideAsync(config, Frame() with { State = battle, IsCombatDecision = true }, default);
    Check(messages == 2 && sent!.Contains("【愚者】") && sent.Contains("【出牌】") && !sent.Contains("【路线】") && !sent.Contains("【恐惧】"), "combat prompt isolation");
    var chat = System.Text.Json.Nodes.JsonNode.Parse("""{"current":{"player":{"character":"CHARACTER.SILENT"}}}""");
    string advice = config.StrategyFor(chat, false, true);
    Check(advice.Contains("【静默猎手】") && advice.Contains("【出牌】") && !advice.Contains("【储君】"), "chat uses the current player");
    config.Strategy = "自定义：重视长期收益。";
    await client.DecideAsync(config, frame, default);
    Check(sent == config.Strategy, "custom prompt delivered verbatim");
});

await Test("pilot chat uses live facts and returns short plain text", async () =>
{
    string? instructions = null;
    string? context = null;
    string verbose = "### **建议**\n- 优先保留 `打击`，查看[说明](https://example.test/game)。\n\n" + new string('牌', 500);
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        instructions = body.RootElement.GetProperty("instructions").GetString();
        context = body.RootElement.GetProperty("input").EnumerateArray().Last().GetProperty("content").GetString();
        return JsonResponse(new { output_text = JsonSerializer.Serialize(new { actionId = "reply", reply = verbose }) });
    }));
    using var client = new ProviderClient(http);
    var config = Config();
    config.ApiMode = "Responses";
    var frame = new DecisionFrame("test-chat", "PilotChat", new { current = new { player = new { hp = 37 } },
        lastDecision = new { state = new { player = new { hp = 21 } } }, question = "目前该怎么办？" },
        [new("reply", "只回答问题", "conversation")]);
    var reply = await client.DecideAsync(config, frame, CancellationToken.None);
    Check(instructions?.Contains("current is the native game snapshot", StringComparison.Ordinal) == true
        && instructions.Contains("lastDecision is historical", StringComparison.Ordinal), "authoritative current vs prior decision");
    using var captured = JsonDocument.Parse(context!);
    var state = captured.RootElement.GetProperty("state");
    Check(state.GetProperty("current").GetProperty("player").GetProperty("hp").GetInt32() == 37
        && state.GetProperty("lastDecision").GetProperty("state").GetProperty("player").GetProperty("hp").GetInt32() == 21,
        "live and historical health are distinct");
    Check(reply.Reply is { Length: <= 300 } formatted && formatted.StartsWith("建议\n• 优先保留 打击，查看说明。", StringComparison.Ordinal)
        && !formatted.Contains("example.test", StringComparison.Ordinal), "short plain text");
});

await Test("pilot chat accepts plain Responses text as reply only", async () =>
{
    const string text = "**你好！** 可以问我当前局面。";
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(JsonResponse(new
    {
        output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } }
    }))));
    using var client = new ProviderClient(http);
    var config = Config();
    config.ApiMode = "Responses";
    config.UseJsonMode = false;
    var frame = new DecisionFrame("greeting", "PilotChat", new { question = "你好" },
        [new("reply", "只回答问题", "conversation"), new("map:2", "精英", "travel")]);
    var reply = await client.DecideAsync(config, frame, CancellationToken.None);
    Check(reply.ActionId == "reply" && reply.Reply == "你好！ 可以问我当前局面。", "plain text only produces a chat reply");
    await Throws<ProviderFormatException>(() => client.DecideAsync(config, Frame(), CancellationToken.None));
});

await Test("open group chat lets each seat speak or stay silent", async () =>
{
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(JsonResponse(new
    {
        output_text = "{\"actionId\":\"group-reply\",\"replies\":[{\"seat\":2,\"speak\":false},{\"seat\":3,\"speak\":true,\"reply\":\"我看到了，先稳住血线。\"}]}"
    }))));
    using var client = new ProviderClient(http);
    var config = Config();
    config.ApiMode = "Responses";
    var frame = new DecisionFrame("group", "PilotChat", new { question = "大家怎么看？", speakers = new[] { new { seat = 2 }, new { seat = 3 } } },
        [new("group-reply", "由相关队友接话或保持安静", "conversation")]);
    var reply = await client.DecideAsync(config, frame, CancellationToken.None);
    Check(reply.ActionId == "group-reply" && reply.GroupReplies?.Count == 1
        && reply.GroupReplies[0].Seat == 3 && reply.GroupReplies[0].Text == "我看到了，先稳住血线。", "group replies are sparse and addressed");
});

await Test("pilot chat requires a valid legal ID for structured action proposals", async () =>
{
    var config = Config();
    config.ApiMode = "Responses";
    var frame = new DecisionFrame("proposal", "PilotChat", new { question = "建议去精英" },
        [new("reply", "只回答问题", "conversation"), new("map:2", "精英", "travel")]);
    async Task<ModelDecision> Send(string text)
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(JsonResponse(new { output_text = text }))));
        using var client = new ProviderClient(http);
        return await client.DecideAsync(config, frame, CancellationToken.None);
    }
    var proposal = await Send("""{"actionId":"map:2","reply":"当前战力适合挑战精英。"}""");
    Check(proposal.ActionId == "map:2", "valid proposal remains available for player approval");
    await Throws<ModelProtocolException>(() => Send("""{"actionId":"map:9","reply":"走这里。"}"""));
    await Throws<ProviderFormatException>(() => Send("""{"actionId":"map:2","reply":"""));
});

await Test("endpoint roots and full endpoints", () =>
{
    foreach (var input in new[] { "https://example.test", "https://example.test/", "https://example.test/v1", "https://example.test/v1/", "https://example.test/v1/chat/completions", "https://example.test/v1/responses" })
    {
        Check(ProviderClient.BuildEndpoint(input, false).AbsoluteUri == "https://example.test/v1/chat/completions", input);
        Check(ProviderClient.BuildEndpoint(input, true).AbsoluteUri == "https://example.test/v1/responses", input);
    }
    Check(ProviderClient.BuildEndpoint("https://api.deepseek.com", true).AbsolutePath == "/responses", "DeepSeek official root");
    Check(ProviderClient.BuildEndpoint("https://example.test/responses", true).AbsolutePath == "/responses", "explicit root endpoint");
    Check(ProviderClient.BuildEndpoint("https://example.test", true).AbsolutePath == "/v1/responses", "generic gateway root");
    Check(ProviderClient.BuildEndpoint("http://localhost:8080/proxy/v2", false).AbsolutePath == "/proxy/v2/chat/completions", "custom prefix");
    return Task.CompletedTask;
});

await Test("chat request and legal decision", async () =>
{
    using var handler = new FakeHandler(async (request, ct) =>
    {
        Check(request.Method == HttpMethod.Post, "method");
        Check(request.RequestUri!.AbsolutePath == "/v1/chat/completions", "endpoint");
        Check(request.Headers.Authorization?.ToString() == "Bearer test-secret-456", "auth header");
        var body = await request.Content!.ReadAsStringAsync(ct);
        using var json = JsonDocument.Parse(body);
        Check(json.RootElement.GetProperty("model").GetString() == "configured-model", "model");
        Check(json.RootElement.GetProperty("messages")[0].GetProperty("role").GetString() == "system", "system message");
        Check(body.Contains("map:1") && !body.Contains("test-secret-456"), "legal actions and credential separation");
        Check(!json.RootElement.TryGetProperty("temperature", out _), "temperature omitted");
        Check(json.RootElement.GetProperty("response_format").GetProperty("type").GetString() == "json_object", "JSON mode default");
        Check(!json.RootElement.TryGetProperty("thinking", out _) && !json.RootElement.TryGetProperty("reasoning", out _), "thinking default omitted");
        return Chat("{\"actionId\":\"map:1\",\"reason\":\"Recover health\"}");
    });
    using var http = new HttpClient(handler);
    using var client = new ProviderClient(http);
    var result = await client.DecideAsync(Config(), Frame(), CancellationToken.None);
    Check(result.ActionId == "map:1" && result.Reason == "Recover health", "decision");
    Check(handler.Calls == 1, "single POST");
});

await Test("Responses request and nested output_text", async () =>
{
    var config = Config(); config.ApiMode = "Responses"; config.Temperature = 0.2;
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        Check(request.RequestUri!.AbsolutePath == "/v1/responses", "endpoint");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Check(body.RootElement.GetProperty("input")[1].GetProperty("content").GetString()!.Contains("map:1"), "input state");
        Check(body.RootElement.GetProperty("instructions").GetString()!.Contains("actionId"), "instructions");
        Check(!body.RootElement.TryGetProperty("store", out _), "generic stateless service omits store");
        Check(!body.RootElement.TryGetProperty("response_format", out _), "chat JSON extension omitted for Responses");
        Check(body.RootElement.GetProperty("temperature").GetDouble() == 0.2, "optional temperature");
        return JsonResponse(new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "```json\n{\"actionId\":\"map:2\",\"reason\":\"Strong deck\"}\n```" } } } } });
    }));
    using var client = new ProviderClient(http);
    Check((await client.DecideAsync(config, Frame(), CancellationToken.None)).ActionId == "map:2", "response decision");
});

await Test("JSON mode instructs each actual user turn including a server continuation", async () =>
{
    var config = Config(); config.ApiMode = "Responses"; config.UseJsonMode = true;
    config.BaseUrl = "https://api.openai.com/v1"; config.PersistentSession = true;
    int calls = 0;
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var root = body.RootElement;
        Check(root.GetProperty("text").GetProperty("format").GetProperty("type").GetString() == "json_object", "format");
        var last = root.GetProperty("input").EnumerateArray().Last();
        Check(last.GetProperty("role").GetString() == "user" && last.GetProperty("content").GetString()!.Contains("Return JSON."), "JSON instruction in actual latest input");
        if (++calls == 2) Check(root.GetProperty("previous_response_id").GetString() == "resp1", "continuation");
        return JsonResponse(new { id = "resp" + calls, output_text = "{\"actionId\":\"map:1\"}" });
    }));
    using var client = new ProviderClient(http);
    await client.DecideAsync(config, Frame(), CancellationToken.None);
    await client.DecideAsync(config, Frame(), CancellationToken.None);
});

await Test("Responses event stream uses the completed envelope and its usage", async () =>
{
    var config = Config(); config.ApiMode = "Responses";
    const string stream = """
        : heartbeat

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","delta":"{\"actionId\":\"map:2\"}"}

        event: response.completed
        data: {"type":"response.completed",
        data: "response":{"id":"resp_1","status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"{\"actionId\":\"map:1\",\"reason\":\"Campfire\"}"}]}],"usage":{"input_tokens":30,"input_tokens_details":{"cached_tokens":20},"output_tokens":7}}}

        data: [DONE]
        """;
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(stream.ReplaceLineEndings("\r\n"), Encoding.UTF8, "text/event-stream")
    })));
    using var client = new ProviderClient(http);
    var result = await client.DecideAsync(config, Frame(), CancellationToken.None);
    Check(result.ActionId == "map:1" && result.Reason == "Campfire", "terminal text takes precedence over deltas");
    Check(result.Usage is { PromptTokens: 30, CachedTokens: 20, CompletionTokens: 7 }, "terminal usage");
});

await Test("Responses event streams require a valid completed envelope", async () =>
{
    var config = Config(); config.ApiMode = "Responses";
    const string delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"{\\\"actionId\\\":\\\"map:1\\\"}\"}\n\n";
    foreach (var terminal in new[]
    {
        "",
        "data: [DONE]\n\n",
        "event: response.incomplete\ndata: {\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\"}}\n\n",
        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}",
        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"incomplete\",\"output_text\":\"{\\\"actionId\\\":\\\"map:1\\\"}\"}}\n\n"
    })
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(delta + terminal, Encoding.UTF8, "text/event-stream")
        })));
        using var client = new ProviderClient(http);
        await Throws<ModelProtocolException>(() => client.DecideAsync(config, Frame(), CancellationToken.None));
    }
});

await Test("Responses direct output and chat text parts", () =>
{
    using var direct = JsonDocument.Parse("{\"output_text\":\"hello\"}");
    Check(ProviderClient.ReadOutputText(direct.RootElement, true) == "hello", "direct text");
    using var parts = JsonDocument.Parse("{\"choices\":[{\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"a\"},{\"type\":\"text\",\"text\":\"b\"}]}}]}");
    Check(ProviderClient.ReadOutputText(parts.RootElement, false) == "ab", "parts");
    return Task.CompletedTask;
});

await Test("stable message prefix survives volatile frame changes in both protocols", async () =>
{
    foreach (var responses in new[] { false, true })
    {
        var captured = new List<string>();
        using var http = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            captured.Add(await request.Content!.ReadAsStringAsync(ct));
            return responses ? JsonResponse(new { output_text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}" }) : Chat("{\"actionId\":\"map:1\",\"reason\":\"ready\"}");
        }));
        using var client = new ProviderClient(http);
        var config = Config(); config.ApiMode = responses ? "Responses" : "ChatCompletions";
        var first = Frame() with { StableContext = new { map = "stable-map", deck = new[] { "Strike", "Defend" } } };
        await client.DecideAsync(config, first, CancellationToken.None);
        await client.DecideAsync(config, first with { Token = "random-new-token", State = new { hp = 20, history = "new history" } }, CancellationToken.None);
        using var a = JsonDocument.Parse(captured[0]); using var b = JsonDocument.Parse(captured[1]);
        var field = responses ? "input" : "messages";
        var prefixLength = responses ? 1 : 2;
        for (var i = 0; i < prefixLength; i++)
        {
            Check(a.RootElement.GetProperty(field)[i].GetRawText() == b.RootElement.GetProperty(field)[i].GetRawText(), "byte identical stable messages");
            Check(!a.RootElement.GetProperty(field)[i].GetRawText().Contains("token-123"), "volatile token absent from prefix");
        }
        Check(b.RootElement.GetProperty(field).GetArrayLength() > a.RootElement.GetProperty(field).GetArrayLength(), "conversation appends without rewriting prefix");
        Check(!captured[1].Contains("random-new-token"), "local token omitted from model input");
        Check(captured[0].Split("stable-map").Length == 2, "stable context serialized once");
    }
});

await Test("native Chinese card descriptions remain real text inside protocol message content", async () =>
{
    foreach (var responses in new[] { false, true })
    {
        using var http = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var messages = doc.RootElement.GetProperty(responses ? "input" : "messages");
            var stable = messages[responses ? 0 : 1].GetProperty("content").GetString()!;
            var changing = messages[responses ? 1 : 2].GetProperty("content").GetString()!;
            Check(stable.Contains("造成6点伤害") && !stable.Contains("\\u9020"), "stable native text preserved");
            Check(changing.Contains("选择卡牌") && !changing.Contains("\\u9009"), "volatile native text preserved");
            Check(JsonDocument.Parse(stable).RootElement.GetProperty("stableContext").GetProperty("description").GetString() == "造成6点伤害", "nested JSON remains valid");
            return responses ? JsonResponse(new { output_text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}" }) : Chat("{\"actionId\":\"map:1\",\"reason\":\"ready\"}");
        }));
        using var client = new ProviderClient(http);
        var config = Config(); config.ApiMode = responses ? "Responses" : "ChatCompletions";
        await client.DecideAsync(config, Frame() with { StableContext = new { description = "造成6点伤害" }, State = new { prompt = "选择卡牌" } }, CancellationToken.None);
    }
});

await Test("route plan and visible reasoning summaries parse with strict coordinates", async () =>
{
    var result = ProviderClient.ParseDecision("{\"actionId\":\"map:1\",\"reason\":\"Recover\",\"routePlan\":[{\"row\":1,\"column\":2},{\"row\":2,\"column\":3}],\"planReason\":\"Campfire before boss\",\"reasoningSummary\":\"Low health favors rest\"}", Frame().Actions);
    Check(result.RoutePlan?.Count == 2 && result.RoutePlan[1] == new RouteStep(2, 3), "route parsed");
    Check(result.PlanReason == "Campfire before boss" && result.ReasoningSummary == "Low health favors rest", "summaries parsed");
    foreach (var route in new[] { "{}", "[{\"row\":1.5,\"column\":0}]", "[{\"row\":1}]" })
        await Throws<ModelProtocolException>(() => Task.FromResult(ProviderClient.ParseDecision("{\"actionId\":\"map:1\",\"routePlan\":" + route + "}", Frame().Actions)));
});

await Test("usage covers DeepSeek and OpenAI with missing counts nullable", () =>
{
    foreach (var sample in new[]
    {
        ("{\"usage\":{\"prompt_tokens\":100,\"prompt_cache_hit_tokens\":70,\"prompt_cache_miss_tokens\":30,\"completion_tokens\":8}}", 100L, 70L, 8L),
        ("{\"usage\":{\"prompt_cache_hit_tokens\":70,\"prompt_cache_miss_tokens\":30,\"completion_tokens\":8}}", 100L, 70L, 8L),
        ("{\"usage\":{\"prompt_tokens\":100,\"prompt_tokens_details\":{\"cached_tokens\":60},\"completion_tokens\":9}}", 100L, 60L, 9L),
        ("{\"usage\":{\"input_tokens\":100,\"input_tokens_details\":{\"cached_tokens\":50},\"output_tokens\":10}}", 100L, 50L, 10L)
    })
    {
        using var doc = JsonDocument.Parse(sample.Item1);
        var usage = ProviderClient.ReadUsage(doc.RootElement, 1234);
        Check(usage.PromptTokens == sample.Item2 && usage.CachedTokens == sample.Item3 && usage.CompletionTokens == sample.Item4 && usage.ElapsedMilliseconds == 1234, "usage mapping");
    }
    using var absent = JsonDocument.Parse("{}");
    Check(ProviderClient.ReadUsage(absent.RootElement, 42) == new ProviderUsage(null, null, null, 42), "missing usage stays nullable");
    return Task.CompletedTask;
});

await Test("Advisor explanations accept only a positive reason for the chosen action", () =>
{
    var heal = AdvisorExplanation.For(new("r", "休息", "rest", new { option = "HEAL" }), null,
        ChatContext.Snapshot(new { hp = 24, maxHp = 80 }));
    var accepted = heal.Render("当前生命 24/80，提高连续作战的容错率。");
    Check(accepted == "API 解读 · 当前生命 24/80，提高连续作战的容错率。", "player-specific explanation");
    var fallback = heal.Render(null);
    Check(fallback.Contains("回复生命"), "grounded local reason");
    foreach (var text in new[] { "回复生命，但其实升级更合适。", "回复生命，提高连续作战的容错率。不过不推荐。",
        "强化现有卡牌，提高单卡收益。", "当前生命 56/80，提高连续作战的容错率。", "回复生命，提高连续作战的容错率\n改去升级",
        "Not worth it", "**这一步很糟**", "回复生命，提高连续作战的容错率\u200b", "" })
        Check(heal.Render(text) == fallback, "untrusted text leaked: " + text);
    var card = new LegalAction("c", "选择卡牌：打击", "select_card", new { card = new { type = "Attack", cost = 1 } });
    var take = AdvisorExplanation.For(card, "战后拿牌", null).Render("补充攻击手段，争取更快结束战斗");
    var remove = AdvisorExplanation.For(card, "删牌", null).Render("补充攻击手段，争取更快结束战斗");
    Check(take.Contains("补充攻击手段") && remove.Contains("精简牌组"), "taking vs removing the same card");
    var skip = AdvisorExplanation.For(new("s", "跳过", "alternative"), null, null).Render("拿下打击");
    Check(skip.Contains("保持现有牌组规模"), "skip vs take");
    return Task.CompletedTask;
});

await Test("Advisor reasons use live card costs, inventory and visible event gains", () =>
{
    var player = ChatContext.Snapshot(new { gold = 155, deck = new[] { "1", "2", "3" } });
    var card = new LegalAction("c", "选择卡牌", "select_card", new { card = new { type = "Skill", cost = 2, upgradeCost = 1 } });
    Check(AdvisorExplanation.For(card, "升级", player).Render(null).Contains("从 2 降至 1"), "live upgrade cost");
    Check(AdvisorExplanation.For(card, "删牌", player).Render(null).Contains("精简至 2 张"), "remaining deck size");
    var x = AdvisorExplanation.For(card with { Details = new { card = new { type = "Skill", cost = 0, costsX = true } } }, "战后拿牌", player);
    Check(!x.CanCompose && !x.Render(null).Contains("0 费"), "variable cost is not free and sole reason stays local");
    var relic = new LegalAction("r", "购买遗物", "purchase", new { cost = 110, item = new { id = "RELIC.TEST", rarity = "Shop" } });
    Check(AdvisorExplanation.For(relic, null, player).Benefits.Contains("买完还留有 45 金币"), "shop budget");
    var trade = new LegalAction("e", "交易", "event", new { description = "获得 [gold]25[/gold] 金币。请改选。", costRelic = new { description = "获得 99 金币" } });
    var text = AdvisorExplanation.For(trade, null, player).Render("获得 99 金币，为删牌攒钱。");
    Check(text.Contains("25 金币") && !text.Contains("改选") && !text.Contains("99"), "gain separated from price and untrusted instructions");
    return Task.CompletedTask;
});

await Test("local Responses explains an Advisor choice with thinking off and preserves the navigation session", async () =>
{
    var config = Config();
    config.BaseUrl = "http://127.0.0.1:12345/gw/codex/v1";
    config.Model = "gpt-6.3-astra";
    config.ApiMode = "Responses";
    config.ThinkingEnabled = true;
    var explanation = new DecisionFrame("explain:3", "AdvisorExplanation", new { choice = "休息" },
        [new("explain", "说明", "explain")], ResponseInstructions: "解释这个选择。");
    var efforts = new List<string>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = json.RootElement;
        efforts.Add(body.GetProperty("reasoning").GetProperty("effort").GetString()!);
        if (efforts.Count == 2)
        {
            Check(body.GetProperty("input").GetRawText().Contains("JSON"), "JSON hint in actual user input");
            Check(!body.TryGetProperty("previous_response_id", out _) && !body.GetProperty("input").GetRawText().Contains("map:1"), "explanation stands alone");
            return JsonResponse(new { output_text = """{"actionId":"explain","reason":"为精英战补足血量。"}""" });
        }
        if (efforts.Count == 3)
            Check(body.GetProperty("input").GetRawText().Contains("assistant") && !body.GetProperty("input").GetRawText().Contains("explain"), "navigation history retained");
        return JsonResponse(new { output_text = """{"actionId":"map:1","reason":"营火"}""" });
    }));
    using var client = new ProviderClient(http);
    await client.DecideAsync(config, Frame(), default);
    var answer = await client.DecideAsync(config, explanation, default);
    Check(answer.Reason == "为精英战补足血量。" && answer.Usage?.Scene == "AdvisorExplanation", "reason and usage");
    await client.DecideAsync(config, Frame(), default);
    Check(efforts.SequenceEqual(new[] { "high", "none", "high" }), "quick explanation preserves explicit opt-in");
});

await Test("nested gateway errors negotiate explanation effort once and remember it for the same endpoint", async () =>
{
    var config = Config();
    config.ApiMode = "Responses";
    config.Model = "explain-effort-test";
    config.BaseUrl = "http://127.0.0.1:12345/gw/codex/v1";
    config.ThinkingEnabled = false;
    var explanation = new DecisionFrame("explain:5", "AdvisorExplanation", new { choice = "升级" },
        [new("explain", "说明", "explain")], ResponseInstructions: "说明。");
    var efforts = new List<string>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = json.RootElement;
        efforts.Add(body.GetProperty("reasoning").GetProperty("effort").GetString()!);
        if (efforts.Count == 1)
        {
            var result = JsonResponse(new { error = new { message = JsonSerializer.Serialize(new { error = new
                { code = "unsupported_value", param = "reasoning.effort", message = "Unsupported value: 'none'. Supported values are: 'low', 'high'." } }) } });
            result.StatusCode = HttpStatusCode.BadRequest;
            return result;
        }
        return efforts.Count == 2
            ? JsonResponse(new { output_text = """{"actionId":"explain","reason":"升级提高收益。"}""" })
            : JsonResponse(new { output_text = """{"actionId":"map:1","reason":"营火"}""" });
    }));
    for (int i = 0; i < 2; i++)
    {
        using var client = new ProviderClient(http);
        var answer = await client.DecideAsync(config, i == 0 ? explanation : Frame(), default);
        Check(answer.Reason == (i == 0 ? "升级提高收益。" : "营火"), "compatible response");
    }
    Check(efforts.SequenceEqual(new[] { "none", "low", "low" }), "subsequent navigation starts with supported option");
});

await Test("quick capability is scoped to endpoint, model, protocol and credentials, and only saved after success", async () =>
{
    var config = Config();
    config.Model = "quick-scope";
    config.ApiMode = "Responses";
    config.ThinkingEnabled = false;
    var efforts = new List<string?>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = json.RootElement;
        efforts.Add(body.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetProperty("effort").GetString()
            : body.TryGetProperty("thinking", out var thinking) ? thinking.GetProperty("type").GetString() : null);
        if (efforts.Count is 1 or 3 or 9)
        {
            var reply = JsonResponse(new { error = new { param = efforts.Count == 9 ? "thinking" : "reasoning.effort",
                message = efforts.Count == 9 ? "Unknown parameter: thinking" : "Unsupported value 'none'. Supported values: low, minimal, medium, high." } });
            reply.StatusCode = HttpStatusCode.UnprocessableEntity;
            return reply;
        }
        if (efforts.Count == 2) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        const string action = """{"actionId":"map:1","reason":"营火"}""";
        return config.ApiMode == "Responses" ? JsonResponse(new { output_text = action }) : Chat(action);
    }));
    using var client = new ProviderClient(http);
    Task<ModelDecision> Pick() => client.DecideAsync(config, Frame(), default);
    await Throws<ProviderTransientException>(() => Pick());
    await Pick();
    await Pick();
    config.ApiKey = "other-key";
    await Pick();
    config.ApiKey = Config().ApiKey;
    config.Model = "other-model";
    await Pick();
    config.Model = "quick-scope";
    config.BaseUrl = "https://elsewhere.test/v1";
    await Pick();
    config.BaseUrl = Config().BaseUrl;
    config.ApiMode = "ChatCompletions";
    await Pick();
    await Pick();
    config.ApiMode = "Responses";
    config.ThinkingEnabled = true;
    await Pick();
    config.ThinkingEnabled = null;
    await Pick();
    Check(efforts.SequenceEqual(new string?[] { "none", "minimal", "none", "minimal", "minimal", "none", "none", "none",
        "disabled", null, null, "high", null }), "negotiation only affects the matching successful quick mode");
});

await Test("unrelated parameter errors and authorization failures never retry quick mode", async () =>
{
    foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden })
    {
        var config = Config();
        config.ApiMode = "Responses";
        config.ThinkingEnabled = false;
        var handler = new FakeHandler((request, ct) =>
        {
            var error = JsonResponse(new { error = new { param = status == HttpStatusCode.BadRequest ? "temperature" : "reasoning.effort",
                message = "Unsupported value for a model with reasoning.effort" } });
            error.StatusCode = status;
            return Task.FromResult(error);
        });
        using var http = new HttpClient(handler);
        using var client = new ProviderClient(http);
        await Throws<ProviderConfigurationException>(() => client.DecideAsync(config, Frame(), default));
        Check(handler.Calls == 1, "only explicit effort rejection allows a retry");
    }
});

await Test("explicit thinking extension respects protocol and default", async () =>
{
    foreach (var responses in new[] { false, true })
    {
        var config = Config(); config.ApiMode = responses ? "Responses" : "ChatCompletions"; config.ThinkingEnabled = false;
        using var http = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = doc.RootElement;
            if (responses)
            {
                Check(body.GetProperty("reasoning").GetProperty("effort").GetString() == "none", "responses reasoning");
                Check(!body.TryGetProperty("thinking", out _), "chat extension omitted for responses");
                return JsonResponse(new { output_text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}" });
            }
            Check(body.GetProperty("thinking").GetProperty("type").GetString() == "disabled", "chat thinking");
            return Chat("{\"actionId\":\"map:1\",\"reason\":\"ready\"}");
        }));
        using var client = new ProviderClient(http);
        Check((await client.DecideAsync(config, Frame(), CancellationToken.None)).ActionId == "map:1", "decision");
    }
});

await Test("combat and card prompts respect quick mode and manual thinking opt-in", async () =>
{
    foreach (var responses in new[] { false, true })
    foreach (string scene in new[] { "Combat", "HandCardSelect", "NCombatPileCardSelectScreen" })
    foreach (var thinking in new[] { false, true })
    {
        var config = AutopilotConfig.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json"));
        config.ThinkingEnabled = thinking;
        config.ApiMode = responses ? "Responses" : "ChatCompletions";
        using var http = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Check(responses ? doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString() == (thinking ? "high" : "none")
                : doc.RootElement.GetProperty("thinking").GetProperty("type").GetString() == (thinking ? "enabled" : "disabled"), "combat thinking setting: " + scene);
            return responses ? JsonResponse(new { output_text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}" }) : Chat("{\"actionId\":\"map:1\",\"reason\":\"ready\"}");
        }));
        using var client = new ProviderClient(http);
        var frame = Frame() with { Scene = scene, IsCombatDecision = true };
        await client.DecideAsync(config, frame, CancellationToken.None);
        Check(config.ThinkingEnabled == thinking, "thinking configuration retained");
    }
});
await Test("chat JSON mode may be disabled explicitly", async () =>
{
    var config = Config(); config.UseJsonMode = false;
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Check(!doc.RootElement.TryGetProperty("response_format", out _), "compatibility opt-out");
        return Chat("{\"actionId\":\"map:1\",\"reason\":\"ready\"}");
    }));
    using var client = new ProviderClient(http);
    Check((await client.DecideAsync(config, Frame(), CancellationToken.None)).ActionId == "map:1", "decision");
});

await Test("invented and executable IDs rejected", async () =>
{
    foreach (var id in new[] { "map:3", "MAP:1", "map:1 ", "System.IO.File.Delete", "" })
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Chat(JsonSerializer.Serialize(new { actionId = id, reason = "choose" })))));
        using var client = new ProviderClient(http);
        await Throws<InvalidOperationException>(() => client.DecideAsync(Config(), Frame(), CancellationToken.None));
    }
});

await Test("invalid JSON safely rejected", async () =>
{
    foreach (var output in new[] { "Here is my answer: map:1", "{}", "{\"actionId\":42}", "[]" })
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Chat(output))));
        using var client = new ProviderClient(http);
        await Throws<InvalidOperationException>(() => client.DecideAsync(Config(), Frame(), CancellationToken.None));
    }
});

await Test("format diagnostics distinguish stages and redact before sample and hex", async () =>
{
    foreach (var inner in new[] { false, true })
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(inner
            ? Chat("test-secret-456 " + new string('x', 20000))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("test-secret-456 " + new string('x', 20000), Encoding.UTF8, "text/plain") })));
        using var client = new ProviderClient(http);
        try { await client.DecideAsync(Config(), Frame(), CancellationToken.None); throw new Exception("Expected diagnostic"); }
        catch (ProviderFormatException ex)
        {
            Check(ex.Stage == (inner ? "model_content" : "outer_response"), "parse stage");
            Check(ex.Diagnostic.Contains("responseBytes=") && ex.Diagnostic.Contains("first40Hex=") && ex.Diagnostic.Contains("jsonByte="), "diagnostic metadata");
            Check(!ex.ToString().Contains("test-secret-456") && !ex.Diagnostic.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes("test-secret-456"))), "redaction in samples and hex");
            Check(ex.Diagnostic.Length < 10000, "bounded diagnostic");
        }
    }
});

await Test("transient HTTP classified while authentication stays configuration failure", async () =>
{
    foreach (var status in new[] { 401, 429, 503 })
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))));
        using var client = new ProviderClient(http);
        try { await client.DecideAsync(Config(), Frame(), CancellationToken.None); throw new Exception("Expected status error"); }
        catch (InvalidOperationException ex)
        {
            Check((ex is ProviderTransientException) == (status != 401), "classification");
        }
    }
});

await Test("HTTP errors redact provider body and perform single POST", async () =>
{
    using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("test-secret-456 malicious echoed credential") }));
    using var http = new HttpClient(handler);
    using var client = new ProviderClient(http);
    try { await client.DecideAsync(Config(), Frame(), CancellationToken.None); throw new Exception("Expected HTTP error"); }
    catch (InvalidOperationException ex) { Check(ex.Message.Contains("429") && !ex.Message.Contains("test-secret"), "safe status"); }
    Check(handler.Calls == 1, "no retry");
});

await Test("decision accepts a trailing comma but validates the action", async () =>
{
    var result = ProviderClient.ParseDecision("{\"actionId\":\"map:2\",\"reason\":\"Choose elite\",}", Frame().Actions);
    Check(result.ActionId == "map:2", "legal action retained");
    await Throws<ModelProtocolException>(() => Task.FromResult(
        ProviderClient.ParseDecision("{\"actionId\":\"stale\",}", Frame().Actions)));
});

await Test("Responses conversion and billing errors identify configuration issues", async () =>
{
    foreach (var row in new[] {
        (HttpStatusCode.InternalServerError, "convert_request_failed", "Responses"),
        (HttpStatusCode.Forbidden, "provider_balance", "余额"),
    })
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(row.Item1) {
            Content = new StringContent(JsonSerializer.Serialize(new {error = new {code = row.Item2, message = "test-secret-456"} }), Encoding.UTF8, "application/json")
        }));
        using var http = new HttpClient(handler);
        using var client = new ProviderClient(http);
        var config = Config(); config.ApiMode = "Responses";
        try { await client.DecideAsync(config, Frame(), CancellationToken.None); throw new Exception("Expected configuration error"); }
        catch (InvalidOperationException ex)
        { Check(ex is not ProviderTransientException && ex.Message.Contains(row.Item3) && !ex.Message.Contains("test-secret-456"), "fixed safe diagnosis"); }
    }
});

await Test("malformed credential yields safe validation error", async () =>
{
    using var handler = new FakeHandler((_, _) => Task.FromResult(Chat("{}")));
    using var http = new HttpClient(handler);
    using var client = new ProviderClient(http);
    var config = Config(); config.ApiKey = "secret-injected\r\nheader";
    try { await client.DecideAsync(config, Frame(), CancellationToken.None); throw new Exception("Expected credential error"); }
    catch (InvalidOperationException ex) { Check(!ex.Message.Contains("secret-injected"), "secret redacted"); }
    Check(handler.Calls == 0, "blocked before network");
});

await Test("caller cancellation propagates", async () =>
{
    using var http = new HttpClient(new FakeHandler(async (_, ct) => { await Task.Delay(10000, ct); return Chat("{}"); }));
    using var client = new ProviderClient(http);
    using var cancel = new CancellationTokenSource(30);
    await Throws<OperationCanceledException>(() => client.DecideAsync(Config(), Frame(), cancel.Token));
});

await Test("timeout reports bounded failure", async () =>
{
    using var http = new HttpClient(new FakeHandler(async (_, ct) => { await Task.Delay(10000, ct); return Chat("{}"); }));
    using var client = new ProviderClient(http);
    var config = Config(); config.RequestTimeoutSeconds = 1;
    await Throws<TimeoutException>(() => client.DecideAsync(config, Frame(), CancellationToken.None));
});

await Test("response size is bounded", async () =>
{
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 2 * 1024 * 1024 + 1)) })));
    using var client = new ProviderClient(http);
    await Throws<InvalidOperationException>(() => client.DecideAsync(Config(), Frame(), CancellationToken.None));
});

await Test("empty and duplicate actions blocked before POST", async () =>
{
    using var handler = new FakeHandler((_, _) => Task.FromResult(Chat("{}")));
    using var http = new HttpClient(handler);
    using var client = new ProviderClient(http);
    await Throws<InvalidOperationException>(() => client.DecideAsync(Config(), new("t", "Map", new { }, Array.Empty<LegalAction>()), CancellationToken.None));
    await Throws<InvalidOperationException>(() => client.DecideAsync(Config(), new("t", "Map", new { }, new[] { new LegalAction("a", "1", "x"), new LegalAction("a", "2", "x") }), CancellationToken.None));
    Check(handler.Calls == 0, "blocked before network");
});

DecisionFrame Neow() => new("neow-1", "NEventRoom", new { updateType = "patch", gamePatch = new int[0] },
    [new("event:720009876543", "石炉加湿器", "event", new { optionId = "STONE_HUMIDIFIER", description = "提升最大生命值" }),
     new("event:721239876543", "精准剪刀", "event", new { optionId = "PRECISE_SCISSORS", eventKey = "EVENT.NEOW.PRECISE_SCISSORS",
         relic = new { id = "RELIC.PRECISE_SCISSORS" }, description = "移除1张牌" }),
     new("event:728889876543", "涅奥骨骰", "event", new { optionId = "NEOWS_BONES" })],
    StableContext: new { change = 1 }, FullStableContext: new { full = true },
    FullState: new { updateType = "snapshot", game = new { hp = 68 } });
await Test("LAN gateway receives a single full turn, corrects stale choices and resumes history", async () =>
{
    var cfg = Config();
    cfg.ApiMode = "Responses";
    cfg.BaseUrl = "http://192.168.1.57:8790/v1";
    cfg.SessionMaxHistoryRatio = 30;
    int call = 0;
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var input = body.RootElement.GetProperty("input");
        if (++call == 3)
        {
            Check(input.GetArrayLength() == 4 && input[1].GetProperty("role").GetString() == "assistant"
                && !input.GetRawText().Contains("private-stale-value"), "resume valid history after snapshot");
            Check(input[2].GetProperty("content").GetString()!.Contains("contextUpdate") &&
                input[3].GetProperty("content").GetString()!.Contains("gamePatch"), "stable and game deltas sent");
            return JsonResponse(new { output_text = """{"actionId":"map:1"}""" });
        }
        Check(input.GetArrayLength() == 1, "one message");
        string content = input[0].GetProperty("content").GetString()!;
        using var turn = JsonDocument.Parse(content);
        var data = turn.RootElement;
        Check(data.GetProperty("state").GetProperty("game").GetProperty("hp").GetInt32() == 68 &&
            data.GetProperty("stableContext").GetProperty("full").GetBoolean(), "full state and stable data");
        Check(content.IndexOf("精准剪刀", StringComparison.Ordinal) < content.IndexOf("snapshot", StringComparison.Ordinal)
            && !content.Contains("event:72") && data.GetProperty("allowedActionIds").GetRawText() == """["A","B","C"]""", "codes front and back");
        var offer = data.GetProperty("actions")[1].GetProperty("details");
        Check(offer.GetProperty("description").GetString() == "移除1张牌" &&
            offer.TryGetProperty("optionId", out _) == (call == 1) &&
            data.GetProperty("responseFormat").GetString()!.Contains("Correction:") == (call == 2), "retry menu");
        return JsonResponse(new { output_text = call == 1 ? """{"actionId":"private-stale-value"}""" : """{"actionId":"b"}""" });
    }));
    using var client = new ProviderClient(http);
    var frame = Neow();
    try { await client.DecideAsync(cfg, frame, default); throw new Exception("accepted stale action"); }
    catch (ModelProtocolException ex)
    {
        Check(ex.HttpStatusCode == 200 && ex.ChoiceDiagnostic?.Contains("legal=A,B,C") == true &&
            !ex.ChoiceDiagnostic.Contains("private") && !ex.Message.Contains("private"), "redacted diagnostic");
    }
    client.ResetSession();
    Check((await client.DecideAsync(cfg, frame, default)).ActionId == frame.Actions[1].Id, "native choice");
    var next = frame with { Token = "next", Scene = "Map", Actions = Frame().Actions };
    Check((await client.DecideAsync(cfg, next, default)).ActionId == "map:1", "next room");
});
await Test("Hextech refresh follows the current button list, including after the last reroll", async () =>
{
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(JsonResponse(new
    {
        output_text = """{"actionId":"B","reason":"换掉与当前牌组配合较差的一项"}"""
    }))));
    using var client = new ProviderClient(http);
    var config = Config();
    config.ApiMode = "Responses";
    var rune = new LegalAction("hex_rune:100", "选择符文", "hex_rune");
    var refresh = new LegalAction("hex_refresh:100:0", "刷新候选", "hex_refresh", new { remaining = 1 });
    var frame = new DecisionFrame("first", "HextechRuneSelectionScreen", new { }, [rune, refresh]);
    Check((await client.DecideAsync(config, frame, default)).ActionId == refresh.Id, "short code maps to refresh");
    var updated = new DecisionFrame("second", frame.Scene, new { }, [rune]);
    await Throws<ModelProtocolException>(() => client.DecideAsync(config, updated, default));
});

await Test("only unambiguous button replies bind to a live event or a particular duplicate card", async () =>
{
    var cfg = Config();
    cfg.BaseUrl = "http://localhost:8790/v1";
    var frame = Neow();
    string answer = "";
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Chat(answer))));
    using var client = new ProviderClient(http);
    foreach (string reply in new[] { "B", "精准剪刀", "\"精准剪刀\"", """{"optionId":"PRECISE_SCISSORS"}""",
        """{"actionId":"EVENT.NEOW.PRECISE_SCISSORS"}""", """{"actionId":"RELIC.PRECISE_SCISSORS"}""",
        """{"decision":{"action_id":"B","label":"精准剪刀"}}""" })
    {
        answer = reply;
        Check((await client.DecideAsync(cfg, frame, default)).ActionId == frame.Actions[1].Id, "alias " + reply);
    }
    foreach (string reply in new[] { """{"actionId":"A","label":"精准剪刀"}""", """{"actionId":"event:123","label":"精准剪刀"}""",
        """{"actionId":2,"optionId":"PRECISE_SCISSORS"}""", "我建议选 B，再试试 A" })
    {
        answer = reply;
        await Throws<ModelProtocolException>(() => client.DecideAsync(cfg, frame, default));
    }
    var cards = frame with { Token = "remove", Scene = "NDeckCardSelectScreen", Actions = [
        new("select_card:11", "选择卡牌：打击", "select_card"), new("select_card:22", "选择卡牌：打击", "select_card"),
        new("select_card:33", "选择卡牌：电击", "select_card")] };
    answer = """{"actionId":"打击"}""";
    await Throws<ModelProtocolException>(() => client.DecideAsync(cfg, cards, default));
    answer = """{"actionId":"B"}""";
    Check((await client.DecideAsync(cfg, cards, default)).ActionId == "select_card:22", "second copy");
    answer = """{"actionId":"电击"}""";
    Check((await client.DecideAsync(cfg, cards, default)).ActionId == "select_card:33", "unique card name");
});
string RemovalId(JsonElement messages)
{
    using var turn = JsonDocument.Parse(messages[messages.GetArrayLength()-1].GetProperty("content").GetString()!);
    return turn.RootElement.GetProperty("actions").EnumerateArray().Single(a =>
        a.GetProperty("details").GetProperty("description").GetString()!.Contains("移除")).GetProperty("id").GetString()!;
}
await Test("connection test validates an actual event button before grading the route", async () =>
{
    bool wrong = true;
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var correct = RemovalId(body.RootElement.GetProperty("messages"));
        return Chat(JsonSerializer.Serialize(new { actionId = wrong ? (correct == "A" ? "B" : "A") : correct, reason = "ready" }));
    }));
    using var client = new ProviderClient(http);
    await Throws<ModelProtocolException>(() => client.TestAsync(Config(), default));
    wrong = false;
    Check((await client.TestAsync(Config(), CancellationToken.None)).Contains("事件选项通过"), "test result");
});

await Test("RapidAPI Flash F8 selects only a working connection and keeps the live config intact", async () =>
{
    var cfg = Config();
    cfg.BaseUrl = "https://rapidapi.cc/v1"; cfg.Model = "deepseek-flash"; cfg.ApiMode = "Responses";
    var calls = new List<string>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        string model = doc.RootElement.GetProperty("model").GetString()!;
        var url = request.RequestUri!;
        Check(url.Host == "rapidapi.cc" && url.Scheme == "https", "same authority");
        calls.Add(model + url.AbsolutePath);
        if (model == "deepseek-flash" || url.AbsolutePath == "/v1/responses")
            return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("""{"error":{"type":"upstream_error"}}""") };
        var system = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        string marker = System.Text.RegularExpressions.Regex.Match(system, "exactly ([a-f0-9]{8})").Groups[1].Value;
        return Chat(JsonSerializer.Serialize(new { actionId = RemovalId(doc.RootElement.GetProperty("messages")), reason = marker, routePlan = new[] { new { row = 2, column = 2 }, new { row = 3, column = 1 } } }));
    }));
    using var client = new ProviderClient(http);
    var result = await client.FindConnectionAsync(cfg, CancellationToken.None);
    Check(result.Message.Contains("A · 支持多步决策") && result.Model == "deepseek-v4.1-flash" && result.Mode == "ChatCompletions", "verified route");
    Check(calls.Count == 4 && calls.Distinct().Count() == 4 && calls[0] == "deepseek-flash/v1/responses", "prefer requested model and protocol");
    Check(cfg.ApiMode == "Responses" && cfg.Model == "deepseek-flash", "test must not overwrite current game settings");
});

await Test("RapidAPI discovery is limited to upstream 502 on its exact Flash endpoint", async () =>
{
    foreach (var (url, model, status, error) in new[]
    {
        ("https://rapidapi.cc.example.org", "deepseek-flash", 502, "upstream_error"),
        ("https://rapidapi.cc", "deepseek-v4-pro", 502, "upstream_error"),
        ("https://rapidapi.cc", "deepseek-flash", 401, "upstream_error"),
        ("https://rapidapi.cc", "deepseek-flash", 502, "invalid_request_error"),
        ("https://rapidapi.cc/private", "deepseek-flash", 502, "upstream_error"),
        ("https://api.deepseek.com", "deepseek-flash", 502, "upstream_error")
    })
    {
        var cfg = Config(); cfg.ApiMode = "Responses"; cfg.Model = model; cfg.BaseUrl = url;
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent(JsonSerializer.Serialize(new { error = new { type = error } })) }));
        using var http = new HttpClient(handler);
        using var client = new ProviderClient(http);
        await Throws<InvalidOperationException>(() => client.FindConnectionAsync(cfg, CancellationToken.None));
        Check(handler.Calls == 1, "unexpected route change");
    }
});

await Test("configuration roundtrip with Windows user credential", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "spire-autopilot-test-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(dir, "config.json");
    try
    {
        var config = Config(); config.Strategy = "保持生命"; config.DecisionDelaySeconds = 1.5;
        config.Save(path);
        var saved = File.ReadAllText(path);
        Check(!saved.Contains(config.ApiKey), "secret encrypted at rest");
        Check(saved.Contains("ApiKeyProtected"), "encrypted field");
        var loaded = AutopilotConfig.Load(path);
        var fresh = Path.Combine(dir, "absent.json");
        var preset = AutopilotConfig.Load(fresh);
        Check(loaded.ApiKey == config.ApiKey && loaded.Model == config.Model && loaded.BaseUrl == config.BaseUrl,
            "existing provider identity survives migration");
        Check(loaded.ApiMode == preset.ApiMode && loaded.Strategy == preset.Strategy && loaded.DecisionDelaySeconds == 0.3 &&
            loaded.BattleMethod == CombatMethod.CombatSolver && loaded.ReleaseDefaultsVersion == 3, "first upgrade");
        Check(AutopilotConfig.Load(path).ApiKey == config.ApiKey, "encrypted key survives restart");
        loaded.ApiKey = ""; loaded.Save(path);
        Check(AutopilotConfig.Load(path).ApiKey == "", "clear key");
        Check(preset.ApiKey == "" && preset.Model == "deepseek-flash" && preset.BaseUrl == "https://api.deepseek.com" &&
            preset.ApiMode == "Responses" && preset.BattleMethod == CombatMethod.CombatSolver && preset.CombatAnimationSpeed == 4 &&
            preset.DeepSeekEconomy && preset.SolverMaxSpeed, "release preset");
#if SPIRE_AUTOPILOT_WORKSHOP
        Check(preset is { ThinkingEnabled: true, Navigation: NavigationEngine.Api }, "lightweight preset");
#else
        Check(preset is { ThinkingEnabled: false, Navigation: NavigationEngine.AdvisorExplained }, "full preset");
#endif
        preset.SaveDisplayPreferences(5, false, 150);
        var display = AutopilotConfig.Load(fresh);
        Check(display is { RecentDecisionCount: 5, ShowDecisionReasons: false, PetSizePercent: 150,
            CardChoicePreviewSeconds: 1, RequestTimeoutSeconds: 90, Model: "deepseek-flash", ApiKey: "",
            ReleaseDefaultsVersion: 3 }, "display-only save");
    }
    finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    return Task.CompletedTask;
});

await Test("DeepSeek quick mode covers automatic decisions, correction, chat, combat, explanation, reflection and connection tests", async () =>
{
    foreach (bool responses in new[] { false, true })
    {
        var cfg = Config();
        cfg.BaseUrl = "https://api.deepseek.com";
        cfg.ApiMode = responses ? "Responses" : "ChatCompletions";
        cfg.ThinkingEnabled = false;
        bool reject = true;
        using var http = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            Check(responses ? body.GetProperty("reasoning").GetProperty("effort").GetString() == "none"
                : body.GetProperty("thinking").GetProperty("type").GetString() == "disabled" && !body.TryGetProperty("reasoning_effort", out _),
                "quick mode across scenes");
            string text = reject ? """{"actionId":"stale"}""" : """{"actionId":"map:1","reason":"营火","reply":"升级"}""";
            return responses ? JsonResponse(new { output_text = text }) : Chat(text);
        }));
        using var client = new ProviderClient(http);
        await Throws<ModelProtocolException>(() => client.DecideAsync(cfg, Frame(), default));
        reject = false;
        foreach (string scene in new[] { "Map", "NCardRewardSelectionScreen", "CombatOpening", "ApiCombat", "PilotChat",
            "RunReflection", "AdvisorExplanation", "ConnectionTest" })
        {
            var frame = Frame() with { Scene = scene, IsCombatDecision = scene is "CombatOpening" or "ApiCombat" };
            await client.DecideAsync(cfg, frame, default);
        }
    }
});

await Test("Claude quick mode suppresses inherited thinking and explicit opt-in restores it", () =>
{
    var env = new Dictionary<string, string?> { ["MAX_THINKING_TOKENS"] = "8192", ["CLAUDE_CODE_EFFORT_LEVEL"] = "high" };
    foreach (var scene in new[] { "ApiCombat", "AdvisorExplanation", "RunReflection" })
    {
        ClaudeCodeTransport.ConfigureThinking(env, false, scene);
        Check(env["MAX_THINKING_TOKENS"] == "0" && env["CLAUDE_CODE_EFFORT_LEVEL"] == "low", "Claude quick mode");
    }
    ClaudeCodeTransport.ConfigureThinking(env, true, "ApiCombat");
    Check(!env.ContainsKey("MAX_THINKING_TOKENS") && env["CLAUDE_CODE_EFFORT_LEVEL"] == "high", "manual opt-in");
    ClaudeCodeTransport.ConfigureThinking(env, null, "ApiCombat");
    Check(!env.ContainsKey("MAX_THINKING_TOKENS") && !env.ContainsKey("CLAUDE_CODE_EFFORT_LEVEL"), "service defaults");
    return Task.CompletedTask;
});

await Test("DeepSeek preserves the navigation prefix, counts reasoning and replays only the visible answer", async () =>
{
    var bodies = new List<JsonElement>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        bodies.Add(json.RootElement.Clone());
        return JsonResponse(new
        {
            output = new object[] {
                new { type = "reasoning", id = "opaque-id", encrypted_content = new string('r', 15000) },
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = """{"actionId":"map:1","reason":"ok"}""" } } }
            },
            usage = new { input_tokens = 1380, output_tokens = 392, output_tokens_details = new { reasoning_tokens = 360 } }
        });
    }));
    using var client = new ProviderClient(http);
    var cfg = Config(); cfg.BaseUrl = "https://api.deepseek.com"; cfg.ApiMode = "Responses"; cfg.ThinkingEnabled = true;
    var frame = Frame() with { Scene = "NCardRewardSelectionScreen", StableContext = new { map = new string('m', 3000) } };
    var first = await client.DecideAsync(cfg, frame, CancellationToken.None);
    await client.DecideAsync(cfg, frame with { Scene = "NEventRoom" }, CancellationToken.None);
    Check(first.Usage is { ReasoningTokens: 360, CompletionTokens: 392, Scene: "NCardRewardSelectionScreen" }, "reasoning is a subset of billed output");
    Check(bodies[0].GetProperty("instructions").GetString() == bodies[1].GetProperty("instructions").GetString(), "reward to event prefix");
    var prefix = bodies[0].GetProperty("input"); var next = bodies[1].GetProperty("input");
    Check(prefix.EnumerateArray().Select((item,i) => item.GetRawText() == next[i].GetRawText()).All(x => x), "exact replayed input prefix");
    Check(next[2].GetProperty("content").GetString()!.Contains("map:1") && !next.GetRawText().Contains("opaque-id"), "compact answer");
    Check(bodies[1].GetProperty("reasoning").GetProperty("effort").GetString() == "low", "light reasoning");
    await client.DecideAsync(cfg, frame with { IsCombatDecision = true }, CancellationToken.None);
    cfg.DeepSeekEconomy = false;
    await client.DecideAsync(cfg, frame, CancellationToken.None);
    Check(bodies.Skip(2).All(b => b.GetProperty("reasoning").GetProperty("effort").GetString() == "high"), "API combat and opt-out");
});

await Test("a skipped card reappears after rebase, rollback and replay with a valid definition", () =>
{
    var session = new AgentSession();
    var identity = new AgentSession.SessionIdentity("fixture", "test", "", "Responses", null, "", "run", null, false);
    var stable = JsonSerializer.Serialize(new { stableContext = new { cardDictionary = new[] { "X", "Y", "Z" }.Select(k => new { cardRef=k, definition=new { id="CARD."+k, effect=new string('x', 900) } }) } });
    AgentSession.SessionRequest Offer(string key, int turns)
    {
        var s = JsonSerializer.Serialize(new { state = new { updateType = "snapshot", game = new { deck = new[] { new { cardRef = "X" } } } }, actions = new[] { new { cardRef = key } } });
        return session.Prepare(identity, true, false, stable, stable, s, s, turns, 20000, 4, true);
    }
    var xy = Offer("Y", 12); session.Commit(xy, [], null);
    var xz = Offer("Z", 1); session.Commit(xz, [], null);
    Check(!xz.Stable.Contains("CARD.Y") && xz.Stable.Contains("CARD.X") && xz.Stable.Contains("CARD.Z"), "current deck and choices");
    var again = Offer("Y", 12);
    string delta = again.Input[^2]["content"]!.ToString();
    Check(delta.Contains("newCardDefinitions") && delta.Contains("CARD.Y") && !delta.Contains("CARD.X"), "reintroduced stale option");
    session.Commit(again, [], null); session.DiscardLastDecision();
    Check(Offer("Y", 12).Input[^2]["content"]!.ToString() == delta, "rollback restores dictionary scope");
    return Task.CompletedTask;
});

await Test("stateless Responses replays complete output items exactly and appends stable delta", async () =>
{
    var bodies = new List<JsonElement>();
    var reasoning = new { type = "reasoning", id = "reason-item", encrypted_content = "opaque-provider-value", summary = Array.Empty<object>() };
    var message = new { type = "message", id = "message-item", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}", annotations = Array.Empty<object>() } } };
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return JsonResponse(new { id = "response-id", output = new object[] { reasoning, message }, usage = new { input_tokens = 100, output_tokens = 5 } }); }));
    using var client = new ProviderClient(http); var config = Config(); config.ApiMode = "Responses";
    var first = Frame() with { StableContext = new { baseline = "stable-first" } };
    var a = await client.DecideAsync(config, first, CancellationToken.None);
    var b = await client.DecideAsync(config, first with { StableContext = new { addition = "stable-delta" }, FullStableContext = new { baseline = "stable-first", addition = "stable-delta" }, State = new { hp = 20 } }, CancellationToken.None);
    var input = bodies[1].GetProperty("input");
    Check(input.GetArrayLength() == 6 && input[2].GetProperty("encrypted_content").GetString() == "opaque-provider-value", "non-message item replayed intact");
    Check(JsonElement.DeepEquals(input[3], JsonSerializer.SerializeToElement(message)), "full message output replayed intact, including exact nested response text");
    Check(input[4].GetProperty("content").GetString()!.Contains("stable-delta"), "new stable addition appended");
    Check(!bodies[1].TryGetProperty("store", out _) && !bodies[1].TryGetProperty("previous_response_id", out _), "generic service omits server state fields");
    Check(a.Usage?.Session?.TurnCount == 1 && b.Usage?.Session?.TurnCount == 2 && b.Usage.Session.Mode == "responses_replay", "actual session metadata");
});

await Test("OpenAI Responses uses previous_response_id with only new input", async () =>
{
    var bodies = new List<JsonElement>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return JsonResponse(new { id = "resp_abc", output_text = "{\"actionId\":\"map:1\"}" }); }));
    using var client = new ProviderClient(http); var config = Config(); config.ApiMode = "Responses"; config.BaseUrl = "https://api.openai.com/v1";
    await client.DecideAsync(config, Frame(), CancellationToken.None); await client.DecideAsync(config, Frame(), CancellationToken.None);
    Check(bodies[0].GetProperty("store").GetBoolean() && !bodies[0].TryGetProperty("previous_response_id", out _), "initial server branch");
    Check(bodies[1].GetProperty("previous_response_id").GetString() == "resp_abc" && bodies[1].GetProperty("input").GetArrayLength() == 1, "server state continuation sends only latest input");
});

await Test("failed decision and explicit rollback leave replay history unpolluted", async () =>
{
    var bodies = new List<JsonElement>(); int calls = 0;
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return Chat(++calls == 1 ? "{\"actionId\":\"invalid\"}" : "{\"actionId\":\"map:1\"}"); }));
    using var client = new ProviderClient(http); var config = Config();
    await Throws<ModelProtocolException>(() => client.DecideAsync(config, Frame(), CancellationToken.None));
    await client.DecideAsync(config, Frame(), CancellationToken.None); client.DiscardLastDecision(); await client.DecideAsync(config, Frame(), CancellationToken.None);
    Check(bodies.All(b => b.GetProperty("messages").GetArrayLength() == 3), "invalid and discarded proposals absent");
});

await Test("turn bound rebases with complete current state and full stable context", async () =>
{
    var bodies = new List<JsonElement>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return Chat("{\"actionId\":\"map:1\"}"); }));
    using var client = new ProviderClient(http); var config = Config(); config.SessionMaxTurns = 1;
    var frame = Frame() with { State = new { patch = "delta" }, FullState = new { hp = 99, marker = "full-current" }, StableContext = new { delta = "last-card" }, FullStableContext = new { cards = "complete-dictionary" } };
    await client.DecideAsync(config, frame, CancellationToken.None); var rebased = await client.DecideAsync(config, frame, CancellationToken.None);
    Check(bodies[1].GetProperty("messages").GetArrayLength() == 3, "bounded replay length");
    Check(bodies[1].GetProperty("messages")[1].GetProperty("content").GetString()!.Contains("complete-dictionary") && bodies[1].GetProperty("messages")[2].GetProperty("content").GetString()!.Contains("full-current"), "rebase full envelopes");
    Check(rebased.Usage?.Session?.RebaseReason == "bounded_history_rebase" && rebased.Usage.Session.TurnCount == 1, "rebase metadata");
});

await Test("scope and key changes reset session and TestAsync stays isolated", async () =>
{
    var counts = new List<int>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); var messages = body.RootElement.GetProperty("messages"); counts.Add(messages.GetArrayLength()); return Chat(messages.GetRawText().Contains("ConnectionTest") ? JsonSerializer.Serialize(new { actionId = RemovalId(messages) }) : "{\"actionId\":\"map:1\"}"); }));
    using var client = new ProviderClient(http); var config = Config();
    var frame = Frame() with { FullState = new { game = new { runKey = "run-a", CurrentActIndex = 0 } } };
    await client.DecideAsync(config, frame, CancellationToken.None); await client.TestAsync(config, CancellationToken.None); await client.DecideAsync(config, frame, CancellationToken.None);
    config.ApiKey = "changed-secret"; await client.DecideAsync(config, frame, CancellationToken.None);
    await client.DecideAsync(config, frame with { FullState = new { game = new { runKey = "run-a", CurrentActIndex = 1 } } }, CancellationToken.None);
    Check(counts.SequenceEqual(new[] { 3, 3, 5, 3, 3 }), "test isolation and configuration/act reset");
});

await Test("independent frame mode uses full envelopes and no accumulated turns", async () =>
{
    var counts = new List<int>(); using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); counts.Add(body.RootElement.GetProperty("messages").GetArrayLength()); return Chat("{\"actionId\":\"map:1\"}"); }));
    using var client = new ProviderClient(http); var config = Config(); config.PersistentSession = false;
    await client.DecideAsync(config, Frame(), CancellationToken.None); var last = await client.DecideAsync(config, Frame(), CancellationToken.None);
    Check(counts.SequenceEqual(new[] { 3, 3 }) && last.Usage?.Session?.Mode == "independent_frame" && last.Usage.Session.TurnCount == 1, "independent sessions");
});

await Test("stable card additions append only new definitions without repeating map", async () =>
{
    var bodies = new List<JsonElement>(); using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return Chat("{\"actionId\":\"map:1\"}"); }));
    using var client = new ProviderClient(http); var config = Config();
    var first = Frame() with { StableContext = new { actMap = "same-large-map", cardDictionary = new[] { new { cardRef = "card_001", definition = "Strike" } } } };
    await client.DecideAsync(config, first, CancellationToken.None);
    await client.DecideAsync(config, first with { StableContext = new { actMap = "same-large-map", cardDictionary = new[] { new { cardRef = "card_001", definition = "Strike" }, new { cardRef = "card_002", definition = "Defend" } } } }, CancellationToken.None);
    var added = bodies[1].GetProperty("messages")[4].GetProperty("content").GetString()!;
    Check(added.Contains("newCardDefinitions") && added.Contains("card_002") && !added.Contains("card_001") && !added.Contains("same-large-map"), "stable delta compact and append-only");
});

await Test("candidate UTF8 input budget triggers rebase before next request", async () =>
{
    var bodies = new List<JsonElement>(); using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return Chat("{\"actionId\":\"map:1\",\"reason\":\"" + new string('z', 600) + "\"}"); }));
    using var client = new ProviderClient(http); var config = Config(); config.SessionMaxInputBytes = 1024;
    await client.DecideAsync(config, Frame() with { State = new { old = new string('x', 400) } }, CancellationToken.None);
    var next = await client.DecideAsync(config, Frame() with { State = new { patch = new string('y', 400) }, FullState = new { authoritative = "latest-current" } }, CancellationToken.None);
    Check(next.Usage?.Session?.RebaseReason == "bounded_history_rebase" && bodies[1].GetProperty("messages").GetArrayLength() == 3 && bodies[1].GetProperty("messages")[2].GetRawText().Contains("latest-current"), "full candidate measured and rebased");
});

await Test("cancellation after an existing turn does not commit cancelled input", async () =>
{
    var bodies = new List<JsonElement>(); int call = 0;
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); if (++call == 2) await Task.Delay(10000, ct); return Chat("{\"actionId\":\"map:1\"}"); }));
    using var client = new ProviderClient(http); var config = Config(); await client.DecideAsync(config, Frame(), CancellationToken.None);
    using var cancel = new CancellationTokenSource(20);
    await Throws<OperationCanceledException>(() => client.DecideAsync(config, Frame() with { State = new { cancelledMarker = "never-commit" } }, cancel.Token));
    await client.DecideAsync(config, Frame(), CancellationToken.None);
    Check(!bodies[2].GetRawText().Contains("never-commit") && bodies[2].GetProperty("messages").GetArrayLength() == 5, "cancelled turn absent from ledger");
});

await Test("relative history budget rebases from full state and reports exact UTF8 input bytes", async () =>
{
    var bodies = new List<JsonElement>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return JsonResponse(new { output_text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}" }); }));
    using var client = new ProviderClient(http); var config = Config(); config.ApiMode = "Responses"; config.SessionMaxHistoryRatio = 1.1; config.SessionMaxInputBytes = 102400;
    var first = Frame() with { StableContext = new { description = "造成6点伤害" }, FullState = new { authoritative = "full-one" } };
    await client.DecideAsync(config, first, CancellationToken.None);
    var result = await client.DecideAsync(config, first with { State = new { patch = "delta-two" }, FullState = new { authoritative = "full-two" } }, CancellationToken.None);
    var input = bodies[1].GetProperty("input");
    Check(result.Usage?.Session?.RebaseReason == "bounded_history_rebase" && result.Usage.Session.TurnCount == 1 && input.GetArrayLength() == 2, "relative cap resets full history");
    Check(input[1].GetProperty("content").GetString()!.Contains("full-two") && !input.GetRawText().Contains("delta-two"), "current full snapshot used");
    var textOptions = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    var exact = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(input, textOptions));
    Check(result.Usage!.Session!.InputBytes == exact, "exact actual input UTF8 byte count");
});

await Test("Responses reasoning and function items stay out of decision text but replay in full", async () =>
{
    var bodies = new List<JsonElement>();
    var output = new object[]
    {
        new { type = "reasoning", content = new[] { new { type = "reasoning_text", text = "private reasoning that is not JSON" } }, opaque = "retain-this" },
        new { type = "function_call", content = new[] { new { type = "text", text = "not a decision" } }, name = "unused" },
        new { type = "message", role = "assistant", content = new object[] { new { type = "reasoning_text", text = "exclude-even-here" }, new { type = "output_text", text = "{\"actionId\":\"map:1\",\"reason\":\"visible summary\"}" } } }
    };
    using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); bodies.Add(body.RootElement.Clone()); return JsonResponse(new { output }); }));
    using var client = new ProviderClient(http); var config = Config(); config.ApiMode = "Responses"; config.SessionMaxHistoryRatio = 20;
    var first = await client.DecideAsync(config, Frame(), CancellationToken.None); await client.DecideAsync(config, Frame(), CancellationToken.None);
    Check(first.Reason == "visible summary" && !first.Reason.Contains("private"), "only final public message parsed");
    Check(bodies[1].GetProperty("input")[2].GetProperty("opaque").GetString() == "retain-this" && bodies[1].GetRawText().Contains("private reasoning"), "opaque full output retained for provider replay");
});

await Test("failed or incomplete Responses never commit even with valid content", async () =>
{
    foreach (var failedStatus in new[] { "failed", "incomplete" })
    {
        var lengths = new List<int>(); int calls = 0;
        using var http = new HttpClient(new FakeHandler(async (request, ct) => { using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); lengths.Add(body.RootElement.GetProperty("input").GetArrayLength()); return JsonResponse(new { status = ++calls == 1 ? failedStatus : "completed", output_text = "{\"actionId\":\"map:1\",\"reason\":\"ready\"}" }); }));
        using var client = new ProviderClient(http); var config = Config(); config.ApiMode = "Responses";
        await Throws<ModelProtocolException>(() => client.DecideAsync(config, Frame(), CancellationToken.None));
        var good = await client.DecideAsync(config, Frame(), CancellationToken.None);
        Check(lengths.SequenceEqual(new[] { 2, 2 }) && good.Usage?.Session?.TurnCount == 1, "bad status keeps session empty");
    }
});

await Test("malformed successful envelope remains a retryable protocol error", async () =>
{
    foreach (bool responses in new[] { false, true })
    foreach (string payload in new[] { "null", "[]", "42", "{\"choices\":null}", "{\"output\":null}" })
    {
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(payload, Encoding.UTF8, "application/json") })));
        using var client = new ProviderClient(http);
        var config = Config(); config.ApiMode = responses ? "Responses" : "ChatCompletions";
        await Throws<ModelProtocolException>(() => client.DecideAsync(config, Frame(), CancellationToken.None));
    }
});

await Test("chat truncation does not execute or commit a partial completion", async () =>
{
    int call = 0; var counts = new List<int>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        counts.Add(body.RootElement.GetProperty("messages").GetArrayLength());
        return JsonResponse(new { choices = new[] { new { finish_reason = ++call == 1 ? "length" : "stop", message = new { content = "{\"actionId\":\"map:1\"}" } } } });
    }));
    using var client = new ProviderClient(http);
    await Throws<ModelProtocolException>(() => client.DecideAsync(Config(), Frame(), CancellationToken.None));
    await client.DecideAsync(Config(), Frame(), CancellationToken.None);
    Check(counts.SequenceEqual(new[] { 3, 3 }), "partial response omitted from session");
});

await Test("response body interruption is retryable and leaves session intact", async () =>
{
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new BrokenContent() })));
    using var client = new ProviderClient(http);
    await Throws<ProviderTransientException>(() => client.DecideAsync(Config(), Frame(), CancellationToken.None));
});

DecisionFrame MapRequest() => Frame() with
{
    State = new { mapPlanningRequired = true },
    Actions = new[] { new LegalAction("map:1", "Campfire", "travel", new { row=1,column=2 }),
        new LegalAction("map:2","Elite","travel",new { row=1,column=3 }) }
};

await Test("long maps can return a single segment on Responses and Chat without truncating the native route", async () =>
{
    var path = Enumerable.Range(1, 1024).Select(i => new RouteStep(i, 2)).ToArray();
    foreach (string mode in new[] { "Responses", "ChatCompletions" })
    {
        var config = Config();
        config.ApiMode = mode;
        config.DeepSeekEconomy = false;
        bool validated = false;
        var frame = MapRequest() with
        {
            Segments = new RouteSegments("Start 1\n1@1,2 " + new string('M', 1023) + "B", [path], true),
            ValidateRoute = decision => validated = path.SequenceEqual(decision.RoutePlan!)
        };
        using var http = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Check(body.Contains("integer segment IDs"), "compact format requested");
            string reply = """{"routePlan":[1],"reason":"rest"}""";
            return mode == "Responses" ? JsonResponse(new { output_text = reply }) : Chat(reply);
        }));
        using var client = new ProviderClient(http);
        var choice = await client.DecideAsync(config, frame, default);
        Check(validated && choice.ActionId == "map:1", "all forced steps validated");
    }
});
await Test("Responses route schema uses native coordinates and negotiates compatible JSON", async () =>
{
    var cfg = Config(); cfg.ApiMode="Responses"; cfg.Model="format-test";
    int calls=0;
    using var http = new HttpClient(new FakeHandler(async (request,ct) => {
        Check(request.RequestUri!.AbsolutePath.EndsWith("/responses"),"protocol preserved");
        using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var format=body.RootElement.GetProperty("text").GetProperty("format");
        if(++calls==1){
            var fields=format.GetProperty("schema").GetProperty("properties");
            Check(format.GetProperty("strict").GetBoolean() && fields.GetProperty("routePlan").GetProperty("items").GetProperty("properties").TryGetProperty("column", out _) && !fields.TryGetProperty("routeOptionId", out _),"strict coordinates");
            return new HttpResponseMessage(HttpStatusCode.BadRequest){Content=new StringContent("""{"error":{"message":"json_schema is not supported"}}""", Encoding.UTF8,"application/json")};
        }
        Check(format.GetProperty("type").GetString()=="json_object","compatible JSON");
        return JsonResponse(new {output_text="""{"decision":{"route_plan":[{"row":1,"column":2},[2,0]]}}"""});
    }));
    using var client = new ProviderClient(http);
    for(int i=0;i<2;i++)Check((await client.DecideAsync(cfg,MapRequest(),default)).ActionId=="map:1","derived from first coordinate");
    Check(calls==3,"cache format");
});
await Test("map rejects stale IDs, invalid starts, missing paths and duplicate aliases",async()=>{
    foreach(var reply in new[]{"""{"routeOptionId":"r1","actionId":"map:2"}""","""{"actionId":"map:1","routePlan":[[1,3]]}""","""{"routePlan":[[1,7]]}""","""{"routePlan":[[1,2]],"route_plan":[[1,3]]}""","""{"routePlan":[]}"""}){
        using var http = new HttpClient(new FakeHandler((_,_)=>Task.FromResult(Chat(reply))));using var client=new ProviderClient(http);
        try{await client.DecideAsync(Config(),MapRequest(),default);throw new Exception("conflict accepted");}catch(ModelProtocolException ex){Check(ex.HttpStatusCode==200,"response status");}
    }
});
await Test("invalid edges stay outside session and retry can use a different branch", async () =>
{
    int call = 0; var counts = new List<int>();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        counts.Add(body.RootElement.GetProperty("messages").GetArrayLength());
        Check(!body.RootElement.GetRawText().Contains("routeOptionId"), "open map contract");
        if (call == 1) Check(body.RootElement.GetRawText().Contains("edge correction"), "targeted repair");
        return Chat(++call == 1 ? """{"routePlan":[[1,2],[3,0]]}""" : """{"routePlan":[[1,3],[2,0],[3,0]]}""");
    }));
    using var client = new ProviderClient(http);
    var frame = MapRequest() with { ValidateRoute = d => { if (d.RoutePlan!.Count != 3) throw new ModelProtocolException("edge") { RetryHint = "edge correction" }; } };
    await Throws<ModelProtocolException>(() => client.DecideAsync(Config(), frame, CancellationToken.None));
    Check((await client.DecideAsync(Config(), frame, CancellationToken.None)).ActionId == "map:2", "new legal branch");
    Check(counts.SequenceEqual(new[] { 3, 3 }), "invalid proposal stays outside session");
});

await Test("reflection uses one short stateless request and leaves prose filtering to storage", async () =>
{
    var frame = new DecisionFrame("reflection", "RunReflection", new { previousExperience = "经验" }, new[] { new LegalAction("write_run_experience", "更新", "reflection") });
    using var handler = new FakeHandler(async (request, ct) =>
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var instructions = body.RootElement.GetProperty("instructions").GetString()!;
        Check(instructions.Contains("1500") && !body.RootElement.TryGetProperty("previous_response_id", out _), "concise independent request");
        return JsonResponse(new { output_text = JsonSerializer.Serialize(new { actionId = "write_run_experience", runExperienceNote = "商店先留删牌金币。无法确认牌组。" }) });
    });
    using var http = new HttpClient(handler); using var client = new ProviderClient(http);
    var config = Config();
    config.ApiMode = "Responses";
    var decision = await client.DecideAsync(config, frame, CancellationToken.None);
    Check(handler.Calls == 1 && decision.RunExperienceNote!.Contains("商店先留删牌金币"), "one response carries its usable lesson to storage");
    Check(ExperienceSummaryRules.Accepts("生命低于20时优先安排休息，回复后再进入精英房。"), "affirmative conditional guidance accepted");
});
await Test("map route supports candidate coordinate arrays and object spellings with strict integers", async () =>
{
    foreach (string coordinates in new[] { "[[0,3],[1,0]]", "[{\"row\":0,\"column\":3},{\"row\":1,\"column\":0}]", "[{\"Row\":0,\"Column\":3},{\"Row\":1,\"Column\":0}]" })
    {
        var value = ProviderClient.ParseDecision("{\"actionId\":\"map:1\",\"routePlan\":" + coordinates + "}", Frame().Actions);
        Check(value.RoutePlan!.SequenceEqual(new[] { new RouteStep(0,3), new RouteStep(1,0) }), "equivalent route encoding");
    }
    foreach (string invalid in new[] { "[[1]]", "[[1,2,3]]", "[[1.5,2]]", "[[\"1\",2]]", "[null]", "[{\"row\":1}]" })
        await Throws<ModelProtocolException>(() => Task.FromResult(ProviderClient.ParseDecision("{\"actionId\":\"map:1\",\"routePlan\":" + invalid + "}", Frame().Actions)));
});
await Test("rebase preserves cached stable prefix and cumulative card definitions with rollback", async () =>
{
    foreach (string protocol in new[] { "ChatCompletions", "Responses" })
    {
        var session = new AgentSession();
        var identity = new AgentSession.SessionIdentity("https://fixture.invalid", "fixture", "survival", protocol, null, "", "run", null, false);
        string Stable(int cards) => JsonSerializer.Serialize(new { stableContext = new { actMap = new string('m', 2400), cardDictionary = Enumerable.Range(1, cards).Select(i => new { cardRef = "c" + i }).ToArray() } });
        AgentSession.SessionRequest Prepare(int cards) => session.Prepare(identity, protocol == "Responses", false, Stable(cards), Stable(cards), "{\"state\":1}", "{\"state\":1}", 1, 100000, 2.5, true);
        var first = Prepare(1); session.Commit(first, Array.Empty<System.Text.Json.Nodes.JsonNode>(), null);
        var second = Prepare(2);
        Check(second.Info.RebaseReason == "bounded_history_rebase", "forced rebase");
        Check(second.Input[0].ToJsonString() == first.Input[0].ToJsonString(), "first stable message byte identical after dictionary expansion");
        string delta = second.Input[1]["content"]!.ToString();
        Check(delta.Contains("newCardDefinitions") && delta.Contains("c2") && !delta.Contains("actMap"), "only cumulative new cards sent after anchor");
        session.Commit(second, Array.Empty<System.Text.Json.Nodes.JsonNode>(), null); session.DiscardLastDecision();
        Check(Prepare(2).Input[0].ToJsonString() == first.Input[0].ToJsonString(), "rollback retains anchor");
        session.Reset();
        Check(Prepare(2).Input[0]["content"]!.ToString() == Stable(2), "new session uses current complete anchor");
    }
});
await Test("latest legal actions are validated across persistent history", async () =>
{
    using var http = new HttpClient(new FakeHandler((request, ct) => Task.FromResult(Chat("{\"actionId\":\"map:1\"}"))));
    using var client = new ProviderClient(http);
    await client.DecideAsync(Config(), Frame(), CancellationToken.None);
    await Throws<ModelProtocolException>(() => client.DecideAsync(Config(), Frame() with { Actions = new[] { new LegalAction("new-only", "Current action", "event") } }, CancellationToken.None));
});
Console.WriteLine($"RESULT passed={passed} failed={failures.Count}");
foreach (var failure in failures) Console.WriteLine(failure);
return failures.Count == 0 ? 0 : 1;

sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return handler(request, cancellationToken);
    }
}

sealed class BrokenContent : HttpContent
{
    protected override bool TryComputeLength(out long length) { length = 0; return false; }
    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        => Task.FromException(new IOException("response stream interrupted"));
}
