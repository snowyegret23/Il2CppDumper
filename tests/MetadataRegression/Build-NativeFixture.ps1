param(
    [Parameter(Mandatory)][string]$EditorData,
    [Parameter(Mandatory)][string]$BuildDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$editor = (Resolve-Path -LiteralPath $EditorData).Path
$build = (New-Item -ItemType Directory -Path $BuildDirectory).FullName
$tools = Join-Path $editor 'il2cpp/build/deploy'
$profile = Join-Path $editor 'MonoBleedingEdge/lib/mono/unityaot-win32'
$baselib = Join-Path $editor 'PlaybackEngines/windowsstandalonesupport/Variations/win64_player_nondevelopment_il2cpp'
$managed = (New-Item -ItemType Directory -Path (Join-Path $build 'managed')).FullName
$assembly = Join-Path $managed 'Example.exe'
$coreLibrary = Join-Path $profile 'mscorlib.dll'
$sdk = (dotnet --list-sdks | Select-Object -Last 1)
if ($sdk -notmatch '^(\S+) \[(.+)\]$') { throw "Cannot locate the .NET SDK: $sdk" }
$csc = Join-Path $Matches[2] "$($Matches[1])/Roslyn/bincore/csc.dll"
dotnet $csc /nologo /noconfig /nostdlib+ /target:exe /optimize+ "/reference:$coreLibrary" "/out:$assembly" (Join-Path $PSScriptRoot 'Example.cs.txt')

$linked = Join-Path $build 'linked'
$cpp = Join-Path $build 'cpp'
$data = Join-Path $build 'Data'
$descriptors = Join-Path $editor 'il2cpp/LinkerDescriptors'
& (Join-Path $tools 'UnityLinker.exe') "--include-assembly=$assembly,$coreLibrary" "--search-directory=$profile" "--descriptor-directory=$descriptors" "--out=$linked" --core-action=link --dotnetruntime=il2cpp --dotnetprofile=unityaot-win32 --rule-set=aggressive
$il2cpp = Join-Path $tools 'il2cpp.exe'
& $il2cpp --convert-to-cpp "--directory=$linked" "--generatedcppdir=$cpp" "--data-folder=$data" --dotnetprofile=unityaot-win32
$map = Join-Path $build 'GameAssembly.map'
& $il2cpp --compile-cpp --libil2cpp-static --platform=WindowsDesktop --architecture=x64 --configuration=Release "--generatedcppdir=$cpp" "--baselib-directory=$baselib" "--outputpath=$build/GameAssembly.dll" "--cachedirectory=$build/cache" "--linker-flags=/MAP:`"$map`"" --dotnetprofile=unityaot-win32
