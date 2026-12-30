# 安卓 0.5.57 内置 ONNX 版的模型转换与打包

## 复用上版模型

在仓库根目录运行，准备 Python 3.11 或更高版本、.NET 9 和本机游戏数据目录。下载 [0.5.56 安卓 ONNX 完整包](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.56/SpireAutopilot-0.5.56-Android-ONNX-Preview.zip)，将本版内置求解器放到 `artifacts/solver`。可从本版安卓完整包提取该 DLL。它包含海克斯模拟修复，构建时使用 `-p:DebugType=None`。

```sh
python tools/Package-AndroidOnnx.py --base SpireAutopilot-0.5.56-Android-ONNX-Preview.zip --solver artifacts/solver/SpireAutopilot.CombatSolver.dll --game /path/to/data_sts2_windows_x86_64 --output artifacts/release
```

脚本核验旧包、求解器和 ARM64 运行库，编译领航与 ONNX 组件，复用六个角色的模型，生成 `SpireAutopilot-0.5.57-Android-ONNX-Full.zip`。

## 重新转换模型

在仓库根目录运行。使用 Python 3.11 或更高版本，安装 PyTorch、NumPy、ONNX、ONNX Runtime 和 SpireAdvisor 服务端依赖。编译需要 .NET 9 和游戏数据目录。

1. 将 `SPIRE_ADVISOR_DIR` 指向包含 `server` 和 `vocab` 的 SpireAdvisor 1.9.0 目录。若单独提供测试工具，将 `SPIRE_ADVISOR_TESTS` 指向该版本含 `test_server.py` 的目录。
2. 将 `SPIRE_MODELS` 指向原始权重目录。脚本会按 `tools/AdvisorWeights.json` 校验六份权重。
3. 运行 `python tools/onnx/export_models.py`，再运行 `python tools/onnx/validate_modes.py`。输出位于 `artifacts/converted`。可通过 `SPIRE_SAMPLES` 指定额外的观测样本目录，文件按 `角色ID-场景.obs` 命名。
4. 将下方命令中的目录改成本机路径。打包程序从原助手版提取扫描器，从 OnnxLib 包提取 ARM64 运行库，并随包保留授权文件。求解器使用上节的发行 DLL。

```sh
python tools/Package-AndroidOnnx.py --base SpireAutopilot-0.5.55-Android-PlayerPower.zip --solver artifacts/solver/SpireAutopilot.CombatSolver.dll --library OnnxLib-v0.1.1-android-arm64.zip --reference SpireAdvisorONNX-v0.4.2-android-touchbar-v3.zip --game /path/to/data_sts2_windows_x86_64 --models artifacts/converted/models --output artifacts/release
```

打包程序逐项校验输出 ZIP，在 `artifacts/package.json` 中记录文件数量、大小和 SHA-256。

## 制作 ONNX 增量包

准备同一渠道新旧两份完整 ZIP，按先旧后新的顺序运行以下命令。输出目录使用空目录，避免覆盖已有发布包。

```sh
python tools/onnx/package_update.py SpireAutopilot-0.5.56-Android-ONNX-Preview.zip artifacts/release/SpireAutopilot-0.5.57-Android-ONNX-Full.zip artifacts/updates
```

脚本核对六个角色的权重和文件清单，按 SHA-256 选出变化的文件，再校验合并结果。若升级涉及删除旧文件，请发布完整包。安装增量包时，在启动器中取消勾选「完整更新」，再选择「使用新 MOD」。
