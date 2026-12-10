<#
.SYNOPSIS
Runs one password reset against the locally running service, from start of call to ticket.

.DESCRIPTION
Plays the voice agent: sends its tool calls over the service's development routes, reads the
verification code and the reset link from the stand-in inbox, and opens the reset form in your
browser. You type the new password in the form; the script waits and reports what the reset
system says. Nothing here places a phone call or touches Azure.

The service must be running first, in another terminal, from the source folder:
    dotnet run --project src/VoiceReset.Api --launch-profile http

.PARAMETER Account
The synthetic account to recover. Stand-ins: AB1234, and CD5678 which starts locked.

.PARAMETER Auto
Submit the form from the script instead of opening a browser: a hands-off run of the whole journey.

.PARAMETER NoBrowser
Print the reset link instead of opening it, so you can open it wherever you like.

.EXAMPLE
.\scripts\try-it.ps1

.EXAMPLE
.\scripts\try-it.ps1 -Account CD5678 -Auto
#>
[CmdletBinding()]
param(
    [string]$Account = "AB1234",
    [string]$BaseUrl = "http://localhost:5080",
    [switch]$Auto,
    [switch]$NoBrowser,
    # Used only with -Auto. A made-up value for a synthetic account.
    [string]$Password = "Local-demo-passphrase-42"
)

$ErrorActionPreference = "Stop"

function Invoke-Tool {
    param([string]$Name, $Arguments, [switch]$Quiet)

    $uri = "$BaseUrl/dev/calls/$script:CallId/tools/$Name"
    if ($null -ne $Arguments) {
        $result = Invoke-RestMethod -Method Post $uri -ContentType "application/json" -Body ($Arguments | ConvertTo-Json)
    }
    else {
        $result = Invoke-RestMethod -Method Post $uri
    }

    if (-not $Quiet) {
        Write-Host ("  {0,-26} -> {1}" -f $Name, $result.status)
        Write-Host ("     the agent is told: " + $result.guidance) -ForegroundColor DarkGray
    }

    return $result
}

function Assert-Status {
    param($Result, [string]$Expected)

    if ($Result.status -ne $Expected) {
        throw "Expected '$Expected' here but the service answered '$($Result.status)'. Stopping; start again for a fresh call."
    }
}

function Get-LastInboxMessage {
    # Invoke-RestMethod hands a JSON array over as one object, so it is unwrapped before taking
    # the newest message. Works whether the inbox holds none, one or many.
    $messages = Invoke-RestMethod "$BaseUrl/dev/inbox/$Account"
    return @($messages) | Select-Object -Last 1
}

# 1. The service must be up, with its stand-ins and development routes.
try {
    $health = Invoke-RestMethod "$BaseUrl/healthz" -TimeoutSec 5
}
catch {
    throw "Nothing is answering at $BaseUrl. Start the service first: dotnet run --project src/VoiceReset.Api --launch-profile http"
}

Write-Host "Service is up (commit $($health.commit))."

# 2. The call is answered.
$script:CallId = (Invoke-RestMethod -Method Post "$BaseUrl/dev/calls").sessionId
Write-Host "Call started: session $script:CallId"

# 3. The caller says the account identifier.
Assert-Status (Invoke-Tool start_recovery @{ account_identifier = $Account }) "code_sent"

# 4. The caller reads the code from the inbox. The service never sees the inbox; this script does.
$codeMessage = Get-LastInboxMessage
$code = if ($codeMessage) { [regex]::Match($codeMessage.body, '\d{6}').Value } else { "" }
if (-not $code) {
    Write-Host "No code was delivered for '$Account': the stand-in issuer does not know that account." -ForegroundColor Yellow
    Write-Host "Note that the service answered exactly as it does for a real one. Nothing more to do on this call."
    return
}

Write-Host "  code read from the inbox: $code"

# 5. The caller reads the code aloud.
Assert-Status (Invoke-Tool submit_verification_code @{ code = $code }) "verified"

# 6. The agent sends the reset link to the same inbox.
Assert-Status (Invoke-Tool request_reset_link) "link_sent"
$link = (Get-LastInboxMessage).body

# 7 and 8. The caller opens the link and types the new password, privately.
if ($Auto) {
    $page = Invoke-WebRequest $link -UseBasicParsing
    $form = @{
        token           = [regex]::Match($link, 'token=(.+)$').Groups[1].Value
        submissionId    = [regex]::Match($page.Content, 'name="submissionId" value="([0-9A-F]{32})"').Groups[1].Value
        newPassword     = $Password
        confirmPassword = $Password
    }
    $posted = Invoke-WebRequest -Method Post "$BaseUrl/reset" -UseBasicParsing -Body $form
    Write-Host ("  form submitted by the script; the page says: " + [regex]::Match($posted.Content, '<h1>([^<]+)</h1>').Groups[1].Value)
}
else {
    if ($NoBrowser) {
        Write-Host "Open this link in a browser:" -ForegroundColor Cyan
        Write-Host "  $link"
    }
    else {
        Start-Process $link
        Write-Host "The reset form is open in your browser." -ForegroundColor Cyan
    }

    Write-Host "Type a new password in both boxes and press Reset password." -ForegroundColor Cyan
    Write-Host "  It needs at least 12 characters, a letter and a number, and must not contain $Account."
    Write-Host "  For example: Local-demo-passphrase-42"
    Write-Host "Waiting for the reset system (the link lasts ten minutes; Ctrl-C to give up)..."
}

# 9. The agent announces only what the reset system reports. Poll until the call reaches an outcome.
$deadline = (Get-Date).AddMinutes(11)
$last = $null
while ($true) {
    $status = Invoke-Tool check_reset_status -Quiet
    if ($status.status -ne "reset_pending" -and ($status.status -ne $last -or $status.status -eq "policy_rejected")) {
        Write-Host ("  {0,-26} -> {1}" -f "check_reset_status", $status.status)
        Write-Host ("     the agent is told: " + $status.guidance) -ForegroundColor DarkGray
    }

    $last = $status.status
    if ($status.endCall -or (Get-Date) -gt $deadline) {
        break
    }

    Start-Sleep -Seconds 2
}

# 10. The ticket recorded for this call.
$tickets = Invoke-RestMethod "$BaseUrl/dev/tickets"
$ticket = @($tickets) | Where-Object { $_.sessionId -eq $script:CallId }
Write-Host ""
if ($status.status -eq "reset_confirmed") {
    Write-Host "Result: reset confirmed from the reset system's receipt." -ForegroundColor Green
}
else {
    Write-Host "Result: $($status.status)." -ForegroundColor Yellow
}

if ($ticket) {
    Write-Host "Ticket: $($ticket.reference)  outcome=$($ticket.outcome)  reason=$($ticket.reason)  receipt=$($ticket.receiptId)"
}
else {
    Write-Host "Ticket: none recorded yet."
}

if ($status.status -ne "reset_confirmed") {
    exit 1
}
