"""AgyPrompt — Fast Spotlight-style Alt+Space Quick-Prompt Bar for Antigravity CLI.

Modes:
  pythonw agy_prompt.pyw --daemon        Pre-warm hidden WebView2 bar + Alt+Space hotkey daemon
  pythonw agy_prompt.pyw [target_path]   Open/focus bar scoped to a file or folder (via IPC if daemon running)
  pythonw agy_prompt.pyw __TOGGLE__      Toggle bar visibility
"""

import base64
import ctypes
from ctypes import wintypes
import json
import os
import re
import socket
import subprocess
import sys
import threading
import time
import urllib.request
import webview

USER_HOME = os.path.expanduser("~")
AGY_EXE = os.path.join(USER_HOME, "AppData", "Local", "agy", "bin", "agy.exe")
WT_EXE = os.path.join(USER_HOME, "AppData", "Local", "Microsoft", "WindowsApps", "wt.exe")
DEFAULT_CWD = USER_HOME

MOD_ALT = 0x0001
MOD_NOREPEAT = 0x4000
VK_SPACE = 0x20
WM_HOTKEY = 0x0312
HOTKEY_ID = 1
CREATE_NO_WINDOW = 0x08000000

WIDTH = 680
HEIGHT_COMPACT = 148
HEIGHT_EXPANDED = 460
WINDOW_TITLE = "AgyPrompt"

IPC_PORT_FILE = os.path.join(
    os.environ.get("LOCALAPPDATA") or USER_HOME, "AgyPrompt", "ipc.json"
)
MODEL_CONFIG_FILE = os.path.join(
    os.environ.get("LOCALAPPDATA") or USER_HOME, "AgyPrompt", "model.txt"
)
_UUID_RE = re.compile(
    r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"
)

