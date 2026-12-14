using System.Text;
using System.Text.Json.Nodes;
using SpireAutopilot;

string directory = Path.Combine(Path.GetTempPath(), "SpireRunExperienceTests-" + Guid.NewGuid().ToString("N"));
int checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
var isolated = Path.Combine(directory,"assisted");
var control = new RunExperienceStore(isolated);
control.BeginRun("normal",new { hp=40 });
control.FinishRun(new { result="通关" });
control.BeginRun("assisted",new { hp=5 });
control.RecordDecision("Shop","buy","补充金币");
control = new RunExperienceStore(isolated);
control.BeginRun("assisted",new { hp=70 });
control.DiscardAssistedRun("assisted");
control = new RunExperienceStore(isolated);
Check(control.HasPendingReflection && Directory.GetFiles(isolated,"checkpoint-*.json*").Length == 1,"only the normal run remains after reloading an assisted run");
var store = new RunExperienceStore(directory);
Check(!store.HasPendingReflection && store.ReadLessons() == "", "empty");
var snapshot = new JsonObject { ["hp"] = 77, ["floor"] = 1, ["api_key"] = "privatevalue", ["deck"] = new JsonArray("STRIKE", "DEFEND") };
store.BeginRun("run-1", snapshot); snapshot["hp"] = 1;
store.RecordDecision("Map", "route:1,2", "前往休息点");
Check(store.CreateReflectionFrame(null) == null && !store.HasPendingReflection, "idle polling leaves an unfinished run active");
store.Observe(new { hp = 70, floor = 2, enemy = "TUNNELER", hpLoss = 7 });
Check(!store.HasPendingReflection && !Directory.GetFiles(directory, "run-*.md").Any(), "active run produces checkpoint only");
Check(Directory.GetFiles(directory, "checkpoint-*.json").Length == 1, "active checkpoint saved");
store = new RunExperienceStore(directory); store.BeginRun("run-1", new { hp = 2 });
store.RecordDecision("Shop", "buy:DEFEND", "补防御");
var frame = store.CreateReflectionFrame(new { result = "victory", hp = 30, floor = 50 })!;
var state = (JsonObject)frame.State;
Check(state["start"]!["hp"]!.GetValue<int>() == 77, "resume preserves initial snapshot");
Check(!state.ToJsonString().Contains("privatevalue"), "secret fields removed");
Check(state["decisions"]!.ToJsonString().Contains("Shop") && state["decisions"]!.ToJsonString().Contains("Map"), "resume preserves decisions");
Check(frame.Scene == "RunReflection" && frame.Actions.Single().Id == "write_run_experience", "run only reflection contract");
Check(store.HasPendingReflection && store.CreateReflectionFrame(null)!.Token == frame.Token, "finished pending token stable");
Check(!store.CommitReflection(frame.Token, new ModelDecision("write_run_experience", "reason fallback"), null), "full note required");
Check(!store.CommitReflection("stale", new ModelDecision("write_run_experience", "", RunExperienceNote: "note"), null), "stale token rejected");
store = new RunExperienceStore(directory); var resumed = store.CreateReflectionFrame(null)!;
Check(resumed.Token == frame.Token, "pending report restored after restart");
var decision = new ModelDecision("write_run_experience", "", RunExperienceNote: "# 第一局\n路线先休息；商店买防御。\n## 战斗出牌\n前往精英。\n## 牌组\n生命偏低时保留休息点；无法确认牌组；掘地者战损7。\n商店先留删牌资金。actualprivate012345 sk-examplecredential123456");
Check(store.CommitReflection(resumed.Token, decision, "actualprivate012345"), "commit finished run");
Check(Directory.GetFiles(directory, "run-*.md").Length == 0 && File.Exists(Path.Combine(directory, "experience.md")) && Directory.GetFiles(directory, "checkpoint-*.json").Length == 0, "one run file checkpoint retired");
string content = File.ReadAllText(Path.Combine(directory, "experience.md"));
Check(content.Contains("商店买防御") && content.Contains("生命偏低时保留休息点")
    && !content.Contains("掘地者") && !content.Contains("前往精英") && !content.Contains("无法确认")
    && !content.Contains("actualprivate012345") && !content.Contains("sk-example"), "commit keeps positive route and shop lessons and strips combat, disclaimers and credentials");
