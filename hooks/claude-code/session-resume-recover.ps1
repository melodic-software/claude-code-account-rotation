# SessionStart stdout is injected into Claude's context, so clean runs emit 0 bytes.
# https://code.claude.com/docs/en/hooks#sessionstart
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

function Get-FieldOrDefault {
    param($Obj, [string]$Name, [string]$DefaultValue)
    $present = $Obj.PSObject.Properties[$Name] `
        -and -not [string]::IsNullOrWhiteSpace([string]$Obj.$Name)
    if ($present) {
        return [string]$Obj.$Name
    }
    return $DefaultValue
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

function Format-SubagentLine {
    param($Item)
    $aid = Get-FieldOrDefault -Obj $Item -Name 'agent_id' -DefaultValue 'unknown'
    $atype = Get-FieldOrDefault -Obj $Item -Name 'agent_type' -DefaultValue 'unknown'
    $tp = Get-FieldOrDefault -Obj $Item -Name 'agent_transcript_path' -DefaultValue ''
    if (-not [string]::IsNullOrEmpty($tp)) {
        return "- $aid ($atype) transcript=$tp"
    }
    return "- $aid ($atype)"
}

try {
    $raw = [Console]::In.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($raw)) {
        exit 0
    }

    $data = $raw | ConvertFrom-Json
    $source = if ($data.PSObject.Properties['source']) { [string]$data.source } else { '' }
    if ($source -ne 'resume' -and $source -ne 'fork') {
        exit 0
    }

    $sessionId = if ($data.PSObject.Properties['session_id']) { [string]$data.session_id } else { '' }
    $safeId = Get-SafeSessionId -Raw $sessionId
    if ($null -eq $safeId) {
        exit 0
    }

    $stateDir = Get-StateDirectory
    $checkpoint = Join-Path $stateDir ($safeId + '.json')
    if (-not (Test-Path -LiteralPath $checkpoint)) {
        exit 0
    }

    $script:outputLines = @()
    Invoke-WithSessionLock -StateDir $stateDir -SafeId $safeId -Action {
        if (-not (Test-Path -LiteralPath $checkpoint)) {
            return
        }
        $doc = Get-Content -LiteralPath $checkpoint -Raw | ConvertFrom-Json
        $isInterrupted = $null -ne $doc `
            -and $doc.PSObject.Properties['interrupted'] `
            -and [bool]$doc.interrupted
        if (-not $isInterrupted) {
            return
        }

        $subs = @()
        if ($doc.PSObject.Properties['active_subagents'] -and $null -ne $doc.active_subagents) {
            $subs = @($doc.active_subagents)
        }
        if ($subs.Count -eq 0) {
            return
        }

        $errorType = Get-FieldOrDefault -Obj $doc -Name 'error_type' -DefaultValue 'stop_failure'
        $interruptedAt = Get-FieldOrDefault -Obj $doc -Name 'interrupted_at' -DefaultValue 'unknown'

        Remove-Item -LiteralPath $checkpoint -Force -ErrorAction SilentlyContinue

        $headerPrefix = "[ccar-recovery] Previous turn stopped ($errorType at $interruptedAt);"
        if ($subs.Count -eq 1) {
            $script:outputLines = @(
                "$headerPrefix 1 interrupted subagent:",
                (Format-SubagentLine -Item $subs[0]),
                'Verify partial results or re-run the interrupted subagent before continuing.'
            )
        } elseif ($subs.Count -eq 2) {
            $script:outputLines = @(
                "$headerPrefix 2 interrupted subagents:",
                (Format-SubagentLine -Item $subs[0]),
                (Format-SubagentLine -Item $subs[1]),
                'Verify partial results or re-run interrupted subagents before continuing.'
            )
        } else {
            $extra = @()
            for ($i = 2; $i -lt $subs.Count; $i++) {
                $item = $subs[$i]
                $aid = Get-FieldOrDefault -Obj $item -Name 'agent_id' -DefaultValue 'unknown'
                $atype = Get-FieldOrDefault -Obj $item -Name 'agent_type' -DefaultValue 'unknown'
                $tp = Get-FieldOrDefault -Obj $item -Name 'agent_transcript_path' -DefaultValue ''
                if (-not [string]::IsNullOrWhiteSpace($tp)) {
                    $extra += "${aid}(${atype}):${tp}"
                } else {
                    $extra += "${aid}(${atype})"
                }
            }
            $overflow = $subs.Count - 2
            $secondLine = Format-SubagentLine -Item $subs[1]
            $extraSummary = $extra -join ', '
            $script:outputLines = @(
                "$headerPrefix $($subs.Count) interrupted subagents:",
                (Format-SubagentLine -Item $subs[0]),
                "$secondLine (+$overflow more: $extraSummary)",
                'Verify partial results or re-run interrupted subagents before continuing.'
            )
        }
    }

    if ($script:outputLines.Count -gt 0) {
        [Console]::Out.Write(($script:outputLines -join "`n") + "`n")
    }
} catch {
    $null = $_
}

exit 0
