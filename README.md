# AgyPrompt

A Spotlight-style **`Alt+Space`** frosted-glass quick-prompt bar for the [Antigravity CLI (`agy`)](https://antigravity.google/) on Windows 10/11.

Press **`Alt+Space`** anywhere to toggle the floating prompt bar, ask a quick inline question (with optional file/folder context via Windows Explorer's right-click **Ask Antigravity** menu), copy the answer, or press **`Ctrl+Enter`** to hand the conversation off to an interactive Windows Terminal session with `--remote-control`.

## Two Editions Included

| Edition | Path | Best for |
|---|---|---|
| **Native WPF (.NET)** *(Default)* | `native/AntigravityPrompt.cs` | Zero third-party dependencies, `<5 ms` toggle latency, named-pipe IPC; compiles with Windows' built-in .NET Framework 4 `csc.exe`. |
| **Python (WebView2)** | `python/agy_prompt.pyw` | Works out of the box even when Windows Smart App Control blocks unsigned local `.exe` files (runs via signed `pythonw.exe`). |

## Requirements

- **Windows 10 / 11**
- **Antigravity CLI (`agy`)** installed at `%LOCALAPPDATA%\agy\bin\agy.exe`
- **Native edition:** Built-in Windows .NET Framework 4.x (`csc.exe`)
- **Python edition:** Python 3.9+ and `pip install -r python/requirements.txt` (`pywebview`)

## Quick Start

### Native WPF Edition

```powershell
git clone https://github.com/crowley-labs/AgyPrompt.git
cd AgyPrompt
powershell -ExecutionPolicy Bypass -File .\native\build.ps1
.\native\AntigravityPrompt.exe --daemon
```

### Python Edition (Smart App Control Friendly)

```powershell
pip install -r python\requirements.txt
pythonw python\agy_prompt.pyw --daemon
```

### Auto-Start & Explorer Context Menu (`Ask Antigravity`)

```powershell
# Native WPF edition (default)
powershell -ExecutionPolicy Bypass -File .\scripts\install-startup.ps1 -Mode native -StartNow

# Or Python edition (recommended if Windows Smart App Control is enabled)
powershell -ExecutionPolicy Bypass -File .\scripts\install-startup.ps1 -Mode python -StartNow
```

Pass `-SkipContextMenu` if you do not want the Explorer right-click menu registered.

## Optional Environment Variables

- `AGY_ELEVATE=1` — Launch interactive Windows Terminal sessions elevated (`runas`) in the Python edition.
- `AGY_BRIDGE_URL=http://<host>:<port>` (or `AGY_NOTIFY_URL=http://<host>:<port>/notify/phone`) — Target endpoint for the **Send to Phone** button (POSTs `{"title": "Antigravity (<HOSTNAME>)", "message": "..."}`).
- `AGY_HA_NOTIFY_SERVICE=<mobile_app_service_name>` — Optional Home Assistant `notify.<service>` fallback when `AGY_HA_URL`/`AGY_HA_TOKEN` (or `~/.gemini/config/mcp_config.json`) are configured.

## Keyboard Shortcuts

- **`Alt+Space`** — Toggle the quick-prompt bar open / closed (single-instance enforced)
- **`Enter`** — Run quick inline prompt via `agy -p`
- **`Ctrl+Enter`** — Continue inline conversation (or start interactive session) in Windows Terminal with `--remote-control`
- **`Esc`** — Dismiss popup and clean up temporary inline conversation

## Project Structure

```text
AgyPrompt/
├── native/
│   ├── AntigravityPrompt.cs    # Native WPF acrylic edition (named-pipe IPC + user-only DACL)
│   └── build.ps1               # Compiles AntigravityPrompt.exe with built-in csc.exe
├── python/
│   ├── agy_prompt.pyw          # WebView2 frosted-glass quick-prompt bar & Alt+Space daemon
│   └── requirements.txt        # pywebview
├── scripts/
│   └── install-startup.ps1     # Adds Windows Startup shortcut & Explorer context menu
└── LICENSE                     # MIT
```

## License

[MIT](LICENSE)

*Developed with AI assistance and tested on Windows 11.*
