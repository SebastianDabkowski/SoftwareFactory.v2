param([ValidateRange(1024, 65535)][int]$Port = 5097)

$ErrorActionPreference = 'Stop'
$probe = New-Object System.Net.Sockets.TcpClient
try {
    $probe.Connect([System.Net.IPAddress]::Loopback, $Port)
    throw "Port $Port is already in use. Stop the previous panel (Ctrl+C in its API terminal), or pass -Port 5098."
} catch [System.Net.Sockets.SocketException] {
    if ($_.Exception.SocketErrorCode -ne [System.Net.Sockets.SocketError]::ConnectionRefused) { throw }
} finally {
    $probe.Dispose()
}

$repo = Split-Path -Parent $PSScriptRoot
$output = Join-Path $repo ".artifacts/control-panel/operator-$Port"
$staging = Join-Path $repo ('.artifacts/control-panel/stage-' + [Guid]::NewGuid().ToString('N'))
$variables = 'FACTORY_ROOT', 'FACTORY_CLI_DLL', 'FACTORY_PANEL_PORT'
$previous = @{}
foreach ($variable in $variables) { $previous[$variable] = [Environment]::GetEnvironmentVariable($variable) }
Push-Location -LiteralPath $repo
try {
    # Isolate the operator build from a Vite session holding native modules open on Windows.
    $webRoot = Join-Path $staging 'web'
    $source = Join-Path $PSScriptRoot 'web'
    New-Item -ItemType Directory -Path $webRoot -Force | Out-Null
    try {
        foreach ($item in 'package.json', 'package-lock.json', 'index.html', 'tsconfig.json', 'vite.config.mjs', 'src') {
            Copy-Item -LiteralPath (Join-Path $source $item) -Destination $webRoot -Recurse
        }
        & npm.cmd --prefix $webRoot ci --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
        & npm.cmd --prefix $webRoot run build
        if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
        $dist = Join-Path $webRoot 'dist'
        & dotnet publish control-panel/Api/FactoryControl.Api.csproj -c Release --artifacts-path (Join-Path $staging 'dotnet') -o $output --nologo --disable-build-servers "-p:PanelWebDist=$dist"
        if ($LASTEXITCODE -ne 0) { throw 'API publish failed.' }
    } finally {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }

    $cli = & node factory/cli-bootstrap.mjs
    if ($LASTEXITCODE -ne 0 -or -not $cli -or -not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw 'Could not prepare Factory CLI.' }
    $env:FACTORY_ROOT = Join-Path $repo 'factory'
    $env:FACTORY_CLI_DLL = $cli
    $env:FACTORY_PANEL_PORT = "$Port"
    Set-Location -LiteralPath $output
    Write-Host "`nPanel operatora: http://127.0.0.1:$Port" -ForegroundColor Cyan
    Write-Host "Dane administratora pojawia sie przy pierwszym uruchomieniu. Ctrl+C zatrzymuje panel.`n"
    & dotnet FactoryControl.Api.dll
    if ($LASTEXITCODE -ne 0) { throw "API exited with code $LASTEXITCODE." }
} finally {
    Pop-Location
    foreach ($variable in $variables) { [Environment]::SetEnvironmentVariable($variable, $previous[$variable]) }
}
