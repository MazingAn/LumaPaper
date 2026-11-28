[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')][string[]] $Architecture = @('x64', 'arm64'),
    [string] $PayloadRoot,
    [Alias('OutputDir')][string] $OutputDirectory,
    [string] $InnoCompiler
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'src/LumaPaper.App/LumaPaper.App.csproj'
$trayProject = Join-Path $repo 'src/LumaPaper.Tray/LumaPaper.Tray.csproj'
$version = ([xml](Get-Content -Raw -LiteralPath $project)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Unsupported application version: $version" }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'release' }
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ($PayloadRoot) { $PayloadRoot = (Resolve-Path -LiteralPath $PayloadRoot).ProviderPath }

if (!$InnoCompiler) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 7/ISCC.exe')
        (Join-Path $env:ProgramFiles 'Inno Setup 7/ISCC.exe')
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7/ISCC.exe')
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1)
    )
    $InnoCompiler = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
}
if (!$InnoCompiler -or !(Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
    throw 'Install Inno Setup 7 or supply -InnoCompiler with the path to ISCC.exe.'
}

function Assert-NativeMachine([string] $Path, [int] $ExpectedMachine) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Invalid executable: $Path" }
        $reader.BaseStream.Position = 0x3c
        $offset = $reader.ReadInt32()
        $reader.BaseStream.Position = $offset
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $ExpectedMachine) {
            throw "Incorrect PE architecture in $Path"
        }
    } finally { $reader.Dispose() }
}

$tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$work = Join-Path $tempBase ("LumaPaper-setup-" + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
try {
    foreach ($arch in $Architecture | Select-Object -Unique) {
        $arch = $arch.ToLowerInvariant()
        $package = "LumaPaper-$version-windows-$arch"
        if ($PayloadRoot) {
            $payload = Join-Path $PayloadRoot $package
        } else {
            $payload = Join-Path $work $package
            $platform = if ($arch -eq 'x64') { 'x64' } else { 'ARM64' }
            $artifacts = Join-Path $work "build-$arch"
            foreach ($targetProject in $project, $trayProject) {
                & dotnet publish $targetProject -c Release -r "win-$arch" "-p:Platform=$platform" --self-contained true --artifacts-path $artifacts -o $payload --nologo -v:q
                if ($LASTEXITCODE) { throw "dotnet publish failed for $targetProject ($arch, exit $LASTEXITCODE)." }
            }
            Get-ChildItem -LiteralPath $payload -File -Filter '*.pdb' | Remove-Item
        }
        foreach ($file in 'LumaPaper.App.exe', 'LumaPaper.UI.exe', 'LumaPaper.UI.dll', 'LumaPaper.UI.deps.json',
                'LumaPaper.UI.runtimeconfig.json', 'coreclr.dll', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.UI.Xaml.dll', 'resources.pri') {
            if (!(Test-Path -LiteralPath (Join-Path $payload $file) -PathType Leaf)) { throw "Missing $file in $payload" }
        }
        $runtime = Get-Content -LiteralPath (Join-Path $payload 'LumaPaper.UI.runtimeconfig.json') -Raw | ConvertFrom-Json
        if ('Microsoft.NETCore.App' -notin @($runtime.runtimeOptions.includedFrameworks.name)) {
            throw "The payload must include the self-contained .NET runtime: $payload"
        }
        $machine = if ($arch -eq 'x64') { 0x8664 } else { 0xaa64 }
        $app = Get-Item -LiteralPath (Join-Path $payload 'LumaPaper.App.exe')
        Assert-NativeMachine $app.FullName $machine
        Assert-NativeMachine (Join-Path $payload 'LumaPaper.UI.exe') $machine
        Assert-NativeMachine (Join-Path $payload 'coreclr.dll') $machine
        if (($app.VersionInfo.ProductVersion -split '\+')[0] -ne $version) {
            throw "Application version $($app.VersionInfo.ProductVersion) in $payload does not match $version."
        }
        & $InnoCompiler '/Q' "/O$work" "/DAppVersion=$version" "/DTargetArch=$arch" "/DPayloadDir=$payload" (Join-Path $PSScriptRoot 'LumaPaper.iss')
        if ($LASTEXITCODE) { throw "ISCC failed for $arch (exit $LASTEXITCODE)." }
    }

    [IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
    foreach ($setup in Get-ChildItem -LiteralPath $work -Filter '*-setup.exe' -File) {
        $target = Join-Path $OutputDirectory $setup.Name
        $staged = Join-Path $OutputDirectory ('.' + $setup.Name + '.' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::Copy($setup.FullName, $staged)
            if ([IO.File]::Exists($target)) {
                [IO.File]::Replace($staged, $target, [System.Management.Automation.Language.NullString]::Value)
            }
            else { [IO.File]::Move($staged, $target) }
        } finally { if ([IO.File]::Exists($staged)) { [IO.File]::Delete($staged) } }
        Get-Item -LiteralPath $target
    }
} finally {
    $resolvedWork = (Resolve-Path -LiteralPath $work).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedWork) -eq $tempBase -and [IO.Path]::GetFileName($resolvedWork) -match '^LumaPaper-setup-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
}
