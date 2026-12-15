# Standalone mock test under Windows PowerShell 5.1. No desktop calls.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'player-firewall-answer.ps1')

function Reset-Fixture {
    $script:request = @{
        promptId = ('a' * 64); executablePath = 'C:\Project\Build\Game.exe'; projectRoot = 'C:\Project'
        decision = 'allow'; profiles = @('private')
    }
    $script:prompt = @{ promptId = $request.promptId; executableIndex = 0; executablePath = $request.executablePath; supported = $true; actionable = $true }
    $script:controls = @(
        @{name='Private networks'; kind='CheckBox'; profileKey='privateNetwork'; state='unchecked'; enabled=$true; visible=$true},
        @{name='Public networks'; kind='CheckBox'; profileKey='publicNetwork'; state='checked'; enabled=$true; visible=$true},
        @{name='Zugriff zulassen'; kind='Button'; enabled=$true; visible=$true},
        @{name='Abbrechen'; kind='Button'; enabled=$true; visible=$true}
    )
    $script:submitted = @()
    $script:toggles = @()
    $script:scans = 0
    $script:scenario = ''
}
function Read-FirewallDesktop($executables, $projectRoot, $callback) {
    $script:scans++
    $prompts = @($prompt)
    if ($scenario -eq 'duplicate') { $prompts += $prompt }
    if ($scenario -eq 'stack') { $other = $prompt.Clone(); $other.promptId = ('b' * 64); $prompts += $other }
    if ($scenario -eq 'disappear' -and $scans -gt 1) { $prompts = @() }
    foreach ($p in $prompts) { & $callback @{prompt=$p; controls=$controls; window=$null} }
    return @{status='observed'; reason= $(if ($scenario -eq 'partialScan') { 'scan_limit' }); prompts=$prompts}
}
function Set-AnswerToggle($control) {
    $script:toggles += $control.profileKey
    if ($scenario -eq 'ignore') { return }
    $control.state = if ($control.state -eq 'checked') { 'unchecked' } else { 'checked' }
}
function Test-AnswerControls($snapshot, $wanted) { return $scenario -ne 'race' }
function Test-AnswerPath($request) { return $scenario -ne 'missingBuild' }
function Submit-AnswerButton($control) {
    $script:submitted += $control.name
    if ($scenario -eq 'lostReply') { throw 'provider unavailable' }
}
function Check($ok, $description) { if (!$ok) { throw "Mock failed: $description" } }

foreach ($mode in @('stack','decline','missing','duplicate','partialScan','disappear','ignore','race','lostReply','unsupported','unknownCheckbox','ambiguousButton','wrongPath','noProfiles','missingBuild')) {
    Reset-Fixture
    $script:scenario = $mode
    switch ($mode) {
        'decline' { $request.decision = 'decline'; $request.Remove('profiles'); $prompt.actionable = $false }
        'missing' { $request.profiles = @('domain') }
        'unsupported' { $prompt.supported = $false }
        'unknownCheckbox' { $controls += @{kind='CheckBox'; name='Other'; state='checked'; visible=$true; enabled=$true} }
        'ambiguousButton' { $controls += $controls[2] }
        'wrongPath' { $prompt.executablePath = 'C:\Other\Game.exe' }
        'noProfiles' { $request.profiles = @() }
    }
    $answer = Invoke-ScopedFirewallAnswer $request
    Check ($answer.retryAutomatically -eq $false) "$mode retry"
    switch ($mode) {
        'stack' {
            Check ($answer.status -eq 'submitted' -and $submitted.Count -eq 1 -and $submitted[0] -eq 'Zugriff zulassen') "$mode submit"
            Check ($toggles.Count -eq 2 -and $scans -eq 3 -and $controls[0].state -eq 'checked' -and $controls[1].state -eq 'unchecked') "$mode exact profiles"
        }
        'decline' { Check ($answer.reason -eq 'cancel_invoked' -and $submitted[0] -eq 'Abbrechen' -and !$toggles.Count) "$mode cancel" }
        'lostReply' { Check ($answer.status -eq 'outcome_unknown' -and $answer.submissionAttempted -and $submitted.Count -eq 1) "$mode single attempt" }
        default {
            Check ($answer.status -eq 'not_submitted' -and !$answer.submissionAttempted -and !$submitted.Count) "$mode refusal"
            if ($mode -eq 'ignore') { Check ($answer.profilesChanged -eq $false -and $toggles.Count -eq 1) "$mode unchanged on readback" }
            elseif ($mode -eq 'disappear') { Check ($null -eq $answer.profilesChanged -and $toggles.Count -eq 1) "$mode unknown change" }
            elseif ($mode -eq 'race') { Check ($answer.profilesChanged) "$mode confirmed partial change" }
            else { Check (!$toggles.Count) "$mode no changes" }
        }
    }
}
Write-Output 'Firewall answer mock scenarios passed.'
