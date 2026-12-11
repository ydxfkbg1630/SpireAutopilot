![尖塔全程领航](assets/banner.png)

# 尖塔全程领航 · SpireAutopilot

让《杀戮尖塔 2》的单人爬塔自动进行。战斗默认由内置 SpireAdvisor 接管，模型负责地图、事件、奖励、商店、休息与选牌。每局结束后更新同一份经验总结。

[订阅创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3839527748) · [下载发布版](https://github.com/ydxfkbg1630/SpireAutopilot/releases) · [更新记录](CHANGELOG.md)

## 开始使用

本版适配 Windows 原版单人游戏 **v0.115.0（Steam 公开测试分支）**。SpireAdvisor、六名原版角色的权重以及 CombatSolver 随领航一同安装。游戏 v0.114.0 可继续使用[领航 0.5.19](https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.19)。

1. 在工坊订阅并启用[尖塔全程领航](https://steamcommunity.com/sharedfiles/filedetails/?id=3839527748)。此前为领航安装的独立求解器可在模组列表中停用。手动安装时，将 ZIP 内的 `SpireAutopilot` 文件夹放入游戏的 `mods/`。
2. 按 **F8** 打开设置，在「模型」页填写接口地址、模型 ID 和 API Key，选择服务支持的协议。
3. 点击「测试连接」，连接成功后点击「保存设置」。
4. 开始或继续单人游戏。领航启动时默认开启，可随时按 **F9** 暂停或继续。

SpireAdvisor 在本机运行。地图、事件等局外决策及「我的 API 模型」使用玩家配置的服务，按服务商规则计费。接口地址支持服务根地址和完整接口地址，默认协议为 Responses。

新版东尼算法动态牌和 Limitless 战斗规则仍在适配。东尼算法动态牌可使用游戏 v0.113.x、[领航 0.5.13](https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.13) 和 [CombatSolver 0.51.10 离线兼容包](https://github.com/ydxfkbg1630/CombatSolver/releases/tag/v0.51.10)。

如果 Claude 网关要求使用 Claude Code，请先安装 Windows 版 Claude Code。然后在 **F8 → 模型 → 展开连接设置** 中填写网关地址、API Key 和完整 Claude 模型 ID，选择 **Responses**，勾选「通过本机 Claude Code 连接」，再测试并保存。按网关账户的额度计费；也可直接使用支持 Responses 的 Claude 网关。

## 领航与显示

| 按键 | 功能 |
| --- | --- |
| **F8** | 打开或收起设置 |
| **F9** | 暂停或继续领航 |
| **F10** | 显示或隐藏直播窗 |

在 **F8 → 直播 → 领航模式** 选择「自动领航」或「顾问 · 手动操作」。顾问会展示决策和「一直允许」「允许一次」「拒绝」按钮。长期授权按操作类别保存，可在同一页清除。F9 可随时暂停。

按 **F10** 显示大肥鱼。气泡显示当前决策、理由摘要或战斗进度。点击「对话」，可以询问当前局面或上一条决策。拖动对话标题可移动窗口，拖动右下角可调整大小。

直播窗默认保留最近 3 轮模型决策。F8 →「直播」可调为 1–12 轮，并可切换「仅显示决策」。F9 暂停后仍可阅读建议；点「本局记录」可按楼层回看。拖动标题可移动窗口。

模型选牌时，直播窗先展示牌名、简短理由和倒计时，默认 3 秒后执行。按 **F8** →「直播」→「选牌预览（秒）」可设为 0–10 秒，0 秒为立即执行。

领航直接读取游戏状态。地图按幕规划，商店按整次访问规划购买、删牌和药水替换，休息点一次规划休息、锻造和升级选牌。普通金币领取、开货架和单纯推进由本地规则处理。

在 **F8 → 直播 → 战斗方式** 选择战斗来源。

- **SpireAdvisor（默认）** 在本机使用原版角色的对应权重，决策和操作进度显示在领航窗口。
- **CombatSolver** 随领航安装，由求解器计算并执行出牌路线。
- **我的 API 模型** 每回合读取牌堆、药水、遗物和双方状态，一次规划出牌、目标及结算时的选牌。沿用整局模型策略。此模式可能大幅增加 API 用量和费用。

## 经验与策略

整局模型默认参考菜农来辣（农神）的实战，围绕现有牌组和遗物构筑，根据当局战力、损血和后续路线决定资源投入。此策略用于地图、事件、构筑、局内建议和 API 战斗。在 F8 可填写自己的策略。[实战录像](https://www.bilibili.com/video/BV1m3ypzuE4B/) · [构筑案例](https://www.bilibili.com/video/BV1MdQ7B8E22/)

每局结算后，模型结合本局结果修订同一份 `experience.md`，供后续游戏参考。

「模型」页提供「每局更新经验总结」「决策时参考经验」开关，以及「打开经验目录」按钮。经验更新也会产生模型调用。

## 求解器设置

F8 →「求解器」集中管理 CombatSolver 参数，可按名称或分类查找。搜索时间、节点数、束宽与线程预算可按设备和等待偏好调整。

点击「应用设置」后，参数随下一次搜索生效；「重新读取」加载已保存值，「恢复默认」恢复求解器默认值。

## 数据与支持

API Key 使用当前 Windows 账户加密保存。配置和经验保存在游戏用户数据目录，个人接口信息由玩家在本地填写。

遇到兼容或运行问题，可在 [GitHub Issues](https://github.com/ydxfkbg1630/SpireAutopilot/issues) 提交游戏与模组版本、复现步骤和脱敏错误摘要。

开发、构建与测试见 [开发指南](docs/DEVELOPMENT.md)。参与贡献与安全反馈见 [CONTRIBUTING.md](CONTRIBUTING.md) 和 [SECURITY.md](SECURITY.md)。

原创代码采用 [Apache-2.0](LICENSE) 许可。游戏、SpireAdvisor、SpireNet、CombatSolver、RitsuLib、FoolSolverCompat、Godot 与 Harmony 遵循各自许可，署名见 [NOTICE](NOTICE)。

大肥鱼形象与动作引自 [PC2005-cloud/dsh-pet](https://github.com/PC2005-cloud/dsh-pet)。角色原型「溟月」出自上善无形，女仆鲸鱼娘设计出自 ZipZipPipe。领航使用的动画图集沿用 [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)。
