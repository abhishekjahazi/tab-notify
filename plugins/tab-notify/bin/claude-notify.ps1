# Claude Code -> Windows notifications for every event that matters.
# Called by hooks in ~/.claude/settings.json; the hook JSON arrives on stdin and its
# hook_event_name decides the message. Every event is logged to notify.log.
#
# Options (environment variables):
#   CLAUDE_NOTIFY_QUIET_WHEN_FOCUSED=1  skip popups while a Windows Terminal window is in front
#   CLAUDE_NOTIFY_SUBAGENTS=0           no popup when a sub-agent finishes
param([string]$Kind = '', [switch]$Force)

$ErrorActionPreference = 'SilentlyContinue'
[Console]::InputEncoding = [Text.Encoding]::UTF8
$raw = ''
if ([Console]::IsInputRedirected) { $raw = [Console]::In.ReadToEnd() }
$p = $null
if ($raw) { try { $p = $raw | ConvertFrom-Json } catch { } }
if ($p -and $p.hook_event_name) { $Kind = [string]$p.hook_event_name }
if (-not $Kind) { $Kind = 'Stop' }

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$logDir = Join-Path $env:LOCALAPPDATA 'ClaudeNotify'; New-Item -ItemType Directory -Force $logDir | Out-Null
$logFile = Join-Path $logDir 'notify.log'
function E([int]$cp) { [char]::ConvertFromUtf32($cp) }
function Write-Log([string]$msg) {
    try {
        if ((Test-Path $logFile) -and (Get-Item $logFile).Length -gt 512KB) { Move-Item $logFile "$logFile.old" -Force }
        Add-Content -Path $logFile -Value ("{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), $msg) -Encoding UTF8
    } catch { }
}
function Short([string]$s, [int]$n = 180) {
    if (-not $s) { return '' }
    $s = $s -replace '```[\s\S]*?```', '[code]' -replace '[`*#>|_]+', '' -replace '\[([^\]]+)\]\([^)]+\)', '$1' -replace '\s+', ' '
    $s = $s.Trim(); if ($s.Length -gt $n) { $s = $s.Substring(0, $n - 3).TrimEnd() + '...' }
    $s
}
function First-Text($obj, [string[]]$names) {
    if (-not $obj) { return '' }
    foreach ($n in $names) { $v = $obj.$n; if ($v -and "$v".Trim()) { return [string]$v } }
    ''
}
function Describe-Tool($name, $in) {
    $detail = First-Text $in @('command', 'file_path', 'notebook_path', 'url', 'pattern', 'path', 'query', 'description', 'prompt', 'skill')
    if (-not $detail -and $in) {
        $first = $in.PSObject.Properties | Where-Object { $_.Value -is [string] -and $_.Value.Trim() } | Select-Object -First 1
        if ($first) { $detail = $first.Value }
    }
    if ($detail) { "${name}: $detail" } else { "$name" }
}

# ---- Session context ----
$folder = if ($p -and $p.cwd) { Split-Path -Leaf $p.cwd } else { 'Claude Code' }
$session = $folder
$tp = if ($p) { $p.transcript_path } else { $null }
$tail = $null
if ($tp -and (Test-Path -LiteralPath $tp)) {
    $tail = Get-Content -LiteralPath $tp -Tail 300 -Encoding UTF8
    $t = $tail | Where-Object { $_ -match '"type":"ai-title"' } | Select-Object -Last 1
    if ($t) { try { $session = ($t | ConvertFrom-Json).aiTitle } catch { } }
}
$sid = if ($p -and $p.session_id) { [string]$p.session_id } else { 'nosession' }
$stamp = Join-Path $env:TEMP ("claude-notify-perm-" + ($sid -replace '[^\w-]', '') + '.txt')

# ---- Decide the message ----
$urgent = $false      # urgent = stays on screen until dismissed, reminder sound
$title = ''; $body = ''
switch ($Kind) {
    'PermissionRequest' {
        $urgent = $true
        $title = "$(E 0x1F510) Permission needed - $session"
        $body = Describe-Tool $p.tool_name $p.tool_input
        Set-Content -Path $stamp -Value (Get-Date).ToString('o')
    }
    'PreToolUse' {
        $urgent = $true
        if ($p.tool_name -eq 'ExitPlanMode') {
            $title = "$(E 0x1F4CB) Plan ready for your approval - $session"
            $body = First-Text $p.tool_input @('plan')
            if (-not $body) { $body = 'Claude has a plan and is waiting for you to approve it.' }
        } else {
            $title = "$(E 0x2753) Claude is asking you - $session"
            $qs = @($p.tool_input.questions)
            $body = if ($qs.Count -gt 0 -and $qs[0].question) { [string]$qs[0].question } else { 'Claude has a question for you.' }
            if ($qs.Count -gt 1) { $body += " (+$($qs.Count - 1) more)" }
        }
    }
    'Elicitation' {
        $urgent = $true
        $title = "$(E 0x2753) Input requested - $session"
        $body = First-Text $p @('message', 'prompt', 'mcp_server_name')
        if (-not $body) { $body = 'A tool is asking for your input.' }
    }
    'Notification' {
        $type = [string]$p.notification_type
        $msg = [string]$p.message
        if ($type -eq 'permission_prompt' -or $msg -match 'permission') {
            # Skip if PermissionRequest already announced it in the last 60 s
            $prev = Get-Content $stamp -ErrorAction SilentlyContinue
            if ($prev -and ((Get-Date) - [datetime]::Parse($prev, $null, 'RoundtripKind')).TotalSeconds -lt 60) { Write-Log "$Kind/$type [$session] skipped (already shown)"; return }
            $urgent = $true; $title = "$(E 0x1F510) Permission needed - $session"
        } elseif ($type -eq 'idle_prompt') {
            $title = "$(E 0x23F3) Still waiting for you - $session"
        } elseif ($type -match 'elicitation') {
            $urgent = $true; $title = "$(E 0x2753) Input requested - $session"
        } else {
            $title = "$(E 0x1F514) Claude - $session"
        }
        $body = if ($msg) { $msg } else { 'Claude is waiting for your input.' }
    }
    'PermissionDenied' {
        $title = "$(E 0x26D4) Action blocked - $session"
        $body = Describe-Tool $p.tool_name $p.tool_input
        $why = First-Text $p @('reason', 'message')
        if ($why) { $body += " - $why" }
    }
    'StopFailure' {
        $urgent = $true
        $title = "$(E 0x26A0) Claude stopped with an error - $session"
        $body = First-Text $p @('error', 'error_message', 'message', 'reason')
        if ($p.error -and $p.error -isnot [string]) { $body = First-Text $p.error @('message', 'type') }
        if (-not $body) { $body = 'The task ended unexpectedly. Check the terminal.' }
    }
    'SubagentStop' {
        if ($env:CLAUDE_NOTIFY_SUBAGENTS -eq '0') { return }
        $title = "$(E 0x1F916) Agent finished - $session"
        $agent = First-Text $p @('agent_type', 'subagent_type', 'agent_name')
        $last = First-Text $p @('last_assistant_message', 'result')
        $body = (@($agent, $last) | Where-Object { $_ }) -join ': '
        if (-not $body) { $body = 'A sub-agent completed its work.' }
    }
    'TaskCompleted' {
        $title = "$(E 0x2611) Task completed - $session"
        $body = First-Text $p @('task_subject', 'subject', 'title', 'task_title', 'description', 'content')
        if (-not $body -and $p.task) { $body = First-Text $p.task @('subject', 'title', 'description', 'content') }
        if (-not $body) { $body = 'A task was marked complete.' }
    }
    default {   # Stop
        $title = "$(E 0x2705) Claude finished - $session"
        $snippet = if ($p -and $p.last_assistant_message) { [string]$p.last_assistant_message } else { '' }
        if (-not $snippet -and $tail) {
            $lines = @($tail | Where-Object { $_ -match '"type":"assistant"' })
            for ($i = $lines.Count - 1; $i -ge 0 -and -not $snippet; $i--) {
                try {
                    $o = $lines[$i] | ConvertFrom-Json
                    $txt = ($o.message.content | Where-Object { $_.type -eq 'text' } | ForEach-Object { $_.text }) -join ' '
                    if ($txt.Trim()) { $snippet = $txt }
                } catch { }
            }
        }
        $body = if ($snippet) { $snippet } else { 'Reply ready.' }
    }
}

$body = Short $body
Write-Log "$Kind [$session] $title | $body"

# ---- Optional: stay quiet while a terminal window is in front ----
if (-not $Force -and $env:CLAUDE_NOTIFY_QUIET_WHEN_FOCUSED -eq '1' -and -not $urgent) {
    Add-Type -Namespace CN -Name W -MemberDefinition @'
[DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
'@
    $fg = 0; [void][CN.W]::GetWindowThreadProcessId([CN.W]::GetForegroundWindow(), [ref]$fg)
    $n = (Get-Process -Id $fg -ErrorAction SilentlyContinue).ProcessName
    if ($n -match '^(WindowsTerminal|conhost|OpenConsole)$') { Write-Log "  (quiet: terminal focused)"; return }
}

# ---- Show the toast ----
$text = "$body`n$folder"
try {
    [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
    [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null
    $esc = { param($s) [Security.SecurityElement]::Escape($s) }
    if ($urgent) {
        $xmlText = "<toast scenario='reminder'><visual><binding template='ToastGeneric'><text>$(& $esc $title)</text><text>$(& $esc $text)</text></binding></visual>" +
                   "<actions><action content='OK' arguments='dismiss' activationType='system'/></actions><audio src='ms-winsoundevent:Notification.Reminder'/></toast>"
    } else {
        $xmlText = "<toast><visual><binding template='ToastGeneric'><text>$(& $esc $title)</text><text>$(& $esc $text)</text></binding></visual><audio src='ms-winsoundevent:Notification.Default'/></toast>"
    }
    $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
    $xml.LoadXml($xmlText)
    $toast = New-Object Windows.UI.Notifications.ToastNotification $xml
    $toast.Group = 'claude-code'
    $toast.Tag = ([guid]::NewGuid().ToString('N')).Substring(0, 16)   # unique: every event gets its own toast
    $appId = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
    [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast)
} catch {
    Write-Log "  toast failed: $($_.Exception.Message); using balloon"
    Add-Type -AssemblyName System.Windows.Forms
    $ni = New-Object System.Windows.Forms.NotifyIcon
    $ni.Icon = [System.Drawing.SystemIcons]::Information; $ni.Visible = $true
    $ni.ShowBalloonTip(10000, $title, $text, 'Info'); Start-Sleep 10; $ni.Dispose()
}
