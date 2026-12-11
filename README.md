![尖塔全程领航](assets/banner.png)

# 尖塔全程领航 · SpireAutopilot

让《杀戮尖塔 2》的单人爬塔自动进行。CombatSolver 负责战斗，模型负责地图路线、事件、奖励、商店、休息与选牌；每局结束后更新一份经验总结。

[订阅创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3839527748) · [下载发布版](https://github.com/ydxfkbg1630/SpireAutopilot/releases) · [更新记录](CHANGELOG.md)

## 开始使用

本版适配 Windows 原版单人游戏 **v0.115.0（Steam 公开测试分支）**，搭配 **CombatSolver 领航兼容版 1.0.10-spire.1** 和 **RitsuLib 0.6.18**。游戏 v0.114.0 可继续使用[领航 0.5.19](https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.19)。

1. 订阅并启用[战斗路线求解器 · 尖塔领航兼容版](https://steamcommunity.com/sharedfiles/filedetails/?id=3854193629)、[RitsuLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3747602295) 和本模组。游戏内只启用兼容版求解器即可。手动安装可使用发布页的一体包，将其中三个模组文件夹放入游戏的 `mods/`。
2. 按 **F8** 打开设置，在「模型」页填写接口地址、模型 ID 和 API Key，选择服务支持的协议。
3. 点击「测试连接」，连接成功后点击「保存设置」。
4. 开始或继续单人游戏。领航启动时默认开启，可随时按 **F9** 暂停或继续。

需要一个可用的 OpenAI 兼容模型服务；模型调用费用由所选服务商计收。支持 Responses 与 Chat Completions，地址可填写服务根地址或完整接口地址。

新版东尼算法动态牌和 Limitless 战斗规则仍在适配。东尼算法动态牌可使用游戏 v0.113.x、[领航 0.5.13](https://github.com/ydxfkbg1630/SpireAutopilot/releases/tag/v0.5.13) 和 [CombatSolver 0.51.10 离线兼容包](https://github.com/ydxfkbg1630/CombatSolver/releases/tag/v0.51.10)。

如果 Claude 网关要求使用 Claude Code，请先安装 Windows 版 Claude Code。然后在 **F8 → 模型 → 展开连接设置** 中填写网关地址、API Key 和完整 Claude 模型 ID，选择 **Responses**，勾选「通过本机 Claude Code 连接」，再测试并保存。按网关账户的额度计费；也可直接使用支持 Responses 的 Claude 网关。

## 领航与显示

| 按键 | 功能 |
| --- | --- |
| **F8** | 打开或收起设置 |
| **F9** | 暂停或继续领航 |
| **F10** | 显示或隐藏直播窗 |

在 **F8 → 直播 → 领航模式** 选择「自动领航」或「顾问 · 手动操作」。在顾问模式中，CombatSolver 推荐下一步出牌或药水，模型推荐地图、事件、奖励和商店选项，每一步都由玩家操作。载入领航后，战斗求解器统一使用领航界面。

按 **F10** 显示大肥鱼。等待模型回复时，气泡显示正在评估的事项。模型选定后，气泡显示选择和理由摘要；战斗中则显示 CombatSolver 的搜索或出牌进度。

直播窗默认保留最近 3 轮模型决策。F8 →「直播」可调为 1–12 轮，并可切换「仅显示决策」。F9 暂停后仍可阅读建议；点「本局记录」可按楼层回看。拖动标题可移动窗口。

模型选牌时，直播窗先展示牌名、简短理由和倒计时，默认 3 秒后执行。按 **F8** →「直播」→「选牌预览（秒）」可设为 0–10 秒，0 秒为立即执行。

模型直接读取游戏状态并执行游戏动作，支持地图、事件、奖励、商店、休息、选牌和宝箱等场景。地图决策结合整层路线规划；卡牌选择结合牌组、角色状态、遗物和当前位置。战斗由 CombatSolver 独立负责。

## 经验与策略

在 F8 设置中填写策略偏好，指导局外决策。每局结算后，模型结合本局结果修订同一份 `experience.md`，供后续游戏参考。

「模型」页提供「每局更新经验总结」「决策时参考经验」开关，以及「打开经验目录」按钮。经验更新也会产生模型调用。

## 求解器设置

F8 →「求解器」集中管理 CombatSolver 参数，可按名称或分类查找。搜索时间、节点数、束宽与线程预算可按设备和等待偏好调整。

点击「应用设置」后，参数随下一次搜索生效；「重新读取」加载已保存值，「恢复默认」恢复求解器默认值。

## 数据与支持

API Key 使用当前 Windows 账户加密保存。配置和经验保存在游戏用户数据目录，个人接口信息由玩家在本地填写。

遇到兼容或运行问题，可在 [GitHub Issues](https://github.com/ydxfkbg1630/SpireAutopilot/issues) 提交游戏与模组版本、复现步骤和脱敏错误摘要。

开发、构建与测试见 [开发指南](docs/DEVELOPMENT.md)。参与贡献与安全反馈见 [CONTRIBUTING.md](CONTRIBUTING.md) 和 [SECURITY.md](SECURITY.md)。

原创代码采用 [Apache-2.0](LICENSE) 许可。游戏、CombatSolver、RitsuLib、FoolSolverCompat、Godot 与 Harmony 遵循各自许可，署名见 [NOTICE](NOTICE)。

大肥鱼形象与动作引自 [PC2005-cloud/dsh-pet](https://github.com/PC2005-cloud/dsh-pet)。角色原型「溟月」出自上善无形，女仆鲸鱼娘设计出自 ZipZipPipe。领航使用的动画图集沿用 [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)。