Check(!store.CommitReflection(resumed.Token, decision, null), "retry no duplicate");
const string mixed = "奖励优先选择带毒刺击。启动后每张牌6伤。天赋君权开局3星。用啾就绪+、啾坚定+、啾叽兑现。休息点优先升级子弹时间。高压节点前备1瓶药水。";
Check(ExperienceSummaryRules.Filter(mixed) == "奖励优先选择带毒刺击。休息点优先升级子弹时间。高压节点前备1瓶药水。", "mixed draft keeps specific noncombat choices and strips combat timing and sequences");
Check(ExperienceSummaryRules.Filter("## 战斗\n优先选择左侧目标。\n## 路线\n低血量优先进入休息点。") == "## 路线\n低血量优先进入休息点。", "combat section excluded even when it uses otherwise valid decision verbs");
store.BeginRun("run-1", new { hp = 77 }); Check(store.CreateReflectionFrame(new { result = "victory" }) == null, "same run remains committed");
store.BeginRun("run-2", new { hp = 77 });
for (int i = 0; i < 240; i++) { store.RecordDecision("Event", "choice" + i, new string('牌', 1000)); store.Observe(new { floor = i, hp = 77, enemies = new[] { new { id = "TUNNELER", hpLoss = 7 } } }); }
foreach (string scene in new[] { "Map", "Shop", "Event", "Reward", "Combat", "Other" })
for (int i = 0; i < 30; i++) store.RecordDecision(scene, new string('行', 180), new string('理', 180));
var bounded = store.CreateReflectionFrame(new { result = "defeat", floor = 31 })!;
var compactState = (JsonObject)bounded.State;
Check(compactState["entries"] == null && compactState["decisions"]!["combat"] == null
    && Encoding.UTF8.GetByteCount(compactState.ToJsonString()) < 24000, "request excludes raw journal and combat and has a small byte budget");
Check(new FileInfo(Directory.GetFiles(directory, "checkpoint-*.json").Single()).Length <= 1024 * 1024, "checkpoint bytes bounded");
Check(!store.CommitReflection(bounded.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: new string('字', 6001)), null), "overlong report rejected");
var verbose = string.Join('\n', Enumerable.Repeat("优先在商店筛选补足构筑的卡牌。", 250));
Check(store.CommitReflection(bounded.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: verbose), null), "long model draft keeps useful complete lines within budget");
Check(Directory.GetFiles(directory, "*.md").Length == 1, "one rolling document after two runs");
Check(!File.ReadAllText(Path.Combine(directory, "experience.md")).Contains("商店买防御"), "model replacement updates rather than appends");
Check(Encoding.UTF8.GetByteCount(store.ReadLessons()) <= 24 * 1024, "recent lessons bounded");
Check(store.ReadLessons().Contains("经验总结"), "lessons labeled empirical");
File.WriteAllText(Path.Combine(directory, "experiences.md"), "legacy battle data");
Check(!store.ReadLessons().Contains("legacy battle data"), "old battle documents ignored");
var retryStore = new RunExperienceStore(Path.Combine(directory, "retry")); retryStore.BeginRun("retry", new { hp = 10 });
var retryFrame = retryStore.CreateReflectionFrame(new { result = "defeat" })!;
string retryCheckpoint = Directory.GetFiles(Path.Combine(directory, "retry"), "checkpoint-*.json").Single();
byte[] checkpointBefore = File.ReadAllBytes(retryCheckpoint); bool failed = false;
using (var held = new FileStream(retryCheckpoint, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
{ try { retryStore.CommitReflection(retryFrame.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "路线优先前往休息点。"), null); } catch (IOException) { failed = true; } }
Check(failed && retryStore.HasPendingReflection && File.ReadAllBytes(retryCheckpoint).SequenceEqual(checkpointBefore), "failed write keeps checkpoint and pending");
Check(retryStore.CommitReflection(retryFrame.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "路线优先前往休息点。"), null), "retry successful");
string queuedDirectory = Path.Combine(directory, "queued");
var queued = new RunExperienceStore(queuedDirectory);
queued.BeginRun("first-finished", new { hp = 50 });
var firstPending = queued.CreateReflectionFrame(new { result = "defeat", floor = 5 })!;
queued.BeginRun("second-active", new { hp = 80 });
queued.RecordDecision("Shop", "second-run-purchase", "second-run-reason");
Check(Directory.GetFiles(queuedDirectory, "checkpoint-*.json").Length == 2, "pending reflection permits next run journal");
queued = new RunExperienceStore(queuedDirectory);
queued.BeginRun("second-active", new { hp = 1 });
var oldest = queued.CreateReflectionFrame(new { result = "victory", floor = 50 })!;
Check(oldest.Token == firstPending.Token, "older pending reflection survives new finished run and restart");
var schedule = new RunReflectionSchedule();
schedule.Queue();
Check(schedule.TryStart(100), "first finished run schedules an immediate reflection");
schedule.Complete(100, saved: false, retryable: true);
schedule.Queue();
Check(!schedule.TryStart(114.99) && !File.Exists(Path.Combine(queuedDirectory, "experience.md")),
    "ordinary polling honors the delay after a transient provider failure");
