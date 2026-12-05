param(
    [Parameter(Mandatory=$true)][string]$GamePath,
    [string]$Compiler = $env:MSC_CSC_PATH,
    [ValidateRange(1,65535)][int]$BuildNumber = 12
)
$ErrorActionPreference = 'Stop'
$taskProjectRoot = $PSScriptRoot
$taskManaged = Join-Path $GamePath 'mysummercar_Data\Managed'
if (-not $Compiler) {
    $taskProgramFiles = [Environment]::GetFolderPath('ProgramFilesX86')
    $taskCandidates = @(
        (Join-Path $taskProgramFiles 'Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'),
        (Join-Path $taskProgramFiles 'Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe')
    )
    $Compiler = $taskCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $Compiler -or -not (Test-Path -LiteralPath $Compiler -PathType Leaf)) {
    throw 'Set -Compiler or MSC_CSC_PATH to a modern Roslyn csc.exe.'
}
$taskBin = Join-Path $taskProjectRoot 'bin'
$taskMetadata = Join-Path $taskBin 'obj'
[IO.Directory]::CreateDirectory($taskMetadata) | Out-Null
$taskAssemblyInfo = Join-Path $taskProjectRoot 'src\MSCCoop\AssemblyInfo.cs'
$taskAssemblyText = [IO.File]::ReadAllText($taskAssemblyInfo)
$taskVersion = [regex]::Match($taskAssemblyText, 'AssemblyFileVersion\("(\d+\.\d+\.\d+)\.\d+"\)')
if (-not $taskVersion.Success) { throw 'AssemblyFileVersion must have four numeric components.' }
$taskBaseVersion = $taskVersion.Groups[1].Value
$taskBuildLabel = $taskBaseVersion + '-b' + $BuildNumber.ToString('D3', [Globalization.CultureInfo]::InvariantCulture)
if ($taskBuildLabel.Length -gt 16) { throw 'Build label exceeds the network version limit.' }
$taskStampedInfo = Join-Path $taskMetadata 'AssemblyInfo.cs'
$taskStampedText = $taskAssemblyText.Replace($taskVersion.Value, ('AssemblyFileVersion("' + $taskBaseVersion + '.' + $BuildNumber + '")'))
[IO.File]::WriteAllText($taskStampedInfo, $taskStampedText, (New-Object Text.UTF8Encoding($false)))
$taskOutput = Join-Path $taskBin 'SatsumaCoop.dll'
$taskArgs = @('/nologo','/noconfig','/nostdlib+','/target:library','/runtimeMetadataVersion:v2.0.50727',
    '/langversion:latest','/codepage:65001','/deterministic+','/optimize+','/warn:4','/warnaserror+',
    ('/pathmap:' + $taskProjectRoot + '=/_/SatsumaCoop'), ('/out:' + $taskOutput))
foreach ($taskReference in @('mscorlib','System','System.Core','MSCLoader','0Harmony','Assembly-CSharp',
    'ES2','PlayMaker','Assembly-CSharp-firstpass','UnityEngine','UnityEngine.UI','cInput')) {
    $taskReferencePath = Join-Path $taskManaged ($taskReference + '.dll')
    if (-not (Test-Path -LiteralPath $taskReferencePath -PathType Leaf)) { throw ('Missing reference: ' + $taskReferencePath) }
    $taskArgs += '/reference:' + $taskReferencePath
}
$taskSources = @()
foreach ($taskFolder in @('MSCCoop.Net','MSCCoop')) {
    $taskSources += @(Get-ChildItem -LiteralPath (Join-Path $taskProjectRoot ('src\' + $taskFolder)) -Filter '*.cs' -File |
        Where-Object { $_.Name -ne 'AssemblyInfo.cs' } | Sort-Object Name | ForEach-Object { $_.FullName })
}
$taskSources += $taskStampedInfo
$taskArgs += $taskSources
$taskAssets = Join-Path $taskProjectRoot 'src\MSCCoop\Assets'
foreach ($taskLook in 0..11) {
    $taskPortrait = Join-Path $taskAssets ('look-' + $taskLook + '.png')
    if (-not (Test-Path -LiteralPath $taskPortrait -PathType Leaf)) { throw ('Missing portrait: ' + $taskPortrait) }
    $taskArgs += '/resource:' + $taskPortrait + ',SatsumaCoop.Look' + $taskLook
}
$taskMenuAsset = Join-Path $taskAssets 'menu-avatar.bin'
if (-not (Test-Path -LiteralPath $taskMenuAsset -PathType Leaf)) { throw ('Missing menu asset: ' + $taskMenuAsset) }
$taskArgs += '/resource:' + $taskMenuAsset + ',SatsumaCoop.MenuAvatar'
$taskInfoBanner = Join-Path $taskAssets 'coop-info.png'
if (-not (Test-Path -LiteralPath $taskInfoBanner -PathType Leaf)) { throw ('Missing info banner: ' + $taskInfoBanner) }
$taskArgs += '/resource:' + $taskInfoBanner + ',SatsumaCoop.InfoBanner'
& $Compiler @taskArgs
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
$taskAssembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($taskOutput))
if ($taskAssembly.ImageRuntimeVersion -ne 'v2.0.50727') { throw 'Wrong CLR metadata version.' }
$taskIdentity = $taskAssembly.GetType('MSCCoop.BuildIdentity', $true)
if ($taskIdentity.GetField('Version', [Reflection.BindingFlags]'Public,Static').GetValue($null) -ne $taskBuildLabel) {
    throw 'Compiled network/display version does not match the output filename.'
}
$taskNamedOutput = Join-Path $taskBin ('SatsumaCoop-' + $taskBuildLabel + '.dll')
Copy-Item -LiteralPath $taskOutput -Destination $taskNamedOutput -Force
Write-Host ('Built: ' + $taskNamedOutput)
Write-Host ('SHA256: ' + (Get-FileHash -LiteralPath $taskNamedOutput -Algorithm SHA256).Hash)
Write-Host 'One production DLL. The game was not started or modified.'
