# OW Translator · Win11 便携版验收记录

2026-12-10，Release / win-x64 / framework-dependent。本机完成了制包审计、双 OCR 后端、故障恢复和真实 GUI 内存采样。**Phase 5B 的 Bing 免费主通道首轮三向直连通过，第二轮 2/3 通过。两轮日志脱敏均通过，MyMemory 独立探测仍受限流。** Win10、真实对局性能及下文列出的项目仍待签收。

## 环境与制品

| 项 | 实际值 |
|---|---|
| 系统 | Windows 11 家庭版中文版 x64，10.0.26300 |
| CPU | AMD Ryzen 9 8945HX，16 核 / 32 逻辑处理器 |
| SDK / 桌面运行时 | .NET SDK 10.0.405 / Microsoft.WindowsDesktop.App 10.0.16 |
| 截图工具 / Windows OCR 语言 | Microsoft.ScreenSketch 11.2610.23.0 / 仅 `zh-Hans-CN` |
| 便携制品 | `dist/OWTranslator-win-x64/`，13 个文件，含 README、MIT LICENSE；ZIP 大小 7,049,485 字节 |
| ZIP SHA-256 | `FE44A3109C0B51BA64452C8B81085E32A575BDD66EB373844EBBF8A75ED67784` |

## 本机实测通过项

构建、回归、制包和免费链数据已按 Phase 5B 更新。下列双 OCR、内存、故障注入与负向发布夹具数据来自同日 Phase 5 验收。

