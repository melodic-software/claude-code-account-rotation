<#
.SYNOPSIS
Optional headless Claude Code workflow supervisor (Windows / PowerShell).

.DESCRIPTION
Wraps `claude -p --session-id <uuid>`, detects rate-limit / StopFailure exits,
waits for an account switch via the local rotation leader (`/api/status`) or
`claude auth status`, and resumes cleanly via:
    claude -p --resume <uuid> --allow-account-switch

All flags passed via `-ClaudeFlags` (or remaining arguments alongside `-Prompt`)
are replayed verbatim on both the initial run and every `--resume` attempt.

.EXAMPLE
& .\hooks\claude-code\claude-loop-wrapper.ps1 `
    -Prompt "Implement feature X" `
    -ClaudeFlags @('--disallowedTools', 'Bash', '--max-budget-usd', '2.50')
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$SessionId = '',
    [string]$Prompt = '',
    [string[]]$ClaudeFlags = @(),
    [int]$MaxRetries = 5,
    [int]$PollIntervalSeconds = 15,
    [int]$WaitTimeoutSeconds = 1800,
    [string]$ResumePrompt = 'Continue the interrupted workflow from where it stopped.',
    [string]$ClaudeBin = 'claude',
    [string]$InstanceFile = '',
    [string]$Side = '',
    [switch]$DisableAccountDialog,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ClaudeArgs = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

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
    return (Join-Path $localApp 'ccar-claude-hooks')
}

