#Requires -Version 5.1
<#
.SYNOPSIS
    Packs all packable WowUI libraries into NuGet packages and runs an end-to-end
    out-of-repo consumer smoke test against the generated .nupkg artifacts.

.DESCRIPTION
    Steps executed in order (stops on first failure, returns exit code 0 on pass / 1 on fail):
      1. Pack         - runs dotnet pack across WowUI.slnx (-warnaserror) into artifacts/nupkgs/.
      2. Verify nupkg - checks every packable src/ library produced a .nupkg (and .snupkg where
                        applicable), no sample/test/CLI project was packed, and WowUI.Compiler
                        contains analyzers/dotnet/cs/WowUI.Compiler.dll plus
                        buildTransitive/WowUI.Compiler.props.
      3. Smoke test   - creates an isolated .NET 11 console project in a temp directory outside
                        the repository referencing ONLY local WowUI .nupkg packages, compiles a
                        real .wowui component (<style scoped lang="less" token="AliasToken"> +
                        <AntButton> + ConfigProvider) without manual <AdditionalFiles>, builds
                        with -warnaserror, runs it, and verifies layout, events, theming, and
                        [DesignToken] source generation.
      4. Desktop smoke - creates a second isolated consumer referencing ONLY WowUI.Desktop + WowUI.AntDesign
                        (no WowUI.Compiler reference), compiles a .wowui root component with constructor
                        injection, and runs it headless through WowUIDesktopApplication + UseAntDesign().
      5. Templates smoke - installs WowUI.Templates.<ver>.nupkg into an isolated dotnet new custom hive,
                        generates all 5 templates (wowui-desktop, wowui-antd, wowui-arc, wowui-mobile,
                        wowui-wasm) outside the repo, builds each with -warnaserror against local .nupkgs,
                        and runs each headless.

    This file is intentionally ASCII-only for Windows PowerShell 5.1 compatibility.

.PARAMETER Configuration
    Build configuration for dotnet pack and the smoke test. Default Release.

.PARAMETER OutputDir
    Output directory relative to repository root (or absolute path). Default artifacts/nupkgs.

.PARAMETER SkipSmokeTest
    Skip the external NuGet consumer smoke test (only pack and inspect .nupkg layout).

.PARAMETER KeepTempDir
    Preserve the temporary consumer smoke-test directory for diagnostics.

.EXAMPLE
    .\build\pack.ps1

.EXAMPLE
    .\build\pack.ps1 -Configuration Release -OutputDir artifacts\nupkgs
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputDir = 'artifacts/nupkgs',
    [switch]$SkipSmokeTest,
    [switch]$KeepTempDir,
    [switch]$RequireMobileTargets
)

$ErrorActionPreference = 'Continue'

Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path -Parent $PSScriptRoot
$outputFullPath = if ([System.IO.Path]::IsPathRooted($OutputDir)) {
    [System.IO.Path]::GetFullPath($OutputDir)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutputDir))
}

$results = New-Object System.Collections.Generic.List[object]

function Invoke-Native {
    param([string]$File, [string[]]$Arguments)
    $output = & $File @Arguments 2>&1 | ForEach-Object { "$_" }
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = @($output) }
}

function Write-Tail {
    param([string[]]$Lines, [int]$Count = 45)
    Write-Host '    ---- last output lines ----' -ForegroundColor DarkGray
    $Lines | Select-Object -Last $Count | ForEach-Object { Write-Host "    $_" -ForegroundColor DarkGray }
}

function New-StepResult {
    param([bool]$Ok, [string]$Detail, [string[]]$Output)
    if (-not $Ok -and $Output) { Write-Tail -Lines $Output }
    return [pscustomobject]@{ Ok = $Ok; Detail = $Detail }
}

function Get-RepoPackageVersion {
    param([string]$Root)
    $propsPath = Join-Path $Root 'Directory.Build.props'
    [xml]$xml = Get-Content -Path $propsPath -Raw
    $node = $xml.SelectSingleNode('/Project/PropertyGroup/Version')
    if (-not $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) {
        throw "Could not read <Version> from $propsPath"
    }
    return $node.InnerText.Trim()
}

function Get-ExpectedPackableIds {
    param([string]$Root)
    $srcDir = Join-Path $Root 'src'
    $projects = Get-ChildItem -Path $srcDir -Recurse -Filter '*.csproj' |
        Where-Object { $_.BaseName -ne 'WowUI.LanguageServer' } |
        Sort-Object BaseName
    return @($projects | ForEach-Object { $_.BaseName })
}

function Get-CentralPackageProperty {
    param([string]$Root, [string]$Name, [string]$PackageId = '')
    [xml]$xml = Get-Content -Path (Join-Path $Root 'Directory.Packages.props') -Raw
    $node = $xml.SelectSingleNode("/Project/PropertyGroup/$Name")
    if ($node -and -not [string]::IsNullOrWhiteSpace($node.InnerText)) {
        return $node.InnerText.Trim()
    }
    $lookupId = if (-not [string]::IsNullOrWhiteSpace($PackageId)) { $PackageId } elseif ($Name -eq 'NImpellerVersion') { 'NImpeller' } else { '' }
    if ($lookupId) {
        $pkgNode = $xml.SelectSingleNode("/Project/ItemGroup/PackageVersion[@Include='$lookupId']")
        if ($pkgNode -and -not [string]::IsNullOrWhiteSpace($pkgNode.Version)) {
            return $pkgNode.Version.Trim()
        }
    }
    throw "Could not read <$Name> or PackageVersion '$lookupId' from Directory.Packages.props"
}

function Get-CliMobileWorkloads {
    $wlRun = Invoke-Native 'dotnet' @('workload', 'list')
    $hasAndroid = $false
    $hasIos = $false
    $hasWasm = $false
    if ($wlRun.ExitCode -eq 0) {
        foreach ($line in $wlRun.Output) {
            if ($line -match '^\s*android\s+.*\bSDK\b') { $hasAndroid = $true }
            if ($line -match '^\s*ios\s+.*\bSDK\b') { $hasIos = $true }
            if ($line -match '^\s*wasm-tools\s+.*\bSDK\b') { $hasWasm = $true }
        }
    }
    return [pscustomobject]@{
        HasAndroid = $hasAndroid
        HasIos     = $hasIos
        HasWasm    = $hasWasm
        RawOutput  = $wlRun.Output
    }
}

function Test-ZipEntryContainsAsciiToken {
    param($ZipEntry, [string[]]$Tokens)
    $stream = $ZipEntry.Open()
    $ms = New-Object System.IO.MemoryStream
    try {
        $stream.CopyTo($ms)
        $ascii = [System.Text.Encoding]::ASCII.GetString($ms.ToArray())
        foreach ($tok in $Tokens) {
            if ($ascii.IndexOf($tok, [System.StringComparison]::Ordinal) -lt 0) {
                return $tok
            }
        }
        return $null
    }
    finally {
        $ms.Dispose()
        $stream.Dispose()
    }
}

# Creates the isolated consumer feed: seeds cached third-party packages (never WowUI.*) from the host global
# cache so smoke tests run in seconds, and writes a nuget.config resolving every WowUI.* package strictly from
# the freshly packed output. Each seed is @(idPrefix, version); a $null version copies all cached versions.
function Initialize-SmokeWorkspace {
    param([string]$TempRoot, [string]$PackagesDir, [object[]]$Seeds)

    $globalCacheRun = Invoke-Native 'dotnet' @('nuget', 'locals', 'global-packages', '--list')
    $globalCacheDir = $null
    if ($globalCacheRun.ExitCode -eq 0) {
        $cacheLine = ($globalCacheRun.Output | Select-Object -First 1)
        if ($cacheLine -match 'global-packages:\s*(.+)$') {
            $candidateDir = $Matches[1].Trim()
            if (Test-Path $candidateDir) { $globalCacheDir = $candidateDir }
        }
    }
    if ($globalCacheDir) {
        Get-ChildItem -Path $globalCacheDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            $dirName = $_.Name.ToLowerInvariant()
            foreach ($seed in $Seeds) {
                $prefix = $seed[0]
                $seedVersion = $seed[1]
                if ($dirName -ne $prefix -and -not $dirName.StartsWith($prefix, [System.StringComparison]::Ordinal)) { continue }
                if ($null -eq $seedVersion) {
                    Copy-Item -Path $_.FullName -Destination (Join-Path $PackagesDir $_.Name) -Recurse -Force
                }
                else {
                    $versionDir = Join-Path $_.FullName $seedVersion
                    if (Test-Path $versionDir) {
                        $targetDir = Join-Path $PackagesDir $_.Name
                        New-Item -Path $targetDir -ItemType Directory -Force | Out-Null
                        Copy-Item -Path $versionDir -Destination (Join-Path $targetDir $seedVersion) -Recurse -Force
                    }
                }
                break
            }
        }
    }

    $nugetConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-wowui" value="$outputFullPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local-wowui">
      <package pattern="WowUI" />
      <package pattern="WowUI.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@
    [System.IO.File]::WriteAllText((Join-Path $TempRoot 'nuget.config'), $nugetConfig, [System.Text.UTF8Encoding]::new($false))
}

