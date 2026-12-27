<div align="center">
  <a href="https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.53"><img src="docs/images/skyline.svg" alt="尖塔全程领航 · SpireAutopilot — 杀戮尖塔 2 自动领航与手动顾问" width="100%"></a>
  <p></p>
  <a href="https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.53"><img alt="发行版本 0.5.53" src="docs/images/release.svg"></a>
  <a href="https://github.com/ydxfkbg1630/SpireAutopilot/actions/workflows/ci.yml"><img alt="自动测试" src="https://github.com/ydxfkbg1630/SpireAutopilot/actions/workflows/ci.yml/badge.svg?branch=main"></a>
  <a href="LICENSE"><img alt="代码许可 Apache 2.0" src="docs/images/license.svg"></a>
  <p><strong>跟着大肥鱼的提示自己打，或让它接手整局。</strong><br>为《杀戮尖塔 2》规划路线、挑选奖励、逛商店和出牌。支持单人和多人联机。</p>
  <p><a href="https://steamcommunity.com/sharedfiles/filedetails/?id=3839527748"><strong>Steam 订阅</strong></a> · <a href="docs/GUIDE.md"><strong>图文教程</strong></a> · <a href="CHANGELOG.md">更新记录</a> · <a href="https://github.com/ydxfkbg1630/SpireAutopilot/issues">反馈</a></p>
</div>

## 下载 v0.5.53

适配《杀戮尖塔 2》公开测试版 **v0.115.0**。轻量版内置 **CombatSolver**，只想算牌可以直接玩。想让 **SpireAdvisor** 在本机选牌、走图或打牌，选完整版。点击文件大小下载，点击平台名称查看安装步骤。

