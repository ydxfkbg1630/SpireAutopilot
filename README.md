<div align="center">
  <a href="https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.58"><img src="docs/images/skyline.svg" alt="尖塔全程领航 · SpireAutopilot — 杀戮尖塔 2 自动领航与手动顾问" width="100%"></a>
  <p>
  <a href="https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.58"><img alt="发行版本 0.5.58" src="docs/images/release.svg"></a>
  <a href="https://github.com/ydxfkbg1630/SpireAutopilot/actions/workflows/ci.yml"><img alt="自动测试" src="https://github.com/ydxfkbg1630/SpireAutopilot/actions/workflows/ci.yml/badge.svg?branch=main"></a>
  <a href="LICENSE"><img alt="代码许可 Apache 2.0" src="docs/images/license.svg"></a>
  </p>
  <p><strong>让桌宠「大肥鱼」带你爬一局，或跟着提示亲手打。</strong><br>《杀戮尖塔 2》单人和联机模组。选路、挑牌、逛店、出牌用药，随时可以接手。</p>
  <p><a href="https://steamcommunity.com/sharedfiles/filedetails/?id=3839527748"><strong>Steam 订阅</strong></a> · <a href="docs/GUIDE.md"><strong>图文教程</strong></a> · <a href="CHANGELOG.md">更新记录</a> · <a href="https://github.com/ydxfkbg1630/SpireAutopilot/issues">反馈</a></p>
</div>

## 下载 v0.5.58