$version = Get-RepoPackageVersion -Root $repoRoot
$expectedIds = Get-ExpectedPackableIds -Root $repoRoot
$mobileWorkloads = Get-CliMobileWorkloads

$steps = New-Object System.Collections.Generic.List[object]

$steps.Add(@{ Name = 'Pack'; Action = {
    if ($RequireMobileTargets -and (-not $mobileWorkloads.HasAndroid -or -not $mobileWorkloads.HasIos)) {
        return New-StepResult $false "-RequireMobileTargets requires both 'android' and 'ios' CLI SDK workloads (HasAndroid=$($mobileWorkloads.HasAndroid), HasIos=$($mobileWorkloads.HasIos))" $mobileWorkloads.RawOutput
    }

    if (Test-Path $outputFullPath) {
        Remove-Item -Path $outputFullPath -Recurse -Force
    }
    New-Item -Path $outputFullPath -ItemType Directory -Force | Out-Null

    $run = Invoke-Native 'dotnet' @(
        'pack', 'WowUI.slnx',
        '-c', $Configuration,
        '-p:EnableAndroidTarget=false',
        '-p:RestoreForceEvaluate=true',
        '-o', $outputFullPath,
        '-warnaserror',
        '-nologo',
        '-v', 'q'
    )
    if ($run.ExitCode -ne 0) {
        return New-StepResult $false "dotnet pack failed (exit $($run.ExitCode))" $run.Output
    }

    # Re-pack WowUI.Platform.Mobile and WowUI.Mobile with all installed CLI mobile workloads enabled
    # so their .nupkg/.snupkg ship lib/net11.0-android*/ (and lib/net11.0-ios*/ when ios CLI workload is installed)
    # alongside lib/net11.0/ without forcing non-packable sample apps in WowUI.slnx to build APKs/IPAs.
    if ($mobileWorkloads.HasAndroid -or $mobileWorkloads.HasIos) {
        $enableAndroidProp = if ($mobileWorkloads.HasAndroid) { 'true' } else { 'false' }
        $enableIosProp = if ($mobileWorkloads.HasIos) { 'true' } else { 'false' }
        foreach ($mobileProj in @(
            'src/WowUI.Platform.Mobile/WowUI.Platform.Mobile.csproj',
            'src/WowUI.Mobile/WowUI.Mobile.csproj'
        )) {
            $mRun = Invoke-Native 'dotnet' @(
                'pack', $mobileProj,
                '-c', $Configuration,
                "-p:EnableAndroidTarget=$enableAndroidProp",
                "-p:EnableIosTarget=$enableIosProp",
                '-p:RestoreForceEvaluate=true',
                '-o', $outputFullPath,
                '-warnaserror',
                '-nologo',
                '-v', 'q'
            )
            if ($mRun.ExitCode -ne 0) {
                return New-StepResult $false "Multi-target mobile dotnet pack failed for $mobileProj (exit $($mRun.ExitCode))" $mRun.Output
            }
        }
    }

    $nupkgs = @(Get-ChildItem -Path $outputFullPath -Filter '*.nupkg')
    $snupkgs = @(Get-ChildItem -Path $outputFullPath -Filter '*.snupkg')
    $mobTargetsSummary = "net11.0" + ($(if ($mobileWorkloads.HasAndroid) { '+android' } else { '' })) + ($(if ($mobileWorkloads.HasIos) { '+ios' } else { '' }))
    return New-StepResult $true "$($nupkgs.Count) .nupkg, $($snupkgs.Count) .snupkg ($Configuration, v$version, mobile=$mobTargetsSummary)" $null
} })

