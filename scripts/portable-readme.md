# OW Translator v0.3.4 Beta · Windows x64

解压整个目录后运行 `OwTranslator.App.exe`。默认便携包需要 Microsoft .NET 10 Desktop Runtime (x64)。首次启动请阅读隐私声明，按 F6 框选守望先锋聊天区，确认后自动启动监控。F5 打开回话条，F7 暂停或继续，F8 显示或隐藏译文。

免费或 AI 模式会把需要翻译的消息正文发送到所选服务。「仅本地词典」模式可离线使用。包内不含 OneOCR 私有组件。可使用 Windows OCR 并在系统设置安装所需语言包。Windows 10 x64 的实机兼容性仍待验证。

默认每次启动在后台向 GitHub Releases 检查一次更新，发现新版会提醒，也可在侧栏「关于与更新」手动检查。检查使用已保存的代理，不发送聊天、截图或 API 密钥。完全离线使用时请关闭该页的启动检查并避免手动检查。下载按钮打开浏览器，软件不会自动安装或覆盖文件。

需要排查重复翻译、漏翻或延迟时，可在侧栏「调试模式」开启录制。默认关闭，开关仅本次运行有效。录制后停止监控或关闭开关，等待保存完成并打开录制文件夹。录制包含聊天选区截图、OCR 原文和玩家名，仅保存在本机，不自动上传。分享前请检查内容。

悬浮窗支持上、下、左、右优先及原文对照。回话可开启可编辑预览，或点击战术短语，复制后回游戏手动 Ctrl+V。本局记录最多 100 条，仅驻内存。AI 入站可附带 60 秒内最多三条经过滤的历史正文，可在设置关闭。已同意旧版隐私声明的用户升级时继续使用单句外发，可手动开启上下文。登录启动、启动缩到托盘和自动挂靠游戏均为可选。词典支持合并导入和导出 JSON。

Extract the entire folder and run `OwTranslator.App.exe`. The default portable package requires the Microsoft .NET 10 Desktop Runtime (x64). Read the privacy notice, then use F6 to select the Overwatch chat area. Monitoring starts when you confirm the selection. F5 opens the reply bar, F7 pauses or resumes monitoring, and F8 toggles the translation overlay.

Free and AI modes send message bodies to the selected translation service. Local dictionary mode works offline. The package excludes private OneOCR components. Windows OCR uses the recognition languages installed in Windows Settings. Windows 10 x64 compatibility is awaiting device verification.

The app checks GitHub Releases once in the background on each startup and notifies you of new versions. Manual checking is available under 关于与更新 (About & Updates). Checks use the saved proxy and send no chats, screenshots, or API keys. For fully offline use, disable startup checks on that page and avoid manual checks. Downloads open in your browser. The app does not install or replace files automatically.

Use 调试模式 (Debug Mode) in the sidebar to record duplicate translations, missed messages, or latency. Recording is off by default and applies only to the current app session. Stop monitoring or turn recording off, wait for saving to finish, then open the recording folder. Recordings contain chat-region screenshots, OCR text, and player names. Files stay local and are never uploaded automatically. Review them before sharing.

Choose any of four overlay sides and optionally show the original text. The reply bar offers an editable preview and tactical callouts. Paste manually with Ctrl+V in the game. Match history keeps at most 100 translations in memory. Incoming AI requests may include up to three filtered message bodies from the last 60 seconds. You can disable context in Settings. Sign-in startup, tray startup and automatic game monitoring are optional. The glossary supports JSON import and export.
