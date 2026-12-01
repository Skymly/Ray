[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $NativeHostPath,

    [Parameter(Mandatory)]
    [ValidatePattern('^[a-p]{32}$', Options = 'None')]
    [string[]] $ExtensionId,

    [ValidateSet('Chrome', 'Edge', 'Both')]
    [string] $Browser = 'Both'
)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') {
    throw 'The Ray browser bridge installer requires Windows.'
}

$hostExecutable = (Resolve-Path -LiteralPath $NativeHostPath).ProviderPath
if (-not (Test-Path -LiteralPath $hostExecutable -PathType Leaf) -or
    [IO.Path]::GetFileName($hostExecutable) -ne 'Ray.Browser.Host.exe') {
    throw 'NativeHostPath must point to the published Ray.Browser.Host.exe.'
}

& $hostExecutable --configure @ExtensionId
if ($LASTEXITCODE -ne 0) {
    throw 'Ray.Browser.Host.exe could not configure the permitted extension IDs.'
}

$rayDirectory = if ([string]::IsNullOrWhiteSpace($env:RAY_DATA_DIRECTORY)) {
    Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Ray'
} else {
    [IO.Path]::GetFullPath($env:RAY_DATA_DIRECTORY)
}
$bridgeName = 'com.skymly.ray'
$manifestPath = Join-Path $rayDirectory ($bridgeName + '.json')
$manifest = [ordered]@{
    name = $bridgeName
    description = 'Ray browser download bridge'
    path = $hostExecutable
    type = 'stdio'
    allowed_origins = @($ExtensionId | Select-Object -Unique | ForEach-Object { "chrome-extension://$_/" })
}
$json = $manifest | ConvertTo-Json -Depth 3
[IO.File]::WriteAllText($manifestPath, $json, [Text.UTF8Encoding]::new($false))

$locations = @()
if ($Browser -in 'Chrome', 'Both') {
    $locations += "Software\Google\Chrome\NativeMessagingHosts\$bridgeName"
}
if ($Browser -in 'Edge', 'Both') {
    $locations += "Software\Microsoft\Edge\NativeMessagingHosts\$bridgeName"
}

foreach ($location in $locations) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($location)
    try {
        $key.SetValue('', $manifestPath, [Microsoft.Win32.RegistryValueKind]::String)
    } finally {
        $key.Dispose()
    }
}

Write-Output "Ray browser bridge registered for $Browser. Native host manifest: $manifestPath"
