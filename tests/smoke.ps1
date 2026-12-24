$ErrorActionPreference = 'Stop'
$workspace = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$env:CAMPUSSTUDIO_DATA_DIR = Join-Path $workspace 'CampusStudio\.testdata'
$serverPath = Join-Path $workspace 'CampusStudio\Server\bin\Debug\net10.0-windows\CampusStudio.Server.exe'
$server = Start-Process -FilePath $serverPath -WindowStyle Hidden -PassThru
try {
    $ready = $false
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        Start-Sleep -Milliseconds 250
        try {
            $health = Invoke-RestMethod 'http://127.0.0.1:5052/health' -TimeoutSec 1
            if ($health.service -eq 'CampusStudio') { $ready = $true; break }
        } catch { }
    }
    if (-not $ready) { throw 'Local service did not start.' }

    $token = (Get-Content (Join-Path $env:CAMPUSSTUDIO_DATA_DIR 'viewer-token') -Raw).Trim()
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $page = Invoke-WebRequest "http://127.0.0.1:5052/open?access=$token" -WebSession $session -UseBasicParsing
    if ($page.StatusCode -ne 200 -or -not $page.Content.Contains('Workspace Preview')) {
        throw 'Viewer cover page did not load.'
    }

    $keys = @('Q', '7', 'P', '2', 'M')
    $status = Invoke-RestMethod 'http://127.0.0.1:5052/api/key' -WebSession $session
    if ($status.count -eq 0) {
        $body = @{ first = $keys; repeat = $keys } | ConvertTo-Json -Depth 4
        Invoke-RestMethod 'http://127.0.0.1:5052/api/key/setup' -Method Post -ContentType 'application/json' -Body $body -WebSession $session | Out-Null
    } else {
        if ($status.count -ne 5) { throw 'Unexpected test key length.' }
        $body = @{ keys = $keys } | ConvertTo-Json -Depth 3
        Invoke-RestMethod 'http://127.0.0.1:5052/api/key/verify' -Method Post -ContentType 'application/json' -Body $body -WebSession $session | Out-Null
    }
    $state = Invoke-RestMethod 'http://127.0.0.1:5052/api/state' -WebSession $session
    if ($state.fingerprint.Length -ne 64) { throw 'Encrypted device identity was not available.' }
    Invoke-RestMethod 'http://127.0.0.1:5052/api/lock' -Method Post -WebSession $session | Out-Null
    try {
        Invoke-RestMethod 'http://127.0.0.1:5052/api/state' -WebSession $session | Out-Null
        throw 'Locked chat state was still accessible.'
    } catch [System.Net.WebException] {
        if ($_.Exception.Response.StatusCode.value__ -ne 401) { throw }
    }

    $native = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    Invoke-WebRequest "http://127.0.0.1:5052/open?access=$token&mode=desktop" -WebSession $native -UseBasicParsing | Out-Null
    $nativeState = Invoke-RestMethod 'http://127.0.0.1:5052/api/state' -WebSession $native
    if ($nativeState.fingerprint -ne $state.fingerprint) { throw 'Desktop and RStudio identities differed.' }
    Write-Output 'PASS: cover, key setup/verification, lock, and shared desktop identity'
} finally {
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
}