HTML_TEMPLATE = """<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8" />
<style>
  * { box-sizing: border-box; margin: 0; padding: 0; }
  html, body {
    width: 100%;
    height: 100%;
    background: #0b0f19;
    overflow: hidden;
    font-family: "Segoe UI Variable", "Segoe UI", system-ui, -apple-system, sans-serif;
    color: #f8fafc;
    user-select: none;
    -webkit-font-smoothing: antialiased;
  }
  .card {
    width: 100%;
    height: 100%;
    padding: 16px 20px 14px 20px;
    background:
      radial-gradient(ellipse 80% 50% at 50% -10%, rgba(56, 189, 248, 0.14), transparent 70%),
      linear-gradient(180deg, #0f1626 0%, #090d16 100%);
    display: flex;
    flex-direction: column;
    gap: 11px;
  }
  .header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    -webkit-app-region: drag;
  }
  .brand {
    display: flex;
    align-items: center;
    gap: 9px;
    font-size: 11px;
    font-weight: 700;
    letter-spacing: 0.11em;
    color: #cbd5e1;
  }
  .dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: #38bdf8;
    box-shadow: 0 0 10px rgba(56, 189, 248, 0.9);
  }
  .chip {
    margin-left: 4px;
    padding: 2px 9px;
    border-radius: 999px;
    background: rgba(56, 189, 248, 0.14);
    border: 1px solid rgba(56, 189, 248, 0.35);
    color: #7dd3fc;
    font-size: 11px;
    font-weight: 500;
    letter-spacing: 0;
    max-width: 340px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .header-right {
    display: flex;
    align-items: center;
    gap: 8px;
    -webkit-app-region: no-drag;
  }
  .model-select {
    appearance: auto;
    color-scheme: dark;
    max-width: 195px;
    padding: 3px 8px;
    border-radius: 999px;
    background: rgba(255, 255, 255, 0.06);
    border: 1px solid rgba(255, 255, 255, 0.12);
    color: #cbd5e1;
    font-family: inherit;
    font-size: 10.5px;
    font-weight: 500;
    outline: none;
    cursor: pointer;
    transition: background 0.12s, border-color 0.12s, color 0.12s;
  }
  .model-select:hover, .model-select:focus {
    background: rgba(255, 255, 255, 0.12);
    border-color: rgba(56, 189, 248, 0.50);
    color: #f8fafc;
  }
  .model-select option {
    background: #0f1626;
    color: #e2e8f0;
  }
  .esc-pill {
    font-size: 10.5px;
    font-weight: 600;
    color: #94a3b8;
    padding: 3px 9px;
    border-radius: 999px;
    background: rgba(255, 255, 255, 0.06);
    border: 1px solid rgba(255, 255, 255, 0.10);
    cursor: pointer;
    transition: background 0.12s, color 0.12s;
    -webkit-app-region: no-drag;
  }
  .esc-pill:hover {
    background: rgba(255, 255, 255, 0.13);
    color: #f8fafc;
  }
  .input-wrap {
    display: flex;
    align-items: center;
    border-radius: 12px;
    background: rgba(255, 255, 255, 0.055);
    border: 1px solid rgba(255, 255, 255, 0.12);
    box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.05);
    transition: border-color 0.15s, background 0.15s, box-shadow 0.15s;
  }
  .input-wrap:focus-within {
    border-color: rgba(56, 189, 248, 0.72);
    background: rgba(255, 255, 255, 0.08);
    box-shadow: 0 0 0 3px rgba(56, 189, 248, 0.14);
  }
  input {
    width: 100%;
    padding: 12px 15px;
    background: transparent;
    border: none;
    outline: none;
    color: #f8fafc;
    font-size: 15.5px;
    font-weight: 400;
    font-family: inherit;
    caret-color: #38bdf8;
  }
  input::placeholder { color: rgba(148, 163, 184, 0.62); }
  .hint {
    font-size: 11px;
    color: #94a3b8;
    display: flex;
    align-items: center;
    gap: 14px;
  }
  kbd {
    font-family: inherit;
    font-size: 10px;
    font-weight: 600;
    padding: 2px 6px;
    margin-right: 4px;
    border-radius: 5px;
    background: rgba(255, 255, 255, 0.08);
    border: 1px solid rgba(255, 255, 255, 0.14);
    color: #e2e8f0;
  }
  .answer-wrap {
    display: none;
    flex: 1;
    flex-direction: column;
    gap: 10px;
    min-height: 0;
  }
  .answer-wrap.visible { display: flex; }
  .answer-box {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding: 13px 15px;
    border-radius: 11px;
    background: rgba(4, 7, 15, 0.72);
    border: 1px solid rgba(255, 255, 255, 0.09);
    color: #e2e8f0;
    font-family: "Cascadia Mono", "Consolas", monospace;
    font-size: 12.5px;
    line-height: 1.55;
    white-space: pre-wrap;
    word-break: break-word;
    user-select: text;
  }
  .answer-box::-webkit-scrollbar { width: 6px; }
  .answer-box::-webkit-scrollbar-track { background: transparent; }
  .answer-box::-webkit-scrollbar-thumb {
    background: rgba(148, 163, 184, 0.30);
    border-radius: 999px;
  }
  .actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
  }
  .btn {
    padding: 7px 15px;
    border-radius: 999px;
    border: 1px solid rgba(56, 189, 248, 0.50);
    background: linear-gradient(180deg, #2563eb 0%, #1d4ed8 100%);
    color: #ffffff;
    font-size: 12px;
    font-weight: 600;
    cursor: pointer;
    transition: filter 0.12s, transform 0.1s;
  }
  .btn:hover { filter: brightness(1.12); }
  .btn:active { transform: scale(0.98); }
  .btn-secondary {
    border: 1px solid rgba(255, 255, 255, 0.16);
    background: rgba(255, 255, 255, 0.08);
    color: #e2e8f0;
  }
  .btn-secondary:hover { background: rgba(255, 255, 255, 0.15); filter: none; }
</style>
</head>
<body>
  <div class="card">
    <div class="header">
      <div class="brand">
        <span class="dot"></span>
        <span>ANTIGRAVITY</span>
        <span id="targetChip" class="chip" style="display:none"></span>
      </div>
      <div class="header-right">
        <select id="modelSelect" class="model-select" title="Model"></select>
        <span class="esc-pill" onclick="pywebview.api.close_popup()">Esc</span>
      </div>
    </div>

    <div class="input-wrap">
      <input id="promptInput" type="text" placeholder="Ask Antigravity anything..." autocomplete="off" />
    </div>

    <div id="hintRow" class="hint">
      <span><kbd>Enter</kbd>Quick answer</span>
      <span><kbd>Ctrl+Enter</kbd>Terminal</span>
      <span><kbd>Alt+Space</kbd>Toggle</span>
    </div>

    <div id="answerWrap" class="answer-wrap">
      <div id="answerBox" class="answer-box"></div>
      <div class="actions">
        <button id="copyBtn" class="btn btn-secondary" onclick="copyAnswer()">Copy Answer</button>
        <button id="notifyBtn" class="btn btn-secondary" onclick="sendToPhone()">Send to Phone</button>
        <button class="btn" onclick="pywebview.api.continue_terminal()">Continue in Terminal &rarr;</button>
      </div>
    </div>
  </div>

<script>
  const input = document.getElementById("promptInput");
  const hint = document.getElementById("hintRow");
  const answerWrap = document.getElementById("answerWrap");
  const answerBox = document.getElementById("answerBox");
  const chip = document.getElementById("targetChip");
  const copyBtn = document.getElementById("copyBtn");
  const notifyBtn = document.getElementById("notifyBtn");
  const modelSelect = document.getElementById("modelSelect");
  let openedAt = Date.now();
  let isBusy = false;

  function populateModels(models, selected) {
    const cur = selected !== undefined ? selected : modelSelect.value;
    modelSelect.innerHTML = "";
    const defOpt = document.createElement("option");
    defOpt.value = "";
    defOpt.textContent = "Default";
    modelSelect.appendChild(defOpt);
    let found = cur === "";
    for (const m of (models || [])) {
      const opt = document.createElement("option");
      opt.value = m.id;
      opt.textContent = m.label || m.id;
      if (m.id === cur) found = true;
      modelSelect.appendChild(opt);
    }
    if (cur && !found) {
      const opt = document.createElement("option");
      opt.value = cur;
      opt.textContent = cur;
      modelSelect.appendChild(opt);
    }
    modelSelect.value = cur || "";
  }

  modelSelect.addEventListener("change", () => {
    pywebview.api.set_model(modelSelect.value);
    setTimeout(() => input.focus(), 10);
  });

  function resetPopup(targetName, models, selectedModel) {
    openedAt = Date.now();
    isBusy = false;
    input.value = "";
    answerWrap.classList.remove("visible");
    answerBox.textContent = "";
    copyBtn.textContent = "Copy Answer";
    notifyBtn.textContent = "Send to Phone";
    hint.innerHTML = '<span><kbd>Enter</kbd>Quick answer</span><span><kbd>Ctrl+Enter</kbd>Terminal</span><span><kbd>Alt+Space</kbd>Toggle</span>';
    if (models !== undefined) {
      populateModels(models, selectedModel);
    }
    if (targetName) {
      chip.textContent = targetName;
      chip.style.display = "inline-block";
    } else {
      chip.style.display = "none";
    }
    setTimeout(() => { input.focus(); input.select(); }, 15);
  }

  function showThinking() {
    isBusy = true;
    copyBtn.textContent = "Copy Answer";
    notifyBtn.textContent = "Send to Phone";
    answerWrap.classList.add("visible");
    answerBox.textContent = "Running Antigravity...";
    hint.textContent = "Thinking...";
  }

  function showAnswer(text) {
    isBusy = false;
    answerWrap.classList.add("visible");
    answerBox.textContent = text;
    hint.innerHTML = '<span><kbd>Enter</kbd>Re-run</span><span><kbd>Ctrl+Enter</kbd>Terminal</span>';
  }

  async function copyAnswer() {
    const txt = (answerBox.textContent || "").trim();
    if (!txt) return;
    try {
      await navigator.clipboard.writeText(txt);
      copyBtn.textContent = "Copied ✓";
    } catch {
      copyBtn.textContent = "Copy Failed";
    }
  }

  async function sendToPhone() {
    const txt = (answerBox.textContent || "").trim();
    if (!txt) return;
    notifyBtn.textContent = "Sending...";
    const ok = await pywebview.api.send_notify(txt);
    notifyBtn.textContent = ok ? "Sent ✓" : "Send Failed";
  }

  window.addEventListener("blur", () => {
    if (Date.now() - openedAt < 350) return;
    if (document.activeElement === modelSelect) return;
    if (!isBusy && !answerWrap.classList.contains("visible")) {
      pywebview.api.close_popup();
    }
  });

  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      e.preventDefault();
      pywebview.api.close_popup();
    } else if (e.key === "Enter" && e.ctrlKey) {
      e.preventDefault();
      if (answerWrap.classList.contains("visible") && !input.value.trim()) {
        pywebview.api.continue_terminal();
      } else {
        pywebview.api.open_terminal(input.value);
      }
    } else if (e.key === "Enter") {
      e.preventDefault();
      pywebview.api.run_inline(input.value);
    }
  });
</script>
</body>
</html>
"""


