# Windows PowerShell 5.1. The Node caller bounds the lifetime of this UIA worker.
. (Join-Path $PSScriptRoot 'player-firewall-observer.ps1')

function Test-AnswerPath($request) {
    if (!(Test-FirewallProjectPath $request.executablePath $request.projectRoot)) { return $false }
    if ($request.decision -eq 'decline') { return $true }
    $dir = [IO.Path]::GetDirectoryName($request.executablePath)
    $name = [IO.Path]::GetFileNameWithoutExtension($request.executablePath)
    foreach ($file in @($request.executablePath, [IO.Path]::Combine($dir,'UnityPlayer.dll'), [IO.Path]::Combine($dir,$name + '_Data','boot.config'))) {
        if (!(Test-FirewallProjectPath $file $request.projectRoot) -or ![IO.File]::Exists($file)) { return $false }
    }
    return $true
}

function Get-AnswerSnapshot($request) {
    $records = New-Object System.Collections.ArrayList
    $collect = { param($record) [void]$records.Add($record) }.GetNewClosure()
    $scan = Read-FirewallDesktop @($request.executablePath) $null $collect
    if ($scan.reason -or $scan.status -ne 'observed') { throw 'complete_scan_unavailable' }
    $matches = @($scan.prompts | Where-Object { $_.promptId -ceq $request.promptId })
    if ($matches.Count -ne 1 -or $null -eq $matches[0].executableIndex -or $matches[0].executableIndex -ne 0 -or
        ![string]::Equals($matches[0].executablePath, $request.executablePath, [StringComparison]::OrdinalIgnoreCase)) { throw 'prompt_stale_or_ambiguous' }
    $selected = @($records | Where-Object { $_.prompt.promptId -ceq $request.promptId })
    if ($selected.Count -ne 1 -or !$selected[0].prompt.supported) { throw 'prompt_unsupported_or_inaccessible' }
    $controls = $selected[0].controls
    if ($request.decision -eq 'decline') {
        $cancel = @($controls | Where-Object {
            $_.kind -eq 'Button' -and ($_.name -replace '&','') -cin @('Cancel','Abbrechen')
        })
        if ($cancel.Count -ne 1 -or !$cancel[0].visible -or !$cancel[0].enabled) { throw 'cancel_button_unavailable' }
        return @{ profiles = @{}; button = $cancel[0]; window = $selected[0].window }
    }
    if (!$selected[0].prompt.actionable) { throw 'prompt_unsupported_or_inaccessible' }
    $items = @{}
    foreach ($control in @($controls | Where-Object { $_.kind -eq 'CheckBox' })) {
        $key = $control.profileKey
        if (!$control.visible -or !$control.enabled -or $key -cnotin @('privateNetwork','publicNetwork','domainNetwork') -or
            $items.ContainsKey($key) -or $control.state -cnotin @('checked','unchecked')) { throw 'profile_controls_unsupported' }
        $items[$key] = $control
    }
    foreach ($profile in $request.profiles) {
        if (!$items.ContainsKey($profile + 'Network')) { throw 'requested_profile_unavailable' }
    }
    $allow = @($controls | Where-Object {
        $_.kind -eq 'Button' -and ($_.name -replace '&','') -cin @('Allow access','Allow Access','Zugriff zulassen')
    })
    if ($allow.Count -ne 1 -or !$allow[0].visible -or !$allow[0].enabled) { throw 'allow_button_unavailable' }
    return @{ profiles = $items; button = $allow[0]; window = $selected[0].window }
}

function Test-AnswerControls($snapshot, $wanted) {
    if (![FirewallObservationDesktop]::IsInteractiveInputDesktop()) { return $false }
    $ownerId = $snapshot.window.Current.ProcessId
    if ($snapshot.window.Current.IsOffscreen -or !$snapshot.window.Current.IsEnabled) { return $false }
    foreach ($control in @($snapshot.profiles.Values) + @($snapshot.button)) {
        $current = $control.element.Current
        if ($current.ProcessId -ne $ownerId -or $current.IsOffscreen -or !$current.IsEnabled) { return $false }
        if ($current.Name -cne $control.name) { return $false }
        if ($control.kind -ne 'CheckBox') { continue }
        $pattern = $control.element.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        $expected = if ($wanted.ContainsKey($control.profileKey)) { 'On' } else { 'Off' }
        if ($pattern.Current.ToggleState.ToString() -cne $expected) { return $false }
    }
    return $true
}

