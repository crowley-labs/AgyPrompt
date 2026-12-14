$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"

if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc (.NET Framework 4.x is required)."
}

$outExe = Join-Path $dir "AntigravityPrompt.exe"
& $csc /nologo /target:winexe /optimize+ `
  /out:"$outExe" `
  /r:"$wpf\PresentationCore.dll" `
  /r:"$wpf\PresentationFramework.dll" `
  /r:"$wpf\WindowsBase.dll" `
  /r:"System.Xaml.dll" `
  (Join-Path $dir "AntigravityPrompt.cs")

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
Write-Host "Built: $outExe"
