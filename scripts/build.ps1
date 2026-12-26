[CmdletBinding()]
param([string]$Destination = "artifacts/release-$(Get-Date -Format yyyyMMddHHmmss)")
$ErrorActionPreference = 'Stop'
$version = '1.0.0'
Push-Location -LiteralPath (Join-Path $PSScriptRoot '..')
try {
    if (-not [Environment]::Is64BitOperatingSystem -or $env:OS -ne 'Windows_NT') {
        throw 'Run on Windows x64 with the .NET 10 SDK and a Direct3D 11 hardware adapter.'
    }
    if (Test-Path -LiteralPath $Destination) { throw 'Use a new build destination.' }
    $dist = (New-Item -Path $Destination -ItemType Directory).FullName
    $app = Join-Path $dist QSplitBench
    foreach ($project in 'Desktop','Cli') {
        dotnet publish "src/$project" -c Release -r win-x64 --self-contained true --output $app -p:DebugType=None -p:DebugSymbols=false -p:NuGetAudit=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:EnableCompressionInSingleFile=true -p:SatelliteResourceLanguages=zh-Hans
        if ($LASTEXITCODE -ne 0) { throw "Failed to publish $project" }
    }

    $licenses = (New-Item -Path (Join-Path $app licenses) -ItemType Directory).FullName
    Copy-Item -LiteralPath LICENSE -Destination (Join-Path $licenses 'QSplitBench.txt')
    Copy-Item -LiteralPath 'scripts/START-HERE.txt' -Destination $app
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
    foreach ($name in 'microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64') {
        $assets = Get-Content 'src/Desktop/obj/project.assets.json' -Raw | ConvertFrom-Json
        $package = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies |
            Where-Object { $_.name -eq $name } | Select-Object -First 1
        $runtime = [regex]::Match($package.version,'\d+\.\d+\.\d+').Value
        if (-not $runtime) { throw "Missing runtime version for $name" }
        $directory = Join-Path $packages "$name/$runtime"
        $notices = @(Get-ChildItem -LiteralPath $directory -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY)')
        if (-not $notices.Count) { throw "No license for $name" }
        foreach ($f in $notices) {
            Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $licenses "$name-$($f.Name)")
        }
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = Join-Path $dist "QSplitBench-$version-windows-x64.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $archive, [IO.Compression.CompressionLevel]::Fastest, $true)
    $test = Join-Path $dist test
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $test)
    $cli = Join-Path $test 'QSplitBench/qsplit.exe'
    $gui = Join-Path $test 'QSplitBench/QSplitBench.exe'
    foreach ($engine in '--warp','--gpu') {
        & $cli selftest $engine
        if ($LASTEXITCODE -ne 0) { throw "Kernel test failed for $engine" }
    }
    & $cli run --type Q4_K --rounds 3 --holdout 9 --out (Join-Path $test 'smoke')
    if ($LASTEXITCODE -ne 0) { throw 'CLI measurement failed' }
    & $gui --snapshot (Join-Path $test 'preview') | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $test 'preview-zh.png'))) {
        throw 'Desktop snapshot failed'
    }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($archive))" | Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ascii
    Write-Output "Validated $archive"
}
finally { Pop-Location }