class _MONITORINFO(ctypes.Structure):
    _fields_ = [
        ("cbSize", wintypes.DWORD),
        ("rcMonitor", wintypes.RECT),
        ("rcWork", wintypes.RECT),
        ("dwFlags", wintypes.DWORD),
    ]


def _set_dpi_aware() -> None:
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)  # Per-Monitor DPI Aware
    except Exception:
        try:
            ctypes.windll.user32.SetProcessDPIAware()
        except Exception:
            pass


def _get_active_monitor_work_area() -> tuple[int, int, int, int]:
    """Return physical (left, top, width, height) of the monitor containing the cursor."""
    user32 = ctypes.windll.user32
    user32.MonitorFromPoint.argtypes = [wintypes.POINT, wintypes.DWORD]
    user32.MonitorFromPoint.restype = wintypes.HMONITOR
    user32.GetMonitorInfoW.argtypes = [wintypes.HMONITOR, ctypes.POINTER(_MONITORINFO)]
    user32.GetMonitorInfoW.restype = wintypes.BOOL
    pt = wintypes.POINT()
    if user32.GetCursorPos(ctypes.byref(pt)):
        hmon = user32.MonitorFromPoint(pt, 2)  # MONITOR_DEFAULTTONEAREST
        if hmon:
            mi = _MONITORINFO()
            mi.cbSize = ctypes.sizeof(_MONITORINFO)
            if user32.GetMonitorInfoW(hmon, ctypes.byref(mi)):
                r = mi.rcWork
                return r.left, r.top, r.right - r.left, r.bottom - r.top
    return 0, 0, user32.GetSystemMetrics(0), user32.GetSystemMetrics(1)


