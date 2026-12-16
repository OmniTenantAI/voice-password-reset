<#
.SYNOPSIS
Saves the redacted transcript of every finished call on a deployment as a text file.

.DESCRIPTION
A deployment keeps its calls' transcripts in memory, already redacted, behind the dev key. This reads them
and writes one file a call into docs/transcripts, with the same name and text the service writes when it
runs from a clone. A call already saved is skipped. It publishes nothing: read the new files, then commit them.

.PARAMETER BaseUrl
The deployment, e.g. https://example.azurecontainerapps.io.

.PARAMETER DevKeyFile
A file whose last line is the dev key, with or without "Key: " before it. The key is never printed.

.PARAMETER Folder
Where to write. Default: docs/transcripts in this repository.

.PARAMETER Watch
Keep looking, every 20 seconds, until stopped. A restart of the deployment clears what it holds, so run
this during a demo rather than after it.
#>
param(
    [Parameter(Mandatory)][string]$BaseUrl,
    [string]$DevKeyFile,
    [string]$Folder = (Join-Path $PSScriptRoot '../docs/transcripts'),
    [switch]$Watch
)
$ErrorActionPreference = 'Stop'
$origin = $BaseUrl.TrimEnd('/')
$headers = @{}
if ($DevKeyFile) { $headers['x-dev-key'] = ((Get-Content -LiteralPath $DevKeyFile)[-1] -replace '^Key:\s*', '').Trim() }
New-Item -ItemType Directory -Force $Folder | Out-Null

do {
    try {
        $saved = 0
        foreach ($call in (Invoke-RestMethod "$origin/dev/transcripts" -Headers $headers -TimeoutSec 30).calls) {
            # The name comes from the deployment: only the shape this repository writes is accepted.
            if (-not $call.ended -or $call.file -notmatch '^[0-9_Z-]+_[0-9A-Za-z]{1,6}\.txt$') { continue }
            $file = Join-Path $Folder $call.file
            if (Test-Path -LiteralPath $file) { continue }
            $text = Invoke-RestMethod "$origin/dev/calls/$($call.sessionId)/transcript?format=text" -Headers $headers -TimeoutSec 30
            [IO.File]::WriteAllText([IO.Path]::GetFullPath($file), $text, [Text.UTF8Encoding]::new($false))
            Write-Host "saved $($call.file)"
            $saved++
        }
        if (-not $Watch) { Write-Host "$saved new transcript(s) in $([IO.Path]::GetFullPath($Folder))" }
    }
    catch {
        if (-not $Watch) { throw }
        Write-Warning "could not read the transcripts: $($_.Exception.Message)"
    }
    if ($Watch) { Start-Sleep -Seconds 20 }
} while ($Watch)