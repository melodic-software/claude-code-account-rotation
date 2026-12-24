# Claude Code requires zero stdout and exit 0 so SubagentStart/SubagentStop hooks never block turns.
# https://code.claude.com/docs/en/hooks
Set-StrictMode -Version Latest
$ErrorActionPreference = 'SilentlyContinue'

function Get-StateDirectory {
    if (-not [string]::IsNullOrWhiteSpace($env:CCAR_HOOK_STATE_DIR)) {
        return $env:CCAR_HOOK_STATE_DIR
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        return (Join-Path $env:LOCALAPPDATA 'ccar-claude-hooks')
    }
    if (-not [string]::IsNullOrWhiteSpace($env:XDG_STATE_HOME)) {
        return (Join-Path $env:XDG_STATE_HOME 'ccar-claude-hooks')
    }
    $localApp = [Environment]::GetFolderPath('LocalApplicationData')
    if (-not [string]::IsNullOrWhiteSpace($localApp)) {
        return (Join-Path $localApp 'ccar-claude-hooks')
    }
    return (Join-Path $HOME '.local/state/ccar-claude-hooks')
}

function Get-SafeSessionId {
    param([string]$Raw)
    if ([string]::IsNullOrWhiteSpace($Raw)) {
        return $null
    }
    $cleaned = [regex]::Replace($Raw, '[^A-Za-z0-9._-]', '')
    $invalid = [string]::IsNullOrEmpty($cleaned) `
        -or $cleaned -eq '.' `
        -or $cleaned -eq '..' `
        -or $cleaned.Contains('..')
    if ($invalid) {
        return $null
    }
    return $cleaned
}

function Invoke-WithSessionLock {
    param(
        [string]$StateDir,
        [string]$SafeId,
        [scriptblock]$Action
    )
    if (-not (Test-Path -LiteralPath $StateDir)) {
        New-Item -ItemType Directory -Path $StateDir -Force | Out-Null
    }
    $lockPath = Join-Path $StateDir ('.' + $SafeId + '.lock')
    $lockStream = $null
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
    while ($null -eq $lockStream) {
        try {
            $lockStream = [System.IO.File]::Open(
                $lockPath,
                [System.IO.FileMode]::OpenOrCreate,
                [System.IO.FileAccess]::ReadWrite,
                [System.IO.FileShare]::None
            )
        } catch [System.IO.IOException] {
            if ([DateTimeOffset]::UtcNow -ge $deadline) {
                return
            }
            Start-Sleep -Milliseconds 20
        }
    }
    try {
        & $Action
    } finally {
        $lockStream.Dispose()
    }
}

function Write-JsonAtomic {
    param([string]$Path, [string]$Json)
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    $tmp = Join-Path $dir ('.' + (Split-Path -Leaf $Path) + '.tmp.' + $PID)
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($tmp, $Json, $utf8NoBom)
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

try {
    $raw = [Console]::In.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($raw)) {
        exit 0
    }

    $data = $raw | ConvertFrom-Json
    $eventName = [string]$data.hook_event_name
    $sessionId = [string]$data.session_id
    $agentId = [string]$data.agent_id
    $hasType = $data.PSObject.Properties['agent_type'] `
        -and -not [string]::IsNullOrWhiteSpace([string]$data.agent_type)
    $agentType = if ($hasType) { [string]$data.agent_type } else { 'unknown' }
    $hasTp = $data.PSObject.Properties['agent_transcript_path'] `
        -and $null -ne $data.agent_transcript_path
    $transcriptPath = if ($hasTp) { [string]$data.agent_transcript_path } else { '' }

    if ([string]::IsNullOrWhiteSpace($sessionId) -or [string]::IsNullOrWhiteSpace($agentId)) {
        exit 0
    }

    $safeId = Get-SafeSessionId -Raw $sessionId
    if ($null -eq $safeId) {
        exit 0
    }

    if ($eventName -ne 'SubagentStart' -and $eventName -ne 'SubagentStop') {
        exit 0
    }

    $stateDir = Get-StateDirectory
    $checkpoint = Join-Path $stateDir ($safeId + '.json')
    if ($eventName -eq 'SubagentStop' -and -not (Test-Path -LiteralPath $checkpoint)) {
        exit 0
    }

    Invoke-WithSessionLock -StateDir $stateDir -SafeId $safeId -Action {
        if ($eventName -eq 'SubagentStart') {
            $now = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
            $interrupted = $false
            $errorType = $null
            $interruptedAt = $null
            $existing = @()

            if (Test-Path -LiteralPath $checkpoint) {
                try {
                    $loaded = Get-Content -LiteralPath $checkpoint -Raw | ConvertFrom-Json
                    if ($null -ne $loaded) {
                        if ($loaded.PSObject.Properties['interrupted']) {
                            $interrupted = [bool]$loaded.interrupted
                        }
                        if ($loaded.PSObject.Properties['error_type']) {
                            $errorType = $loaded.error_type
                        }
                        if ($loaded.PSObject.Properties['interrupted_at']) {
                            $interruptedAt = $loaded.interrupted_at
                        }
                        $hasSubs = $loaded.PSObject.Properties['active_subagents'] `
                            -and $null -ne $loaded.active_subagents
                        if ($hasSubs) {
                            $existing = @(
                                $loaded.active_subagents | Where-Object {
                                    $null -ne $_ -and [string]$_.agent_id -ne $agentId
                                }
                            )
                        }
                    }
                } catch {
                    $existing = @()
                }
            }

            $entry = [ordered]@{
                agent_id              = $agentId
                agent_type            = $agentType
                started_at            = $now
                agent_transcript_path = $transcriptPath
            }
            $updated = @($existing) + @($entry)
            $doc = [ordered]@{
                session_id       = $sessionId
                interrupted      = $interrupted
                error_type       = $errorType
                interrupted_at   = $interruptedAt
                active_subagents = $updated
            }
            $json = $doc | ConvertTo-Json -Depth 6 -Compress
            Write-JsonAtomic -Path $checkpoint -Json $json
        } elseif ($eventName -eq 'SubagentStop') {
            if (-not (Test-Path -LiteralPath $checkpoint)) {
                return
            }
            $loaded = Get-Content -LiteralPath $checkpoint -Raw | ConvertFrom-Json
            if ($null -eq $loaded) {
                return
            }
            $remaining = @()
            $hasSubs = $loaded.PSObject.Properties['active_subagents'] `
                -and $null -ne $loaded.active_subagents
            if ($hasSubs) {
                $remaining = @(
                    $loaded.active_subagents | Where-Object {
                        $null -ne $_ -and [string]$_.agent_id -ne $agentId
                    }
                )
            }
            if ($remaining.Count -eq 0) {
                Remove-Item -LiteralPath $checkpoint -Force -ErrorAction SilentlyContinue
            } else {
                $doc = [ordered]@{
                    session_id       = [string]$loaded.session_id
                    interrupted      = [bool]$loaded.interrupted
                    error_type       = $loaded.error_type
                    interrupted_at   = $loaded.interrupted_at
                    active_subagents = $remaining
                }
                $json = $doc | ConvertTo-Json -Depth 6 -Compress
                Write-JsonAtomic -Path $checkpoint -Json $json
            }
        }
    }
} catch {
    $null = $_
}

exit 0
