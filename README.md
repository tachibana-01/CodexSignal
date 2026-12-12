# CodexSignal

CodexSignal is a Windows companion for Codex Desktop. It adds a compact status bar to the Work composer so you can see input and output tokens, cache hit rate, and remaining context while you work. The app reads Codex's local records and supports active and historical chats.

## Download

[Download v1.0.2 for Windows x64](https://github.com/tachibana-01/CodexSignal/releases/download/v1.0.2/CodexSignal-v1.0.2-win-x64.zip) · [SHA-256](https://github.com/tachibana-01/CodexSignal/releases/download/v1.0.2/CodexSignal-v1.0.2-win-x64.zip.sha256) · [Release notes](https://github.com/tachibana-01/CodexSignal/releases/tag/v1.0.2)

If upgrading, exit the previous copy from the CodexSignal tray menu first. Select **Extract All** on the ZIP and double-click **CodexSignal.exe** in the extracted folder. Keep the files together. The .NET runtime is included.

## Use CodexSignal

1. Open a Work chat in Codex Desktop and launch CodexSignal. The status bar appears between the permission and model controls when CodexSignal identifies the composer.
2. Click the bar to see session totals, usage for the current turn, the most recent verified model request, and recorded timing for turns and tools.
3. Right-click the bar while Codex is in the foreground to switch between session totals and current-turn usage. Click the CodexSignal icon in the Windows notification area to change the displayed metrics, theme, tooltips, or language.

CodexSignal follows the active chat by default. To pin a local chat, copy its link in Codex with **Ctrl+Alt+L** and paste it into **Pin a chat** in CodexSignal settings. Select **Follow active chat** and save to resume following. A dash means CodexSignal is waiting for a verified reading. [Codex Desktop commands](https://learn.chatgpt.com/docs/app/commands#deep-links)

In settings you can enable **Start with ChatGPT Desktop**. Launch CodexSignal from its executable before turning this on. If you move the app, launch it once from the new location to update the startup path.

When the last ChatGPT Desktop window closes or hides to the tray, CodexSignal hides its status bar and tray icon and pauses collection. It resumes when a host window reopens and exits when the host process ends. A minimized window still counts as open.

The interface is available in English, 简体中文, 繁體中文, and 日本語. By default, it follows the Windows display language when supported and uses English otherwise.

## Build from source

Install Git and the .NET 10 SDK on Windows x64. To use the status bar, open a Work chat in Codex Desktop. [Download the .NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

    git clone https://github.com/tachibana-01/CodexSignal.git
    cd CodexSignal
    dotnet build .\src\CodexSignal\CodexSignal.csproj -c Release

Open the executable from PowerShell or File Explorer. Keep it with the other files in its output folder.

    .\src\CodexSignal\bin\Release\net10.0-windows\CodexSignal.exe

The .NET SDK restores the NuGet dependency during the build.

## Local data

CodexSignal reads local Codex session records to calculate the usage shown in the status bar. It stores settings in `%LOCALAPPDATA%\CodexSignal\settings.json`. Optional diagnostic logging is managed from the notification area menu and writes to `%LOCALAPPDATA%\CodexSignal\diagnostics.log`.

## License and credits

CodexSignal is distributed under the [MIT License](LICENSE).

CodexSignal adapts portions of the log reader and token formatting from CodexTokenOverlay. The original copyright and MIT license, along with the notices for ZstdSharp.Port and Zstandard, are included in the source and copied into the build output. [Third-party notices](src/CodexSignal/Telemetry/THIRD-PARTY-NOTICE.txt)

The implementation also drew on references for active-chat detection and composer placement. [codex-usage-hud](https://github.com/Justin-147/codex-usage-hud/blob/b341923d93b60c51ceba61768d064febec2170b9/backend.js#L241-L278) · [codex-statusbar](https://github.com/dongyue-19/codex-statusbar/blob/17f0ddd25512b9a823b56a37da325d36ca53971f/src/CodexStatusbar/ComposerDock.cs#L473-L702)
