# 旁释 Pangshi

**读英文时就地查词，记下你在这句话里的理解。下次遇见同一个词，找回当时的原句和眉批。**

Windows 11 x64 · 2.2 预览版 · 默认离线查词 · [English](README.en.md) · [安全与隐私](SECURITY.md)

![查找 went，边笺显示读音、go 的过去式和释义](docs/images/form-popup.png)

## 一分钟试读

1. 打开「阅读工作台」，输入 `went`，按 **Ctrl + Enter**。读音对应当前拼写，下面会显示「go 的过去式」。
2. 点星号收藏，在「我的眉批」写下这次的用法。点击保存，或在眉批框中按 **Ctrl + Enter**。
3. 在「边注」搜索 `go`。你能找到收藏的 `went`，也可以给两个词分别写眉批。需要复习时，导出 Markdown 或 Anki TSV。

![在知识库搜索 go，查看 went 当时的语境和个人眉批](docs/images/lemma-search.png)

[工作台全图](docs/images/form.png)和上图均由 WPF 使用合成样本在 125% 缩放下渲染。

## 开始使用

拿到本机预览文件后，双击 `Pangshi-2.2-preview-win-x64.exe` 即可使用。它自带 .NET 运行时，未签名。先核对文件来源和 SHA-256。关闭主窗口后程序保留在系统托盘，双击图标重新打开，右键选择「退出」彻底关闭。

首次使用建议先试离线单词。离线词典支持部分英语词形，整句翻译需要手动开启联网。英语发音、OCR 和部分选区读取取决于系统组件、语言包及目标应用。

|操作|默认入口|使用边界|
|---|---|---|
|跨应用查词|Alt + Q|读取当前应用通过 Windows UI Automation 提供的选区。读取失败时可自行复制，再点「翻译剪贴板」。程序不会模拟复制或自动恢复剪贴板。|
|双语写作预览|Alt + W|需开启联网。核对预览后自行复制、粘贴，原文不自动替换。|
|框选识字|Alt + Shift + S|依赖 Windows OCR。识别文本如需发送到外部服务，请先检查内容。|
|快速找功能|Ctrl + K|在工作台打开命令面板。|

快捷键冲突时到设置里重选。不同应用、权限级别、中文输入法和 OCR 部署方式仍需分别验证。查不到的词、专业义项和多义词请结合上下文复核。比如 `beam` 可能漏掉结构中的「梁」。

## 数据去向

预览版使用独立目录 `%LocalAppData%\ReadingLabProfile`，不会自动迁移旧版词库。历史记录默认开启，可在设置中关闭。个人眉批与自动草稿分开存储。**备份前请从托盘退出，保留整个目录。** 密钥和草稿受当前 Windows 用户保护，拷贝到其他账户不保证可读。

联网翻译使用 MyMemory，提交内容可能长期保留或交由合作方处理。AI 边注有独立的发送按钮，即使显示「离线查词」，主动请求也会发送相关内容。详见[数据和服务边界](SECURITY.md)。

## 从源码构建

准备 Windows 11 x64、.NET 10 SDK、PowerShell 7 和可用的 NuGet 包源。词典已经内置，构建无需另行下载词表。在仓库根目录执行以下命令。

```powershell
dotnet restore tests/Smoke/Smoke.csproj
pwsh -NoProfile -File tools/Test-ReleaseGate.ps1 -NoRestore
pwsh -NoProfile -File tools/Build-Preview.ps1 -Destination .\artifacts\preview
```

最后一步使用新的输出目录，生成单文件程序并在独立目录执行 `--self-check`，检查窗口布局、离线读音、词形和许可通知。若需再次打包，请指定另一个空路径。开发预览可直接运行 `dotnet run --project src/WTG0.SelectionProbe.csproj -c Release`，它会按正常方式使用本地配置和全局快捷键。

[自动化检查](.github/workflows/verify.yml)使用合成数据和模拟网络。私有仓库可手动触发。真实第三方桌面兼容性、全新系统测试和公网 API 使用条件单独验收。

## 权利与反馈

当前仅供内部试用，未授予项目级开源许可。自有代码、试读文字和品牌权属待核，禁止将预览包作为正式版本对外分发。词典和音标按[各自来源和许可](src/Data/SOURCES-LICENSE.txt)处理，运行时通知可从单文件版的「设置 → 关于与开源许可」查阅。

反馈前请阅读[贡献约定](CONTRIBUTING.md)。安全问题请勿发在公开 Issue 中。
