# 安卓 0.5.59 内置 ONNX 版

在安卓完整版源码根目录运行。准备 Python 3.11+、.NET 9 和游戏数据目录。

## 用已发布的六个 ONNX 模型重新编译

下载 [0.5.59 安卓 ONNX 完整版](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.59/SpireAutopilot-0.5.59-Android-ONNX-Full.zip)，先按同页 SHA256SUMS.txt 校验压缩包。提取其中 SpireAutopilot/SpireAutopilot.CombatSolver.dll 放入 artifacts/solver/，再执行以下命令。

```sh
python tools/Package-AndroidOnnx.py --base SpireAutopilot-0.5.59-Android-ONNX-Full.zip --solver artifacts/solver/SpireAutopilot.CombatSolver.dll --game /path/to/data_sts2_windows_x86_64 --output artifacts/release
```

脚本从源码编译领航与原生桥接组件，校验 ARM64 运行库、内置扫描器和六个模型。打包结果的 SHA-256 写入 artifacts/package.json。内置扫描器来自 source/AndroidAdvisor.zip，源码包缺少该文件时会从基准包恢复。

## 从原始权重转换战士与猎手

1. 准备 SpireAdvisor 1.9.0 的工作副本，包含 server 与 vocab。设置环境变量 SPIRE_ADVISOR_DIR 指向副本，SPIRE_ADVISOR_TESTS 指向含 test_server.py 的目录。安装 PyTorch、NumPy、ONNX、ONNX Runtime 及服务端依赖。
2. 将 SPIRE_MODELS 指向存放两个原始权重的目录。按 tools/AdvisorWeights.json 中的地址下载 IRONCLAD-dread-v20261228.pt 和 SILENT-dread-u4484-ema.pt。
3. 在工作副本中准备 v0.115.0 词表和 MAP_AHEAD 编码，再导出。导出器会校验源文件哈希并比较三个输入的 PyTorch 和 ONNX 输出。

```sh
python tools/spirit/stage.py /path/to/SpireAdvisor
python tools/onnx/export_models.py IRONCLAD SILENT
python tools/Package-AndroidOnnx.py --base SpireAutopilot-0.5.58-Android-ONNX-Full.zip --solver artifacts/solver/SpireAutopilot.CombatSolver.dll --game /path/to/data_sts2_windows_x86_64 --models artifacts/converted/models --output artifacts/release
```

此命令使用 [0.5.58 热修版](https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v0.5.58/SpireAutopilot-0.5.58-Android-ONNX-Full.zip) 保留另外四份模型，求解器使用 0.5.59 版。若导出工具版本引起战士模型哈希变化，请先核对导出数值及 MAP_AHEAD 编码，再同步 native/LocalPolicy.cs 的战士哈希和打包脚本的模型哈希。若要重新导出全部六名角色，准备清单中全部权重并运行 python tools/onnx/export_models.py。

## 制作安卓增量包

```sh
python tools/onnx/package_update.py SpireAutopilot-0.5.58-Android-ONNX-Full.zip artifacts/release/SpireAutopilot-0.5.59-Android-ONNX-Full.zip artifacts/updates
```

导入增量包时，取消勾选「完整更新」，再选择「使用新 MOD」。