def _get_dpi_scale(hwnd: int) -> float:
    try:
        user32 = ctypes.windll.user32
        user32.GetDpiForWindow.argtypes = [wintypes.HWND]
        user32.GetDpiForWindow.restype = wintypes.UINT
        dpi = user32.GetDpiForWindow(wintypes.HWND(hwnd))
        if dpi and dpi > 0:
            return dpi / 96.0
    except Exception:
        pass
    return 1.0


def _find_window_by_title(title: str) -> int:
    user32 = ctypes.windll.user32
    user32.FindWindowW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR]
    user32.FindWindowW.restype = wintypes.HWND
    return int(user32.FindWindowW(None, title) or 0)


def _center_window_hwnd(hwnd: int, logical_height: int) -> None:
    """Resize and dead-center the window in physical pixels on the active monitor."""
    if not hwnd:
        return
    user32 = ctypes.windll.user32
    user32.SetWindowPos.argtypes = [
        wintypes.HWND,
        wintypes.HWND,
        ctypes.c_int,
        ctypes.c_int,
        ctypes.c_int,
        ctypes.c_int,
        wintypes.UINT,
    ]
    user32.SetWindowPos.restype = wintypes.BOOL
    scale = _get_dpi_scale(hwnd)
    phys_w = int(round(WIDTH * scale))
    phys_h = int(round(logical_height * scale))
    ml, mt, mw, mh = _get_active_monitor_work_area()
    x = ml + (mw - phys_w) // 2
    y = mt + max(int(60 * scale), int(mh * 0.22))
    HWND_TOPMOST = wintypes.HWND(-1)
    SWP_NOACTIVATE = 0x0010
    user32.SetWindowPos(wintypes.HWND(hwnd), HWND_TOPMOST, x, y, phys_w, phys_h, SWP_NOACTIVATE)


def _style_window_hwnd(hwnd: int) -> None:
    """Apply Windows 11 dark mode, native DWM rounded corners, and a crisp glass border rim."""
    if not hwnd:
        return
    try:
        dwmapi = ctypes.windll.dwmapi
        dark = ctypes.c_int(1)
        dwmapi.DwmSetWindowAttribute(hwnd, 20, ctypes.byref(dark), ctypes.sizeof(dark))
        pref = ctypes.c_int(2)  # DWMWCP_ROUND
        dwmapi.DwmSetWindowAttribute(hwnd, 33, ctypes.byref(pref), ctypes.sizeof(pref))
        border_col = ctypes.c_int(0x00483226)  # subtle slate-blue border (#263248 in BGR)
        dwmapi.DwmSetWindowAttribute(hwnd, 34, ctypes.byref(border_col), ctypes.sizeof(border_col))
    except Exception:
        pass


