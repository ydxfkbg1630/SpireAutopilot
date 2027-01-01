# 开发指南

## 环境与构建

游戏侧运行目标为 Godot 4.5.1 / .NET 9。安装 .NET 9 SDK，并通过本地游戏目录提供游戏程序集。

在仓库根目录运行，按实际安装位置设置游戏数据目录：

```powershell
$env:STS2_GAME_DATA = 'D:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64'
dotnet build source/SpireAutopilot.csproj -c Release -m:1
```

上述命令单独编译领航程序集。v0.5.59 对应的 [内置求解器源码和构建说明](../tools/EmbeddedCombatSolver/README.md) 包含海克斯多回合搜索。构建后将两个程序集放在同一个模组目录。

## 测试

离线逻辑测试使用 .NET 10 SDK：

```powershell
dotnet run --project source/tests/ProviderTests.csproj
dotnet run --project source/tests/PlanningTests.csproj
dotnet run --project source/tests/RunExperienceTests.csproj
dotnet run --project source/tests/MemoryTests.csproj
```

动画隔离测试使用游戏对应的 .NET 9 与 Harmony：

```powershell
dotnet run --project source/tests/VisualIsolationTests.csproj
```

`*Probe` 为开发联调工具。真实服务探针使用本地配置，会产生 API 用量。

提交验证结果时，分别记录离线测试和游戏内观察。实机验证覆盖设置保存、局外决策、自动战斗、暂停恢复与整局经验更新等受改动影响的流程。

顾问路线回归使用 [AdvisorRouteClient](../source/tests/AdvisorRouteClient/Run.ps1) 在隔离的 Windows 客户端运行发行 DLL。脚本从游戏安装目录读取领航和内置求解器，用独立存档启动固定战斗，逐步核对建议、实际出牌、目标与求解器的 `SearchesStarted` 计数。可用 `-PilotDll` 指向本次构建。加 `-External` 可复查同时启用工坊独立求解器和 RitsuLib 的情况。

```powershell
$gameRoot = 'E:/Steam/steamapps/common/Slay the Spire 2'
./source/tests/AdvisorRouteClient/Run.ps1 -GameRoot $gameRoot
./source/tests/AdvisorRouteClient/Run.ps1 -GameRoot $gameRoot -External
./source/tests/AdvisorRouteClient/Run.ps1 -GameRoot $gameRoot -External -Deviate
```

该固定战斗要求首回合至少连续打出两张牌，按建议跨回合获胜时整场只搜索一次。`-Deviate` 在第二回合主动改打一张牌，要求只增加一次搜索，其后沿用新路线。每次运行的输出目录中均有逐步记录 `result.json`。

