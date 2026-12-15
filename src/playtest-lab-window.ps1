param(
    [Parameter(Mandatory = $true)][int]$TargetPid,
    [Parameter(Mandatory = $true)][ValidatePattern('^lab-[a-f0-9-]{36}$')][string]$LaunchLabel
)
$ErrorActionPreference = 'Stop'
$process = [Diagnostics.Process]::GetProcessById($TargetPid)
try {
    # Pin this process object before checking its unique launch label or enumerating HWNDs.
    $null = $process.Handle
    $record = Get-CimInstance Win32_Process -Filter "ProcessId=$TargetPid"
    $argument = '(?:^|\s)-mcpPlayerId\s+"?' + [regex]::Escape($LaunchLabel) + '"?(?:\s|$)'
    if ($process.HasExited -or !$record -or $record.CommandLine -notmatch $argument) { exit 2 }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LabPlayerWindow {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr previous, string className, IntPtr title);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr handle, int command);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr handle);
}
'@
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt 3000 -and !$process.HasExited) {
        $handle = [IntPtr]::Zero
        for ($i = 0; $i -lt 256; $i++) {
            $handle = [LabPlayerWindow]::FindWindowEx([IntPtr]::Zero, $handle, 'UnityWndClass', [IntPtr]::Zero)
            if ($handle -eq [IntPtr]::Zero) { break }
            [uint32]$owner = 0
            [void][LabPlayerWindow]::GetWindowThreadProcessId($handle, [ref]$owner)
            if ($owner -ne $TargetPid -or $process.HasExited) { continue }
            if ([LabPlayerWindow]::IsWindowVisible($handle) -and ![LabPlayerWindow]::IsIconic($handle)) { exit 0 }
            # SW_SHOWNOACTIVATE. Unity can present frames while the user's active window keeps focus.
            [void][LabPlayerWindow]::ShowWindowAsync($handle, 4)
        }
        Start-Sleep -Milliseconds 50
    }
    exit 3
} finally {
    $process.Dispose()
}