| 平台 | 轻量版 | 完整版 |
| :--- | :--- | :--- |
| [**Windows**](docs/GUIDE.md#windows) | [8.7 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.53/SpireAutopilot-0.5.53-Workshop.zip) | [592 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.53/SpireAutopilot-0.5.53-Windows.zip) |
| [**Android**](docs/GUIDE.md#android) | [8.7 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.53/SpireAutopilot-0.5.53-Android-Workshop.zip) | [610 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.53/SpireAutopilot-0.5.53-Android-PlayerPower.zip) |
| [**macOS**](docs/GUIDE.md#macos) | [8.7 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.53/SpireAutopilot-0.5.53-macOS-Light.zip) | [748 MB](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.53/SpireAutopilot-0.5.53-macOS.zip) |

> **第一次玩，建议先试一场顾问。** 在新手教程选「手动顾问 → 仅战斗辅助」。进入战斗就能看到推荐手牌和目标。想看它自己打，点大肥鱼切到全自动。

<details>
<summary><strong>已经订阅 Steam，怎么换 Windows 完整版？</strong></summary>

1. 从上表下载 **Windows 完整版**。停用工坊版或取消订阅，退出游戏。
2. 在 Steam 库右键游戏，选「管理 → 浏览本地文件」。把旧的手动安装目录移到游戏外备份。
3. 解压 ZIP，将其中的 `SpireAutopilot` 文件夹放入游戏的 `mods`。打开 `mods/SpireAutopilot/`，可以直接看到 `SpireAutopilot.dll` 和 `advisor` 文件夹。
4. 启动游戏，只启用本地这一份领航。按 **F8 → 策略 → 局外决策**，看到四个选项就装对了。两版的连接设置分开保存，首次切换请在「模型」页确认。

[查看目录树和首次设置](docs/GUIDE.md#windows)

</details>

## 跟着顾问打一场

这一手有 3 点能量。金色箭头指向 2 费的「痛击」，红框圈住蛮兽。先挂上易伤，剩下 1 费还能再出一张「打击」。想换成「防御」也可以，顾问会从你打出的那张牌接着算。

[![铁甲战士对阵蛮兽，金色箭头指向痛击，红框标出目标](docs/images/combat.jpg)](docs/images/combat.jpg)

**v0.5.53 的单人顾问会记住整场路线。** 用 CombatSolver 跟着建议打，换回合就接着看下一步。这场实测打了 5 回合、15 步，求解器只搜索了 1 次。改打别的牌、改换目标、局面偏离预期或路线走完时，才会重新规划。

| 地图与本局记录 | 完整版的局外决策 |
| :---: | :---: |
| [![大肥鱼标出下一站与后续路线，菜单按楼层保留建议](docs/images/map.png)](docs/images/map.png) | [![局外决策下拉菜单的四种选择](docs/images/navigation.png)](docs/images/navigation.png) |
| 金圈是下一站，青线是后续路线。战斗中也能打开地图。 | 选牌和出牌可以分开设置。点图查看四种方案。 |

## 这一局，哪些事交给领航

<img align="right" src="docs/images/workshop.gif" alt="大肥鱼与海克斯符文，Steam 工坊动态封面" width="25%">

**路线与构筑**　先拿完先古奖励，再按血量和补给规划路线。遇到选牌，领航会把跳过也算进去，结合已有遗物、牌组缺口和高进阶战绩比较收益。[策略与经验](docs/GUIDE.md#strategy)

**商店与火堆**　打完精英刚好够买遗物，还要留钱删牌吗？领航会把一整趟购物放在一起算，到了火堆再看下场压力，决定回血还是敲牌。

**海克斯大乱斗**　选符文、刷新敌方强化、锻造和附魔都能接着处理。拿到「前奏」，先选好起手牌，再交给求解器。[海克斯设置](docs/GUIDE.md#hextech)

**朋友手打，你开领航**　原版联机里，谁想用谁安装。领航只操作自己的角色，可以投票选路、出支援牌、给队友用药。一起玩海克斯时，全队启用同版海克斯。[联机说明](docs/GUIDE.md#coop)

<br clear="right">

## 选牌和出牌分开配

**战斗**在「直播」页选。默认的 CombatSolver 在本机搜索出牌与用药路线。完整版还可选 SpireAdvisor。选「我的 API 模型」会让模型按回合规划，通常花费更高。

**局外**在「策略」页选。工坊版可以自己走图选牌，或接入模型使用纯 API。完整版有四种选择。

| 想怎么玩 | 局外决策 |
| :--- | :--- |
| 想知道这张牌为什么值得拿 | **SpireAdvisor 优先，API 解释** · 完整版默认，本地先选，模型解释关键选择并接手其余场景 |
| 想少用一点 API | **SpireAdvisor 优先，按需调用** · 只有本地处理不了的局面才请模型决策 |
| 想按自定义打法规划整幕 | **纯 API** · 模型结合当前牌组、资源和策略决定 |
| 想靠本机玩单人 | **仅 SpireAdvisor（实验）** · 特殊选择自己点，选完继续 |

模型服务使用你自己的接口。对话、模型决策与解读、测试连接、局后总结等按服务商规则计费。[连接与费用](docs/GUIDE.md#api) · [常见问题](docs/GUIDE.md#faq)

**F8** 设置与教程　·　**F9** 暂停或恢复　·　**F10** 显示或隐藏大肥鱼。手机上轻点大肥鱼打开菜单。

## 参与项目

[玩家指南](docs/GUIDE.md) · [开发与构建](docs/DEVELOPMENT.md) · [参与贡献](CONTRIBUTING.md) · [安全反馈](SECURITY.md) · [版本记录](CHANGELOG.md)

官方 QQ 群 **1127575983**　·　作者 QQ **1786862434**。遇到卡点，欢迎带上游戏版本、模组版本、复现步骤和脱敏后的错误摘要提交 [Issue](https://github.com/ydxfkbg1630/SpireAutopilot/issues)。

<details>
<summary><strong>平台源码、六角色权重与求解器构建</strong></summary>

| 平台 | 轻量版源码 | 完整版源码 |
| --- | --- | --- |
| Windows | [workshop](https://github.com/ydxfkbg1630/SpireAutopilot/tree/workshop/0.5.53) | [v0.5.53](https://github.com/ydxfkbg1630/SpireAutopilot/tree/v0.5.53) |
| Android | [android-workshop](https://github.com/ydxfkbg1630/SpireAutopilot/tree/android-workshop/0.5.53) | [android](https://github.com/ydxfkbg1630/SpireAutopilot/tree/android/0.5.53) |
| macOS | [macos-workshop](https://github.com/ydxfkbg1630/SpireAutopilot/tree/macos-workshop/0.5.53) | [macos](https://github.com/ydxfkbg1630/SpireAutopilot/tree/macos/0.5.53) |

三个平台的完整版共用[六份权重与 SHA-256 清单](https://github.com/ydxfkbg1630/SpireAutopilot/blob/v0.5.53/tools/AdvisorWeights.json)。铁甲战士使用 [D2 u5939](https://github.com/xjdxx123/sts2-ironclad-dread-model/releases/tag/ironclad-dread-u5939)，故障机器人使用 [S61 v91619](https://github.com/YuuLuo/spire-advisor/releases/tag/v1.7.0)，其余四名角色使用 [SpireNet v2.2](https://github.com/YuuLuo/spirenet/releases/tag/v2.2) 的对应权重。

复现内置求解器时，将两仓库并排放置。在 CombatSolver 仓库检出[基线提交](https://github.com/ydxfkbg1630/CombatSolver/tree/a299dd4946d8a6bd0f3d0510d6071724c0e097a1)，运行 `git apply ../SpireAutopilot/tools/patches/CombatSolver-0.5.53.patch`，按[构建指南](docs/DEVELOPMENT.md#发行)传入 `-SolverProject`。

</details>

### 许可与致谢

原创代码采用 [Apache-2.0](LICENSE)。感谢 CombatSolver、SpireAdvisor、SpireNet、Spire Codex，以及 [CombatSolverHextechAdapter](https://github.com/chensiwu666-sketch/CombatSolverHextechAdapter) 和 [HextechSolverCompat](https://github.com/tianyilt/HextechSolverCompat) 的开发者。[第三方声明](NOTICE)

大肥鱼动画改编自 [dsh-pet](https://github.com/PC2005-cloud/dsh-pet)，沿用 [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)。角色原型「溟月」出自上善无形，女仆鲸鱼娘设计出自 ZipZipPipe。