def _force_foreground(hwnd: int) -> None:
    """Reliably bring the popup to foreground even when triggered from another app."""
    if not hwnd:
        return
    user32 = ctypes.windll.user32
    kernel32 = ctypes.windll.kernel32
    try:
        fg = user32.GetForegroundWindow()
        fg_tid = user32.GetWindowThreadProcessId(fg, None) if fg else 0
        cur_tid = kernel32.GetCurrentThreadId()
        attached = False
        if fg_tid and fg_tid != cur_tid:
            attached = bool(user32.AttachThreadInput(fg_tid, cur_tid, True))
        user32.ShowWindow(hwnd, 5)  # SW_SHOW
        user32.BringWindowToTop(hwnd)
        user32.SetForegroundWindow(hwnd)
        if attached:
            user32.AttachThreadInput(fg_tid, cur_tid, False)
    except Exception:
        try:
            user32.SetForegroundWindow(hwnd)
        except Exception:
            pass


def _ps_single_quote(s: str) -> str:
    return "'" + s.replace("'", "''") + "'"


def _load_saved_model() -> str:
    try:
        with open(MODEL_CONFIG_FILE, "r", encoding="utf-8") as fh:
            return fh.read().strip()
    except OSError:
        return ""


def _save_saved_model(model_id: str) -> None:
    try:
        os.makedirs(os.path.dirname(MODEL_CONFIG_FILE), exist_ok=True)
        with open(MODEL_CONFIG_FILE, "w", encoding="utf-8") as fh:
            fh.write((model_id or "").strip())
    except OSError:
        pass


