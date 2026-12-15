# Windows PowerShell 5.1. Reads UI Automation properties and ToggleState only.
# Run in a bounded child process: a UIA provider may stop answering mid-call.
function Get-FirewallProfileKey([string]$name) {
    switch -Regex ($name) {
        '^(?:Private networks?|Private Netzwerke?)\b' { return 'privateNetwork' }
        '^(?:Public networks?|[\u00d6O]ffentliche Netzwerke?)\b' { return 'publicNetwork' }
        '^(?:Domain networks?|Dom[\u00e4a]nennetzwerke?)\b' { return 'domainNetwork' }
    }
}

function Test-FirewallProjectPath([string]$path, [string]$projectRoot) {
    if (!$projectRoot -or !$path -or $path -notmatch '^[a-z]:\\' -or $path.Substring(2) -match '[:*?"<>|/]' -or $path -match '(?:^|\\)\.\.?\\|[ .]\\') { return $false }
    try {
        $root = [IO.Path]::GetFullPath($projectRoot).TrimEnd('\')
        $full = [IO.Path]::GetFullPath($path)
        if ($path -cne $full -or !$full.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { return $false }
        # Walk existing ancestors, including the project root. A missing candidate is
        # normal for a stale prompt. Access denied and reparse points fail closed.
        for ($current = $full; $current.Length -ge $root.Length; $current = [IO.Path]::GetDirectoryName($current)) {
            try {
                if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $false }
            } catch [IO.FileNotFoundException] {} catch [IO.DirectoryNotFoundException] {}
            if ([string]::Equals($current,$root,[StringComparison]::OrdinalIgnoreCase)) { break }
        }
        return $true
    } catch { return $false }
}

function Get-FirewallPromptEvidence($controls, [string[]]$executables, [string]$projectRoot) {
    $controls = @($controls | Where-Object { $_.visible -ne $false })
    $names = @($controls | ForEach-Object { $_.name })
    $body = $names -join ' '
    if ($body -notmatch '(?i)firewall' -or $body -notmatch '(?i)blocked|blockiert|gesperrt') { return }
    if (!@($controls | Where-Object { $_.kind -eq 'Button' -and ($_.name -replace '&','') -match '^(Allow access|Zugriff zulassen)$' }).Count) { return }
    $profile = @{ privateNetwork = 'unknown'; publicNetwork = 'unknown'; domainNetwork = 'unknown' }
    $seen = @{}
    $paths = @()
    for ($i = 0; $i -lt $controls.Count; $i++) {
        $control = $controls[$i]
        $name = $control.name.Trim()
        if ($name -match '^(?:Path|Pfad)\s*:\s*(.*)$') {
            $value = $Matches[1].Trim()
            if (!$value) {
                for ($j = $i + 1; $j -lt $controls.Count; $j++) {
                    if ($controls[$j].kind -in 'Button','CheckBox') { break }
                    $value = $controls[$j].name.Trim()
                    if ($value) { break }
                }
            }
            $paths += $value
        }
        if ($control.kind -ne 'CheckBox') { continue }
        $key = Get-FirewallProfileKey $name
        if (!$key) { continue }
        if (!$seen.ContainsKey($key) -and $control.state -in 'checked','unchecked') { $profile[$key] = $control.state }
        else { $profile[$key] = 'unknown' }
        $seen[$key] = $true
    }
    $index = $null
    $path = $null
    $distinct = @($paths | Select-Object -Unique)
    if ($distinct.Count -eq 1 -and $distinct[0] -match '^(?:[A-Z]:\\|\\\\).+\.exe$' -and $distinct[0] -notmatch '\.\.\.|\u2026') {
        for ($i = 0; $i -lt $executables.Count; $i++) {
            if ([string]::Equals($distinct[0], $executables[$i], [StringComparison]::OrdinalIgnoreCase)) { $index = $i; $path = $executables[$i]; break }
        }
        if ($executables.Count -eq 0 -and (Test-FirewallProjectPath $distinct[0] $projectRoot)) { $path = $distinct[0] }
    }
    [pscustomobject]@{ executableIndex = $index; executablePath = $path; privateNetwork = $profile.privateNetwork; publicNetwork = $profile.publicNetwork; domainNetwork = $profile.domainNetwork }
}

function Test-FirewallPromptActionable([bool]$classic, $controls) {
    if (!$classic) { return $false }
    $checks = @($controls | Where-Object { $_.kind -eq 'CheckBox' })
    $invalid = @($checks | Where-Object { !$_.profileKey -or !$_.visible -or !$_.enabled -or $_.state -notin 'checked','unchecked' })
    if (!$checks.Count -or $invalid.Count) { return $false }
    $duplicates = @($checks | Group-Object { $_.profileKey } | Where-Object { $_.Count -ne 1 })
    $allow = @($controls | Where-Object { $_.kind -eq 'Button' -and ($_.name -replace '&','') -match '^(Allow access|Zugriff zulassen)$' })
    return (!$duplicates.Count -and $allow.Count -eq 1 -and $allow[0].enabled -and $allow[0].visible)
}

function Test-FirewallHost([int]$ownerId) {
    $process = Get-Process -Id $ownerId -ErrorAction Stop
    $system = [Environment]::SystemDirectory
    $windows = [IO.Directory]::GetParent($system).FullName
    try {
        $image = $process.Path
        if (!$image) { throw 'unreadable host' }
        foreach ($dir in @($system, [IO.Path]::Combine($windows, 'SysWOW64'))) {
            foreach ($file in @('rundll32.exe','FirewallControlPanel.exe','SecurityHealthHost.exe')) {
                if (![string]::Equals($image, [IO.Path]::Combine($dir,$file), [StringComparison]::OrdinalIgnoreCase)) { continue }
                if ($file -ne 'rundll32.exe') { return $true }
                # rundll32 is a generic host. Verify its entry point, not merely that
                # FirewallControlPanel.dll happens to be loaded alongside another DLL.
                $cmd = (Get-CimInstance Win32_Process -Filter "ProcessId = $ownerId" -ErrorAction Stop).CommandLine
                if (!$cmd) { throw 'unreadable host' }
                $dll = [Regex]::Escape([IO.Path]::Combine($dir,'FirewallControlPanel.dll'))
                if ($cmd -notmatch ('^\s*(?:"[^"]*rundll32(?:\.exe)?"|[^"\s]*rundll32(?:\.exe)?)\s+"?(?:' + $dll + '|FirewallControlPanel\.dll)"?\s*,\s*ShowNotificationDialogW?(?:\s|$)')) { return $false }
                $modules = @($process.Modules | Where-Object { $_.ModuleName -eq 'FirewallControlPanel.dll' })
                return ($modules.Count -eq 1 -and [string]::Equals($modules[0].FileName, [IO.Path]::Combine($dir,'FirewallControlPanel.dll'), [StringComparison]::OrdinalIgnoreCase))
            }
        }
        return $false
    } finally { $process.Dispose() }
}

# Unrelated windows count only toward the bounded desktop scan, never the
# result page. This lets an exact-file scan reach players beneath older alerts.
function Test-FirewallResultSlot($prompt, [int]$matchingCount, [ref]$unmatchedCount) {
    if (!$prompt.executablePath) {
        $unmatchedCount.Value = [Math]::Min(16, $unmatchedCount.Value + 1)
        return $false
    }
    if ($matchingCount -ge 16) { throw 'result_limit' }
    return $true
}

function Read-FirewallDesktop([string[]]$executables, [string]$projectRoot, [scriptblock]$onMatch) {
    $prompts = New-Object System.Collections.ArrayList
    $unmatchedCount = 0
    $reason = $null
    try {
        if (![Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) { throw 'desktop' }
        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
        if (!('FirewallObservationDesktop' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
public static class FirewallObservationDesktop {
    delegate bool WindowVisitor(IntPtr window, IntPtr unused);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visit, IntPtr unused);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    public static IntPtr[] CandidateWindows(out bool truncated) {
        var output = new List<IntPtr>();
        int count = 0;
        bool limited = false;
        var title = new StringBuilder(128);
        bool complete = EnumWindows(delegate(IntPtr window, IntPtr unused) {
            if (++count > 4096) { limited = true; return false; }
            if (!IsWindowVisible(window)) return true;
            title.Clear();
            if (GetWindowText(window, title, title.Capacity) > 0 && Regex.IsMatch(title.ToString(),
                @"^(Windows Security Alert|Windows[- ]Sicherheitshinweis|Windows[- ]Sicherheitswarnung|Windows Defender Firewall|Windows Defender-Firewall|Windows Security|Windows[- ]Sicherheit)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) {
                if (output.Count >= 64) { limited = true; return false; }
                output.Add(window);
            }
            return true;
        }, IntPtr.Zero);
        if (!complete && !limited) throw new InvalidOperationException("window enumeration incomplete");
        truncated = limited;
        if (count == 0) throw new InvalidOperationException("desktop unavailable");
        return output.ToArray();
    }
    [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("wtsapi32.dll", CharSet=CharSet.Unicode)]
    static extern bool WTSQuerySessionInformation(IntPtr server, int session, int info, out IntPtr buffer, out int length);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, uint size, out uint needed);
    static string Name(IntPtr handle) {
        var b = new StringBuilder(256); uint needed;
        return handle != IntPtr.Zero && GetUserObjectInformation(handle, 2, b, 512, out needed) ? b.ToString() : "";
    }
    public static bool IsInteractiveInputDesktop() {
        IntPtr state; int length;
        // WTS_CURRENT_SESSION, WTSConnectState. Disconnected sessions can still
        // have a WinSta0 desktop whose pending windows aren't on the user's screen.
        if (!WTSQuerySessionInformation(IntPtr.Zero, -1, 8, out state, out length)) return false;
        try { if (length < 4 || Marshal.ReadInt32(state) != 0) return false; }
        finally { WTSFreeMemory(state); }
        if (!String.Equals(Name(GetProcessWindowStation()), "WinSta0", StringComparison.OrdinalIgnoreCase)) return false;
        var input = OpenInputDesktop(0, false, 1);
        if (input == IntPtr.Zero) return false;
        try {
            string current = Name(GetThreadDesktop(GetCurrentThreadId()));
            return current != "" && String.Equals(current, Name(input), StringComparison.OrdinalIgnoreCase);
        } finally { CloseDesktop(input); }
    }
}
'@
        }
        if (![FirewallObservationDesktop]::IsInteractiveInputDesktop()) { throw 'desktop' }
        $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $truncated = $false
        $candidates = [FirewallObservationDesktop]::CandidateWindows([ref]$truncated)
        foreach ($candidate in $candidates) {
            if ($timer.ElapsedMilliseconds -gt 5000) { throw 'limit' }
            $window = [Windows.Automation.AutomationElement]::FromHandle($candidate)
            $info = $window.Current
            if ($info.IsOffscreen) { continue }
            $alertTitle = $info.Name -match '^(?:Windows Security Alert|Windows[- ]Sicherheitshinweis|Windows[- ]Sicherheitswarnung)$'
            if (!(Test-FirewallHost $info.ProcessId)) {
                if ($alertTitle) { $reason = 'unverified_alert_host' }
                continue
            }
            if ($info.Name -match '^(?:Windows Security Alert|Windows[- ]Sicherheitshinweis|Windows[- ]Sicherheitswarnung|Windows Defender Firewall|Windows Defender-Firewall|Windows Security|Windows[- ]Sicherheit)$') {
                $controls = New-Object System.Collections.ArrayList
                $pending = New-Object System.Collections.Stack
                $first = $walker.GetFirstChild($window)
                if ($null -ne $first) { $pending.Push($first) }
                $count = 0
                while ($pending.Count) {
                    if (++$count -gt 160 -or $timer.ElapsedMilliseconds -gt 5000) { throw 'limit' }
                    $item = $pending.Pop()
                    $props = $item.Current
                    $sibling = $walker.GetNextSibling($item)
                    if ($null -ne $sibling) { $pending.Push($sibling) }
                    $child = $walker.GetFirstChild($item)
                    if ($null -ne $child) { $pending.Push($child) }
                    $name = [string]$props.Name
                    if ($name.Length -gt 4096) { throw 'limit' }
                    $kind = $props.ControlType.ProgrammaticName -replace '^ControlType\.', ''
                    $state = 'unknown'
                    if ($kind -eq 'CheckBox') {
                        $toggle = $null
                        if ($item.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$toggle)) {
                            $state = switch ($toggle.Current.ToggleState.ToString()) { 'On' { 'checked' }; 'Off' { 'unchecked' }; default { 'unknown' } }
                        }
                    }
                    $key = if ($kind -eq 'CheckBox') { Get-FirewallProfileKey $name }
                    [void]$controls.Add(@{ name = $name; kind = $kind; state = $state; enabled = $props.IsEnabled; visible = !$props.IsOffscreen; profileKey = $key; element = $item })
                }
                $prompt = Get-FirewallPromptEvidence $controls $executables $projectRoot
                if (!$prompt -and $alertTitle) { $reason = 'unrecognized_alert_controls' }
                if ($null -ne $prompt -and (Test-FirewallResultSlot $prompt $prompts.Count ([ref]$unmatchedCount))) {
                    $owner = Get-Process -Id $info.ProcessId -ErrorAction Stop
                    try { $start = $owner.StartTime.ToUniversalTime().Ticks } finally { $owner.Dispose() }
                    $handle = $info.NativeWindowHandle
                    $path = $prompt.executablePath.ToUpperInvariant()
                    $runtimeId = ($window.GetRuntimeId() -join '.')
                    $identity = '{0}|{1}|{2}|{3}|{4}' -f $info.ProcessId,$start,$handle,$path,$runtimeId
                    $sha = [Security.Cryptography.SHA256]::Create()
                    try {
                        $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identity))
                        $id = [BitConverter]::ToString($bytes).Replace('-','').ToLowerInvariant()
                    } finally { $sha.Dispose() }
                    $classic = $handle -ne 0 -and $runtimeId -and $info.ClassName -eq '#32770'
                    $prompt | Add-Member -NotePropertyName promptId -NotePropertyValue $id
                    $prompt | Add-Member -NotePropertyName supported -NotePropertyValue $classic
                    $prompt | Add-Member -NotePropertyName actionable -NotePropertyValue (Test-FirewallPromptActionable $classic $controls)
                    [void]$prompts.Add($prompt)
                    if ($onMatch) { $null = & $onMatch ([pscustomobject]@{ prompt = $prompt; window = $window; controls = $controls }) }
                }
            }
        }
        if (![FirewallObservationDesktop]::IsInteractiveInputDesktop()) { throw 'desktop' }
        if ($truncated) { $reason = 'candidate_limit' }
    } catch {
        $reason = switch ($_.Exception.Message) {
            'desktop' { 'interactive_desktop_unavailable' }
            'limit' { 'scan_limit' }
            'result_limit' { 'result_limit' }
            default { 'inspection_unavailable' }
        }
    }
    $status = if ($prompts.Count -or $unmatchedCount) { 'observed' } elseif ($reason) { 'unknown' } else { 'none_observed' }
    [pscustomobject]@{ status = $status; scope = 'classic_desktop'; reason = $reason; prompts = @($prompts); unmatchedCount = $unmatchedCount }
}

if ($MyInvocation.InvocationName -ne '.') {
    $ErrorActionPreference = 'Stop'
    $executables = @()
    if ($env:UNITY_MCP_FIREWALL_EXECUTABLES) {
        $executables = @(ConvertFrom-Json $env:UNITY_MCP_FIREWALL_EXECUTABLES)
    }
    Read-FirewallDesktop $executables $env:UNITY_MCP_FIREWALL_PROJECT | ConvertTo-Json -Compress -Depth 4
}
