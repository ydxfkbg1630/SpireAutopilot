using System.Text.Json.Nodes;
using SpireAutopilot;

static void Check(bool pass, string label)
{
    if (!pass) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

static string Ciphertext(string path) =>
    JsonNode.Parse(File.ReadAllText(path))!["ApiKeyProtected"]!.GetValue<string>();

Check(AndroidCredential.PrivateRoot("/data/user/10/org.example/files/.godot/mono/publish/arm64/") ==
    "/data/user/10/org.example/no_backup/SpireAutopilot", "profile path");
Check(AndroidCredential.PrivateRoot("/storage/emulated/0/Android/data/org.example/files/a") == "",
    "exclude shared storage");

var folder = Directory.CreateTempSubdirectory("spire-android-config-");
try
{
    var previous = Path.Combine(folder.FullName, "v42.json");
    File.WriteAllText(previous, """{"ReleaseDefaultsVersion":3,"BaseUrl":"https://example.org/v1","Model":"v42","ApiMode":"Responses","AutoCombat":true,"AdvisorMode":true,"BattleMethod":2,"ShowDeckPanel":false}""");
    var prior = AutopilotConfig.Load(previous);
    Check(prior.AdvisorMode && prior.AutoCombat && !prior.ShowDeckPanel && prior.Model == "v42" && prior.ApiMode == "Responses", "0.5.42 settings retained");
#if SPIRE_AUTOPILOT_WORKSHOP
    Check(prior.BattleMethod == CombatMethod.CombatSolver, "light maps full-only engine to installed solver");
#else
    Check(prior.BattleMethod == CombatMethod.SpireAdvisor, "full edition retains selected advisor");
#endif
    Check(prior.CoopPlayIntervalSeconds == 1 && prior.CoopDecisionCooldownSeconds == 5,
        "old Android profiles acquire the new co-op defaults");
    prior.CoopPlayIntervalSeconds = 12;
    prior.CoopDecisionCooldownSeconds = -1;
    Check(prior.CoopPlayIntervalSeconds == 10 && prior.CoopDecisionCooldownSeconds == 0, "co-op timing limits");
    prior.CoopPlayIntervalSeconds = 0;
    prior.CoopDecisionCooldownSeconds = 7.5;
    prior.Save(previous);
    var reopened = AutopilotConfig.Load(previous);
    Check(reopened.CoopPlayIntervalSeconds == 0 && reopened.CoopDecisionCooldownSeconds == 7.5,
        "co-op timing survives Android restart");
    var freshPath = Path.Combine(folder.FullName, "fresh.json");
    var fresh = AutopilotConfig.Load(freshPath);
    Check(fresh.BaseUrl == "https://api.deepseek.com" && fresh.Model == "deepseek-flash" &&
        fresh.ApiMode == "Responses" && fresh.ApiKey == "" && fresh.CredentialNotice == null,
        "first launch uses the release endpoint and asks for a personal key");
    Check(fresh.BattleMethod == CombatMethod.CombatSolver && fresh.AutoCombat && !fresh.AdvisorMode &&
        fresh.ShowDeckPanel && fresh.RecentDecisionCount == 3, "first launch gameplay defaults");
    fresh.SaveDeckPreference(false);
    var collapsed = AutopilotConfig.Load(freshPath);
    Check(!collapsed.ShowDeckPanel && collapsed.ApiKey == "" && collapsed.Model == fresh.Model,
        "collapse deck before first settings save");

    // Frozen Android Preview 0.5.34 output for a dummy key with test-only seed bytes 0..63.
    // A fixture from the previous binary catches format changes that a round trip cannot.
    const string legacyUrl = "https://relay.example.org/v1/";
    const string legacyModel = "legacy-model";
    const string legacyKey = "android-034-fake-test-only";
    const string legacyCipher = "android1.N71xBMk73BbezYkfkzrAp9lPFIsViDVaKNrcC280VSU1wSmcwQNOBJaXWkKf20EXA52pLEIcxbtCPs2uro0TwSLH+qLzqVSa0hu336JJ4QE=";
    var legacyJson = new JsonObject
    {
        ["BaseUrl"] = legacyUrl, ["Model"] = legacyModel, ["ApiKeyProtected"] = legacyCipher,
        ["ApiMode"] = "ChatCompletions", ["AutoCombat"] = false, ["BattleMethod"] = 1,
        ["AdvisorMode"] = true
    }.ToJsonString();
    var path = Path.Combine(folder.FullName, "settings.json");
    var seedPath = Path.Combine(folder.FullName, "test-private", "model.v1");
    Directory.CreateDirectory(Path.GetDirectoryName(seedPath)!);
    var seed = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
    File.WriteAllBytes(seedPath, seed);
    File.WriteAllText(path, legacyJson);
    var upgraded = AutopilotConfig.Load(path);
    Check(upgraded.BaseUrl == legacyUrl && upgraded.Model == legacyModel && upgraded.ApiKey == legacyKey &&
        upgraded.CredentialNotice == null, "0.5.34 credentials decrypt after upgrade");
    Check(Ciphertext(path) == legacyCipher && !File.ReadAllText(path).Contains(legacyKey),
        "migration keeps original ciphertext");
    Check(upgraded.ReleaseDefaultsVersion == fresh.ReleaseDefaultsVersion && upgraded.ApiMode == fresh.ApiMode &&
        upgraded.AutoCombat && !upgraded.AdvisorMode && upgraded.BattleMethod == CombatMethod.CombatSolver &&
        upgraded.ShowDeckPanel, "apply current gameplay settings on upgrade");

    // The settings panel submits a new object to the host on every save.
    var edited = new AutopilotConfig
    {
        BaseUrl = upgraded.BaseUrl, Model = upgraded.Model, ApiKey = upgraded.ApiKey,
        ApiMode = "ChatCompletions", AdvisorMode = true, BattleMethod = CombatMethod.ApiModel
    };
    edited.PreserveCredentialFrom(upgraded);
    edited.Save(path);
    var encrypted = Ciphertext(path);
    Check(encrypted.StartsWith("android1.") && !File.ReadAllText(path).Contains(legacyKey), "encrypted settings save");
    edited.SaveDeckPreference(false);
    edited.SaveDisplayPreferences(5, false, 140);
    var saved = AutopilotConfig.Load(path);
    Check(saved.AdvisorMode && saved.BattleMethod == CombatMethod.ApiModel && saved.ApiMode == "ChatCompletions",
        "custom settings survive restart after migration");
    Check(!saved.ShowDeckPanel && saved.RecentDecisionCount == 5 && !saved.ShowDecisionReasons &&
        saved.PetSizePercent == 140, "deck and display preferences survive restart");
    Check(saved.ApiKey == legacyKey && saved.Model == legacyModel && Ciphertext(path) == encrypted,
        "display changes preserve credential");

    File.WriteAllText(path, legacyJson.Replace("relay.example.org", "other.example.org"));
    var changedEndpoint = AutopilotConfig.Load(path);
    Check(changedEndpoint.ApiKey == "" && changedEndpoint.CredentialNotice != null, "endpoint binding");

    File.Delete(seedPath);
    File.WriteAllText(path, legacyJson);
    var missing = AutopilotConfig.Load(path);
    Check(missing.ApiKey == "" && missing.CredentialNotice != null && missing.Model == legacyModel &&
        missing.BaseUrl == legacyUrl, "upgrade after reinstall prompts for a replacement key");
    var retry = new AutopilotConfig { BaseUrl = missing.BaseUrl, Model = missing.Model, AdvisorMode = true };
    retry.PreserveCredentialFrom(missing);
    retry.Save(path);
    retry.SaveDeckPreference(false);
    Check(Ciphertext(path) == legacyCipher && !File.Exists(seedPath), "keep old ciphertext until private storage returns");
    File.WriteAllBytes(seedPath, seed);
    var restored = AutopilotConfig.Load(path);
    Check(restored.ApiKey == legacyKey && restored.CredentialNotice == null && !restored.ShowDeckPanel &&
        restored.AdvisorMode, "original key recovers after storage returns");

    File.Delete(seedPath);
    var replacement = AutopilotConfig.Load(path);
    var newKey = Guid.NewGuid().ToString();
    replacement.ApiKey = newKey;
    replacement.Save(path);
    Check(AutopilotConfig.Load(path).ApiKey == newKey && !File.ReadAllText(path).Contains(newKey) &&
        replacement.CredentialNotice == null, "replace missing credential after reinstall");
    replacement.ApiKey = "";
    replacement.Save(path);
    Check(AutopilotConfig.Load(path).ApiKey == "" && Ciphertext(path) == "", "clear credential");
}
finally
{
    folder.Delete(true);
}