| 检查 | 结果 |
|---|---|
| `dotnet build OwTranslator.sln -c Release` | 4 个项目，0 警告、0 错误，2.12 s（Phase 5B） |
| `dotnet test OwTranslator.sln -c Release` | 1 个测试程序集，总计 620，通过 620，失败 0，跳过 0，8 s（Phase 5B） |
| 发布与审计 | 默认打包、包内裸 `--oneocr-worker` 退出 0。源码、发布目录、ZIP 中四类禁用文件均为 0。另扫整个工作区（含 bin/obj）无 `oneocr*`、`onnxruntime*` 文件。Phase 5B 打包后独立复查最终目录与 ZIP，冒烟程序和便携包的 Core DLL SHA-256 均为 `E4D64BF22BFED286C5299C79E571B106C42DE9DFD8ACCB0E47552E32222F9B11`。 |
| 脚本负向验证 | Windows PowerShell 5.1 下的隔离夹具检出大小写变体、嵌套目录、ZIP 条目及退出码 7；审计失败保留上一版制品。仓库外副本的自包含发布也通过 Worker 检查。 |
| 运行时发现 | GUI 使用本机版本化缓存 `%LocalAppData%\OWTranslator\oneocr\versions\11.2610.23.0-9048c04f462dc1a6\`。故障注入在同一缓存根下的临时 `smoke-<GUID>` 子目录隔离执行、结束清理；组合指纹为 `9048c04f462dc1a673144610d2881421d4630c1eae76845fa7dffb247983f78e`。 |

### 四语 OCR、纯 IPC 与整帧延迟

将 10 张 `501 × 251` BGRA 图像以 Stride 2016、每行填充 12 字节、缩放 1.5× 发送给发布版 Worker。每帧的文字横向移动 1 像素。预热后连续测量，10 帧输出一致（40 行），所有返回框均在原图范围内。

| 输入语言 | OneOCR 实际输出（10/10 帧） | Windows OCR 实际输出（zh-Hans-CN，单帧） |
|---|---|---|
| 英文 | `[Mercy]: I need healing` | `[Mercy]: 丨 need healing` |
| 韩文 | `[Ana]: 힐 좀 주세요` | `[Ana]: 斧 矧` |
| 日文 | `[Genji]:回復をお願いします` | `[Genji]: 回 復 願 、 C 圭` |
| 中文 | `[Mei]:请保护队友` | `[Mei]: 请 保 护 队 友` |

| 测量 | P50 | P95 | 口径 |
|---|---:|---:|---|
| 纯管道 IPC | 0.178 ms | **1.083 ms** | 双进程、当前用户命名管道、生产协议编解码，发送 506,048 字节请求并接收 732 字节四行响应。对端回放固定结果。预热 5 次，计时 10 次，达到本机 ≤2 ms 目标。 |
| 单帧 OCR 端到端 | 84.040 ms | **86.445 ms** | 从调用客户端识别到收到已归一化行，含双向 IPC、缩放和原生推理。输入位图已生成；测量不含桌面捕获、共识或翻译。预热 1 帧，计时 10 帧。 |

百分位采用最近秩法，10 次采样的 P95 为最大值。纯 IPC 的 10 个样本（ms）为 `0.187, 0.190, 1.083, 0.178, 0.188, 0.165, 0.161, 0.154, 0.150, 0.736`。整帧样本为 `86.445, 84.810, 83.218, 82.647, 84.613, 83.601, 84.400, 83.492, 86.044, 84.040`。OneOCR 冷启动至 Ready 用时 863.0 ms。独立 WinRT 调用耗时 24.2 ms，先前的故障测试已使用过 WinRT。本机中文语言包完成未打包进程识别；其余三种语言的输出可见明显识别误差。

### 真实 GUI 与 Worker 内存

启动发布版 GUI，使用只含演示选区、LocalOnly 和 OneOCR 设置的临时测试配置以及本机合成聊天窗。开始前确认用户配置文件不存在，结束后移除本次创建的夹具。按父 PID 找到 GUI 实际创建的 Worker；等待 5 s 后用 `Win32_PerfFormattedData_PerfProc_Process.WorkingSetPrivate` 同步取 10 次样，每次间隔约 1 s。单位为 MiB；合计按每次同屏样本相加。

| 进程 | P50 | 范围 | P95 |
|---|---:|---:|---:|
| 发布版 GUI（PID 34868） | 50.04 | 49.29–52.60 | 52.60 |
| 其 OneOCR Worker（PID 664） | 134.45 | 129.47–221.87 | 221.87 |
| 两进程同期合计 | **184.49** | **178.77–273.07** | **273.07** |

10 次合计分别为 `182.07, 178.77, 180.38, 181.35, 185.54, 184.49, 187.04, 273.07, 189.58, 190.88` MiB。9 次在规格书约 175–250 的参考带内，第 8 次出现峰值。需在指定基线机器复核峰值。独立 10 帧 OCR 微基准中的测试程序 P50 为 25.402 MiB、Worker P50 为 123.996 MiB，两组使用不同的主进程。

### 故障、重启与降级

| 故障注入 | 本机结果 |
|---|---|
| 强杀真实 Worker | PID 30948 被终止，目标帧丢弃；新 PID 33652 恢复，下一帧返回 4 行。自注入计时，`t_fault=20.0 ms`、`t_ready=563.1 ms`、`t_next_sent=563.6 ms`、`t_next_returned=674.4 ms`。 |
| 恢复前连续故障 | 向真实进程注入原生异常退出码 `0xC0000005`，重启后首帧成功前再次终止进程（退出码 1）。OneOCR 进入 OcrUnavailable，Auto 选中 Windows OCR。自第一次终止至兜底 Ready 551.3 ms，至返回 4 行 648.3 ms。新客户端也识别到了隔离缓存中的禁用指纹。 |
| 强杀 Job 宿主 | 只终止父进程 PID 14816，OS 回收其 Worker PID 15096，测试等待子进程退出成功。 |

## Phase 5B 免费链直连复测

使用真实 Release 翻译器、直连、Google 关闭。每条样本新建策略与翻译器，排除术语直译与会话缓存。Bing 页面与 POST 共用 2.2 秒，整链上限 3.0 秒。表中为客户端整链延迟，单位 ms。

| 输入与方向 | 第一轮实际译文 / 耗时 | 第二轮实际译文 / 耗时 |
|---|---|---|
| 韩→中 `다리 아래에서 기다려 주세요.` | 请在桥下等我。 / 1,366 | 请在桥下等。 / 1,495 |
| 日→中 `左の入口を守ってください。` | 请守住左边的入口。 / 1,555 | 请守住左边的入口。 / 1,511 |
| 中→英 `请保护一下辅助` | Please protect the support / 1,390 | 无译文 / 2,999 |

六次会话 GET 均为 200，五次成功的翻译 POST 均为 200。第二轮中→英 GET 用时 352 ms，POST 在约 1,846 ms 后到达通道截止，MyMemory 在剩余约 797 ms 内也未返回 HTTP 状态。另对五次已成功样本独立探测 MyMemory，均为 HTTP 429。两轮冒烟退出码分别为 0、1。五条成功样本通过语义检查。

两轮共派发 18 次 HTTP 请求，收到 18 条诊断记录。逐条核对主机、允许路径及四字段结构（Host、Path、StatusCode、LatencyMs），均无正文、查询串、Token、Cookie 或测试密钥。译文单列在固定验收样本输出中。

调参前 2.0 秒通道预算下共做三轮冷会话（3/3、2/3、2/3）。两次超时后，正式包将 Bing 通道上限设为 2.2 秒。最初的独立 HTTP 探针读到网页字段，但翻译 POST 返回 401；表中结果来自实际 .NET 生产传输。

## 历史基线 · Phase 5 旧路由

测试使用合成正文、全新内存配置、冷会话、`ProxyMode.Direct`、Google 关闭，先排除 L0 词典命中。边界与业务配置相同，免费链总预算 3 s。未使用真实 API Key。

| 正常免费链输入 | Edge 鉴权 | MyMemory 降级 | 真实译文 | 整链延迟 |
|---|---|---|---|---:|
| 韩文 `다리 아래에서 기다려 주세요.` | HTTP 404，621 ms | HTTP 429，1,031 ms | 无 | 1,699 ms |
| 日文 `左の入口を守ってください。` | HTTP 404，541 ms | HTTP 429，982 ms | 无 | 1,525 ms |

独立 MyMemory 探测同样收到 HTTP 429，韩文 963 ms、日文 999 ms。Edge 失败发生在鉴权阶段，未取得 Token 或发起正文翻译 POST。直连链按策略尝试了 MyMemory，但本次未取得可供语义验收的译文。两条样本的 `--free-chain` 综合冒烟退出码为 **1**。

**日志脱敏通过。** 对 6 次真实 HTTP 请求逐条核对派发数和诊断记录数、提供方与主机/路径白名单，以及六字段结构。诊断中没有查询串、明文 `q=`、合成正文或测试密钥标记。

## 复现命令

```powershell
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip
dotnet run --project tests/OwTranslator.Ocr.Smoke -c Release -- .\dist\OWTranslator-win-x64\OwTranslator.App.exe
dotnet run --project tests/OwTranslator.Ocr.Smoke -c Release -- --free-chain
```

两项冒烟为显式命令。带管道参数的 OneOCR Worker 来自指定发布目录。独立测试程序所用 `OwTranslator.Core.dll` 与 `OwTranslator.Ocr.dll` 已分别与发布版比对 SHA-256，字节相同。

## 待目标实机签收

- **目标 Win10 x64**：解压便携包、安装对应桌面运行时及语言包，实测未打包 EXE 的 Windows OCR 完整抓取、识别、显示路径。当前无 Win10 实机通过记录。
- **OW2 性能**：在固定 Win11 6–8 核环境比较开关工具的真实对局平均 FPS 和 1% Low；补 60 s 双进程增量 CPU（非游戏、暂停、静态与动态空闲）、WinOCR 内存及 OneOCR 工作集峰值复测。
- **管线延迟与识别质量**：补真实 `FirstObservedAt` 到接纳/终态 ≤4 s、L0/L1 与 L2 首译分位数。双后端各用 ≥50 条独立标注样本评估框误差、漏拆行、频道与最终解析率，包含混排和已安装的相应语言包。
- **交互与网络**：游戏内实测拖窗、混合 DPI 负坐标多屏、F6/Esc/外切草稿和焦点。用获授权的 DeepSeek Key 测试配置的模型；在目标出口复核冷会话延迟与可用性，并在 MyMemory 限流解除后验收真实兜底译文。
