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

$manifest = Get-Content -Path $manifestSrc -Raw | ConvertFrom-Json
$pluginVersion = if ($null -ne $manifest.PluginVersion -and -not [string]::IsNullOrWhiteSpace([string]$manifest.PluginVersion)) {
    [string]$manifest.PluginVersion
} else {
    "0.1.0.0"
}

$assetFileNames = New-Object System.Collections.Generic.List[string]
if ($null -ne $manifest.Assets) {
    foreach ($asset in $manifest.Assets) {
        $assetName = [string]$asset.FilePath
        if (-not [string]::IsNullOrWhiteSpace($assetName)) {
            $assetFileNames.Add($assetName)
        }
    }
}

if (-not ($assetFileNames -contains "PGR.dll")) {
    $assetFileNames.Add("PGR.dll")
}

New-Item -ItemType Directory -Path $resolvedOutputDir -Force | Out-Null

foreach ($staleZip in @(Get-ChildItem -Path $resolvedOutputDir -Filter "*.zip" -File)) {
    Remove-Item -Path $staleZip.FullName -Force
}

$manifestDest = Join-Path $resolvedOutputDir "manifest.json"
Copy-Item -Path $manifestSrc -Destination $manifestDest -Force

$copiedAssets = @()
foreach ($assetName in $assetFileNames) {
    $assetSrc = Join-Path $publishDir $assetName
    if (-not (Test-Path $assetSrc)) {
        throw "Manifest asset '$assetName' was not found at '$assetSrc'."
    }

    $assetDest = Join-Path $resolvedOutputDir $assetName
    $assetDestDir = Split-Path -Parent $assetDest
    if (-not [string]::IsNullOrWhiteSpace($assetDestDir)) {
        New-Item -ItemType Directory -Path $assetDestDir -Force | Out-Null
    }
    Copy-Item -Path $assetSrc -Destination $assetDest -Force
    $copiedAssets += $assetDest
}

$copiedZips = @()
foreach ($zip in $zipFiles) {
    $zipDest = Join-Path $resolvedOutputDir $zip.Name
    Copy-Item -Path $zip.FullName -Destination $zipDest -Force

    # PluginPackerAndIndexer 1.3 calls ZstandardStream.Flush() instead of Dispose(),
    # leaving .zstd entries without an end-of-frame trailer. Verify and repack via .NET 11.
    $repackScript = Join-Path $publishDir "repack-zstd.fsx"
    @'
open System
open System.IO
open System.IO.Compression

let args = fsi.CommandLineArgs
let zipPath = args.[1]
let srcDir = args.[2]

let needsRepack =
    use za = ZipFile.OpenRead(zipPath)
    za.Entries
    |> Seq.exists (fun e ->
        if not (e.FullName.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase)) then false
        else
            try
                use es = e.Open()
                use zs = new ZstandardStream(es, CompressionMode.Decompress)
                zs.CopyTo(Stream.Null)
                false
            with _ -> true)

if needsRepack then
    let entrySpecs =
        use za = ZipFile.OpenRead(zipPath)
        za.Entries
        |> Seq.map (fun e -> e.FullName, e.LastWriteTime)
        |> Seq.toList

    let tempZip = zipPath + ".tmp"
    if File.Exists(tempZip) then File.Delete(tempZip)

    do
        use fs = File.Create(tempZip)
        use za = new ZipArchive(fs, ZipArchiveMode.Create, false, System.Text.Encoding.UTF8)
        for (entryName, lastWrite) in entrySpecs do
            let isZstd = entryName.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase)
            let rawName = if isZstd then entryName.Substring(0, entryName.Length - 5) else entryName
            let srcPath = Path.Combine(srcDir, rawName)
            if not (File.Exists(srcPath)) then
                failwithf "Source file '%s' missing for archive entry '%s'." srcPath entryName
            if isZstd then
                use compressed = new MemoryStream()
                do
                    use zs = new ZstandardStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)
                    use src = File.OpenRead(srcPath)
                    src.CopyTo(zs)
                compressed.Position <- 0L
                let entry = za.CreateEntry(entryName, CompressionLevel.NoCompression)
                entry.LastWriteTime <- lastWrite
                use es = entry.Open()
                compressed.CopyTo(es)
            else
                let entry = za.CreateEntry(entryName, CompressionLevel.SmallestSize)
                entry.LastWriteTime <- lastWrite
                use es = entry.Open()
                use src = File.OpenRead(srcPath)
                src.CopyTo(es)

    File.Move(tempZip, zipPath, overwrite = true)

    use verifyZa = ZipFile.OpenRead(zipPath)
    for e in verifyZa.Entries do
        if e.FullName.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase) then
            use es = e.Open()
            use zs = new ZstandardStream(es, CompressionMode.Decompress)
            zs.CopyTo(Stream.Null)
    printfn "Repacked and verified .zstd entries in %s" (Path.GetFileName(zipPath))
'@ | Set-Content -Path $repackScript -Encoding UTF8

    dotnet fsi $repackScript $zipDest $publishDir | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to verify/repack .zstd entries in '$zipDest' (exit code $LASTEXITCODE)."
    }
    Remove-Item -Path $repackScript -Force -ErrorAction SilentlyContinue

    $copiedZips += $zipDest
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$sideloadZipName = "PGR_${pluginVersion}_sideload.zip"
$sideloadZipPath = Join-Path $resolvedOutputDir $sideloadZipName
if (Test-Path $sideloadZipPath) {
    Remove-Item -Path $sideloadZipPath -Force
}

$sideloadEntries = @("manifest.json") + @($assetFileNames)
$archive = [System.IO.Compression.ZipFile]::Open($sideloadZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($entryName in $sideloadEntries) {
        $srcFile = Join-Path $publishDir $entryName
        $normalizedEntryName = $entryName.Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive,
            $srcFile,
            $normalizedEntryName,
            [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally {
    $archive.Dispose()
}

$verifyArchive = [System.IO.Compression.ZipFile]::OpenRead($sideloadZipPath)
try {
    $entryNames = @($verifyArchive.Entries | ForEach-Object { $_.FullName })
    if (-not ($entryNames -contains "manifest.json") -or -not ($entryNames -contains "PGR.dll")) {
        throw "Sideload zip '$sideloadZipPath' is missing required entries."
    }
}
finally {
    $verifyArchive.Dispose()
}

Write-Host "==> Step 4: Packaged artifacts ready in '$resolvedOutputDir':"
Write-Host "    Manifest      : $manifestDest"
foreach ($assetDest in $copiedAssets) {
    Write-Host "    Asset         : $assetDest"
}
Write-Host "    Sideload (<=1.84.8 & 1.83.14+) : $sideloadZipPath"
foreach ($zipDest in $copiedZips) {
    Write-Host "    Indexer  (1.84.10+ / CDN)      : $zipDest"
}