复测 [#1](https://github.com/ydxfkbg1630/SpireAutopilot/issues/1) 时，先按 [README](../README.md) 构建 main 的内置求解器。以下命令使用本机工坊中的海克斯大乱斗 0.11.0，在隔离客户端中为储君配置「循环往复」和「类星体」。

```powershell
./source/tests/AdvisorRouteClient/Run.ps1 -GameRoot $gameRoot -HexArena -SolverDll ./artifacts/full/content/SpireAutopilot.CombatSolver.dll
```

测试只推演候选操作。通过条件为至少评估两个分支、实际出牌次数为零、游戏日志中模拟选牌记录为零，且推演结束后奖励同步器和牌堆数据库在模拟环境的战斗结束事件上均已解除订阅。

## 实现约定

游戏状态读取和原生动作在 Godot 主线程执行，HTTP 请求异步执行。执行模型动作前校验当前局面与合法动作。会话、缓存与诊断采样保持资源上限。

模型协议为 Responses 或 Chat Completions。持续会话维护历史前缀和局面差分；服务兼容能力由配置及接口实际支持情况决定。

## 本地数据

配置位于游戏用户数据目录。完整版使用 `spire_autopilot.json`，由 Windows DPAPI 加密凭据。工坊版使用 `spire_autopilot_workshop.json`，私钥由当前用户的 Windows 密钥存储管理。

统一经验文件位于同一用户数据目录的 `spire_autopilot_run_experience/experience.md`。每局更新前读取已有总结，结合本局结果修订，后续决策按设置引用。

公开配置模板为仓库根目录的 `spire_autopilot.example.json`。提交内容限源码、公开文档和人工测试数据；个人配置、密钥、真实会话、存档、游戏程序集和第三方二进制由本地环境管理。

## 发行

安卓完整版从 0.5.56 之后统一使用内置 ONNX，源码分支为 `android/native-onnx-<版本>`。外置助手 APK 版保留在历史发行页。安卓轻量版来自 `android-workshop/<版本>`，使用 CombatSolver 和触屏界面。Windows 与 macOS 各自继续提供完整版和轻量版。

每次发布在更新说明中邀请外置 APK 用户改用 ONNX 完整包，并附本版下载链接。安卓公告也要写明迁移方式。导入新装包保留「完整更新」勾选，导入增量包先取消勾选。增量包按起始版本、平台和版本类型分别生成，保留旧版中未变化的资源，核对升级后的程序、权重与语音文件是否和新装一致。涉及删除旧文件时改发完整包。

各平台分支升级时，同步修改 `source/SpireAutopilot.csproj` 的 `Version` 与 `SpireAutopilot.json` 的 `version`。在 `CHANGELOG.md` 顶部按 0.5.41 的格式新增 `## 版本 · YYYY-MM-DD`、`### 公告标题` 和至少三条 `- **小标题** 说明`。标题最多 24 字，小标题最多 12 字，说明最多 64 字，均用单行纯文本。优先写玩家最关心的功能、使用条件和入口。连续的加粗条目会全部展示，普通段落留给维护说明。

构建时 `CheckReleaseNews` 核对清单、程序集与最新公告的版本。游戏读取 DLL 内的标题与全部重点，按版本和公告内容记录已读状态。可单独运行 `dotnet msbuild source/SpireAutopilot.csproj -t:CheckReleaseNews` 检查公告。

玩家说明见 [README](../README.md)，许可与第三方署名见 [LICENSE](../LICENSE) 和 [NOTICE](../NOTICE)。发布包携带构建出的 DLL 与版本一致的清单，源码中的个人配置始终以公开模板替代。

完整版源码位于 `main`，每个新版的工坊源码保存在 `workshop/<版本>` 分支。两个分支各自运行 `tools/Build-Workshop.ps1`。工坊分支传入游戏目录、求解器项目和输出目录，生成与 Steam 上传内容相同的文件。下列命令适用于完整版分支。

完整发行包由 CombatSolver 兼容分支、SpireAdvisor 1.9.0、六份 EMA 权重和 Windows x64 CPU 推理环境组成。SpireAdvisor 从原项目 Release 获取。按 [AdvisorWeights.json](../tools/AdvisorWeights.json) 中的下载地址与文件名准备六份权重，每个角色一份。Python 和推理依赖按打包脚本中的文件名准备。构建会校验这些下载的 SHA-256。

```powershell
./tools/Build-Workshop.ps1 `
    -GameRoot 'D:/SteamLibrary/steamapps/common/Slay the Spire 2' `
    -SolverProject '../CombatSolver/CombatSolver.csproj' `
    -AdvisorArchive './downloads/SpireAdvisor-v1.9.0-STS2-v0.115.0.zip' `
    -AdvisorWeights './downloads/weights' `
    -AdvisorRuntimeAssets './downloads/runtime' `
    -Output './artifacts/full'
```

`downloads/runtime/` 放置 Python 嵌入式压缩包，`downloads/runtime/wheels/` 放置推理环境的 wheel 文件，具体版本见 `tools/Build-SpireAdvisorRuntime.py`。

在工坊分支构建时，将 `-Output` 指向独立的 `artifacts/workshop` 目录。Steam 只提交该目录下的 `content/`，语音资源留给玩家选装。GitHub 安装包另行生成，使用完整版分支的打包脚本读取两个渠道的 `content/` 目录。以下路径均相对于当前目录。

```powershell
py -3 tools/Package-Release.py --full ./artifacts/full/content --workshop ./artifacts/workshop/content --output ./artifacts/release
```

Windows 完整版来自 `main`，轻量版来自 `workshop/<版本>`。macOS 保留 `macos/<版本>` 和 `macos-workshop/<版本>` 两个分支。安卓从上一版 ONNX 分支继续维护，按该分支的 `tools/onnx/README.md` 构建完整包及适用的增量包。

在对应的完整和轻量源码目录分别构建 macOS DLL。两个构建目录分开，轻量版额外传入 `-p:SpireWorkshopBuild=true`。打包脚本使用 Python 3.11 及以上版本，根据锁定的 SHA-256 复用两种架构的运行时和六角色权重。

```powershell
dotnet build source/SpireAutopilot.csproj -c Release -p:SpireMacOS=true -o ./artifacts/mac-full
dotnet build ../workshop/source/SpireAutopilot.csproj -c Release -p:SpireMacOS=true -p:SpireWorkshopBuild=true -o ./artifacts/mac-light
$version = (Get-Content -Raw SpireAutopilot.json | ConvertFrom-Json).version
$prefix = "./artifacts/release/SpireAutopilot-$version"
py -3 tools/macOS/package.py --full ./artifacts/mac-full/SpireAutopilot.dll --light ./artifacts/mac-light/SpireAutopilot.dll --windows "$prefix-Windows-Full.zip" --cache ./downloads/mac
```

发行标题统一为 `尖塔全程领航 v<版本> · <本次主题>`，标签为 `v<版本>`。安装包统一为 `SpireAutopilot-<版本>-<平台>-<类型>.zip`。Windows 和 macOS 的类型为 `Full` 或 `Light`，安卓使用 `Android-Light` 和 `Android-ONNX-Full`。增量包使用同平台名称加 `-Update-from-<起始版本>`，安卓 ONNX 版使用 `Android-ONNX-Update-from-<起始版本>`。已发布的增量包沿用原文件名，保留外部下载链接。

以各平台的首装包为准生成增量包。将两个以 `SpireAutopilot-Voice-` 开头的语音包与六个安装包放在同一发行目录。`tools/Bundle-Updates.py` 先将大肥鱼和 Kokoro 两套语音、共用的中文识别模型、对应平台的运行库和授权说明合入三个完整版首装包的 `SpireAutopilot/voice/`，再按平台和版本类型对比新旧安装包。轻量版首装包和增量包均约 19 MiB，语音单独选装。

从 0.5.58 升到 0.5.59，完整版增量包带齐语音资源，并更新铁甲战士和静默猎手的权重。其余四份权重沿用旧版，升级后与新装使用相同的六份权重。

将同版本的桌面版和安卓安装包放到发行目录。`$notes` 指向本次更新说明，包含完整包和适用的增量包链接。下方命令将安卓迁移提示合入发布正文。校验脚本读取 GitHub 返回的文件大小与 SHA-256，逐项对照本地包。Mac 工作流在两种 CPU 上实际启动随包服务，验证普通与恐惧模式的战斗和奖励选牌、凭据保存与设置迁移。检查通过后发布草稿。

```powershell
py -3 tools/Bundle-Updates.py ./artifacts/0.5.58 ./artifacts/release ./artifacts/release --base 0.5.58 --version $version
if ($LASTEXITCODE) { throw "增量包制作失败" }
$archives = Get-ChildItem ./artifacts/release/SpireAutopilot-*.zip -File | Sort-Object Name
$sums = "./artifacts/release/SHA256SUMS.txt"
$archives | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + "  " + $_.Name } | Set-Content -LiteralPath $sums -Encoding ASCII
$packages = @($archives.FullName) + $sums
$notice = (Get-Content -Raw -Encoding UTF8 ./docs/releases/ANDROID.md).Trim()
$body = Get-Content -Raw -Encoding UTF8 -LiteralPath $notes
if (-not $body.Contains($notice)) { $body = "$notice`n`n$body" }
$releaseNotes = "./artifacts/release/notes-$version.md"
Set-Content -LiteralPath $releaseNotes -Value $body -Encoding UTF8
$topic = ((Get-Content -Encoding UTF8 CHANGELOG.md | Select-String "^### " | Select-Object -First 1).Line -replace "^### ", "").Trim()
gh release create "v$version" --draft --target (git rev-parse HEAD) --title "尖塔全程领航 v$version · $topic" --notes-file $releaseNotes
gh release upload "v$version" @packages
py -3 tools/Verify-Release.py ./artifacts/release --draft
gh workflow run mac-release.yml -f "tag=v$version"
```

## 诊断构建

发行构建仅包含运行功能。需要实机探针时，构建附加 `-p:EnableDiagnostics=true`；环境变量与探针产物仅用于本地联调。

## 请求上下文

F8 → 高级 → 查看本次模型上下文，显示当前完整快照、卡牌字典、合法动作及实际序列化请求体。文件随每次模型请求覆盖，授权头与密钥独立处理。游戏运行期间的下一次请求生成该文件；HTTP补丁沿完整会话重建当前状态。
