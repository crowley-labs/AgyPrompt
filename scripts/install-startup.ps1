param(
    [ValidateSet("python", "native")]
    [string]$Mode = "native",
    [switch]$StartNow,
    [switch]$SkipContextMenu
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoDir = Split-Path -Parent $scriptDir
$startupLnk = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup\AgyPrompt.lnk"

$sh = New-Object -ComObject WScript.Shell
$sc = $sh.CreateShortcut($startupLnk)

if ($Mode -eq "native") {
    $exe = Join-Path $repoDir "native\AntigravityPrompt.exe"
    if (-not (Test-Path $exe)) {
        & (Join-Path $repoDir "native\build.ps1")
    }
    $sc.TargetPath = $exe
    $sc.Arguments = "--daemon"
    $sc.WorkingDirectory = Join-Path $repoDir "native"
    $ctxCommandFile = "`"$exe`" `"%1`""
    $ctxCommandBg = "`"$exe`" `"%V`""
} else {
    $pyw = (Get-Command pythonw -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source)
    if (-not $pyw) {
        throw "pythonw.exe not found in PATH. Install Python 3.9+ first."
    }
    $pyScript = Join-Path $repoDir "python\agy_prompt.pyw"
    $sc.TargetPath = $pyw
    $sc.Arguments = "`"$pyScript`" --daemon"
    $sc.WorkingDirectory = Join-Path $repoDir "python"
    $ctxCommandFile = "`"$pyw`" `"$pyScript`" `"%1`""
    $ctxCommandBg = "`"$pyw`" `"$pyScript`" `"%V`""
}

$sc.Description = "AgyPrompt - Alt+Space Quick-Prompt Daemon for Antigravity CLI"
$sc.Save()
Write-Host "Created Startup shortcut ($Mode): $startupLnk"

if (-not $SkipContextMenu) {
    $agyIcon = Join-Path $env:LOCALAPPDATA "agy\bin\agy.exe"
    $keys = @(
        @{ Path = "HKCU:\Software\Classes\*\shell\AskAntigravity"; Cmd = $ctxCommandFile },
        @{ Path = "HKCU:\Software\Classes\Directory\shell\AskAntigravity"; Cmd = $ctxCommandFile },
        @{ Path = "HKCU:\Software\Classes\Directory\Background\shell\AskAntigravity"; Cmd = $ctxCommandBg }
    )
    foreach ($k in $keys) {
        New-Item -Path "$($k.Path)\command" -Force | Out-Null
        Set-ItemProperty -Path $k.Path -Name "(default)" -Value "Ask Antigravity"
        if (Test-Path $agyIcon) {
            Set-ItemProperty -Path $k.Path -Name "Icon" -Value $agyIcon
        }
        Set-ItemProperty -Path "$($k.Path)\command" -Name "(default)" -Value $k.Cmd
    }
    Write-Host "Registered Windows Explorer 'Ask Antigravity' context menu."
}

if ($StartNow) {
    Start-Process -FilePath $sc.TargetPath -ArgumentList $sc.Arguments -WorkingDirectory $sc.WorkingDirectory
    Write-Host "Started AgyPrompt daemon ($Mode)."
}