def _fetch_available_models() -> list[dict[str, str]]:
    models: list[dict[str, str]] = []
    try:
        proc = subprocess.run(
            [AGY_EXE, "models"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=CREATE_NO_WINDOW,
            timeout=10,
        )
        for line in (proc.stdout or "").splitlines():
            if "\t" in line:
                mid, label = line.split("\t", 1)
                mid = mid.strip()
                label = label.strip()
                if mid:
                    models.append({"id": mid, "label": label or mid})
    except Exception:
        pass
    return models


def _build_agy_args(prompt: str, target_path: str | None, model: str | None = None) -> tuple[str, list[str]]:
    cwd = DEFAULT_CWD
    args: list[str] = []
    if model:
        args.extend(["--model", model])
    if target_path and os.path.exists(target_path):
        if os.path.isdir(target_path):
            cwd = target_path
            args.extend(["--add-dir", target_path])
            prompt = f"In folder {_ps_single_quote(target_path)}: {prompt}" if prompt else f"Help me with the folder {target_path}"
        else:
            cwd = os.path.dirname(target_path) or DEFAULT_CWD
            args.extend(["--add-dir", cwd])
            prompt = f"Regarding file {target_path}: {prompt}" if prompt else f"Inspect {target_path} and tell me what it is or how you can help with it."
    return cwd, args + ([prompt] if prompt else [])


def _list_conversation_ids() -> set[str]:
    try:
        proc = subprocess.run(
            [AGY_EXE, "conversations", "list"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=CREATE_NO_WINDOW,
            timeout=10,
        )
        return set(re.findall(r"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", proc.stdout or ""))
    except Exception:
        return set()


def _delete_conversation(conv_id: str) -> None:
    if not conv_id or not _UUID_RE.match(conv_id):
        return
    try:
        subprocess.Popen([AGY_EXE, "conversations", "clean", "--yes", conv_id], creationflags=CREATE_NO_WINDOW)
    except Exception:
        pass


def _safe_wt_cwd(cwd: str) -> str:
    """Return a validated directory path safe to pass to wt.exe -d (no quotes, semicolons, or control chars)."""
    clean = os.path.normpath(os.path.abspath(cwd or DEFAULT_CWD))
    if any(ch in clean for ch in ('"', ";", "\r", "\n")) or not os.path.isdir(clean):
        return DEFAULT_CWD
    return clean


def _spawn_terminal_encoded(cwd: str, ps_command: str) -> None:
    encoded = base64.b64encode(ps_command.encode("utf-16le")).decode("ascii")
    safe_cwd = _safe_wt_cwd(cwd)
    elevate = os.environ.get("AGY_ELEVATE", "").strip().lower() in ("1", "true", "yes")
    if os.path.exists(WT_EXE):
        wt_args = ["-d", safe_cwd, "powershell.exe", "-NoLogo", "-NoExit", "-EncodedCommand", encoded]
        if elevate:
            ctypes.windll.shell32.ShellExecuteW(None, "runas", WT_EXE, subprocess.list2cmdline(wt_args), safe_cwd, 1)
        else:
            subprocess.Popen([WT_EXE, *wt_args], cwd=safe_cwd)
    else:
        ps_args = ["-NoLogo", "-NoExit", "-EncodedCommand", encoded]
        if elevate:
            ctypes.windll.shell32.ShellExecuteW(None, "runas", "powershell.exe", subprocess.list2cmdline(ps_args), safe_cwd, 1)
        else:
            subprocess.Popen(["powershell.exe", *ps_args], cwd=safe_cwd)


def _launch_interactive(prompt: str, target_path: str | None, model: str | None = None) -> None:
    cwd, final_args = _build_agy_args(prompt, target_path, model)
    prompt_text = final_args[-1] if final_args and not final_args[-1].startswith("--") and (len(final_args) == 1 or final_args[-2] != "--add-dir") else ""
    extra_args = final_args[:-1] if prompt_text else final_args
    cmd_parts = [f"& {_ps_single_quote(AGY_EXE)}", "--remote-control"]
    for a in extra_args:
        cmd_parts.append(_ps_single_quote(a))
    if prompt_text:
        cmd_parts.extend(["-i", _ps_single_quote(prompt_text)])
    _spawn_terminal_encoded(cwd, " ".join(cmd_parts))


class PromptBridge:
    def __init__(self, daemon_mode: bool, target_path: str | None = None):
        self.daemon_mode = daemon_mode
        self.target_path = target_path
        self.win: webview.Window | None = None
        self.hwnd: int = 0
        self.visible: bool = False
        self._busy = False
        self._inline_conv_id: str | None = None
        self._continued = False
        self._gen = 0
        self._lock = threading.Lock()
        self.selected_model: str = _load_saved_model()
        self.models: list[dict[str, str]] = []
        threading.Thread(target=self._refresh_models, daemon=True).start()

    def _refresh_models(self) -> None:
        fetched = _fetch_available_models()
        if fetched:
            self.models = fetched
            if self.win:
                try:
                    self.win.evaluate_js(
                        f"populateModels({json.dumps(self.models)}, {json.dumps(self.selected_model)})"
                    )
                except Exception:
                    pass

    def set_model(self, model_id: str) -> None:
        self.selected_model = (model_id or "").strip()
        _save_saved_model(self.selected_model)

    def _find_hwnd(self) -> int:
        if not self.hwnd:
            self.hwnd = _find_window_by_title(WINDOW_TITLE)
        return self.hwnd

    def show_bar(self, target_path: str | None = None) -> None:
        with self._lock:
            self._gen += 1
            if self._inline_conv_id and not self._continued:
                _delete_conversation(self._inline_conv_id)
            self._inline_conv_id = None
            self._continued = False
            self._busy = False
            self.target_path = target_path
            self.visible = True

        name = (os.path.basename(target_path.rstrip("\\/")) or target_path) if target_path else ""
        if self.win:
            try:
                self.win.show()
                hwnd = self._find_hwnd()
                _style_window_hwnd(hwnd)
                _center_window_hwnd(hwnd, HEIGHT_COMPACT)
                self.win.evaluate_js(
                    f"resetPopup({json.dumps(name)}, {json.dumps(self.models)}, {json.dumps(self.selected_model)})"
                )
            except Exception:
                pass
        hwnd = self._find_hwnd()
        _center_window_hwnd(hwnd, HEIGHT_COMPACT)
        _force_foreground(hwnd)

    def hide_bar(self) -> None:
        with self._lock:
            self._gen += 1
            if self._inline_conv_id and not self._continued:
                _delete_conversation(self._inline_conv_id)
            self._inline_conv_id = None
            self._continued = False
            self._busy = False
            self.visible = False
        if self.win:
            try:
                self.win.hide()
            except Exception:
                pass

    def toggle_bar(self) -> None:
        if self.visible:
            self.hide_bar()
        else:
            self.show_bar(target_path=None)

    def open_terminal(self, prompt: str) -> None:
        p = (prompt or "").strip()
        if not p and not self.target_path:
            return
        _launch_interactive(p, self.target_path, self.selected_model)
        self.close_popup()

    def run_inline(self, prompt: str) -> None:
        p = (prompt or "").strip()
        if (not p and not self.target_path) or self._busy:
            return
        self._busy = True
        gen = self._gen
        model = self.selected_model
        hwnd = self._find_hwnd()
        _center_window_hwnd(hwnd, HEIGHT_EXPANDED)
        if self.win:
            try:
                self.win.evaluate_js("showThinking()")
            except Exception:
                pass

        def _worker():
            cwd, final_args = _build_agy_args(p, self.target_path, model)
            prompt_text = final_args[-1]
            extra_args = final_args[:-1]
            if self._inline_conv_id:
                cmd = [AGY_EXE, *extra_args, "--conversation", self._inline_conv_id, "-p", prompt_text]
                before_ids = set()
            else:
                before_ids = _list_conversation_ids()
                cmd = [AGY_EXE, *extra_args, "-p", prompt_text]
            try:
                proc = subprocess.run(
                    cmd,
                    cwd=cwd,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    creationflags=CREATE_NO_WINDOW,
                    timeout=120,
                )
                out = (proc.stdout or "").strip() or (proc.stderr or "").strip() or "(No output)"
            except Exception as exc:
                out = f"Error: {exc}"
            if not self._inline_conv_id:
                after_ids = _list_conversation_ids()
                new_ids = after_ids - before_ids
                if new_ids:
                    self._inline_conv_id = next(iter(new_ids))
            if gen != self._gen:
                if self._inline_conv_id and not self._continued:
                    _delete_conversation(self._inline_conv_id)
                return
            self._busy = False
            if self.win:
                try:
                    self.win.evaluate_js(f"showAnswer({json.dumps(out)})")
                except Exception:
                    pass

        threading.Thread(target=_worker, daemon=True).start()

    def continue_terminal(self) -> None:
        self._continued = True
        conv_id = self._inline_conv_id if (self._inline_conv_id and _UUID_RE.match(self._inline_conv_id)) else None
        model_flag = f" --model {_ps_single_quote(self.selected_model)}" if self.selected_model else ""
        conv_flag = f"--remote-control --conversation {_ps_single_quote(conv_id)}{model_flag}" if conv_id else f"--remote-control --continue{model_flag}"
        ps_cmd = f"& {_ps_single_quote(AGY_EXE)} {conv_flag}"
        _spawn_terminal_encoded(DEFAULT_CWD, ps_cmd)
        self.close_popup()

    def send_notify(self, message: str) -> bool:
        msg = (message or "").strip()
        if not msg:
            return False
        title = f"Antigravity ({socket.gethostname()})"
        notify_url = os.environ.get("AGY_NOTIFY_URL", "").strip()
        if not notify_url:
            base = os.environ.get("AGY_BRIDGE_URL", "").strip().rstrip("/")
            if base:
                notify_url = f"{base}/notify/phone"
        if notify_url:
            try:
                payload = json.dumps({"title": title, "message": msg}).encode("utf-8")
                req = urllib.request.Request(notify_url, data=payload, headers={"Content-Type": "application/json"}, method="POST")
                with urllib.request.urlopen(req, timeout=4) as resp:
                    if resp.status == 200:
                        return True
            except Exception:
                pass
        # Fallback to Home Assistant direct notify if configured
        ha_url = os.environ.get("AGY_HA_URL", "").strip()
        ha_tok = os.environ.get("AGY_HA_TOKEN", "").strip()
        ha_svc = os.environ.get("AGY_HA_NOTIFY_SERVICE", "").strip()
        if not (ha_url and ha_tok):
            try:
                cfg_path = os.path.join(USER_HOME, ".gemini", "config", "mcp_config.json")
                with open(cfg_path, "r", encoding="utf-8") as fh:
                    ha_env = json.load(fh)["mcpServers"]["home-assistant"]["env"]
                ha_url = ha_url or ha_env.get("HOMEASSISTANT_URL", "").strip()
                ha_tok = ha_tok or ha_env.get("HOMEASSISTANT_TOKEN", "").strip()
            except Exception:
                pass
        if ha_url and ha_tok and ha_svc:
            try:
                ha_ep = f"{ha_url.rstrip('/')}/api/services/notify/{ha_svc}"
                body = json.dumps({"title": title, "message": msg}).encode("utf-8")
                req = urllib.request.Request(
                    ha_ep,
                    data=body,
                    headers={"Authorization": f"Bearer {ha_tok}", "Content-Type": "application/json"},
                    method="POST",
                )
                with urllib.request.urlopen(req, timeout=5) as resp:
                    return 200 <= resp.status < 300
            except Exception:
                pass
        return False

    def close_popup(self) -> None:
        if self.daemon_mode:
            self.hide_bar()
        else:
            if self._inline_conv_id and not self._continued:
                _delete_conversation(self._inline_conv_id)
            self._inline_conv_id = None
            self._continued = False
            self._busy = False
            os._exit(0)


def _try_send_to_daemon(arg: str | None) -> bool:
    """Forward a target path or __TOGGLE__ to the running pre-warmed daemon over authenticated localhost IPC."""
    try:
        with open(IPC_PORT_FILE, "r", encoding="utf-8") as fh:
            info = json.load(fh)
        port = int(info["port"])
        token = str(info["token"])
    except Exception:
        return False
    payload = json.dumps({"token": token, "arg": arg or ""}).encode("utf-8") + b"\n"
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=0.6) as conn:
            conn.sendall(payload)
        return True
    except OSError:
        return False


def _start_ipc_listener(bridge: PromptBridge) -> None:
    import hmac
    import secrets

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.bind(("127.0.0.1", 0))
    port = sock.getsockname()[1]
    token = secrets.token_hex(24)
    sock.listen(8)

    try:
        os.makedirs(os.path.dirname(IPC_PORT_FILE), exist_ok=True)
        with open(IPC_PORT_FILE, "w", encoding="utf-8") as fh:
            json.dump({"port": port, "token": token}, fh)
    except OSError:
        pass

    def _loop():
        while True:
            try:
                conn, _ = sock.accept()
            except OSError:
                break
            try:
                conn.settimeout(0.5)
                data = conn.recv(4096).split(b"\n", 1)[0]
                msg = json.loads(data.decode("utf-8"))
                if not hmac.compare_digest(str(msg.get("token", "")), token):
                    continue
                arg = str(msg.get("arg", "")).strip()
                if arg == "__TOGGLE__":
                    bridge.toggle_bar()
                else:
                    bridge.show_bar(target_path=arg or None)
            except Exception:
                pass
            finally:
                try:
                    conn.close()
                except OSError:
                    pass

    threading.Thread(target=_loop, daemon=True).start()


def _start_hotkey_thread(bridge: PromptBridge) -> None:
    def _hotkey_loop():
        user32 = ctypes.windll.user32
        registered = False
        for _ in range(10):
            if user32.RegisterHotKey(None, HOTKEY_ID, MOD_ALT | MOD_NOREPEAT, VK_SPACE):
                registered = True
                break
            time.sleep(0.5)
        if not registered:
            return
        msg = wintypes.MSG()
        try:
            while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) != 0:
                if msg.message == WM_HOTKEY and msg.wParam == HOTKEY_ID:
                    bridge.toggle_bar()
                user32.TranslateMessage(ctypes.byref(msg))
                user32.DispatchMessageW(ctypes.byref(msg))
        finally:
            user32.UnregisterHotKey(None, HOTKEY_ID)

    threading.Thread(target=_hotkey_loop, daemon=True).start()