function Set-AnswerToggle($control) {
    $pattern = $control.element.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $pattern.Toggle()
}

function Submit-AnswerButton($control) {
    $pattern = $control.element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
}

function Invoke-ScopedFirewallAnswer($request) {
    $result = [ordered]@{ status = 'not_submitted'; reason = 'invalid_request'; profilesChanged = $false; submissionAttempted = $false; retryAutomatically = $false }
    $mutex = $null
    $locked = $false
    try {
        if (!$request -or $request.promptId -cnotmatch '^[a-fA-F0-9]{64}$' -or
            $request.executablePath -notmatch '^[A-Z]:\\.+\.exe$' -or !$request.projectRoot -or
            $request.decision -cnotin @('allow','decline') -or
            (($request.decision -eq 'allow') -and ($request.profiles -isnot [Array] -or $request.profiles.Count -notin 1,2,3)) -or ($request.decision -eq 'decline' -and $null -ne $request.profiles)) { return $result }
        $wanted = @{}
        foreach ($name in $request.profiles) {
            if ($name -isnot [string] -or $name -cnotin @('private','public','domain') -or $wanted.ContainsKey($name + 'Network')) { return $result }
            $wanted[$name + 'Network'] = $true
        }
        $mutex = [Threading.Mutex]::new($false, ('Local\UnityMcpFirewallAnswer-' + $request.promptId.ToUpperInvariant()))
        try { $locked = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $locked = $true; throw 'previous_action_interrupted' }
        if (!$locked) { throw 'prompt_action_in_progress' }
        $attempted = @{}
        $confirmed = $false
        while ($true) {
            $snapshot = Get-AnswerSnapshot $request
            if (!(Test-AnswerPath $request)) { throw 'player_path_unverified' }
            foreach ($key in $attempted.Keys) {
                if (!$snapshot.profiles.ContainsKey($key)) { throw 'profile_readback_changed' }
                if ($snapshot.profiles[$key].state -ne $attempted[$key]) { $confirmed = $true }
            }
            $result.profilesChanged = $confirmed
            $different = @($snapshot.profiles.Keys | Where-Object {
                ($snapshot.profiles[$_].state -eq 'checked') -ne $wanted.ContainsKey($_)
            } | Sort-Object)
            if (!$different.Count) { break }
            $key = $different[0]
            if ($attempted.ContainsKey($key)) { throw 'profile_readback_changed' }
            $attempted[$key] = $snapshot.profiles[$key].state
            # A provider can apply a change and then throw or time out.
            if (!$confirmed) { $result.profilesChanged = $null }
            Set-AnswerToggle $snapshot.profiles[$key]
        }
        if (!(Test-AnswerControls $snapshot $wanted)) { throw 'profile_readback_changed' }
        $result.submissionAttempted = $true
        Submit-AnswerButton $snapshot.button
        $result.status = 'submitted'
        $result.reason = if ($request.decision -eq 'allow') { 'allow_invoked' } else { 'cancel_invoked' }
    } catch {
        $known = @('player_path_unverified','cancel_button_unavailable','complete_scan_unavailable','prompt_stale_or_ambiguous','prompt_unsupported_or_inaccessible',
            'profile_controls_unsupported','requested_profile_unavailable','allow_button_unavailable','profile_readback_changed',
            'previous_action_interrupted','prompt_action_in_progress')
        $result.reason = if ($_.Exception.Message -in $known) { $_.Exception.Message } else { 'action_inaccessible_or_provider_failed' }
        if ($result.submissionAttempted) { $result.status = 'outcome_unknown' }
    } finally {
        if ($locked) { $mutex.ReleaseMutex() }
        if ($null -ne $mutex) { $mutex.Dispose() }
    }
    return $result
}

if ($MyInvocation.InvocationName -ne '.') {
    $ErrorActionPreference = 'Stop'
    $request = $null
    try { $request = ConvertFrom-Json -InputObject $env:UNITY_MCP_FIREWALL_ANSWER } catch {}
    ConvertTo-Json -Compress -InputObject (Invoke-ScopedFirewallAnswer $request)
}
