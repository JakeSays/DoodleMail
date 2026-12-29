# SPDX-License-Identifier: GPL-3.0-only
#Requires -Version 7.0
param (
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'linux-x64')]
    [string] $Runtime,
    [ValidatePattern('^\d+\.\d+$')]
    [string] $BuildNumber = '0.0'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'src/DoodleMail.Desktop'
$bridge = Join-Path $root 'src/DoodleMail.Mcp'
$output = Join-Path $root "artifacts/$Runtime"
if (Test-Path $output) {
    throw "Move or remove $output before publishing to avoid packaging stale files."
}

$properties = @('-p:Configuration=Release', "-p:RuntimeIdentifier=$Runtime")
dotnet publish $project @properties -p:PublishProfile=NativeAot --self-contained true --version-suffix "nightly.$BuildNumber" -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet publish $bridge @properties -p:PublishAot=true --self-contained true --version-suffix "nightly.$BuildNumber" -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ((Test-Path "$output/DoodleMail.Desktop.dll") -or (Test-Path "$output/DoodleMail.Mcp.dll")) {
    throw 'Expected Native AOT executables, not managed assemblies.'
}
Get-ChildItem $output -File | Where-Object Extension -In '.pdb', '.dbg' | Remove-Item

$licenses = New-Item -ItemType Directory "$output/licenses"
Copy-Item "$root/LICENSE" "$licenses/DoodleMail.txt"
Copy-Item "$root/src/DoodleMail.Desktop/Assets/Octicons/LICENSE.txt" "$licenses/Octicons.txt"
Copy-Item "$root/submodules/MailKit/LICENSE" "$licenses/MailKit.txt"
Copy-Item "$root/submodules/MailKit/submodules/MimeKit/LICENSE" "$licenses/MimeKit.txt"
Copy-Item "$root/submodules/html-editor/THIRD-PARTY-NOTICES.md" "$licenses/html-editor-THIRD-PARTY-NOTICES.md"
Copy-Item "$root/submodules/html-editor/Painting/Native/dav1d.license.txt" "$licenses/dav1d.txt"

# Native AOT consumes each managed build but does not publish its dependency manifest.
foreach ($component in $project, $bridge) {
    $aot = if ($component -eq $project) { '-p:PublishProfile=NativeAot' } else { '-p:PublishAot=true' }
    $paths = dotnet msbuild $component @properties $aot -nologo -getProperty:ProjectDepsFilePath,ProjectAssetsFile
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $paths = ($paths | ConvertFrom-Json).Properties
    $manifest = Get-Content -LiteralPath $paths.ProjectDepsFilePath -Raw | ConvertFrom-Json -AsHashtable
    if ($component -eq $project) {
        $app = $manifest.libraries.Keys | Where-Object { $_ -like 'DoodleMail.Desktop/*' }
        Set-Content "$output/VERSION" ($app.Split('/')[1]) -NoNewline
    }

    $assets = Get-Content -LiteralPath $paths.ProjectAssetsFile -Raw | ConvertFrom-Json -AsHashtable
    foreach ($entry in $manifest.libraries.GetEnumerator()) {
        if ($entry.Value.type -notin 'package', 'runtimepack') { continue }
        $package = ($entry.Key -replace '^runtimepack\.', '').ToLowerInvariant()
        $path = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $package } |
            Where-Object { Test-Path $_ } | Select-Object -First 1
        if (!$path) { throw "Cannot find $package in the NuGet package folders." }
        $name = $package.Split('/')[0]
        Get-ChildItem $path -File | Where-Object { $_.Name -match '^(licen[cs]e|notice|third-party-notices)' } |
            ForEach-Object { Copy-Item $_.FullName "$licenses/$name-$($_.Name)" }
    }
}

if ($Runtime -eq 'win-x64') {
    $bundle = "$output/DoodleMail.mcpb"
    Compress-Archive -Path "$PSScriptRoot/windows/manifest.json", "$output/DoodleMail.Mcp.exe", $licenses.FullName -DestinationPath "$bundle.zip"
    Move-Item "$bundle.zip" $bundle
}
