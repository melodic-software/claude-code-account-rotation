# Silent and always exits 0: Claude Code ignores StopFailure hook output and exit code.
# https://code.claude.com/docs/en/hooks#stopfailure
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

function Get-InstanceUrlFile {
    if (-not [string]::IsNullOrWhiteSpace($env:CCAR_INSTANCE_URL_FILE)) {
        return $env:CCAR_INSTANCE_URL_FILE
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        return (Join-Path $env:LOCALAPPDATA 'claude-code-account-rotation/instance.url')
    }
    if (-not [string]::IsNullOrWhiteSpace($env:XDG_DATA_HOME)) {
        return (Join-Path $env:XDG_DATA_HOME 'claude-code-account-rotation/instance.url')
    }
    $localApp = [Environment]::GetFolderPath('LocalApplicationData')
    if (-not [string]::IsNullOrWhiteSpace($localApp)) {
        return (Join-Path $localApp 'claude-code-account-rotation/instance.url')
    }
    return (Join-Path $HOME '.local/share/claude-code-account-rotation/instance.url')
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

function Test-LoopbackUrl {
    param([string]$Url)
    if ($Url -notmatch '^http://(127\.0\.0\.1|localhost|\[::1\])(:[0-9]+)?/?$') {
        return $false
    }
    try {
        $uri = [Uri]$Url
        $isLocalHost = ($uri.Host -eq '127.0.0.1' -or $uri.Host -eq 'localhost' -or $uri.Host -eq '::1')
        return (
            $uri.Scheme -eq 'http' `
                -and $isLocalHost `
                -and [string]::IsNullOrEmpty($uri.UserInfo) `
                -and $uri.AbsolutePath -eq '/' `
                -and [string]::IsNullOrEmpty($uri.Query) `
                -and [string]::IsNullOrEmpty($uri.Fragment)
        )
    } catch {
        return $false
    }
}

function Invoke-WithSessionLock {
    param(
        [string]$StateDir,
        [string]$SafeId,
        [scriptblock]$Action
    )
    if (-not (Test-Path -LiteralPath $StateDir)) {
        return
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
    $hasSid = $data.PSObject.Properties['session_id'] -and $null -ne $data.session_id
    $sessionId = if ($hasSid) { [string]$data.session_id } else { '' }
    $errorType = 'unknown'
    $hasErrType = $data.PSObject.Properties['error_type'] `
        -and -not [string]::IsNullOrWhiteSpace([string]$data.error_type)
    $hasErr = $data.PSObject.Properties['error'] `
        -and -not [string]::IsNullOrWhiteSpace([string]$data.error)
    if ($hasErrType) {
        $errorType = [string]$data.error_type
    } elseif ($hasErr) {
        $errorType = [string]$data.error
    }

    $now = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    $script:interruptedCount = 0

    $safeId = Get-SafeSessionId -Raw $sessionId
    if ($null -ne $safeId) {
        $stateDir = Get-StateDirectory
        $checkpoint = Join-Path $stateDir ($safeId + '.json')
        if (Test-Path -LiteralPath $checkpoint) {
            Invoke-WithSessionLock -StateDir $stateDir -SafeId $safeId -Action {
                if (-not (Test-Path -LiteralPath $checkpoint)) {
                    return
                }
                $doc = Get-Content -LiteralPath $checkpoint -Raw | ConvertFrom-Json
                $hasSubs = $null -ne $doc `
                    -and $doc.PSObject.Properties['active_subagents'] `
                    -and $null -ne $doc.active_subagents
                if (-not $hasSubs) {
                    return
                }
                $subs = @($doc.active_subagents)
                if ($subs.Count -eq 0) {
                    return
                }
                $updatedSubs = @()
                foreach ($item in $subs) {
                    $hasTp = $item.PSObject.Properties['agent_transcript_path'] `
                        -and $null -ne $item.agent_transcript_path
                    $tp = if ($hasTp) { [string]$item.agent_transcript_path } else { '' }
                    $updatedSubs += [ordered]@{
                        agent_id              = [string]$item.agent_id
                        agent_type            = [string]$item.agent_type
                        started_at            = [string]$item.started_at
                        agent_transcript_path = $tp
                        interrupted           = $true
                        error_type            = $errorType
                        interrupted_at        = $now
                    }
                }
                $updatedDoc = [ordered]@{
                    session_id       = $sessionId
                    interrupted      = $true
                    error_type       = $errorType
                    interrupted_at   = $now
                    active_subagents = $updatedSubs
                }
                $json = $updatedDoc | ConvertTo-Json -Depth 6 -Compress
                Write-JsonAtomic -Path $checkpoint -Json $json
                $script:interruptedCount = $updatedSubs.Count
            }
        }
    }

    $instanceFile = Get-InstanceUrlFile
    if (-not (Test-Path -LiteralPath $instanceFile)) {
        exit 0
    }
    $lines = Get-Content -LiteralPath $instanceFile -TotalCount 2
    if ($null -eq $lines -or @($lines).Count -lt 2) {
        exit 0
    }
    $url = ([string]$lines[0]).Trim()
    $token = ([string]$lines[1]).Trim()
    if ([string]::IsNullOrWhiteSpace($url) -or [string]::IsNullOrWhiteSpace($token)) {
        exit 0
    }
    if (-not (Test-LoopbackUrl -Url $url)) {
        exit 0
    }

    $body = ([ordered]@{
            event                 = 'stop_failure'
            session_id            = $sessionId
            error_type            = $errorType
            timestamp             = $now
            interrupted_subagents = $script:interruptedCount
        }) | ConvertTo-Json -Compress

    $headers = @{
        'Authorization'                  = ('Bearer ' + $token)
        'X-Claude-Code-Account-Rotation' = '1'
    }
    $endpoint = $url.TrimEnd('/') + '/api/events/stop-failure'
    $irmParams = @{
        Uri         = $endpoint
        Method      = 'Post'
        Headers     = $headers
        ContentType = 'application/json'
        Body        = $body
        TimeoutSec  = 2
    }
    $irmCmd = Get-Command Invoke-RestMethod
    if ($irmCmd.Parameters.ContainsKey('NoProxy')) {
        $irmParams['NoProxy'] = $true
    } else {
        [System.Net.WebRequest]::DefaultWebProxy = $null
    }
    Invoke-RestMethod @irmParams | Out-Null
} catch {
    $null = $_
}

exit 0
