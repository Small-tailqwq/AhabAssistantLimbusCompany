# 仓库目录

根目录承载 .NET 解决方案、公共构建配置和项目入口文档。

| 位置 | 用途 |
|---|---|
| `src/AALC.Core` | 业务规则与不可变配置 |
| `src/AALC.Runtime` | 生产流程、外部效果接口、配置和录制 |
| `src/AALC.Vision.Templates` | 可独立发布的 OpenCV 模板识别与邮件观察 |
| `src/AALC.Vision` | 在模板之上的 OCR、图谱与截图回归，依赖 ONNX Runtime |
| `src/AALC.Platform.Windows` | Windows 窗口、输入、截图与分身 |
| `src/AALC.Platform.Android` | macOS 入口使用的 ADB 设备发现、截图与触控 |
| `src/AALC.Desktop`、`src/AALC.Cli` | Avalonia 与命令行入口 |
| `src/AALC.Mcp` | stdio MCP 服务，通过当前用户管道连接桌面端 |
| `modules/DesktopClone` | 可复用的桌面分身模块：生命周期、Windows 实现、net48 RDP 宿主与测试 |
| `tests/AALC.Core.Tests` | 确定性 xUnit 测试 |
| `tests/screenshots` | 截图测试集的 JSON 定义，图片位于外部数据目录 |
| `scenarios` | 合成场景与配置示例 |
| `assets` | 图片与模型资源 |
| `scripts` | 当前构建、logo 生成、Agent 指引与 notes 校验 |
| `tools/diagnostics` | 独立的日志、录制和模型诊断工具 |
| `.agents/skills`、`.agents/notes` | 可执行验证探针、模型与长期决策记录 |

Python 旧版保存在 `ahab` 分支；当前 GitHub Actions 入口位于 `.github/workflows/`。

`.agents/skills/verify-*/` 保存 TLA+ 模型与生产探针；统一入口为 `scripts/run_guidance_probes.ps1`。Claude 通过根 `CLAUDE.md` 读取 `AGENTS.md`。

本机产物分为：`artifacts/` 构建输出，`logs/` 诊断日志与人工截图，`data/local-archive/` 整理存档，`issues/` issue 原始证据。这些位置均被忽略。真实游戏录制、profile 和截图以 `AALC_DATA_ROOT` / `EvidencePaths` 为准，详见 [应用说明](application.md)。