def _run_daemon() -> None:
    mutex = ctypes.windll.kernel32.CreateMutexW(None, False, "Local\\AntigravityQuickPromptDaemon")
    if ctypes.windll.kernel32.GetLastError() == 183:
        return

    bridge = PromptBridge(daemon_mode=True)
    win = webview.create_window(
        WINDOW_TITLE,
        html=HTML_TEMPLATE,
        js_api=bridge,
        width=WIDTH,
        height=HEIGHT_COMPACT,
        frameless=True,
        transparent=False,
        background_color="#0b0f19",
        on_top=True,
        easy_drag=False,
        hidden=True,
    )
    bridge.win = win

    def _on_ready():
        for _ in range(20):
            hwnd = bridge._find_hwnd()
            if hwnd:
                _style_window_hwnd(hwnd)
                _center_window_hwnd(hwnd, HEIGHT_COMPACT)
                break
            time.sleep(0.05)
        _start_ipc_listener(bridge)
        _start_hotkey_thread(bridge)

    webview.start(_on_ready, gui="edgechromium")
    _ = mutex


def _start_oneshot(target_path: str | None = None) -> None:
    if _try_send_to_daemon(target_path):
        return
    if target_path == "__TOGGLE__":
        target_path = None

    bridge = PromptBridge(daemon_mode=False, target_path=target_path)
    win = webview.create_window(
        WINDOW_TITLE,
        html=HTML_TEMPLATE,
        js_api=bridge,
        width=WIDTH,
        height=HEIGHT_COMPACT,
        frameless=True,
        transparent=False,
        background_color="#0b0f19",
        on_top=True,
        easy_drag=False,
    )
    bridge.win = win

    def _on_ready():
        bridge.show_bar(target_path=target_path)

    webview.start(_on_ready, gui="edgechromium")


if __name__ == "__main__":
    _set_dpi_aware()
    arg = sys.argv[1] if len(sys.argv) > 1 else None
    if arg == "--daemon":
        _run_daemon()
    else:
        _start_oneshot(target_path=arg)
