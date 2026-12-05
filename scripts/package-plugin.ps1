param(
    [string]$PublishProfile = "ReleasePublish-O1",
    [string]$OutputDir = "./dist",
    [string]$IndexerPath = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "Hi3Helper.Plugin.PGR\Hi3Helper.Plugin.PGR.csproj"
$publishDir = Join-Path $repoRoot "publish\Release"
$toolsDir = Join-Path $repoRoot "tools"
$resolvedOutputDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }

if (Test-Path $publishDir) {
    Remove-Item -Path $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

Write-Host "==> Step 1: Publishing NativeAOT PGR.dll ($PublishProfile)..."
dotnet publish $projectPath -c Release -r win-x64 "/p:PublishProfile=$PublishProfile" -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$publishedDll = Join-Path $publishDir "PGR.dll"
if (-not (Test-Path $publishedDll)) {
    throw "Expected published plugin library was not found at '$publishedDll'."
}
Write-Host "==> Step 2: Verified '$publishedDll'."

function Resolve-IndexerExecutable {
    param(
        [string]$ExplicitPath,
        [string]$ToolsDirectory
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (-not (Test-Path $ExplicitPath)) {
            throw "Provided -IndexerPath '$ExplicitPath' does not exist."
        }
        return (Resolve-Path $ExplicitPath).Path
    }

    $cachedIndexer = Join-Path $ToolsDirectory "Indexer.exe"
    if (Test-Path $cachedIndexer) {
        return $cachedIndexer
    }

    $builtIndexer = Join-Path $ToolsDirectory "indexer-bin\Indexer.exe"
    if (Test-Path $builtIndexer) {
        return $builtIndexer
    }

    New-Item -ItemType Directory -Path $ToolsDirectory -Force | Out-Null

    $sevenZipCmd = Get-Command "7z" -ErrorAction SilentlyContinue
    $xzCmd = Get-Command "xz" -ErrorAction SilentlyContinue

    if ($null -ne $sevenZipCmd -or $null -ne $xzCmd) {
        $releaseUrl = "https://github.com/CollapseLauncher/PluginPackerAndIndexer/releases/download/1.3/Indexer.exe.xz"
        $archivePath = Join-Path $ToolsDirectory "Indexer.exe.xz"
        Write-Host "==> Downloading Indexer 1.3 from $releaseUrl..."
        Invoke-WebRequest -Uri $releaseUrl -OutFile $archivePath -UseBasicParsing

        if ($null -ne $sevenZipCmd) {
            & $sevenZipCmd.Source x -y "-o$ToolsDirectory" $archivePath | Out-Host
            if ($LASTEXITCODE -ne 0) {
                throw "7z failed to extract '$archivePath' (exit code $LASTEXITCODE)."
            }
        }
        else {
            & $xzCmd.Source -d -f $archivePath | Out-Host
            if ($LASTEXITCODE -ne 0) {
                throw "xz failed to decompress '$archivePath' (exit code $LASTEXITCODE)."
            }
        }

        if (Test-Path $cachedIndexer) {
            return $cachedIndexer
        }
    }

    $indexerRepoDir = Join-Path $ToolsDirectory "PluginPackerAndIndexer"
    if (-not (Test-Path $indexerRepoDir)) {
        Write-Host "==> Building PluginPackerAndIndexer from source (fallback)..."
        git clone --depth 1 "https://github.com/CollapseLauncher/PluginPackerAndIndexer.git" $indexerRepoDir | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "git clone PluginPackerAndIndexer failed with exit code $LASTEXITCODE."
        }
    }

    $indexerCsproj = Join-Path $indexerRepoDir "Indexer.csproj"
    $indexerBinDir = Join-Path $ToolsDirectory "indexer-bin"
    dotnet publish $indexerCsproj -c Release -p:Platform=x64 --no-self-contained -o $indexerBinDir | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish Indexer.csproj failed with exit code $LASTEXITCODE."
    }

    if (-not (Test-Path $builtIndexer)) {
        throw "Built Indexer executable was not found at '$builtIndexer'."
    }

    return $builtIndexer
}

Write-Host "==> Step 3: Resolving Indexer.exe and generating manifest + package..."
$indexerExe = Resolve-IndexerExecutable -ExplicitPath $IndexerPath -ToolsDirectory $toolsDir
& $indexerExe $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "Indexer failed with exit code $LASTEXITCODE."
}

$manifestSrc = Join-Path $publishDir "manifest.json"
if (-not (Test-Path $manifestSrc)) {
    throw "Indexer did not produce '$manifestSrc'."
}

$zipFiles = @(Get-ChildItem -Path $publishDir -Filter "*.zip" -File)
if ($zipFiles.Count -eq 0) {
    throw "Indexer did not produce a .zip package in '$publishDir'."
}

New-Item -ItemType Directory -Path $resolvedOutputDir -Force | Out-Null

$dllDest = Join-Path $resolvedOutputDir "PGR.dll"
$manifestDest = Join-Path $resolvedOutputDir "manifest.json"
Copy-Item -Path $publishedDll -Destination $dllDest -Force
Copy-Item -Path $manifestSrc -Destination $manifestDest -Force

$copiedZips = @()
foreach ($zip in $zipFiles) {
    $zipDest = Join-Path $resolvedOutputDir $zip.Name
    Copy-Item -Path $zip.FullName -Destination $zipDest -Force
    $copiedZips += $zipDest
}

Write-Host "==> Step 4: Packaged artifacts ready in '$resolvedOutputDir':"
Write-Host "    DLL      : $dllDest"
Write-Host "    Manifest : $manifestDest"
foreach ($zipDest in $copiedZips) {
    Write-Host "    Package  : $zipDest"
}