Check(schedule.TryStart(115) && queued.CreateReflectionFrame(null)?.Token == oldest.Token,
    "one delayed retry resumes the same oldest finished run");
Check(queued.CommitReflection(oldest.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "商店保留删牌资金。"), null), "commit oldest pending");
schedule.Complete(115, saved: true, retryable: false);
Check(queued.HasPendingReflection, "next pending remains after oldest commit");
Check(schedule.TryStart(115), "saving the oldest reflection immediately schedules the next run");
var secondPending = queued.CreateReflectionFrame(null)!;
Check(((JsonObject)secondPending.State)["previousExperience"]!.GetValue<string>() == "商店保留删牌资金。", "next reflection receives the previous complete summary");
Check(((JsonObject)secondPending.State)["start"]!["hp"]!.GetValue<int>() == 80
    && ((JsonObject)secondPending.State)["decisions"]!.ToJsonString().Contains("second-run-purchase"), "new run retains its own initial state and decisions");
Check(queued.CommitReflection(secondPending.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "奖励优先选择防御牌。"), null), "commit second pending");
schedule.Complete(115, saved: true, retryable: false);
Check(Directory.GetFiles(queuedDirectory, "*.md").Length == 1 && !queued.HasPendingReflection, "queued runs update the same summary");
Check(schedule.TryStart(115) && queued.CreateReflectionFrame(null) is null, "draining detects the empty queue");
schedule.Complete(115, saved: false, retryable: false);
Check(!schedule.TryStart(116), "empty queue stops background reflection");

queued.BeginRun("third-finished", new { hp = 65 });
var deferred = queued.CreateReflectionFrame(new { result = "defeat", floor = 17 })!;
schedule.Queue();
Check(schedule.TryStart(200), "a newly finished run reactivates reflection");
schedule.Complete(200, saved: false, retryable: true, retryAfterSeconds: 30);
Check(!schedule.TryStart(229.99) && schedule.TryStart(230), "rate limit retry honors the provider's longer wait");
schedule.Complete(230, saved: false, retryable: true);
Check(!schedule.TryStart(300) && queued.CreateReflectionFrame(null)?.Token == deferred.Token,
    "two failed attempts leave the finished run pending without a repeated request");
schedule.Reset();
Check(schedule.TryStart(300), "reconfiguration resumes a pending run immediately");
schedule.Complete(300, saved: false, retryable: false);
Check(!schedule.TryStart(400), "terminal provider errors leave the reflection scheduler idle");
string corruptDir=Path.Combine(directory,"corrupt");Directory.CreateDirectory(corruptDir);string corruptFile=Path.Combine(corruptDir,"checkpoint-"+new string('a',64)+".json");byte[] corruptBytes=Encoding.UTF8.GetBytes("{broken");File.WriteAllBytes(corruptFile,corruptBytes);var recovered=new RunExperienceStore(corruptDir);Check(!recovered.HasPendingReflection,"corrupt checkpoint does not abort construction");
Check(recovered.RestoreDiagnostic != null && Directory.GetFiles(corruptDir,"*.invalid-*").Any(p=>File.ReadAllBytes(p).SequenceEqual(corruptBytes)),"corrupt original bytes preserved and diagnosed");
string restoreDir=Path.Combine(directory,"restore");var seedRestore=new RunExperienceStore(restoreDir);seedRestore.BeginRun("restore",new{hp=77});seedRestore.CreateReflectionFrame(new{result="victory"});string restorePath=Directory.GetFiles(restoreDir,"checkpoint-*.json").Single();byte[] validRestore=File.ReadAllBytes(restorePath);File.WriteAllBytes(restorePath+".tmp",validRestore);File.WriteAllText(restorePath,"{broken");var tmpRestore=new RunExperienceStore(restoreDir);Check(tmpRestore.HasPendingReflection && tmpRestore.RestoreDiagnostic!.Contains("副本恢复"),"valid temp recovers pending");Check(File.ReadAllBytes(restorePath).SequenceEqual(validRestore),"recovered checkpoint bytes exact");
File.Copy(restorePath,restorePath+".bak",true);File.Delete(restorePath+".tmp");var invalid=JsonNode.Parse(File.ReadAllText(restorePath))!;invalid["pending"]="wrong";File.WriteAllText(restorePath,invalid.ToJsonString());var backupRestore=new RunExperienceStore(restoreDir);Check(backupRestore.HasPendingReflection,"semantic invalid primary recovered from backup");
string migrationDir = Path.Combine(directory, "migration"); Directory.CreateDirectory(migrationDir);
foreach (char id in new[] { 'a', 'b' })
    File.WriteAllText(Path.Combine(migrationDir, "run-" + new string(id, 64) + ".md"), "旧经验" + id);
