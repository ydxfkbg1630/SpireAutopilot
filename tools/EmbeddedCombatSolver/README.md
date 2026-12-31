# 领航内置 CombatSolver

此目录对应 SpireAutopilot v0.5.58 的内置战斗求解器，包含海克斯多回合搜索、局面复制、原生选牌和联机战斗支持。入口是 `src/Runtime/Entry.cs` 中的 `InitializeEmbedded()`，由领航加载。海克斯的搜索逻辑位于 `src/Runtime/Hextech/HexArena.Search.cs`。

## 构建

使用 .NET 9 SDK，在本目录运行。将 `GAME_DATA` 替换为本机游戏 v0.115.0 下同时包含 `sts2.dll`、`GodotSharp.dll` 和 `0Harmony.dll` 的目录，Windows 通常为 `data_sts2_windows_x86_64`。

```sh
dotnet build CombatSolver.csproj -c Release -p:SpireEmbeddedBuild=true "-p:Sts2DataDir=GAME_DATA" -o outputs/embedded
```

首次构建通过 NuGet 还原 Godot.NET.Sdk 4.5.1 和 Krafs.Publicizer 2.3.0。将 `outputs/embedded/SpireAutopilot.CombatSolver.dll` 放入领航安装目录，与 `SpireAutopilot.dll` 同级。游戏依赖由玩家本地提供。

## 许可

本目录依据 [MIT 许可证](LICENSE) 分发，保留 Torch1230、贡献者和 hotwords123 的版权说明。Combat Solver 的战斗模拟核心使用并改造了 Random Foreseer 的部分实现，详见 [第三方声明](THIRD_PARTY_NOTICES.md)。分发求解器 DLL 时请随附这两个文件，发行包中分别命名为 `CombatSolver.LICENSE` 和 `CombatSolver.NOTICE.md`。
