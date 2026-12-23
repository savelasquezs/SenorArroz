#requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$ClientJson,
    [Parameter(Mandatory)][string]$Account
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'La credencial local requiere la protección de Windows.' }
$client = (Get-Content -LiteralPath $ClientJson -Raw | ConvertFrom-Json).installed
if (!$client.client_secret -or $client.client_id -notmatch '^[a-z0-9-]+\.apps\.googleusercontent\.com$') {
    throw 'Descarga el JSON de un cliente OAuth de escritorio de Google Cloud.'
}

function ConvertTo-ContactsBase64Url([byte[]]$Data) {
    [Convert]::ToBase64String($Data).TrimEnd('=').Replace('+','-').Replace('/','_')
}

$state = ConvertTo-ContactsBase64Url ([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$verifier = ConvertTo-ContactsBase64Url ([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
$challenge = ConvertTo-ContactsBase64Url ([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($verifier)))
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
try {
    $redirect = "http://127.0.0.1:$($listener.LocalEndpoint.Port)/"
    $params = @{
        client_id = $client.client_id
        redirect_uri = $redirect
        scope = 'openid email https://www.googleapis.com/auth/contacts'
        response_type = 'code'
        access_type = 'offline'
        prompt = 'consent select_account'
        login_hint = $Account
        state = $state
        code_challenge = $challenge
        code_challenge_method = 'S256'
    }
    $query = ($params.GetEnumerator() | ForEach-Object { $_.Key + '=' + [uri]::EscapeDataString($_.Value) }) -join '&'
    Write-Output "https://accounts.google.com/o/oauth2/v2/auth?$query"
    $timeout = [Threading.CancellationTokenSource]::new([timespan]::FromMinutes(10))
    try {
        $socket = $listener.AcceptTcpClientAsync($timeout.Token).AsTask().GetAwaiter().GetResult()
        $socket.ReceiveTimeout = 5000
        $stream = $socket.GetStream()
        $reader = [IO.StreamReader]::new($stream)
        $line = $reader.ReadLine()
        if ($line -notmatch '^GET /\?([^ ]+) HTTP/1\.[01]$') { throw 'Solicitud inesperada.' }
        $callback = [Web.HttpUtility]::ParseQueryString($Matches[1])
        if ($callback['state'] -cne $state -or !$callback['code']) { throw 'Permiso cancelado o respuesta inválida.' }
        while ($reader.ReadLine()) {}
        $message = "HTTP/1.1 200 OK`r`nContent-Type: text/plain; charset=utf-8`r`nCache-Control: no-store`r`nConnection: close`r`n`r`nRespuesta recibida. Puedes cerrar esta pestaña. La cuenta queda pendiente de validación."
        $bytes = [Text.Encoding]::UTF8.GetBytes($message)
        $stream.Write($bytes, 0, $bytes.Length)
    } finally {
        if ($socket) { $socket.Dispose() }
        $timeout.Dispose()
    }
} finally { $listener.Stop() }

try {
    $token = Invoke-RestMethod -Method Post -Uri 'https://oauth2.googleapis.com/token' -Body @{
        client_id = $client.client_id
        client_secret = $client.client_secret
        redirect_uri = $redirect
        code = $callback['code']
        code_verifier = $verifier
        grant_type = 'authorization_code'
    }
    $profile = Invoke-RestMethod -Uri 'https://openidconnect.googleapis.com/v1/userinfo' -Headers @{
        Authorization = "Bearer $($token.access_token)"
    }
} catch { throw 'No se pudo verificar la autorización de Google.' }
if ($profile.email -ne $Account -or !$profile.email_verified -or !$token.refresh_token -or
    ($token.scope -split ' ') -notcontains 'https://www.googleapis.com/auth/contacts') {
    throw 'La cuenta, el permiso o la autorización sin conexión no coinciden.'
}
$directory = Join-Path $env:LOCALAPPDATA 'SenorArroz'
$null = New-Item -ItemType Directory -Force -Path $directory
$destination = Join-Path $directory "contacts-$($profile.sub).dpapi"
@{
    GoogleContacts__Account = $Account
    GoogleContacts__ClientId = $client.client_id
    GoogleContacts__ClientSecret = $client.client_secret
    GoogleContacts__RefreshToken = $token.refresh_token
} | ConvertTo-Json -Compress | ConvertTo-SecureString -AsPlainText -Force |
    ConvertFrom-SecureString | Set-Content -LiteralPath $destination
Write-Output "Autorización verificada y cifrada en $destination"