var migrating = new RunExperienceStore(migrationDir);
Check(migrating.HasPendingReflection, "legacy notes schedule consolidation");
var migrationFrame = migrating.CreateReflectionFrame(null)!;
Check(((JsonArray)((JsonObject)migrationFrame.State)["legacyNotes"]!).Count == 2, "legacy notes supplied as model evidence");
Check(migrating.CommitReflection(migrationFrame.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "# 经验总结\n路线保留回复节点。"), null), "legacy summary committed");
Check(Directory.GetFiles(migrationDir, "*.md").Length == 1 && Directory.GetFiles(migrationDir + ".legacy", "*.bak").Length == 2, "one active document and archived originals");
Check(!new RunExperienceStore(migrationDir).HasPendingReflection, "migration is idempotent across restart");
migrating.BeginRun("new-after-migration", new { hp = 80 });
var updated = migrating.CreateReflectionFrame(new { result = "victory" })!;
Check(((JsonObject)updated.State)["previousExperience"]!.GetValue<string>().Contains("回复"), "new run receives migrated summary");
File.AppendAllText(Path.Combine(migrationDir, "experience.md"), "\n手动补充：商店优先删牌。");
Check(!migrating.CommitReflection(updated.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "优先选择事件节点。"), null), "external summary edit rejects a stale response");
updated = migrating.CreateReflectionFrame(null)!;
Check(((JsonObject)updated.State)["previousExperience"]!.GetValue<string>().Contains("手动补充"), "retry reads the newest summary");
using (var held = new FileStream(Path.Combine(migrationDir, "experience.md"), FileMode.Open, FileAccess.Read, FileShare.Read))
{
    bool writeFailed = false;
    try { migrating.CommitReflection(updated.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "新总结：商店按需求换药。"), null); }
    catch (IOException) { writeFailed = true; }
    Check(writeFailed && migrating.HasPendingReflection, "failed atomic replacement retains pending work");
}
Check(File.ReadAllText(Path.Combine(migrationDir, "experience.md")).Contains("手动补充"), "failed write preserves original content");
Check(migrating.CommitReflection(updated.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "新总结：商店按需求换药。"), null), "atomic replacement retries successfully");
Check(migrating.ReadLessons().Contains("新总结") && !migrating.ReadLessons().Contains("spire-autopilot-experience"), "only summary prose enters future model context");
string interruptedDir = Path.Combine(directory, "interrupted-commit");
var interrupted = new RunExperienceStore(interruptedDir);
interrupted.BeginRun("interrupted", new { hp = 80 });
var interruptedFrame = interrupted.CreateReflectionFrame(new { result = "victory" })!;
string heldCheckpoint = Directory.GetFiles(interruptedDir, "checkpoint-*.json").Single();
using (var held = new FileStream(heldCheckpoint, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
{
    bool cleanupFailed = false;
    try { interrupted.CommitReflection(interruptedFrame.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "已提交总结：优先进入休息点。"), null); }
    catch (IOException) { cleanupFailed = true; }
    Check(cleanupFailed && File.Exists(Path.Combine(interruptedDir, "experience.md")), "summary is durable before checkpoint retirement");
}
Check(!interrupted.HasPendingReflection, "already committed update stays completed during cleanup retry");
var restartedCommit = new RunExperienceStore(interruptedDir);
Check(!restartedCommit.HasPendingReflection && Directory.GetFiles(interruptedDir, "checkpoint-*.json").Length == 0, "restart retires the checkpoint of an already committed summary");
Check(restartedCommit.ReadLessons().Contains("已提交总结"), "interrupted cleanup preserves the committed lesson");
string backlogDir = Path.Combine(directory, "backlog"); Directory.CreateDirectory(backlogDir);
for (int i = 0; i < 257; i++)
{
    string id = i.ToString("x64");
    var checkpoint = new JsonObject { ["id"] = id, ["startedUtc"] = "2026-01-01T00:00:00Z", ["finishedUtc"] = "2026-01-01T01:00:00Z", ["pending"] = i == 256, ["entries"] = new JsonArray(), ["droppedEntries"] = 0, ["decisionSummary"] = new JsonObject() };
    File.WriteAllText(Path.Combine(backlogDir, "checkpoint-" + id + ".json"), checkpoint.ToJsonString());
}
Check(new RunExperienceStore(backlogDir).HasPendingReflection, "old interrupted runs do not hide a newer pending update");
foreach (string negative in new[] { "无法确认牌组", "不建议购买", "没有足够信息", "仅供参考", "记录不足，待验证", "未见击杀过程", "请避免战斗", "Unknown effects", "Do not buy" })
    Check(!ExperienceSummaryRules.Accepts(negative), "negative or defensive prose requests a rewrite");
Check(ExperienceSummaryRules.Accepts("无色牌与不屈可分别按费用比较，优先规划未来回合。"), "game terms and affirmative applicability remain valid");
string fullDir = Path.Combine(directory, "complete-effects"); var fullStore = new RunExperienceStore(fullDir);
var fullDeck = new JsonArray(Enumerable.Range(0, 80).Select(i => (JsonNode)new JsonObject { ["id"] = "CARD.TEST" + i, ["description"] = new string('效', 180) + i, ["relatedEffects"] = new JsonArray(new JsonObject { ["description"] = "关联效果末尾" + i }) }).ToArray());
var completeSnapshot = new JsonObject { ["player"] = new JsonObject { ["deck"] = fullDeck, ["relics"] = new JsonArray(new JsonObject { ["id"] = "RELIC.TEST", ["description"] = new string('遗', 200), ["relatedEffects"] = new JsonArray("瞄准关联说明") }) } };
fullStore.BeginRun("complete-effects", completeSnapshot);
var fullFrame = fullStore.CreateReflectionFrame(completeSnapshot)!;
Check(((JsonObject)fullFrame.State)["start"]?["player"]?["deckSize"]?.GetValue<int>() == 80, "reflection preserves total size alongside bounded card labels");
Check(((JsonObject)fullFrame.State)["outcome"]?["player"]?["relics"]?[0]?.GetValue<string>() == "RELIC.TEST"
    && !((JsonObject)fullFrame.State).ToJsonString().Contains("关联效果末尾"), "reflection sends final build identifiers without card effect dumps");
Check(!fullStore.CommitReflection(fullFrame.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "无法确认构筑"), null), "storage enforces affirmative prose");
var parallelDir = Path.Combine(directory, "continuous");
var continuous = new RunExperienceStore(parallelDir);
continuous.BeginRun("old", new { hp = 68 });
continuous.FinishRun(new { assisted = true, result = "通关", history = new[] {
    new { act = 1, route = "Monster(61/68)→Shop(61/68)", rewards = new[] { "1层 ★电击/打击", "2层 防御/打击" } } } });
