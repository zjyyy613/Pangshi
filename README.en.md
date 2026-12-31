<img src="src/Assets/Pangshi.png" alt="Pangshi" width="72" />

# Pangshi

Look up a word where you are reading, save a note in context and find it again by the original spelling or its base form. [中文](README.md)

**[Download Pangshi 2.2.1 for Windows 11 x64](https://github.com/zjyyy613/Pangshi/releases/download/v2.2.1/Pangshi-2.2.1-win-x64.exe)** · [Release notes and checksums](https://github.com/zjyyy613/Pangshi/releases/tag/v2.2.1)

Offline dictionary by default. The unsigned, self-contained EXE includes the .NET runtime. Verify the download and read the [terms](TERMS.md) on first launch.

![The local word card for went shows its pronunciation and the base form go](docs/images/form-popup.png)

1. Launch Pangshi. Enter **went** and press Ctrl+Enter.
2. Star the entry. Type a personal note and press Ctrl+Enter in the note editor.
3. Search for **go** in the library to find the saved entry. Notes on the two spellings stay separate. Export to Markdown or Anki TSV when needed.

[Workspace](docs/images/form.png) · [Library](docs/images/lemma-search.png). These are WPF renders with synthetic content at 125% scaling.

Alt+Q reads selections exposed through Windows UI Automation. If that fails, copy the text yourself and explicitly request a clipboard lookup. Alt+W offers an online writing preview with manual copy and paste. Alt+Shift+S invokes Windows OCR. Support depends on application, permission level and language components. Closing the workspace hides it. Exit from the system tray.

The separate local profile is stored under `%LocalAppData%\ReadingLabProfile`. Local lookup can miss specialist meanings and ambiguous forms. To use OpenAI for translation, choose the official preset in Settings, enter your own API key, keep GPT translation checked and save. Enable online translation after switching providers. The preset uses `gpt-4.1-mini` and the same credentials for notes and writing. [API usage is billed separately](https://help.openai.com/en/articles/8156019). Failed GPT translations never fall back to MyMemory.

Without GPT selected, online translation sends text to MyMemory, which may retain it and involve external partners. Explicit AI requests send content to the configured provider independently of the translation switch. See [security and privacy](SECURITY.md).

## Build and check

Use PowerShell 7 and the .NET 10 SDK on Windows with a working NuGet source. Processed dictionary data is included. Choose a fresh destination each time.

```powershell
dotnet restore tests/Smoke/Smoke.csproj
pwsh -NoProfile -File tools/Test-ReleaseGate.ps1 -NoRestore
pwsh -NoProfile -File tools/Build-Preview.ps1 -Destination .\artifacts\preview
```

The packaging script runs the standalone executable with `--self-check` before copying it to the destination. Cross-application behavior and clean-machine compatibility require separate validation.

© 2026 zjyyy613. The official Windows build is free to use. The source is available for inspection. Brand rights are reserved and no project-wide open-source license is granted. The [dictionary notices](src/Data/SOURCES-LICENSE.txt) cover their respective data layers.
