# OW Translator v0.3.5 Beta · Windows x64

解压整个目录后运行 `OwTranslator.App.exe`。默认便携包需要 Microsoft .NET 10 Desktop Runtime (x64)。首次启动请阅读隐私声明，按 F6 框选守望先锋聊天区，确认后自动启动监控。F5 打开回话条，F7 暂停或继续，F8 显示或隐藏译文。

免费或 AI 模式会把需要翻译的消息正文发送到所选服务。「仅本地词典」模式可离线使用。主便携包不含 OneOCR 或 ONNX 私有/原生组件。Win11 默认优先使用本机 OneOCR；Win10 可在侧栏「词典与 OCR」导入独立的 RapidOCR 扩展包（`OWTranslator-ocr-pack-win-x64.zip`，独立子进程运行），或使用系统 Windows OCR 并安装所需语言能力包。

默认每次启动在后台向 GitHub Releases 检查一次更新，发现新版会提醒，也可在侧栏「关于与更新」手动检查。检查使用已保存的代理，不发送聊天、截图或 API 密钥。完全离线使用时请关闭该页的启动检查并避免手动检查。下载按钮打开浏览器，软件不会自动安装或覆盖文件。

遇到问题时，请在退出前打开「日志与反馈」导出 ZIP。基础日志随游戏监控自动开启，滚动保留最近 2 小时，不含聊天正文、玩家名或截图。排查重翻或漏翻时，请先开启详细诊断（含原文、最终译文及玩家名，按所选容量上限流式写入本地临时会话，默认 128 MiB，暂停监控不中断），可按需勾选关键帧截图并通过页面按钮或游戏内临时热键 Ctrl+Alt+F9 标记此刻，随后导出详细日志。程序不会自动上传，退出时清理临时会话。分享前请检查内容。

悬浮窗支持上、下、左、右优先及原文对照。回话可开启可编辑预览，或点击战术短语，复制后回游戏手动 Ctrl+V。本局记录最多 100 条，仅驻内存。AI 入站可附带 60 秒内最多三条经过滤的历史正文，可在设置关闭。已同意旧版隐私声明的用户升级时继续使用单句外发，可手动开启上下文。登录启动、启动缩到托盘和自动挂靠游戏均为可选。词典支持合并导入和导出 JSON。

Extract the entire folder and run `OwTranslator.App.exe`. The default portable package requires the Microsoft .NET 10 Desktop Runtime (x64). Read the privacy notice, then use F6 to select the Overwatch chat area. Monitoring starts when you confirm the selection. F5 opens the reply bar, F7 pauses or resumes monitoring, and F8 toggles the translation overlay.

Free and AI modes send message bodies to the selected translation service. Local dictionary mode works offline. The main portable package excludes private OneOCR and ONNX binaries. Windows 11 prefers local OneOCR; on Windows 10, you can import the optional RapidOCR extension pack (`OWTranslator-ocr-pack-win-x64.zip`, isolated worker process) under 词典与 OCR, or use Windows OCR with the required language capabilities installed.

The app checks GitHub Releases once in the background on each startup and notifies you of new versions. Manual checking is available under 关于与更新 (About & Updates). Checks use the saved proxy and send no chats, screenshots, or API keys. For fully offline use, disable startup checks on that page and avoid manual checks. Downloads open in your browser. The app does not install or replace files automatically.

Open 日志与反馈 (Logs and feedback) and export a ZIP before quitting. Basic logs retain the last 2 hours in memory and exclude chat text, player names and images. Enable detailed diagnostics before reproducing repeated or missed translations; detailed sessions include original messages, final translations and player names and stream to a temporary disk folder up to the selected capacity (default 128 MiB) and persist across pauses. Keyframe screenshots and moment markers (button or optional in-game Ctrl+Alt+F9 hotkey) are available. Temporary session files are cleaned up on exit. Review exports before sharing. Nothing uploads automatically.

Choose any of four overlay sides and optionally show the original text. The reply bar offers an editable preview and tactical callouts. Paste manually with Ctrl+V in the game. Match history keeps at most 100 translations in memory. Incoming AI requests may include up to three filtered message bodies from the last 60 seconds. You can disable context in Settings. Sign-in startup, tray startup and automatic game monitoring are optional. The glossary supports JSON import and export.