continuous = new RunExperienceStore(parallelDir);
var oldFrame = continuous.CreateReflectionFrame(null)!;
var prior = ((JsonObject)oldFrame.State)["outcome"]!;
Check(prior["assisted"]!.GetValue<bool>() && prior["history"]![0]!["route"]!.ToString().Contains("Shop") &&
    prior["history"]![0]!["rewards"]![0]!.ToString().Contains("★电击"), "native history survives restart including assisted label and card choices");
continuous.BeginRun("next", new { hp = 80 });
continuous.RecordDecision("Map", "前往精英", "路线保留休息点");
Check(continuous.CommitReflection(oldFrame.Token, new ModelDecision("write_run_experience", "", RunExperienceNote: "路线优先商店。选牌优先电击。"), null), "late response commits to its original run");
continuous = new RunExperienceStore(parallelDir);
continuous.BeginRun("next", new { hp = 60 });
var nextFrame = (JsonObject)continuous.CreateReflectionFrame(new { result = "战败" })!.State;
Check(nextFrame["start"]!["hp"]!.GetValue<int>() == 80 && nextFrame["decisions"]!["map_route"]![0]!["action"]!.ToString() == "前往精英" &&
    nextFrame["previousExperience"]!.ToString().Contains("电击"), "new run keeps independent journal and inherits old summary");
Console.WriteLine($"Run experience tests passed: {checks}; evidence: {directory}");