$steps.Add(@{ Name = 'Verify nupkg layout'; Action = {
    $actualNupkgs = @(Get-ChildItem -Path $outputFullPath -Filter '*.nupkg' | Select-Object -ExpandProperty Name)
    $expectedNupkgs = @($expectedIds | ForEach-Object { "$($_).$version.nupkg" })

    $missing = @($expectedNupkgs | Where-Object { $actualNupkgs -notcontains $_ })
    if ($missing.Count -gt 0) {
        return New-StepResult $false ("Missing expected .nupkg(s): " + ($missing -join ', ')) $actualNupkgs
    }

    $unexpected = @($actualNupkgs | Where-Object { $expectedNupkgs -notcontains $_ })
    if ($unexpected.Count -gt 0) {
        return New-StepResult $false ("Unexpected non-library .nupkg(s): " + ($unexpected -join ', ')) $actualNupkgs
    }

    foreach ($id in $expectedIds) {
        $nupkgPath = Join-Path $outputFullPath "$id.$version.nupkg"
        $snupkgPath = Join-Path $outputFullPath "$id.$version.snupkg"

        if ($id -ne 'WowUI' -and $id -ne 'WowUI.Compiler' -and $id -ne 'WowUI.Templates' -and -not (Test-Path $snupkgPath)) {
            return New-StepResult $false "Missing symbol package: $id.$version.snupkg" $null
        }

        $zip = [System.IO.Compression.ZipFile]::OpenRead($nupkgPath)
        try {
            $entries = @($zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' })
            if ($entries -notcontains 'README.md') {
                return New-StepResult $false "$id.$version.nupkg is missing README.md" $entries
            }

            $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
            if (-not $nuspecEntry) {
                return New-StepResult $false "$id.$version.nupkg is missing .nuspec" $entries
            }

            $sr = New-Object System.IO.StreamReader($nuspecEntry.Open())
            try { $nuspecText = $sr.ReadToEnd() } finally { $sr.Dispose() }

            if ($nuspecText -notmatch '<license type="expression">MIT</license>') {
                return New-StepResult $false "$id.$version.nupkg missing MIT license expression in nuspec" @($nuspecText)
            }
            if ($nuspecText -notmatch '<readme>README\.md</readme>') {
                return New-StepResult $false "$id.$version.nupkg missing <readme>README.md</readme> in nuspec" @($nuspecText)
            }

            if ($id -eq 'WowUI') {
                $hasLib = @($entries | Where-Object { $_ -like 'lib/*' }).Count -gt 0
                if ($hasLib) {
                    return New-StepResult $false "WowUI.$version.nupkg meta-package should not ship lib/ assemblies" $entries
                }
                if ($nuspecText -notmatch '<dependency id="WowUI\.Compiler" version="[^"]+" include="All"') {
                    return New-StepResult $false 'WowUI nuspec must depend on WowUI.Compiler with include="All"' @($nuspecText)
                }
                foreach ($reqDep in @('WowUI.Core', 'WowUI.Reactive', 'WowUI.Mvvm', 'WowUI.Style', 'WowUI.Layout', 'WowUI.Rendering.Abstractions', 'WowUI.Platform.Abstractions', 'WowUI.Controls', 'WowUI.Hosting')) {
                    if ($nuspecText -notmatch ('<dependency id="' + [regex]::Escape($reqDep) + '"')) {
                        return New-StepResult $false "WowUI nuspec missing core dependency '$reqDep'" @($nuspecText)
                    }
                }
                foreach ($forbiddenDep in @('WowUI.DevTools', 'WowUI.DevTools.Protocol', 'WowUI.HotReload', 'WowUI.Compiler.Core', 'WowUI.Desktop.DevTools', 'WowUI.Mobile.DevTools', 'SkiaSharp', 'NImpeller', 'Avalonia.NImpeller')) {
                    if ($nuspecText -match ('<dependency id="' + [regex]::Escape($forbiddenDep) + '"')) {
                        return New-StepResult $false "WowUI platform-neutral nuspec must not depend on '$forbiddenDep'" @($nuspecText)
                    }
                }
            }

            if ($id -eq 'WowUI.Core') {
                if ($nuspecText -notmatch '<dependency id="WowUI\.Compiler" version="[^"]+" include="All"') {
                    return New-StepResult $false 'WowUI.Core nuspec must depend on WowUI.Compiler with include="All" so every WowUI.* package flows the .wowui source generator' @($nuspecText)
                }
            }

            if ($id -eq 'WowUI.Compiler') {
                if ($nuspecText -notmatch '<developmentDependency>true</developmentDependency>') {
                    return New-StepResult $false 'WowUI.Compiler nuspec must declare <developmentDependency>true</developmentDependency>' @($nuspecText)
                }
                $analyzerPath = 'analyzers/dotnet/cs/WowUI.Compiler.dll'
                $propsEntryPath = 'buildTransitive/WowUI.Compiler.props'
                if ($entries -notcontains $analyzerPath) {
                    return New-StepResult $false "WowUI.Compiler.$version.nupkg missing $analyzerPath" $entries
                }
                if ($entries -notcontains $propsEntryPath) {
                    return New-StepResult $false "WowUI.Compiler.$version.nupkg missing $propsEntryPath" $entries
                }
                $hasLib = @($entries | Where-Object { $_ -like 'lib/*' }).Count -gt 0
                if ($hasLib) {
                    return New-StepResult $false "WowUI.Compiler.$version.nupkg should not ship lib/ assemblies" $entries
                }

                $propsEntry = $zip.Entries | Where-Object { ($_.FullName -replace '\\', '/') -eq $propsEntryPath } | Select-Object -First 1
                $psr = New-Object System.IO.StreamReader($propsEntry.Open())
                try { $propsText = $psr.ReadToEnd() } finally { $psr.Dispose() }
                if ($propsText -notmatch 'AdditionalFiles' -or $propsText -notmatch 'Watch' -or $propsText -notmatch '\*\.wowui') {
                    return New-StepResult $false 'buildTransitive/WowUI.Compiler.props missing AdditionalFiles/Watch globs for *.wowui' @($propsText)
                }
            }

            # WowUI.Desktop, WowUI.Mobile, and WowUI.Browser must flow the .wowui source generator (analyzers + buildTransitive) to consumers.
            if ($id -eq 'WowUI.Desktop' -or $id -eq 'WowUI.Mobile' -or $id -eq 'WowUI.Browser') {
                if ($nuspecText -notmatch '<dependency id="WowUI\.Compiler" version="[^"]+" include="All"') {
                    return New-StepResult $false "$id nuspec must depend on WowUI.Compiler with include=`"All`"" @($nuspecText)
                }
                if ($nuspecText -notmatch '<dependency id="Microsoft\.Extensions\.Hosting"') {
                    return New-StepResult $false "$id nuspec must depend on Microsoft.Extensions.Hosting" @($nuspecText)
                }
                # Option A invariant: runtime host packages must never pull dev-only DevTools / HotReload / Compiler.Core packages.
                foreach ($forbiddenDep in @('WowUI.DevTools', 'WowUI.DevTools.Protocol', 'WowUI.HotReload', 'WowUI.Compiler.Core', 'WowUI.Desktop.DevTools', 'WowUI.Mobile.DevTools')) {
                    if ($nuspecText -match ('<dependency id="' + [regex]::Escape($forbiddenDep) + '"')) {
                        return New-StepResult $false "$id nuspec must not depend on dev-only package '$forbiddenDep'" @($nuspecText)
                    }
                }
            }

            # Pluggable rendering engine invariant (MEM-03/MEM-05/MEM-07/MEM-08):
            # All 3 unified hosts (WowUI.Desktop, WowUI.Mobile, WowUI.Browser) default to WowUI.Rendering.Gpu,
            # and none of the host or platform packages may hard-depend on opt-in Impeller or SkiaSharp backends.
            if ($id -eq 'WowUI.Desktop' -or $id -eq 'WowUI.Mobile' -or $id -eq 'WowUI.Browser') {
                if ($nuspecText -notmatch '<dependency id="WowUI\.Rendering\.Gpu"') {
                    return New-StepResult $false "$id nuspec must depend on default WowUI.Rendering.Gpu backend" @($nuspecText)
                }
            }
            if ($id -eq 'WowUI.Desktop' -or $id -eq 'WowUI.Platform.Desktop' -or $id -eq 'WowUI.Mobile' -or $id -eq 'WowUI.Platform.Mobile' -or $id -eq 'WowUI.Browser' -or $id -eq 'WowUI.Platform.Browser') {
                foreach ($optInDep in @('WowUI.Rendering.Impeller', 'NImpeller', 'Avalonia.NImpeller', 'WowUI.Rendering.Web', 'SkiaSharp')) {
                    if ($nuspecText -match ('<dependency id="' + [regex]::Escape($optInDep) + '"')) {
                        return New-StepResult $false "$id nuspec must not hard-depend on opt-in package '$optInDep'" @($nuspecText)
                    }
                }
            }

            if ($id -eq 'WowUI.Desktop.DevTools') {
                if ($nuspecText -notmatch '<developmentDependency>true</developmentDependency>') {
                    return New-StepResult $false 'WowUI.Desktop.DevTools nuspec must declare <developmentDependency>true</developmentDependency>' @($nuspecText)
                }
                foreach ($reqDep in @('WowUI.Desktop', 'WowUI.DevTools', 'WowUI.HotReload')) {
                    if ($nuspecText -notmatch ('<dependency id="' + [regex]::Escape($reqDep) + '"')) {
                        return New-StepResult $false "WowUI.Desktop.DevTools nuspec missing dependency '$reqDep'" @($nuspecText)
                    }
                }
                if ($entries -notcontains 'buildTransitive/WowUI.Desktop.DevTools.targets') {
                    return New-StepResult $false "WowUI.Desktop.DevTools.$version.nupkg missing buildTransitive/WowUI.Desktop.DevTools.targets" $entries
                }
            }

            if ($id -eq 'WowUI.Mobile.DevTools') {
                if ($nuspecText -notmatch '<developmentDependency>true</developmentDependency>') {
                    return New-StepResult $false 'WowUI.Mobile.DevTools nuspec must declare <developmentDependency>true</developmentDependency>' @($nuspecText)
                }
                foreach ($reqDep in @('WowUI.Mobile', 'WowUI.DevTools')) {
                    if ($nuspecText -notmatch ('<dependency id="' + [regex]::Escape($reqDep) + '"')) {
                        return New-StepResult $false "WowUI.Mobile.DevTools nuspec missing dependency '$reqDep'" @($nuspecText)
                    }
                }
                if ($entries -notcontains 'buildTransitive/WowUI.Mobile.DevTools.targets') {
                    return New-StepResult $false "WowUI.Mobile.DevTools.$version.nupkg missing buildTransitive/WowUI.Mobile.DevTools.targets" $entries
                }
            }

            # Browser WebAssembly JS interop invariant (Issue #28 / FIX-27):
            # WowUI.Platform.Browser must ship contentFiles/any/any/wwwroot/wowui-skwasm.js AND its standard
            # lib/net11.0/WowUI.Platform.Browser.dll must unconditionally export WasmBrowserJsHost and
            # BrowserWasmJsNative ([JSExport]/[JSImport] callbacks consumed by getAssemblyExports('WowUI.Platform.Browser')).
            if ($id -eq 'WowUI.Platform.Browser') {
                $jsRuntimeEntry = 'contentFiles/any/any/wwwroot/wowui-skwasm.js'
                if ($entries -notcontains $jsRuntimeEntry) {
                    return New-StepResult $false "WowUI.Platform.Browser.$version.nupkg missing $jsRuntimeEntry" $entries
                }
                $browserDllEntry = $zip.Entries | Where-Object {
                    ($_.FullName -replace '\\', '/') -eq 'lib/net11.0/WowUI.Platform.Browser.dll'
                } | Select-Object -First 1
                if (-not $browserDllEntry) {
                    return New-StepResult $false "WowUI.Platform.Browser.$version.nupkg missing lib/net11.0/WowUI.Platform.Browser.dll" $entries
                }
                $expectedBrowserTokens = @(
                    'WasmBrowserJsHost',
                    'BrowserWasmJsNative',
                    'OnAnimationFrame',
                    'OnViewportResize',
                    'OnPointerEvent',
                    'OnDragDropEvent',
                    'SubmitGpuSdfFrame',
                    'wowuiSkwasm'
                )
                $missingBrowserTok = Test-ZipEntryContainsAsciiToken -ZipEntry $browserDllEntry -Tokens $expectedBrowserTokens
                if ($missingBrowserTok) {
                    return New-StepResult $false "lib/net11.0/WowUI.Platform.Browser.dll in WowUI.Platform.Browser.$version.nupkg does not export '$missingBrowserTok'" $entries
                }
            }

            # Multi-target mobile library invariant (Issue #27 / FIX-26):
            # WowUI.Platform.Mobile and WowUI.Mobile must ship lib/net11.0/ plus platform-specific
            # lib/net11.0-android*/ (exporting WowUiAndroidActivity / DefaultConfigurationChanges / AndroidSurfaceHost)
            # and lib/net11.0-ios*/ (exporting WowUiIosViewController / IosSurfaceHost) whenever the workloads are present.
            if ($id -eq 'WowUI.Platform.Mobile' -or $id -eq 'WowUI.Mobile') {
                $netLibPath = "lib/net11.0/$id.dll"
                if ($entries -notcontains $netLibPath) {
                    return New-StepResult $false "$id.$version.nupkg missing $netLibPath" $entries
                }

                if ($mobileWorkloads.HasAndroid -or $RequireMobileTargets) {
                    $androidEntry = $zip.Entries | Where-Object {
                        ($_.FullName -replace '\\', '/') -match "^lib/net11\.0-android[^/]*/$([regex]::Escape($id))\.dll$"
                    } | Select-Object -First 1
                    if (-not $androidEntry) {
                        return New-StepResult $false "$id.$version.nupkg missing lib/net11.0-android*/$id.dll" $entries
                    }
                    if ($nuspecText -notmatch '<group targetFramework="net11\.0-android[^"]*"') {
                        return New-StepResult $false "$id.$version.nupkg nuspec missing net11.0-android dependency group" @($nuspecText)
                    }
                    $expectedAndroidTokens = if ($id -eq 'WowUI.Mobile') {
                        @('WowUiAndroidActivity', 'DefaultConfigurationChanges')
                    } else {
                        @('AndroidSurfaceHost', 'WowUiAndroidSurfaceView')
                    }
                    $missingTok = Test-ZipEntryContainsAsciiToken -ZipEntry $androidEntry -Tokens $expectedAndroidTokens
                    if ($missingTok) {
                        return New-StepResult $false "$($androidEntry.FullName) in $id.$version.nupkg does not export '$missingTok'" $entries
                    }
                }

                if ($mobileWorkloads.HasIos -or $RequireMobileTargets) {
                    $iosEntry = $zip.Entries | Where-Object {
                        ($_.FullName -replace '\\', '/') -match "^lib/net11\.0-ios[^/]*/$([regex]::Escape($id))\.dll$"
                    } | Select-Object -First 1
                    if (-not $iosEntry) {
                        return New-StepResult $false "$id.$version.nupkg missing lib/net11.0-ios*/$id.dll" $entries
                    }
                    if ($nuspecText -notmatch '<group targetFramework="net11\.0-ios[^"]*"') {
                        return New-StepResult $false "$id.$version.nupkg nuspec missing net11.0-ios dependency group" @($nuspecText)
                    }
                    $expectedIosTokens = if ($id -eq 'WowUI.Mobile') {
                        @('WowUiIosViewController', 'WowUiIosApplicationDelegate')
                    } else {
                        @('IosSurfaceHost', 'WowUiIosMetalView')
                    }
                    $missingIosTok = Test-ZipEntryContainsAsciiToken -ZipEntry $iosEntry -Tokens $expectedIosTokens
                    if ($missingIosTok) {
                        return New-StepResult $false "$($iosEntry.FullName) in $id.$version.nupkg does not export '$missingIosTok'" $entries
                    }
                }
            }

            # WowUI.Templates must declare PackageType=Template, ship zero lib/ assemblies, and contain all 5 template.json manifests.
            if ($id -eq 'WowUI.Templates') {
                if ($nuspecText -notmatch '<packageType\s+name="Template"') {
                    return New-StepResult $false 'WowUI.Templates nuspec must declare <packageType name="Template" />' @($nuspecText)
                }
                $hasLib = @($entries | Where-Object { $_ -like 'lib/*' }).Count -gt 0
                if ($hasLib) {
                    return New-StepResult $false "WowUI.Templates.$version.nupkg should not ship lib/ assemblies" $entries
                }
                foreach ($tpl in @('wowui-desktop', 'wowui-antd', 'wowui-arc', 'wowui-mobile', 'wowui-wasm')) {
                    $manifest = "content/$tpl/.template.config/template.json"
                    if ($entries -notcontains $manifest) {
                        return New-StepResult $false "WowUI.Templates.$version.nupkg missing $manifest" $entries
                    }
                }
            }
        }
        finally {
            $zip.Dispose()
        }
    }

    return New-StepResult $true "all $($expectedIds.Count) packages verified (analyzer + buildTransitive props + MIT + README + snupkg)" $null
} })

if (-not $SkipSmokeTest) {
    $steps.Add(@{ Name = 'Consumer smoke test'; Action = {
        $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('wowui-nuget-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        $projectDir = Join-Path $tempRoot 'ConsumerSmoke'
        $packagesDir = Join-Path $tempRoot 'packages'
        New-Item -Path $projectDir -ItemType Directory -Force | Out-Null
        New-Item -Path $packagesDir -ItemType Directory -Force | Out-Null

        try {
            Initialize-SmokeWorkspace -TempRoot $tempRoot -PackagesDir $packagesDir -Seeds @(
                @('communitytoolkit.mvvm', $null),
                @('sdcb.simdcodecs.', $null))

            # Single-package consumer (NO WowUI.Sdk, NO manual WowUI.Compiler, NO <AdditionalFiles>, NO <LangVersion>preview</LangVersion>):
            # referencing ONLY WowUI.AntDesign must flow WowUI.Compiler, WowUI.Core.props, and CommunityToolkit.Mvvm source generators,
            # while emitting 0 compiler/analyzer/devtools DLLs in bin/.
            $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="WowUI.AntDesign" Version="$version" />
  </ItemGroup>
</Project>
"@
            $csprojPath = Join-Path $projectDir 'ConsumerSmoke.csproj'
            [System.IO.File]::WriteAllText($csprojPath, $csproj, [System.Text.UTF8Encoding]::new($false))

            $wowui = @'
@namespace ConsumerSmoke
@using WowUI.AntDesign
@using WowUI.Reactive

@param ConfigProvider? ThemeConfig

<script>
public Signal<int> ClickCount { get; } = new(0);
public AntButton? ActionButtonRef { get; private set; }

public void Increment()
{
    ClickCount.Value++;
}
</script>

<template>
  <div class="smoke-card">
    <text class="smoke-title">Clicks: {ClickCount.Value}</text>
    <AntButton ref={ActionButtonRef}
               Config={ThemeConfig}
               Type={AntButtonType.Primary}
               Text="Boost"
               OnClick={Increment} />
  </div>
</template>

<style scoped lang="less" token="AliasToken">
@pad: 12px;

.smoke-card {
  flex-direction: column;
  width: 320px;
  padding: @pad;
  gap: @pad / 2;
  background: {token.ColorBgContainer};
  border: 1px solid {token.ColorBorder};
  border-radius: {token.BorderRadiusLG};
}

.smoke-title {
  font-size: {token.FontSizeLG};
  color: {token.ColorText};
}
</style>
'@
            [System.IO.File]::WriteAllText((Join-Path $projectDir 'SmokeCard.wowui'), $wowui, [System.Text.UTF8Encoding]::new($false))

            $tokenCs = @'
using WowUI.Style;

namespace ConsumerSmoke;

[DesignToken]
public readonly record struct ConsumerBadgeToken(
    AliasToken Alias,
    float PillHeight) : IComponentToken<ConsumerBadgeToken>
{
    static ConsumerBadgeToken IComponentToken<ConsumerBadgeToken>.FromAlias(in AliasToken alias)
        => FromAlias(in alias, default);

    public static ConsumerBadgeToken FromAlias(in AliasToken alias, in ConsumerBadgeTokenPatch patch = default)
    {
        var defaults = new ConsumerBadgeToken(alias, alias.ControlHeightSM);
        return patch.HasAnyOverride ? patch.ApplyTo(in defaults) : defaults;
    }
}
'@
            [System.IO.File]::WriteAllText((Join-Path $projectDir 'ConsumerBadgeToken.cs'), $tokenCs, [System.Text.UTF8Encoding]::new($false))

            $programCs = @'
using System;
using System.Globalization;
using WowUI.AntDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;
using ConsumerSmoke;

var arena = new NodeArena();
var scheduler = new ReactiveScheduler();
var layout = new FlexLayoutEngine();

using var scope = scheduler.EnterScope();

var config = new ConfigProvider(new ThemeConfig
{
    Algorithms = [ThemeAlgorithm.Default],
    Token = new SeedTokenPatch { ColorPrimary = ColorRgba.FromHex("#1677FF") }
});

var root = arena.CreateNode(ElementTag.Root, "SmokeRoot");
using var card = new SmokeCard { ThemeConfig = config };
card.Mount(arena, root);
card.ApplyTheme(arena, config.Theme.Value, config.StyleCache);
scheduler.FlushFrame();

if (card.ActionButtonRef is null || card.ActionButtonRef.RootNode.IsNone)
{
    Console.Error.WriteLine("AntButton ref was not mounted.");
    return 1;
}

var lightBg = ColorRgba.FromPacked(StyleResolver.GetComputedStyle(arena, card.RootNode).BackgroundRgba);
var lightBtnBg = ColorRgba.FromPacked(StyleResolver.GetComputedStyle(arena, card.ActionButtonRef.RootNode).BackgroundRgba);
if (lightBtnBg != config.Theme.Value.Alias.ColorPrimary)
{
    Console.Error.WriteLine($"Expected AntButton primary bg {config.Theme.Value.Alias.ColorPrimary.ToHex()}, got {lightBtnBg.ToHex()}.");
    return 1;
}

layout.ComputeLayout(arena, root, 640f, 480f);
var cardBox = arena.GetBoxModel(card.RootNode).BorderBox;
if (cardBox.Width < 319f || cardBox.Height <= 0f)
{
    Console.Error.WriteLine($"Unexpected card layout box: {cardBox.Width}x{cardBox.Height}.");
    return 1;
}

arena.DispatchEvent(card.ActionButtonRef.RootNode, EventKind.Click);
scheduler.FlushFrame();

if (card.ClickCount.Peek() != 1)
{
    Console.Error.WriteLine($"Expected ClickCount=1 after AntButton click, got {card.ClickCount.Peek()}.");
    return 1;
}

var titleNode = arena.GetTopology(card.RootNode).FirstChild;
var titleText = arena.GetText(titleNode);
if (!string.Equals(titleText, "Clicks: 1", StringComparison.Ordinal))
{
    Console.Error.WriteLine($"Expected reactive text 'Clicks: 1', got '{titleText}'.");
    return 1;
}

config.UpdateTheme(new ThemeConfig
{
    Algorithms = [ThemeAlgorithm.Dark],
    Token = new SeedTokenPatch { ColorPrimary = ColorRgba.FromHex("#722ED1") }
});
card.ApplyTheme(arena, config.Theme.Value, config.StyleCache);
scheduler.FlushFrame();

var darkBg = ColorRgba.FromPacked(StyleResolver.GetComputedStyle(arena, card.RootNode).BackgroundRgba);
if (darkBg == lightBg)
{
    Console.Error.WriteLine("Dark theme did not update scoped LESS component background.");
    return 1;
}

var badgePatch = new ConsumerBadgeTokenPatch { PillHeight = 28f };
var badgeToken = ConsumerBadgeToken.FromAlias(config.Theme.Value.Alias, in badgePatch);
if (MathF.Abs(badgeToken.PillHeight - 28f) > 0.01f)
{
    Console.Error.WriteLine($"Expected generated ConsumerBadgeTokenPatch PillHeight=28, got {badgeToken.PillHeight}.");
    return 1;
}

card.Unmount(arena);
if (arena.ActiveCount != 1)
{
    Console.Error.WriteLine($"Expected clean unmount leaving only root node (ActiveCount=1), got {arena.ActiveCount}.");
    return 1;
}

Console.WriteLine(string.Format(
    CultureInfo.InvariantCulture,
    "[NuGetSmoke] PASS | Clicks={0} | LightBg={1} | DarkBg={2} | Layout={3:F0}x{4:F0} | PatchHeight={5:F0}",
    card.ClickCount.Peek(),
    lightBg.ToHex(),
    darkBg.ToHex(),
    cardBox.Width,
    cardBox.Height,
    badgeToken.PillHeight));
return 0;
'@
            [System.IO.File]::WriteAllText((Join-Path $projectDir 'Program.cs'), $programCs, [System.Text.UTF8Encoding]::new($false))

            Push-Location $projectDir
            try {
                $buildRun = Invoke-Native 'dotnet' @(
                    'build', $csprojPath,
                    '-c', $Configuration,
                    "-p:RestorePackagesPath=$packagesDir",
                    '-warnaserror',
                    '-nologo',
                    '-v', 'q'
                )
                if ($buildRun.ExitCode -ne 0) {
                    return New-StepResult $false "consumer dotnet build failed (exit $($buildRun.ExitCode))" $buildRun.Output
                }

                # Confirm buildTransitive/WowUI.Compiler.props populated Watch items for *.wowui too.
                $watchRun = Invoke-Native 'dotnet' @(
                    'msbuild', $csprojPath,
                    '-nologo',
                    '-getItem:Watch',
                    "-p:RestorePackagesPath=$packagesDir"
                )
                if ($watchRun.ExitCode -ne 0 -or (($watchRun.Output -join "`n") -notmatch 'SmokeCard\.wowui')) {
                    return New-StepResult $false 'buildTransitive/WowUI.Compiler.props did not inject Watch item for SmokeCard.wowui' $watchRun.Output
                }

                $execRun = Invoke-Native 'dotnet' @(
                    'run', '--project', $csprojPath,
                    '-c', $Configuration,
                    '--no-build'
                )
                if ($execRun.ExitCode -ne 0) {
                    return New-StepResult $false "consumer app exited with code $($execRun.ExitCode)" $execRun.Output
                }

                $passLine = ($execRun.Output | Where-Object { $_ -match '^\[NuGetSmoke\] PASS' } | Select-Object -Last 1)
                if (-not $passLine) {
                    return New-StepResult $false 'missing [NuGetSmoke] PASS marker in consumer output' $execRun.Output
                }

                $smokeOutDir = Join-Path $projectDir "bin\$Configuration\net11.0"
                $leakedDlls = @(Get-ChildItem -Path $smokeOutDir -Recurse -Filter '*.dll' -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -match '^(WowUI\.Compiler|Microsoft\.CodeAnalysis|CommunityToolkit\.Mvvm\.SourceGenerators|CommunityToolkit\.Mvvm\.CodeFixers|WowUI\..*DevTools|WowUI\.HotReload)' })
                if ($leakedDlls.Count -gt 0) {
                    return New-StepResult $false ("Single-package consumer output leaked compiler/analyzer/dev DLLs: " + (($leakedDlls | Select-Object -ExpandProperty Name) -join ', ')) $null
                }

                return New-StepResult $true $passLine.Trim() $null
            }
            finally {
                Pop-Location
            }
        }
        finally {
            if (-not $KeepTempDir -and (Test-Path $tempRoot)) {
                Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } })

    # Avalonia-style standard NuGet consumer (NO WowUI.Sdk):
    # 1) SharedUiLib references ONLY the single umbrella package 'WowUI' (compiles .wowui + [ObservableProperty] ViewModel).
    # 2) NoSdkPlugin references ONLY 'WowUI' with ExcludeAssets="runtime" (compiles .wowui + 0 WowUI*.dll in bin/ & deps.json).
    # 3) DesktopSmoke references WowUI.Desktop + WowUI.AntDesign + unconditional WowUI.Desktop.DevTools (no Condition attribute!),
    #    proving Debug activates DevTools while Release build & publish automatically strip 100% of dev/compiler/analyzer DLLs.
    $steps.Add(@{ Name = 'Desktop consumer smoke test'; Action = {
        $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('wowui-desktop-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        $sharedLibDir = Join-Path $tempRoot 'SharedUiLib'
        $pluginLibDir = Join-Path $tempRoot 'NoSdkPlugin'
        $projectDir = Join-Path $tempRoot 'DesktopSmoke'
        $publishDir = Join-Path $tempRoot 'publish-release'
        $packagesDir = Join-Path $tempRoot 'packages'
        foreach ($d in @($sharedLibDir, $pluginLibDir, $projectDir, $packagesDir)) {
            New-Item -Path $d -ItemType Directory -Force | Out-Null
        }

        try {
            $nimpellerVersion = Get-CentralPackageProperty -Root $repoRoot -Name 'NImpellerVersion'
            Initialize-SmokeWorkspace -TempRoot $tempRoot -PackagesDir $packagesDir -Seeds @(
                @('communitytoolkit.mvvm', $null),
                @('sdcb.simdcodecs.', $null),
                @('nimpeller', $nimpellerVersion),
                @('microsoft.extensions.', $null))

            $sharedCsprojPath = Join-Path $sharedLibDir 'SharedUiLib.csproj'
            [System.IO.File]::WriteAllText($sharedCsprojPath, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="WowUI" Version="$version" />
  </ItemGroup>
</Project>
"@, [System.Text.UTF8Encoding]::new($false))
            [System.IO.File]::WriteAllText((Join-Path $sharedLibDir 'SharedViewModel.cs'), @'
using CommunityToolkit.Mvvm.ComponentModel;

namespace SharedUiLib;

public partial class SharedBannerViewModel : ObservableObject
{
    [ObservableProperty]
    private string _header = "Avalonia-Style Single Package";
}
'@, [System.Text.UTF8Encoding]::new($false))
            [System.IO.File]::WriteAllText((Join-Path $sharedLibDir 'SharedBanner.wowui'), @'
@namespace SharedUiLib;
@using WowUI.Core;

@component SharedBanner(string Label = "Ready") {
  return (
    <div class="banner">
      <text>{Label}</text>
    </div>
  );
}

<style scoped lang="css" token="AliasToken">
.banner { padding: 4px; color: {token.ColorText}; }
</style>
'@, [System.Text.UTF8Encoding]::new($false))

            $pluginCsprojPath = Join-Path $pluginLibDir 'NoSdkPlugin.csproj'
            [System.IO.File]::WriteAllText($pluginCsprojPath, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <EnableDynamicLoading>true</EnableDynamicLoading>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="WowUI" Version="$version" ExcludeAssets="runtime" />
  </ItemGroup>
</Project>
"@, [System.Text.UTF8Encoding]::new($false))
            [System.IO.File]::WriteAllText((Join-Path $pluginLibDir 'PluginWidget.wowui'), @'
@namespace NoSdkPlugin;
@using WowUI.Core;

@component PluginWidget() {
  return (
    <div class="plug"><text>Plugin</text></div>
  );
}

<style scoped lang="css" token="AliasToken">
.plug { padding: 2px; }
</style>
'@, [System.Text.UTF8Encoding]::new($false))

            $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="WowUI.Desktop" Version="$version" />
    <PackageReference Include="WowUI.Desktop.DevTools" Version="$version" />
    <PackageReference Include="WowUI.AntDesign" Version="$version" />
    <ProjectReference Include="..\SharedUiLib\SharedUiLib.csproj" />
  </ItemGroup>
</Project>
"@
            $csprojPath = Join-Path $projectDir 'DesktopSmoke.csproj'
            [System.IO.File]::WriteAllText($csprojPath, $csproj, [System.Text.UTF8Encoding]::new($false))

            $wowui = @'
@namespace DesktopSmoke
@using WowUI.AntDesign
@using WowUI.Reactive

<script>
private readonly CounterService _counter;

public MainView(CounterService counter)
{
    _counter = counter;
}

public AntButton? ActionButtonRef { get; private set; }
public Signal<int> Clicks { get; } = new(0);

public void Increment()
{
    Clicks.Value = _counter.Next();
}
</script>

<template>
  <div class="page">
    <text class="title">Clicks: {Clicks.Value}</text>
    <AntButton ref={ActionButtonRef} Type={AntButtonType.Primary} Text="Go" OnClick={Increment} />
  </div>
</template>

<style scoped lang="less" token="AliasToken">
.page {
  flex-direction: column;
  padding: 16px;
  gap: 8px;
  background: {token.ColorBgContainer};
}

.title {
  font-size: {token.FontSizeLG};
  color: {token.ColorText};
}
</style>
'@
            [System.IO.File]::WriteAllText((Join-Path $projectDir 'MainView.wowui'), $wowui, [System.Text.UTF8Encoding]::new($false))

            $programCs = @'
using DesktopSmoke;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedUiLib;
using WowUI.AntDesign;
using WowUI.Controls;
using WowUI.Desktop;
using WowUI.Style;

var sharedVm = new SharedBannerViewModel { Header = "Updated via SourceGen" };
using var sharedBanner = new SharedBanner { Label = sharedVm.Header };

var builder = WowUIDesktopApplication.CreateBuilder(["--headless", "--smoke-test", "5"]);
builder.Logging.ClearProviders();
builder.Services.AddSingleton<CounterService>();
builder.UseAntDesign();
builder.UseDeveloperTools(enableHotReload: false);
using var app = builder.Build();

string buttonBg;
bool devToolsActive;
using (var session = app.CreateSession<MainView>())
{
    devToolsActive = session.DeveloperTools is { IsDevToolsEnabled: true };
    var view = (MainView)session.RootComponent!;
    _ = session.RenderFrame(16.0);
    var button = view.ActionButtonRef!.RootNode;
    var primary = app.Services.GetRequiredService<ConfigProvider>().Theme.Value.Alias.ColorPrimary;
    var bg = ColorRgba.FromPacked(StyleResolver.GetComputedStyle(session.Arena, button).BackgroundRgba);
    if (bg != primary)
    {
        Console.Error.WriteLine($"Expected UseAntDesign() primary button background {primary.ToHex()}, got {bg.ToHex()}.");
        return 1;
    }
    buttonBg = bg.ToHex();

    var rect = OverlayPositioner.ComputeNodeViewportRect(session.Arena, button);
    ((HeadlessDesktopWindow)session.Window).SimulateClick(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f);
    _ = session.RenderFrame(16.0);
    if (view.Clicks.Peek() != 1)
    {
        Console.Error.WriteLine($"Expected 1 routed click through the injected CounterService, got {view.Clicks.Peek()}.");
        return 1;
    }
}

var runExit = app.Run<MainView>();
if (runExit != 0)
{
    Console.Error.WriteLine($"Headless Run<MainView>() returned {runExit}.");
    return 1;
}

Console.WriteLine($"[DesktopNuGetSmoke] PASS | Clicks=1 | ButtonBg={buttonBg} | DevToolsActive={devToolsActive} | RunFrames={app.Options.AutoExitAfterFrames} | RunExit={runExit}");
return 0;

namespace DesktopSmoke
{
    public sealed class CounterService
    {
        private int _count;
        public int Next() => ++_count;
    }
}
'@
            [System.IO.File]::WriteAllText((Join-Path $projectDir 'Program.cs'), $programCs, [System.Text.UTF8Encoding]::new($false))

            # Verify non-SDK dynamic plugin builds with 0 WowUI*.dll in output & deps.json
            $pluginBuild = Invoke-Native 'dotnet' @(
                'build', $pluginCsprojPath,
                '-c', 'Release',
                "-p:RestorePackagesPath=$packagesDir",
                '-warnaserror',
                '-nologo',
                '-v', 'q'
            )
            if ($pluginBuild.ExitCode -ne 0) {
                return New-StepResult $false "non-SDK dynamic plugin build failed (exit $($pluginBuild.ExitCode))" $pluginBuild.Output
            }
            $pluginOut = Join-Path $pluginLibDir 'bin\Release\net11.0'
            $pluginWowDlls = @(Get-ChildItem -Path $pluginOut -Filter 'WowUI*.dll' -ErrorAction SilentlyContinue)
            if ($pluginWowDlls.Count -gt 0) {
                return New-StepResult $false ("Non-SDK plugin unexpectedly shipped WowUI DLLs: " + ($pluginWowDlls.Name -join ', ')) $null
            }
            $pluginDeps = Join-Path $pluginOut 'NoSdkPlugin.deps.json'
            if (-not (Test-Path $pluginDeps) -or ([System.IO.File]::ReadAllText($pluginDeps) -match 'WowUI')) {
                return New-StepResult $false 'Non-SDK plugin deps.json missing or contains WowUI runtime entries' $null
            }

            # Verify non-SDK Debug build activates WowUI.Desktop.DevTools automatically
            $dbgBuild = Invoke-Native 'dotnet' @(
                'build', $csprojPath,
                '-c', 'Debug',
                "-p:RestorePackagesPath=$packagesDir",
                '-warnaserror',
                '-nologo',
                '-v', 'q'
            )
            if ($dbgBuild.ExitCode -ne 0) {
                return New-StepResult $false "desktop consumer Debug build failed (exit $($dbgBuild.ExitCode))" $dbgBuild.Output
            }
            $dbgExec = Invoke-Native 'dotnet' @('run', '--project', $csprojPath, '-c', 'Debug', '--no-build')
            if ($dbgExec.ExitCode -ne 0 -or (($dbgExec.Output -join "`n") -notmatch 'DevToolsActive=True')) {
                return New-StepResult $false 'non-SDK Debug run expected DevToolsActive=True' $dbgExec.Output
            }

            # Verify non-SDK Release build & publish physically strip all compiler/analyzer/devtools DLLs even with unconditional WowUI.Desktop.DevTools PackageReference
            $pubRun = Invoke-Native 'dotnet' @(
                'publish', $csprojPath,
                '-c', 'Release',
                '-o', $publishDir,
                "-p:RestorePackagesPath=$packagesDir",
                '-warnaserror',
                '-nologo',
                '-v', 'q'
            )
            if ($pubRun.ExitCode -ne 0) {
                return New-StepResult $false "desktop consumer Release publish failed (exit $($pubRun.ExitCode))" $pubRun.Output
            }

            $forbiddenPatterns = '^(WowUI\.Compiler|Microsoft\.CodeAnalysis|CommunityToolkit\.Mvvm\.SourceGenerators|CommunityToolkit\.Mvvm\.CodeFixers|WowUI\.Desktop\.DevTools|WowUI\.Mobile\.DevTools|WowUI\.DevTools|WowUI\.HotReload)'
            foreach ($checkDir in @((Join-Path $projectDir 'bin\Release\net11.0'), $publishDir)) {
                $leaked = @(Get-ChildItem -Path $checkDir -Recurse -Filter '*.dll' -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -match $forbiddenPatterns })
                if ($leaked.Count -gt 0) {
                    return New-StepResult $false ("Non-SDK Release output '$checkDir' leaked dev/compiler/analyzer DLLs: " + (($leaked | Select-Object -ExpandProperty Name) -join ', ')) $null
                }
            }
            $pubDepsText = [System.IO.File]::ReadAllText((Join-Path $publishDir 'DesktopSmoke.deps.json'))
            if ($pubDepsText -match 'WowUI\.(Desktop\.DevTools|Mobile\.DevTools|DevTools|HotReload|Compiler)') {
                return New-StepResult $false 'Non-SDK Release DesktopSmoke.deps.json still references DevTools/HotReload/Compiler' @($pubDepsText)
            }

            $publishedDll = Join-Path $publishDir 'DesktopSmoke.dll'
            $execRun = Invoke-Native 'dotnet' @($publishedDll)
            if ($execRun.ExitCode -ne 0) {
                return New-StepResult $false "published Release desktop consumer exited with code $($execRun.ExitCode)" $execRun.Output
            }

            $passLine = ($execRun.Output | Where-Object { $_ -match '^\[DesktopNuGetSmoke\] PASS' } | Select-Object -Last 1)
            if (-not $passLine -or $passLine -notmatch 'DevToolsActive=False') {
                return New-StepResult $false 'missing [DesktopNuGetSmoke] PASS with DevToolsActive=False in published Release output' $execRun.Output
            }
            return New-StepResult $true $passLine.Trim() $null
        }
        finally {
            if (-not $KeepTempDir -and (Test-Path $tempRoot)) {
                Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } })

    # Official dotnet new templates smoke test: install WowUI.Templates into an isolated custom hive,
    # instantiate all 5 templates outside the repo, build with -warnaserror, and run headless.
    $steps.Add(@{ Name = 'Templates smoke test'; Action = {
        $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('wowui-templates-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        $hiveDir = Join-Path $tempRoot 'hive'
        $packagesDir = Join-Path $tempRoot 'packages'
        New-Item -Path $hiveDir -ItemType Directory -Force | Out-Null
        New-Item -Path $packagesDir -ItemType Directory -Force | Out-Null

        $prevNuGetPackages = $env:NUGET_PACKAGES
        try {
            $nimpellerVersion = Get-CentralPackageProperty -Root $repoRoot -Name 'NImpellerVersion'
            Initialize-SmokeWorkspace -TempRoot $tempRoot -PackagesDir $packagesDir -Seeds @(
                @('communitytoolkit.mvvm', $null),
                @('sdcb.simdcodecs.', $null),
                @('nimpeller', $nimpellerVersion),
                @('skiasharp', $null),
                @('microsoft.extensions.', $null))
            $env:NUGET_PACKAGES = $packagesDir

            $templatesNupkg = Join-Path $outputFullPath "WowUI.Templates.$version.nupkg"
            $installRun = Invoke-Native 'dotnet' @('new', 'install', $templatesNupkg, '--debug:custom-hive', $hiveDir)
            if ($installRun.ExitCode -ne 0) {
                return New-StepResult $false "dotnet new install WowUI.Templates failed (exit $($installRun.ExitCode))" $installRun.Output
            }

            $listRun = Invoke-Native 'dotnet' @('new', 'list', '--debug:custom-hive', $hiveDir)
            $listText = $listRun.Output -join "`n"
            $templateCases = @(
                @{ ShortName = 'wowui-desktop'; AppName = 'SmokeDesktopApp'; NewArgs = @('--fps', '60');  ExpectedFpsToken = '60';    UiFile = 'MainView.wowui';           RunArgs = @('--', '--headless', '--fps', '120') },
                @{ ShortName = 'wowui-antd';    AppName = 'SmokeAntdApp';    NewArgs = @('--fps', '144'); ExpectedFpsToken = '144';   UiFile = 'Pages\SettingsPage.wowui'; RunArgs = @('--', '--headless') },
                @{ ShortName = 'wowui-arc';     AppName = 'SmokeArcApp';     NewArgs = @();               ExpectedFpsToken = 'vsync'; UiFile = 'MainView.wowui';           RunArgs = @('--', '--headless') },
                @{ ShortName = 'wowui-mobile';  AppName = 'SmokeMobileApp';  NewArgs = @();               ExpectedFpsToken = $null;   UiFile = $null;                      RunArgs = @() },
                @{ ShortName = 'wowui-wasm';    AppName = 'SmokeWasmApp';    NewArgs = @();               ExpectedFpsToken = $null;   UiFile = $null;                      RunArgs = @() }
            )

            foreach ($tc in $templateCases) {
                if ($listText -notmatch [regex]::Escape($tc.ShortName)) {
                    return New-StepResult $false "dotnet new list missing template '$($tc.ShortName)'" $listRun.Output
                }
            }

            foreach ($tc in $templateCases) {
                $shortName = $tc.ShortName
                $appName = $tc.AppName
                $appDir = Join-Path $tempRoot $appName

                $newCmdArgs = @('new', $shortName, '-n', $appName, '-o', $appDir, '--debug:custom-hive', $hiveDir) + $tc.NewArgs
                $newRun = Invoke-Native 'dotnet' $newCmdArgs
                if ($newRun.ExitCode -ne 0) {
                    return New-StepResult $false "dotnet new $shortName failed (exit $($newRun.ExitCode))" $newRun.Output
                }

                if ($tc.ExpectedFpsToken) {
                    $programText = [System.IO.File]::ReadAllText((Join-Path $appDir 'Program.cs'))
                    $expectedSnippet = 'TryParseTargetFps("' + $tc.ExpectedFpsToken + '"'
                    if ($programText -notmatch [regex]::Escape($expectedSnippet)) {
                        return New-StepResult $false "template $shortName Program.cs missing expected FPS token '$expectedSnippet'" @($programText)
                    }
                    $uiText = [System.IO.File]::ReadAllText((Join-Path $appDir $tc.UiFile))
                    if ($uiText -notmatch 'VSync') {
                        return New-StepResult $false "template $shortName UI file '$($tc.UiFile)' lost its VSync label after --fps replacement" @($uiText)
                    }
                }

                $csprojPath = Join-Path $appDir "$appName.csproj"
                if (-not (Test-Path $csprojPath)) {
                    return New-StepResult $false "dotnet new $shortName did not produce $appName.csproj" $newRun.Output
                }

                $buildCmdArgs = @(
                    'build', $csprojPath,
                    '-c', $Configuration,
                    "-p:RestorePackagesPath=$packagesDir",
                    '-warnaserror',
                    '-nologo',
                    '-v', 'q'
                )
                $runExtraProps = @()
                if ($shortName -eq 'wowui-mobile') {
                    $buildCmdArgs += '-p:EnableAndroidTarget=false'
                    $runExtraProps += '-p:EnableAndroidTarget=false'
                }
                $buildRun = Invoke-Native 'dotnet' $buildCmdArgs
                if ($buildRun.ExitCode -ne 0) {
                    return New-StepResult $false "template $shortName dotnet build failed (exit $($buildRun.ExitCode))" $buildRun.Output
                }

                if ($Configuration -eq 'Release') {
                    $tplBinRelease = Join-Path $appDir 'bin\Release'
                    $tplLeaked = @(Get-ChildItem -Path $tplBinRelease -Recurse -Filter '*.dll' -ErrorAction SilentlyContinue |
                        Where-Object { $_.Name -match '^(WowUI\.Compiler|Microsoft\.CodeAnalysis|CommunityToolkit\.Mvvm\.SourceGenerators|CommunityToolkit\.Mvvm\.CodeFixers|WowUI\.Desktop\.DevTools|WowUI\.Mobile\.DevTools|WowUI\.DevTools|WowUI\.HotReload)' })
                    if ($tplLeaked.Count -gt 0) {
                        return New-StepResult $false ("template $shortName Release output leaked dev/compiler/analyzer DLLs: " + (($tplLeaked | Select-Object -ExpandProperty Name) -join ', ')) $null
                    }
                }

                $runArgs = @('run', '--project', $csprojPath, '-c', $Configuration, '--no-build') + $runExtraProps + $tc.RunArgs
                $execRun = Invoke-Native 'dotnet' $runArgs
                if ($execRun.ExitCode -ne 0) {
                    return New-StepResult $false "template $shortName headless run failed (exit $($execRun.ExitCode))" $execRun.Output
                }

                if ($shortName -eq 'wowui-wasm' -and $mobileWorkloads.HasWasm) {
                    $wasmPublishDir = Join-Path $appDir 'publish-wasm'
                    $wasmBuildRun = Invoke-Native 'dotnet' @(
                        'publish', $csprojPath,
                        '-c', $Configuration,
                        '-p:EnableWasmTarget=true',
                        '-p:RestoreForceEvaluate=true',
                        "-p:RestorePackagesPath=$packagesDir",
                        '-o', $wasmPublishDir,
                        '-warnaserror',
                        '-nologo',
                        '-v', 'q'
                    )
                    if ($wasmBuildRun.ExitCode -ne 0) {
                        return New-StepResult $false "template wowui-wasm browser-wasm publish failed (exit $($wasmBuildRun.ExitCode))" $wasmBuildRun.Output
                    }
                    $wasmDotnetJs = Join-Path $wasmPublishDir 'wwwroot\_framework\dotnet.js'
                    $wasmRuntimeJs = Join-Path $wasmPublishDir 'wwwroot\wowui-skwasm.js'
                    if (-not (Test-Path $wasmDotnetJs) -or -not (Test-Path $wasmRuntimeJs)) {
                        return New-StepResult $false "template wowui-wasm browser-wasm publish missing $wasmDotnetJs or $wasmRuntimeJs" $wasmBuildRun.Output
                    }
                }
            }

            return New-StepResult $true "[TemplatesSmoke] PASS | 5/5 templates (wowui-desktop, wowui-antd, wowui-arc, wowui-mobile, wowui-wasm) generated, built (-warnaserror), and ran headless" $null
        }
        finally {
            $env:NUGET_PACKAGES = $prevNuGetPackages
            if (-not $KeepTempDir -and (Test-Path $tempRoot)) {
                Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } })

    if ($mobileWorkloads.HasAndroid -or $mobileWorkloads.HasIos) {
        $steps.Add(@{ Name = 'Mobile consumer smoke test'; Action = {
            $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('wowui-mobile-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
            $packagesDir = Join-Path $tempRoot 'packages'
            New-Item -Path $packagesDir -ItemType Directory -Force | Out-Null

            try {
                Initialize-SmokeWorkspace -TempRoot $tempRoot -PackagesDir $packagesDir -Seeds @(
                    @('communitytoolkit.mvvm', $null),
                    @('sdcb.simdcodecs.', $null),
                    @('microsoft.extensions.', $null))

                $verifiedMobileTargets = New-Object System.Collections.Generic.List[string]

                if ($mobileWorkloads.HasAndroid) {
                    $androidDir = Join-Path $tempRoot 'RelayAndroidSmoke'
                    New-Item -Path $androidDir -ItemType Directory -Force | Out-Null
                    $androidCsproj = Join-Path $androidDir 'RelayAndroidSmoke.csproj'
                    [System.IO.File]::WriteAllText($androidCsproj, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0-android</TargetFramework>
    <SupportedOSPlatformVersion>24.0</SupportedOSPlatformVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="WowUI.Mobile" Version="$version" />
    <PackageReference Include="WowUI.AntDesign.Mobile" Version="$version" />
  </ItemGroup>
</Project>
"@, [System.Text.UTF8Encoding]::new($false))

                    [System.IO.File]::WriteAllText((Join-Path $androidDir 'RelaySmokeView.wowui'), @'
@namespace RelayAndroidSmoke;
@using WowUI.AntDesign.Mobile;

@component RelaySmokeView() {
  return (
    <div class="smoke-page">
      <AdmSystemBars BottomImmersive={true} />
      <AdmNavBar Title="Relay Android" />
    </div>
  );
}

<style scoped lang="css">
.smoke-page {
  flex-direction: column;
  width: 100%;
}
</style>
'@, [System.Text.UTF8Encoding]::new($false))

                    [System.IO.File]::WriteAllText((Join-Path $androidDir 'RelayMainActivity.cs'), @'
using Android.App;
using Android.Content.PM;
using WowUI.AntDesign.Mobile;
using WowUI.Mobile;
using WowUI.Mobile.Android;
using WowUI.Platform.Mobile.Android;

namespace RelayAndroidSmoke;

[Activity(
    Name = "com.relay.smoke.RelayMainActivity",
    Label = "RelaySmoke",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = DefaultConfigurationChanges)]
public sealed class RelayMainActivity : WowUiAndroidActivity
{
    public static ConfigChanges VerifyInheritedChanges => DefaultConfigurationChanges;

    public AndroidSurfaceHost? InspectHost => AndroidHost;

    public WowUiAndroidSurfaceView? InspectView => SurfaceView;

    protected override void ConfigureApplication(WowUIMobileApplicationBuilder builder)
    {
        builder.UseAntDesignMobile();
    }

    protected override WowUIMobileSession CreateSession(WowUIMobileApplication app)
        => app.CreateSession<RelaySmokeView>();
}
'@, [System.Text.UTF8Encoding]::new($false))

                    $aBuild = Invoke-Native 'dotnet' @(
                        'build', $androidCsproj,
                        '-c', $Configuration,
                        "-p:RestorePackagesPath=$packagesDir",
                        '-warnaserror',
                        '-nologo',
                        '-v', 'q'
                    )
                    if ($aBuild.ExitCode -ne 0) {
                        return New-StepResult $false "External net11.0-android consumer build failed (exit $($aBuild.ExitCode))" $aBuild.Output
                    }
                    $verifiedMobileTargets.Add('net11.0-android')
                }

                if ($mobileWorkloads.HasIos) {
                    $iosDir = Join-Path $tempRoot 'RelayIosSmoke'
                    New-Item -Path $iosDir -ItemType Directory -Force | Out-Null
                    $iosCsproj = Join-Path $iosDir 'RelayIosSmoke.csproj'
                    [System.IO.File]::WriteAllText($iosCsproj, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0-ios</TargetFramework>
    <SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="WowUI.Mobile" Version="$version" />
    <PackageReference Include="WowUI.AntDesign.Mobile" Version="$version" />
  </ItemGroup>
</Project>
"@, [System.Text.UTF8Encoding]::new($false))

                    [System.IO.File]::WriteAllText((Join-Path $iosDir 'RelayIosDelegate.cs'), @'
using Foundation;
using WowUI.Mobile;
using WowUI.Mobile.Ios;
using WowUI.Platform.Mobile.Ios;

namespace RelayIosSmoke;

[Register("RelayAppDelegate")]
public sealed class RelayAppDelegate : WowUiIosApplicationDelegate
{
    public static System.Type SceneControllerType => typeof(WowUiIosViewController);
    public static System.Type MetalViewType => typeof(WowUiIosMetalView);
    public static System.Type HostType => typeof(IosSurfaceHost);
}
'@, [System.Text.UTF8Encoding]::new($false))

                    $iBuild = Invoke-Native 'dotnet' @(
                        'build', $iosCsproj,
                        '-c', $Configuration,
                        "-p:RestorePackagesPath=$packagesDir",
                        '-warnaserror',
                        '-nologo',
                        '-v', 'q'
                    )
                    if ($iBuild.ExitCode -ne 0) {
                        return New-StepResult $false "External net11.0-ios consumer build failed (exit $($iBuild.ExitCode))" $iBuild.Output
                    }
                    $verifiedMobileTargets.Add('net11.0-ios')
                }

                return New-StepResult $true ("[MobileNuGetSmoke] PASS | Targets=" + ($verifiedMobileTargets -join ',')) $null
            }
            finally {
                if (-not $KeepTempDir -and (Test-Path $tempRoot)) {
                    Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
        } })
    }
}

Push-Location $repoRoot
$failed = $false
try {
    Write-Host "WowUI pack | repo: $repoRoot | version: $version | configuration: $Configuration | out: $outputFullPath" -ForegroundColor Cyan
    Write-Host ('dotnet SDK ' + (& dotnet --version))

    foreach ($step in $steps) {
        if ($failed) {
            $results.Add([pscustomobject]@{ Step = $step.Name; Result = 'SKIP'; Seconds = 0; Detail = 'previous step failed' })
            continue
        }

        Write-Host ''
        Write-Host "==> $($step.Name)" -ForegroundColor Cyan
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $outcome = & $step.Action
        }
        catch {
            $outcome = [pscustomobject]@{ Ok = $false; Detail = $_.Exception.Message }
        }
        $sw.Stop()

        $ok = [bool]$outcome.Ok
        $results.Add([pscustomobject]@{
            Step    = $step.Name
            Result  = $(if ($ok) { 'PASS' } else { 'FAIL' })
            Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
            Detail  = $outcome.Detail
        })

        if ($ok) {
            Write-Host "    PASS - $($outcome.Detail)" -ForegroundColor Green
        }
        else {
            Write-Host "    FAIL - $($outcome.Detail)" -ForegroundColor Red
            $failed = $true
        }
    }
}
finally {
    Pop-Location
}

Write-Host ''
Write-Host '==== Summary ====' -ForegroundColor Cyan
$results | Format-Table -AutoSize -Wrap | Out-String -Width 200 | Write-Host

if ($failed) {
    Write-Host 'PACK FAILED' -ForegroundColor Red
    exit 1
}

Write-Host 'PACK PASSED' -ForegroundColor Green
exit 0