function Get-InstanceUrlFile {
    param([string]$OverridePath = '')
    if (-not [string]::IsNullOrWhiteSpace($OverridePath)) {
        return $OverridePath
    }
    if (-not [string]::IsNullOrWhiteSpace($env:CCAR_INSTANCE_URL_FILE)) {
        return $env:CCAR_INSTANCE_URL_FILE
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        return (Join-Path $env:LOCALAPPDATA 'claude-code-account-rotation/instance.url')
    }
    if (-not [string]::IsNullOrWhiteSpace($env:XDG_DATA_HOME)) {
        return (Join-Path $env:XDG_DATA_HOME 'claude-code-account-rotation/instance.url')
    }
    return (Join-Path $HOME '.local/share/claude-code-account-rotation/instance.url')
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

function Get-NonEmptyStringProperty {
    param($Obj, [string]$Name)
    if ($null -eq $Obj -or -not $Obj.PSObject.Properties[$Name]) {
        return $null
    }
    $val = $Obj.$Name
    if ($val -is [string] -and -not [string]::IsNullOrWhiteSpace($val)) {
        return $val
    }
    return $null
}

function Test-SideMatch {
    param(
        $Item,
        [string]$WantSide,
        [string]$LocalSide
    )
    $rawSide = Get-NonEmptyStringProperty -Obj $Item -Name 'side'
    $itemSide = if ($null -ne $rawSide) { $rawSide.Trim().ToLowerInvariant() } else { '' }
    if (-not [string]::IsNullOrEmpty($WantSide)) {
        return ($itemSide -eq $WantSide)
    }
    if (-not [string]::IsNullOrEmpty($LocalSide) -and -not [string]::IsNullOrEmpty($itemSide)) {
        return ($itemSide -eq $LocalSide)
    }
    return $true
}

function Resolve-LeaderAccount {
    param(
        $Resp,
        [string]$TargetSide = ''
    )
    $wantSide = if ([string]::IsNullOrWhiteSpace($TargetSide)) { '' } else { $TargetSide.Trim().ToLowerInvariant() }
    $rawLocalSide = Get-NonEmptyStringProperty -Obj $Resp -Name 'localSide'
    $localSide = if ($null -ne $rawLocalSide) { $rawLocalSide.Trim().ToLowerInvariant() } else { '' }
    $localMachineId = Get-NonEmptyStringProperty -Obj $Resp -Name 'machineId'

    if ($Resp.PSObject.Properties['activeSides'] -and $null -ne $Resp.activeSides) {
        foreach ($item in @($Resp.activeSides)) {
            $sideMid = Get-NonEmptyStringProperty -Obj $item -Name 'machineId'
            $isLocalSide = ($item.PSObject.Properties['isLocal'] -and [bool]$item.isLocal) `
                -or ($null -ne $localMachineId -and $sideMid -eq $localMachineId) `
                -or ($sideMid -eq 'local')
            if (-not $isLocalSide) { continue }
            if (-not (Test-SideMatch -Item $item -WantSide $wantSide -LocalSide $localSide)) { continue }
            $val = Get-NonEmptyStringProperty -Obj $item -Name 'account'
            if ($null -eq $val) {
                $val = Get-NonEmptyStringProperty -Obj $item -Name 'email'
            }
            if ($null -ne $val) { return $val }
        }
    }

    if ($Resp.PSObject.Properties['sides'] -and $null -ne $Resp.sides) {
        foreach ($item in @($Resp.sides)) {
            $isLocal = $item.PSObject.Properties['isLocal'] -and [bool]$item.isLocal
            $isCurrent = $item.PSObject.Properties['current'] -and [bool]$item.current
            if (-not ($isLocal -or $isCurrent)) { continue }
            if (-not (Test-SideMatch -Item $item -WantSide $wantSide -LocalSide $localSide)) { continue }
            $val = Get-NonEmptyStringProperty -Obj $item -Name 'account'
            if ($null -eq $val) {
                $val = Get-NonEmptyStringProperty -Obj $item -Name 'email'
            }
            if ($null -ne $val) { return $val }
        }
    }

    if (-not [string]::IsNullOrEmpty($wantSide) -and $localSide -ne $wantSide) {
        return $null
    }

    $active = Get-NonEmptyStringProperty -Obj $Resp -Name 'activeAccount'
    if ($null -ne $active) {
        return $active
    }
    if ($Resp.PSObject.Properties['liveAccount'] -and $null -ne $Resp.liveAccount) {
        if ($Resp.liveAccount -is [string] -and -not [string]::IsNullOrWhiteSpace($Resp.liveAccount)) {
            return $Resp.liveAccount
        }
        $liveEmail = Get-NonEmptyStringProperty -Obj $Resp.liveAccount -Name 'email'
        if ($null -ne $liveEmail) {
            return $liveEmail
        }
    }
    if ($Resp.PSObject.Properties['live'] -and $null -ne $Resp.live) {
        $liveObjEmail = Get-NonEmptyStringProperty -Obj $Resp.live -Name 'email'
        if ($null -ne $liveObjEmail) {
            return $liveObjEmail
        }
    }
    return $null
}

function Get-CurrentAccountFingerprint {
    param(
        [string]$InstanceFilePath = '',
        [string]$CliBin = 'claude',
        [string]$TargetSide = ''
    )
    $file = Get-InstanceUrlFile -OverridePath $InstanceFilePath
    if (Test-Path -LiteralPath $file) {
        try {
            $lines = Get-Content -LiteralPath $file -TotalCount 2
            if ($null -ne $lines -and @($lines).Count -ge 2) {
                $url = ([string]$lines[0]).Trim()
                $token = ([string]$lines[1]).Trim()
                $validTarget = (-not [string]::IsNullOrWhiteSpace($url)) `
                    -and (-not [string]::IsNullOrWhiteSpace($token)) `
                    -and (Test-LoopbackUrl -Url $url)
                if ($validTarget) {
                    $headers = @{ 'Authorization' = ('Bearer ' + $token) }
                    $irmCmd = Get-Command Invoke-RestMethod
                    $supportsNoProxy = $irmCmd.Parameters.ContainsKey('NoProxy')
                    if (-not $supportsNoProxy) {
                        [System.Net.WebRequest]::DefaultWebProxy = $null
                    }
                    $resp = $null
                    foreach ($route in @('/api/status', '/api/dashboard')) {
                        try {
                            $targetUri = $url.TrimEnd('/') + $route
                            $irmParams = @{
                                Uri        = $targetUri
                                Method     = 'Get'
                                Headers    = $headers
                                TimeoutSec = 3
                            }
                            if ($supportsNoProxy) {
                                $irmParams['NoProxy'] = $true
                            }
                            $resp = Invoke-RestMethod @irmParams
                            if ($null -ne $resp) { break }
                        } catch {
                            $resp = $null
                        }
                    }
                    if ($null -ne $resp) {
                        $resolved = Resolve-LeaderAccount -Resp $resp -TargetSide $TargetSide
                        if ($null -ne $resolved) { return $resolved }
                    }
                }
            }
        } catch {
            $null = $_
        }
    }

    try {
        $authRaw = & $CliBin auth status 2>$null | Out-String
        if (-not [string]::IsNullOrWhiteSpace($authRaw)) {
            $auth = $authRaw | ConvertFrom-Json
            foreach ($prop in @('email', 'accountUuid', 'orgId')) {
                $val = Get-NonEmptyStringProperty -Obj $auth -Name $prop
                if ($null -ne $val) { return $val }
            }
        }
    } catch {
        $null = $_
    }

    return ''
}

function Test-CheckpointInterrupted {
    param([string]$Id)
    $safeId = [regex]::Replace($Id, '[^A-Za-z0-9._-]', '')
    if ([string]::IsNullOrEmpty($safeId)) {
        return $false
    }
    $checkpoint = Join-Path (Get-StateDirectory) ($safeId + '.json')
    if (-not (Test-Path -LiteralPath $checkpoint)) {
        return $false
    }
    try {
        $doc = Get-Content -LiteralPath $checkpoint -Raw | ConvertFrom-Json
        return ($null -ne $doc -and $doc.PSObject.Properties['interrupted'] -and [bool]$doc.interrupted)
    } catch {
        return $false
    }
}

function Test-StderrIndicatesStopFailure {
    param([string]$StderrPath)
    if (-not (Test-Path -LiteralPath $StderrPath)) {
        return $false
    }
    $text = Get-Content -LiteralPath $StderrPath -Raw -ErrorAction SilentlyContinue
    if ([string]::IsNullOrEmpty($text)) {
        return $false
    }
    $pattern = '(?i)rate[ _-]?limit|spend_limit_reached|billing_error|' `
        + 'authentication_failed|usage limit|credit balance|429|quota exceeded'
    return ($text -match $pattern)
}

function Wait-ForAccountSwitch {
    param(
        [string]$PreviousAccount,
        [string]$Id,
        [int]$PollSeconds,
        [int]$TimeoutSeconds,
        [string]$InstanceFilePath = '',
        [string]$CliBin = 'claude',
        [string]$TargetSide = ''
    )
    $label = if ([string]::IsNullOrWhiteSpace($PreviousAccount)) { 'unknown' } else { $PreviousAccount }
    $waitMsg = "[claude-loop-wrapper] Session $Id hit a stop-failure (account=$label). " `
        + "Waiting up to ${TimeoutSeconds}s for account switch..."
    [Console]::Error.WriteLine($waitMsg)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($true) {
        Start-Sleep -Seconds $PollSeconds
        $current = Get-CurrentAccountFingerprint `
            -InstanceFilePath $InstanceFilePath `
            -CliBin $CliBin `
            -TargetSide $TargetSide
        if (-not [string]::IsNullOrWhiteSpace($current) -and $current -ne $PreviousAccount) {
            $switchMsg = "[claude-loop-wrapper] Detected account switch ($label -> $current); " `
                + "resuming session $Id."
            [Console]::Error.WriteLine($switchMsg)
            return $true
        }
        if ([DateTimeOffset]::UtcNow -ge $deadline) {
            $timeoutMsg = "[claude-loop-wrapper] Timed out after ${TimeoutSeconds}s " `
                + 'waiting for account switch.'
            [Console]::Error.WriteLine($timeoutMsg)
            return $false
        }
    }
}

$effectiveFlags = @($ClaudeFlags)
$initialPrompt = ''
if (-not [string]::IsNullOrWhiteSpace($Prompt)) {
    $initialPrompt = $Prompt
    if ($null -ne $ClaudeArgs -and $ClaudeArgs.Count -gt 0) {
        $effectiveFlags += $ClaudeArgs
    }
} elseif ($null -ne $ClaudeArgs -and $ClaudeArgs.Count -eq 1 -and -not $ClaudeArgs[0].StartsWith('-')) {
    $initialPrompt = $ClaudeArgs[0]
} else {
    $errMsg = '[claude-loop-wrapper] Error: pass -Prompt <text> when supplying Claude CLI flags ' `
        + '(so all flags are replayed on --resume).'
    [Console]::Error.WriteLine($errMsg)
    exit 2
}

$targetSide = $Side
if ([string]::IsNullOrWhiteSpace($targetSide) -and -not [string]::IsNullOrWhiteSpace($env:CCAR_SIDE)) {
    $targetSide = $env:CCAR_SIDE
}
if ([string]::IsNullOrWhiteSpace($targetSide)) {
    $isWsl = (-not [string]::IsNullOrWhiteSpace($env:WSL_DISTRO_NAME)) `
        -or (-not [string]::IsNullOrWhiteSpace($env:WSL_INTEROP))
    if ($isWsl) {
        $targetSide = 'wsl'
    }
}

if ([string]::IsNullOrWhiteSpace($SessionId)) {
    $SessionId = [guid]::NewGuid().ToString()
}

if ($DisableAccountDialog) {
    $env:CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG = '1'
}

$stderrLog = [System.IO.Path]::GetTempFileName()
try {
    $attempt = 0
    while ($true) {
        $beforeAccount = Get-CurrentAccountFingerprint `
            -InstanceFilePath $InstanceFile `
            -CliBin $ClaudeBin `
            -TargetSide $targetSide
        [System.IO.File]::WriteAllText($stderrLog, '')

        if ($attempt -eq 0) {
            $invokeArgs = @('-p', '--session-id', $SessionId) `
                + $effectiveFlags + @('--', $initialPrompt)
        } else {
            $invokeArgs = @('-p', '--resume', $SessionId, '--allow-account-switch') `
                + $effectiveFlags + @('--', $ResumePrompt)
        }

        $prevErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & $ClaudeBin @invokeArgs 2>$stderrLog
            $exitCode = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $prevErrorAction
        }
        if (Test-Path -LiteralPath $stderrLog) {
            $errText = Get-Content -LiteralPath $stderrLog -Raw -ErrorAction SilentlyContinue
            if (-not [string]::IsNullOrEmpty($errText)) {
                [Console]::Error.Write($errText)
            }
        }

        $interrupted = Test-CheckpointInterrupted -Id $SessionId
        if ($exitCode -eq 0 -and -not $interrupted) {
            exit 0
        }

        if (-not $interrupted -and -not (Test-StderrIndicatesStopFailure -StderrPath $stderrLog)) {
            exit $exitCode
        }

        if ($attempt -ge $MaxRetries) {
            $maxMsg = "[claude-loop-wrapper] Reached max retries ($MaxRetries) " `
                + "for session $SessionId."
            [Console]::Error.WriteLine($maxMsg)
            if ($exitCode -ne 0) { exit $exitCode } else { exit 1 }
        }

        $switched = Wait-ForAccountSwitch `
            -PreviousAccount $beforeAccount `
            -Id $SessionId `
            -PollSeconds $PollIntervalSeconds `
            -TimeoutSeconds $WaitTimeoutSeconds `
            -InstanceFilePath $InstanceFile `
            -CliBin $ClaudeBin `
            -TargetSide $targetSide
        if (-not $switched) {
            if ($exitCode -ne 0) { exit $exitCode } else { exit 1 }
        }
        $attempt++
    }
} finally {
    Remove-Item -LiteralPath $stderrLog -Force -ErrorAction SilentlyContinue
}
