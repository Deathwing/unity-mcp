$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'player-firewall-observer.ps1')

function Control([string]$name, [string]$kind = 'Text', [string]$state = 'unknown') {
    @{ name = $name; kind = $kind; state = $state; visible = $true; enabled = $true; profileKey = (Get-FirewallProfileKey $name) }
}
function Assert($condition, $message) { if (!$condition) { throw $message } }

$target = 'C:\owned\example.exe'
$controls = @(
    (Control 'Windows Defender Firewall has blocked some features of this app')
    (Control 'Path:')
    (Control $target)
    (Control 'Private networks, such as my home or work network' 'CheckBox' 'unchecked')
    (Control 'Public networks' 'CheckBox' 'checked')
    (Control 'Allow access' 'Button')
)
$result = Get-FirewallPromptEvidence $controls @($target)
Assert (Test-FirewallPromptActionable $true $controls) 'Two distinct English checkbox hashtables should be eligible'
Assert (!(Test-FirewallPromptActionable $true ($controls + (Control 'Private networks' 'CheckBox' 'checked')))) 'Duplicate profiles are ambiguous'
Assert (!(Test-FirewallPromptActionable $true ($controls + (Control 'Other network' 'CheckBox' 'checked')))) 'Unrecognized checkboxes prevent precise selection'
Assert (!(Test-FirewallPromptActionable $true ($controls + (Control 'Allow access' 'Button')))) 'Duplicate allow buttons are ambiguous'
Assert ($result.executableIndex -eq 0) 'Expected exact executable match'
Assert ($result.privateNetwork -eq 'unchecked' -and $result.publicNetwork -eq 'checked' -and $result.domainNetwork -eq 'unknown') 'Unexpected network profile states'
$result = Get-FirewallPromptEvidence ($controls + (Control 'Private networks' 'CheckBox' 'checked')) @($target)
Assert ($result.privateNetwork -eq 'unknown') 'Ambiguous checkboxes must remain unknown'
$controls[2] = Control 'C:\...\example.exe'
$result = Get-FirewallPromptEvidence $controls @($target)
Assert ($null -eq $result.executableIndex) 'A truncated path cannot identify a program'
$controls[2] = Control 'C:\other\example.exe'
$result = Get-FirewallPromptEvidence $controls @($target)
Assert ($null -eq $result.executableIndex) 'A shared basename cannot identify a program'
$german = @(
    (Control 'Die Windows Defender Firewall hat einige Features dieser App blockiert.')
    (Control "Pfad: $target")
    (Control 'Private Netzwerke' 'CheckBox' 'unchecked')
    (Control (([char]0xd6).ToString() + 'ffentliche Netzwerke') 'CheckBox' 'checked')
    (Control 'Zugriff zulassen' 'Button')
)
$result = Get-FirewallPromptEvidence $german @($target)
Assert (Test-FirewallPromptActionable $true $german) 'Two distinct German checkbox hashtables should be eligible'
Assert ($result.executableIndex -eq 0 -and $result.publicNetwork -eq 'checked') 'German controls should expose equivalent evidence'
$project = [IO.Path]::GetFullPath($PSScriptRoot)
$stale = [IO.Path]::Combine($project,'missing-observer-fixture','player.exe')
$german[1] = Control "Pfad: $stale"
$result = Get-FirewallPromptEvidence $german @($target) $project
Assert ($null -eq $result.executablePath) 'An exact executable scope excludes project siblings'
$unmatched = 0
for ($i = 0; $i -lt 36; $i++) {
    $german[1] = Control "Pfad: $project\build-$i\player.exe"
    $sibling = Get-FirewallPromptEvidence $german @($target) $project
    Assert (!(Test-FirewallResultSlot $sibling 0 ([ref]$unmatched))) 'A sibling cannot occupy a targeted result slot'
}
$german[1] = Control "Pfad: $target"
$match = Get-FirewallPromptEvidence $german @($target) $project
Assert ((Test-FirewallResultSlot $match 0 ([ref]$unmatched)) -and $unmatched -eq 16) 'Exact match remains available beneath 36 unrelated alerts'
Assert (Test-FirewallResultSlot $match 15 ([ref]$unmatched)) 'The sixteenth match belongs on page one'
$reason = $null
try { $null = Test-FirewallResultSlot $match 16 ([ref]$unmatched) } catch { $reason = $_.Exception.Message }
Assert ($reason -eq 'result_limit') 'Excess matching prompts must mark the retained page as partial'
$german[1] = Control "Pfad: $stale"
$result = Get-FirewallPromptEvidence $german @() $project
Assert ($result.executablePath -ceq $stale -and $null -eq $result.executableIndex) 'A stale prompt can identify a full executable path inside its project'
$german[1] = Control "Pfad: ${project}-unrelated\player.exe"
$result = Get-FirewallPromptEvidence $german @() $project
Assert ($null -eq $result.executablePath) 'An adjacent directory is outside the project'
$german[1] = Control "Pfad: $project\..\outside.exe"
$result = Get-FirewallPromptEvidence $german @() $project
Assert ($null -eq $result.executablePath) 'Traversal cannot attribute an executable to a project'
$german[1] = Control "Pfad: $stale"
$result = Get-FirewallPromptEvidence ($german + (Control "Pfad: $target")) @($target) $project
Assert ($null -eq $result.executablePath) 'Conflicting paths cannot provide identity'
Assert ($null -eq (Get-FirewallPromptEvidence @((Control 'Firewall options')) @($target))) 'A settings window cannot identify a consent prompt'
Write-Output 'Firewall observer evidence checks passed.'
