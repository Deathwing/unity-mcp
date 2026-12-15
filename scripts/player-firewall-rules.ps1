# Observe explicit program rules in the local ActiveStore. Additional rule
# conditions and Windows filtering policy determine actual network access.
$ErrorActionPreference = 'Stop'
$WarningPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
$result = [ordered]@{ status = 'unavailable'; rules = @(); truncated = $false }

try {
    $program = $env:UNITY_MCP_FIREWALL_PROGRAM
    if ($program -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\]+\\[^\\]+\\)' -or
        $program.IndexOfAny([IO.Path]::GetInvalidPathChars()) -ge 0 -or
        $program -match '[*?]') {
        throw 'Expected a fully qualified Windows program path.'
    }
    $program = [IO.Path]::GetFullPath($program)
    $limit = 16
    # Stream application filters so exact comparison also works with literal
    # brackets in filenames and environment variables in stored program paths.
    $rules = @(Get-NetFirewallApplicationFilter -All -PolicyStore ActiveStore -ErrorAction Stop |
        Where-Object {
            $candidate = [Environment]::ExpandEnvironmentVariables([string]$_.Program)
            [string]::Equals($candidate.Replace('/', '\'), $program, [StringComparison]::OrdinalIgnoreCase)
        } | ForEach-Object {
            Get-NetFirewallRule -AssociatedNetFirewallApplicationFilter $_ -PolicyStore ActiveStore -ErrorAction Stop
        } | Select-Object -First ($limit + 1))

    $result.truncated = $rules.Count -gt $limit
    $result.rules = @(foreach ($rule in ($rules | Select-Object -First $limit)) {
        $protocol = $null
        try {
            $port = Get-NetFirewallPortFilter -AssociatedNetFirewallRule $rule -PolicyStore ActiveStore -ErrorAction Stop |
                Select-Object -First 1
            if ($null -ne $port.Protocol) { $protocol = [string]$port.Protocol }
        } catch {
            # The rule itself was observable even if the protocol was not.
        }
        [ordered]@{
            action = [string]$rule.Action
            direction = [string]$rule.Direction
            profiles = @(([string]$rule.Profile -split ',\s*') | Where-Object { $_ })
            enabled = switch ([string]$rule.Enabled) {
                'True' { $true }
                'False' { $false }
                default { $null }
            }
            protocol = $protocol
        }
    })
    $result.status = 'observed'
} catch {
    $result.status = 'unavailable'
}
ConvertTo-Json -InputObject $result -Compress -Depth 4
