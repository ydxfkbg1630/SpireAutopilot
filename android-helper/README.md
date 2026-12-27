# 安卓本地推理助手

准备 .NET 9 和适配 v0.115.0 的游戏程序集，将 STS2_GAME_DATA 指向包含 sts2.dll 的目录。在分支根目录运行以下命令。

```powershell
py -3 android-helper/embed.py ./downloads/SpireAdvisor-v1.9.0-STS2-v0.115.0.zip
dotnet build source/SpireAutopilot.csproj -c Release -p:SpireAndroidBuild=true
dotnet run --project source/tests/AndroidConfigTests.csproj -c Release
```

嵌入资源来自 [SpireAdvisor v1.9.0](https://github.com/YuuLuo/spire-advisor/releases/tag/v1.9.0)。内置推理助手通过本地回环端口 47800 连接模组。

## 构建助手

使用 Python 3.11+、JDK 17、Android SDK Build Tools 37.0.0 与 android-37.2 平台。设置 ANDROID_SDK_ROOT，再进入 android-helper。

将 0.5.42 安卓助手 APK 中的 assets/payload.zip 提取为 inputs/previous-payload.zip，用于复用 ARM64 运行库并生成旧文件清单。按 [权重清单](../tools/AdvisorWeights.json) 将六个文件放在 inputs/models/。运行 `py -3 payload.py` 和 `py -3 build.py`，使用自己的 Android 签名为 out/ready.apk 签名。覆盖安装需要和已安装版本使用同一证书。

升级测试位于 test/UpgradeCheck.java，使用上版离线资源中的实际文件检查中断恢复、清理范围和自定义文件保留。
