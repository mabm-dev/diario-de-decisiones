param(
    [Parameter(Mandatory = $true)][string]$WebView2SdkPath,
    [string]$OutputPath = (Join-Path $PSScriptRoot 'dist'),
    [switch]$BundleApp
)

$ErrorActionPreference = 'Stop'

function Resolve-SdkFile {
    param([string[]]$RelativeCandidates)
    foreach ($candidate in $RelativeCandidates) {
        $full = Join-Path $WebView2SdkPath $candidate
        if (Test-Path -LiteralPath $full -PathType Leaf) {
            return $full
        }
    }
    throw "No se encuentra $($RelativeCandidates[0]) dentro de $WebView2SdkPath"
}

$core = Resolve-SdkFile @('Microsoft.Web.WebView2.Core.dll', 'lib/net45/Microsoft.Web.WebView2.Core.dll')
$forms = Resolve-SdkFile @('Microsoft.Web.WebView2.WinForms.dll', 'lib/net45/Microsoft.Web.WebView2.WinForms.dll')
$loader = Resolve-SdkFile @('runtimes/win-x64/native/WebView2Loader.dll', 'WebView2Loader.dll')
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$source = Join-Path $PSScriptRoot 'DiarioDesktop.cs'

foreach ($file in @($compiler, $source)) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "No se encuentra $file"
    }
}

New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
$exe = Join-Path $OutputPath 'Diario de decisiones.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Security.dll "/reference:$core" "/reference:$forms" "/out:$exe" $source
if ($LASTEXITCODE -ne 0) { throw "La compilación falló con código $LASTEXITCODE." }
Copy-Item -LiteralPath $core, $forms, $loader -Destination $OutputPath -Force

if ($BundleApp) {
    $root = Split-Path -Parent $PSScriptRoot
    foreach ($asset in @('app.py', 'integrations.py', 'index.html', 'app.js', '.env.example', 'README.md', 'LICENSE')) {
        $srcPath = Join-Path $root $asset
        if (Test-Path -LiteralPath $srcPath -PathType Leaf) {
            Copy-Item -LiteralPath $srcPath -Destination $OutputPath -Force
        }
    }
    Copy-Item -LiteralPath (Join-Path $root 'demo') -Destination (Join-Path $OutputPath 'demo') -Recurse -Force
}