适配《杀戮尖塔 2》公开测试版 **v0.115.0**。轻量版自带 **CombatSolver**，本机算牌，接入自己的 API 后还能走图选牌。完整版另含 **SpireAdvisor**，默认由本机先选，API 补充理由。使用模型服务按提供商规则计费。[纯本地设置](docs/GUIDE.md#engines)

| 安装教程 | 轻量版下载 | 完整版下载 |
| :--- | :--- | :--- |
| [**Windows**](docs/GUIDE.md#windows) | [8.9 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Windows-Light.zip) | [663 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Windows-Full.zip) |
| [**Android · ARM64**](docs/GUIDE.md#android) | [8.9 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Android-Light.zip) | [内置 ONNX · 482 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Android-ONNX-Full.zip) |
| [**macOS**](docs/GUIDE.md#macos) | [8.9 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-macOS-Light.zip) | [748 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-macOS-Full.zip) |

**安卓轻量版**　直接导入 ZIP，内置 CombatSolver，走图和选牌可接自己的 API。

**安卓完整版采用内置 ONNX。** 仍在用「领航推理助手」APK 的玩家可换用 ONNX 完整包。六名角色的模型随游戏自动加载，省去每次启动助手的步骤。

- **首次安装完整版，或从外置 APK 版、轻量版切换到 ONNX**　[下载 ONNX 完整包（482 MB）](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Android-ONNX-Full.zip)。退出游戏，关闭旧助手，在启动器里直接导入 ZIP 并覆盖旧版。
- **已装 0.5.57 或原版 0.5.58 内置 ONNX 版**　[下载增量包（9.64 MB）](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Android-ONNX-Update-from-0.5.57.zip)。保留旧版，导入时**取消勾选「完整更新」**，再点「使用新 MOD」。[查看安装步骤](docs/GUIDE.md#android)

**Windows 完整版新增 CoSpiral。** 打开 F8 → 直播 → 多人联机，默认使用「CoSpiral + 求解器」。模型负责选招，求解器复核斩杀和救援。也可选「CoSpiral 优先」或「沿用单人战斗引擎」。

**v0.5.58 海克斯热修复**　求解器跨回合沿用已算好的路线，推演符文生成的新牌。API 可以保留合适的符文，只刷新其余候选。完整版的普通战和精英战沿用 F8 动态战损设置。已装旧版 v0.5.58 的玩家请重新下载对应安装包。

**变牌和附魔**　选牌界面刷新时沿用已定目标。遇到多张同名牌，会按牌组里的位置分别选择并确认。

**联机接药**　队友给你用攻击药水时，全自动会选好牌再继续出牌。已经点了结束回合、正在等模型回复，也能先处理药水。手动顾问会标出建议，由你确认。

**联机节奏**　在 F8 → 直播调节「联机出牌间隔」和「联机等队友」，默认分别为 1 秒和 5 秒，均可设为 0–10 秒。队友打出「星灭」后，领航会先看还需多少格挡，再决定把费用留给防御还是进攻。

> **平台说明**　CoSpiral 随 Windows 完整版提供。Android 与 macOS 沿用联机求解器，原生游戏联机待实测。

## 跟着顾问打一场

这回合有 3 费。金色箭头指着 2 费的「痛击」，红框圈住蛮兽。先挂易伤，剩 1 费补「打击」。想求稳，改出「防御」也行，顾问会顺着你打出的牌接着算。

[![铁甲战士对阵蛮兽，金色箭头指向痛击，红框标出目标](docs/images/combat.jpg)](docs/images/combat.jpg)

**单人顾问可以跨回合沿用 CombatSolver 的路线。** 跟着建议出牌，抽牌和局面也符合预期，换回合就能接着看下一步。图中这场战斗打了 5 回合、15 步，只搜索了 1 次。换牌、换目标、局面发生意外变化或路线用完时，顾问会重新规划。

> **第一次玩，建议先试一场顾问。** 在新手教程选「手动顾问 → 仅战斗辅助」。进入战斗就能看到推荐手牌和目标。想看它自己打，点大肥鱼切到全自动。

<details>
<summary><strong>已经订阅 Steam，怎么换 Windows 完整版？</strong></summary>

1. 从上表下载 **Windows 完整版**。停用工坊版或取消订阅，退出游戏。
2. 在 Steam 库右键游戏，选「管理 → 浏览本地文件」。把旧的手动安装目录移到游戏外备份。
3. 解压 ZIP，将其中的 `SpireAutopilot` 文件夹放入游戏的 `mods`。打开 `mods/SpireAutopilot/`，可以直接看到 `SpireAutopilot.dll`、`SpireAutopilot.json` 和 `advisor` 文件夹。
4. 启用本地这一份领航，按游戏提示重启。按 **F8 → 直播 → 单人战斗方式**，能选到 **SpireAdvisor** 就装对了。两版的连接设置分开保存，首次切换请在「模型」页确认。

[查看目录树和首次设置](docs/GUIDE.md#windows)

</details>

| 地图与本局记录 | 完整版的局外决策 |
| :---: | :---: |
| [![大肥鱼标出下一站与后续路线，菜单按楼层保留建议](docs/images/map.png)](docs/images/map.png) | [![局外决策下拉菜单的四种选择](docs/images/navigation.png)](docs/images/navigation.png) |
| 金圈是下一站，青线是后续路线。战斗中也能打开地图。 | 选牌和出牌可以分开设置。点图查看四种方案。 |

## 这一局，哪些事交给领航

<img align="right" src="docs/images/workshop.gif" alt="大肥鱼与海克斯符文，Steam 工坊动态封面" width="25%">

**路线与构筑**　先拿完先古奖励，再按血量和补给规划路线。遇到选牌，领航会把跳过也算进去，结合已有遗物、牌组缺口和高进阶战绩比较收益。[策略与经验](docs/GUIDE.md#strategy)

**商店与火堆**　打完精英刚好够买遗物，还要留钱删牌吗？领航会把一整趟购物放在一起算，到了火堆再看下场压力，决定回血还是敲牌。

**海克斯大乱斗**　选符文、刷新敌方强化、锻造和附魔都能接着处理。拿到「前奏」，先选好起手牌，再交给求解器。[海克斯设置](docs/GUIDE.md#hextech)

**[Gravity 重力地图](docs/GUIDE.md#gravity)**　看球上的编号就能跟着走。首领随时可打、走满 15 间再打、全清或自定义房间数，路线都会按本局规则调整。全自动会先亮出路线，再按设定的间隔出发。

**朋友手打，你开领航**　原版联机里，谁想用谁安装。领航只操作自己的角色，可以投票选路、出支援牌、给队友用药。领航结束回合后，队友送牌或能量带来新的出牌机会时，还能撤回结束接着打。[联机说明](docs/GUIDE.md#coop)

<br clear="right">

## 选牌和出牌分开配

**战斗**在「直播」页选。默认的 CombatSolver 在本机搜索出牌与用药路线。完整版还可选 SpireAdvisor。选「我的 API 模型」会让模型按回合规划，通常花费更高。

**局外**在「策略」页选。工坊版可以自己走图选牌，或接入模型使用纯 API。完整版有四种选择。

| 想怎么玩 | 局外决策 |
| :--- | :--- |
| 想知道这张牌为什么值得拿 | **SpireAdvisor 优先，API 解释** · 完整版默认，本地先选，模型说明这一步的好处并接手其余场景 |
| 想少用一点 API | **SpireAdvisor 优先，按需调用** · 只有本地处理不了的局面才请模型决策 |
| 想按自定义打法规划整幕 | **纯 API** · 模型结合当前牌组、资源和策略决定 |
| 想用本机处理局外决策 | **仅 SpireAdvisor** · 优先采用模型推荐，原版特殊选择由本地规则补齐 |

模型服务使用你自己的接口。对话、模型决策与解读、测试连接、局后总结等按服务商规则计费。[连接与费用](docs/GUIDE.md#api) · [常见问题](docs/GUIDE.md#faq)

**F8** 设置与教程　·　**F9** 暂停或恢复　·　**F10** 显示或隐藏大肥鱼。手机上轻点大肥鱼打开菜单。

## 参与项目

[玩家指南](docs/GUIDE.md) · [开发与构建](docs/DEVELOPMENT.md) · [参与贡献](CONTRIBUTING.md) · [安全反馈](SECURITY.md) · [版本记录](CHANGELOG.md)

官方 QQ 群 **1127575983**　·　作者 QQ **1786862434**。遇到卡点，欢迎带上游戏版本、模组版本、复现步骤和脱敏后的错误摘要提交 [Issue](https://github.com/ydxfkbg1630/SpireAutopilot/issues)。

<details>
<summary><strong>平台源码、六角色权重与求解器构建</strong></summary>

| 平台 | 轻量版源码 | 完整版源码 |
| --- | --- | --- |
| Windows | [workshop](https://github.com/ydxfkbg1630/SpireAutopilot/tree/workshop/0.5.58) | [v0.5.58](https://github.com/ydxfkbg1630/SpireAutopilot/tree/v0.5.58) |
| Android | [安卓轻量版](https://github.com/ydxfkbg1630/SpireAutopilot/tree/android-workshop/0.5.58) | [内置 ONNX](https://github.com/ydxfkbg1630/SpireAutopilot/tree/android/native-onnx-0.5.58) |
| macOS | [macos-workshop](https://github.com/ydxfkbg1630/SpireAutopilot/tree/macos-workshop/0.5.58) | [macos](https://github.com/ydxfkbg1630/SpireAutopilot/tree/macos/0.5.58) |

[内置 CombatSolver 源码与构建方法](tools/EmbeddedCombatSolver/README.md) · [Windows 联机模型准备工具](tools/CoSpiral)

三个平台的完整版共用[六份权重与 SHA-256 清单](https://github.com/ydxfkbg1630/SpireAutopilot/blob/v0.5.58/tools/AdvisorWeights.json)。铁甲战士使用 [D2 u5939](https://github.com/xjdxx123/sts2-ironclad-dread-model/releases/tag/ironclad-dread-u5939)，故障机器人使用 [S61 v91619](https://github.com/YuuLuo/spire-advisor/releases/tag/v1.7.0)，其余四名角色使用 [SpireNet v2.2](https://github.com/YuuLuo/spirenet/releases/tag/v2.2) 的对应权重。

复建内置求解器时，将两仓库并排放置。在 CombatSolver 仓库检出[基线提交](https://github.com/ydxfkbg1630/CombatSolver/tree/a299dd4946d8a6bd0f3d0510d6071724c0e097a1)，按顺序应用补丁，再按[构建指南](docs/DEVELOPMENT.md#发行)传入 `-SolverProject`。

```sh
git apply ../SpireAutopilot/tools/patches/CombatSolver-0.5.55.patch
git apply ../SpireAutopilot/tools/patches/CombatSolver-hex-arena.patch
```

</details>

### 许可与致谢

原创代码采用 [Apache-2.0](LICENSE)。感谢 CombatSolver、SpireAdvisor、SpireNet、Spire Codex，以及 [CombatSolverHextechAdapter](https://github.com/chensiwu666-sketch/CombatSolverHextechAdapter) 和 [HextechSolverCompat](https://github.com/tianyilt/HextechSolverCompat) 的开发者。[第三方声明](NOTICE)

大肥鱼动画改编自 [dsh-pet](https://github.com/PC2005-cloud/dsh-pet)，沿用 [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)。角色原型「溟月」出自上善无形，女仆鲸鱼娘设计出自 ZipZipPipe。
