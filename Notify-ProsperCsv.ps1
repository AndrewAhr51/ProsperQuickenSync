param(
    [Parameter(Mandatory=$true)][string]$CsvPath,
    [Parameter(Mandatory=$true)][int]$Count
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$icon = New-Object System.Windows.Forms.NotifyIcon
try {
    $icon.Icon = [System.Drawing.SystemIcons]::Information
    $icon.Text = 'ProsperQuickenSync'
    $icon.Visible = $true
    $icon.BalloonTipTitle = 'Prosper CSV ready for Quicken'
    $icon.BalloonTipText = "$Count new transactions exported. Open Exports folder to import into Quicken."
    $icon.BalloonTipIcon = [System.Windows.Forms.ToolTipIcon]::Info
    $icon.ShowBalloonTip(10000)
    Start-Sleep -Seconds 12
} finally {
    $icon.Visible = $false
    $icon.Dispose()
}
