# 安卓本地推理助手

准备 .NET 9 和适配 v0.115.0 的游戏程序集，将 STS2_GAME_DATA 指向包含 sts2.dll 的目录。在分支根目录运行以下命令。

```powershell
py -3 android-helper/embed.py ./downloads/SpireAdvisor-v1.9.0-STS2-v0.115.0.zip
dotnet build source/SpireAutopilot.csproj -c Release -p:SpireAndroidBuild=true
dotnet run --project source/tests/AndroidConfigTests.csproj -c Release
```

嵌入资源来自 [SpireAdvisor v1.9.0](https://github.com/YuuLuo/spire-advisor/releases/tag/v1.9.0)。内置推理助手通过本地回环端口 47800 连接模组。

0.5.54（版本码 55401）沿用 0.5.43 至 0.5.53 的六角色推理资源。安装前先在旧版助手中停止推理，然后覆盖安装。显示「推理已就绪」后，在游戏内「策略 → 局外决策」选择本地优先或仅 SpireAdvisor，在「直播 → 战斗方式」独立配置战斗引擎。

## 构建助手

使用 Python 3.11+、JDK 17、Android SDK Build Tools 37.0.0 与 android-37.2 平台。设置 ANDROID_SDK_ROOT，再进入 android-helper。

已有 0.5.43 构建目录时，复用其 out 中的 payload.zip、payload.json、previous.tsv 和 current.tsv。首次构建时，将 0.5.42 安卓助手 APK 中的 assets/payload.zip 提取为 inputs/previous-payload.zip，按 [权重清单](../tools/AdvisorWeights.json) 将六个文件放在 inputs/models/，运行 `py -3 payload.py` 生成上述四份文件。

运行 `py -3 build.py`，使用自己的 Android 签名为 out/ready.apk 签名。覆盖安装需要和已安装版本使用同一证书。

升级测试位于 test/UpgradeCheck.java，使用上版离线资源中的实际文件检查中断恢复、清理范围和自定义文件保留。
