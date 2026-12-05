param([ValidateSet('all','moect')][string]$Service = 'all')
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$manifest = Get-Content -LiteralPath (Join-Path $projectRoot 'tools/services/service-manifest.json') -Raw | ConvertFrom-Json

function ProjectPath([string]$Relative) {
    $path = [IO.Path]::GetFullPath((Join-Path $projectRoot $Relative))
    if (-not $path.StartsWith($projectRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Path escapes project root.' }
    return $path
}

function Assert-NoReparsePoint([string]$Path, [string]$StopAt) {
    $current = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetFullPath($StopAt).TrimEnd('\')
    while ($true) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Path contains a reparse point: $current"
            }
        }
        if ($current.TrimEnd('\').Equals($root, [StringComparison]::OrdinalIgnoreCase)) { break }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $current) { break }
        $current = $parent
    }
}

function ExpandValidatedArchive([string]$Archive, [string]$Destination, [string]$Sha256) {
    $destinationFull = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $Sha256) { throw 'Package SHA-256 does not match the pinned manifest.' }
    New-Item -ItemType Directory -Force -Path $destinationFull | Out-Null
    Assert-NoReparsePoint $destinationFull $projectRoot
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        foreach ($entry in $zip.Entries) {
            $entryPath = [IO.Path]::GetFullPath((Join-Path $destinationFull $entry.FullName))
            if (-not $entryPath.StartsWith($destinationFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Archive path traversal rejected.' }
            if ([string]::IsNullOrEmpty($entry.Name) -or $entry.FullName.EndsWith('/') -or $entry.FullName.EndsWith('\')) {
                New-Item -ItemType Directory -Force -Path $entryPath | Out-Null
                Assert-NoReparsePoint $entryPath $destinationFull
                continue
            }
            $entryDir = [IO.Path]::GetDirectoryName($entryPath)
            New-Item -ItemType Directory -Force -Path $entryDir | Out-Null
            Assert-NoReparsePoint $entryDir $destinationFull
            if (Test-Path -LiteralPath $entryPath) {
                $existing = Get-Item -LiteralPath $entryPath -Force
                if ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Target file is a reparse point: $entryPath" }
            }
            $inStream = $entry.Open()
            try {
                $outStream = [IO.File]::Create($entryPath)
                try { $inStream.CopyTo($outStream) } finally { $outStream.Dispose() }
            } finally { $inStream.Dispose() }
        }
    } finally { $zip.Dispose() }
}

foreach ($item in $manifest.services | Where-Object { $Service -eq 'all' -or $_.id -eq $Service }) {
    if (-not $item.package_url.StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) { throw 'Service package URL must use HTTPS.' }
    $destination = ProjectPath $item.install_directory
    $archivePath = ProjectPath $item.package_path
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($archivePath)) | Out-Null
    Assert-NoReparsePoint ([IO.Path]::GetDirectoryName($archivePath)) $projectRoot
    if (-not (Test-Path -LiteralPath $archivePath)) {
        $tempArchive = $archivePath + '.tmp'
        try {
            Invoke-WebRequest -Uri $item.package_url -OutFile $tempArchive
            if ((Get-FileHash -LiteralPath $tempArchive -Algorithm SHA256).Hash -ne $item.package_sha256) {
                throw 'Downloaded package SHA-256 does not match the pinned manifest.'
            }
            Move-Item -LiteralPath $tempArchive -Destination $archivePath -Force
        } finally {
            if (Test-Path -LiteralPath $tempArchive) { Remove-Item -LiteralPath $tempArchive -Force }
        }
    }
    ExpandValidatedArchive $archivePath $destination $item.package_sha256
    Write-Output "Installed $($item.id) $($item.version) in $destination"
}
