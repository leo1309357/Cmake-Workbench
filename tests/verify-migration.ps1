param(
    [string] $CMake,
    [string] $ImportDirectory,
    [switch] $SkipMsvc
)

$ErrorActionPreference = 'Stop'
$cliProject = Join-Path $PSScriptRoot '../src/Workbench.Cli'
dotnet build $cliProject -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Workbench CLI build failed.' }
$cli = Join-Path $cliProject 'bin/Release/net10.0/Workbench.Cli.dll'
$scanArguments = @()
if ($CMake) { $scanArguments += @('--cmake', $CMake) }
if ($ImportDirectory) { $scanArguments += @('--import', $ImportDirectory) }

function Invoke-Workbench([string[]] $Arguments) {
    & dotnet $cli @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Workbench failed: $Arguments" }
}

$folder = Join-Path ([IO.Path]::GetTempPath()) ('workbench-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$original = Join-Path $folder 'original project'
$moved = Join-Path $folder '迁移后的项目'
New-Item -ItemType Directory -Path $original, $moved | Out-Null
Write-Host "Test project: $folder"

@'
cmake_minimum_required(VERSION 3.25)
project(MigrationProbe LANGUAGES CXX)
add_executable(migration main.cpp)
if(WORKBENCH_TEST_PATH)
    string(FIND "$ENV{PATH}" "workbench-configure-sdk" sdk)
    if(sdk LESS 0)
        message(FATAL_ERROR "Configure PATH lost the project SDK")
    endif()
    add_custom_target(check_build_path ALL
        COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/check-build-path.cmake")
    add_dependencies(migration check_build_path)
endif()
'@ | Set-Content -LiteralPath (Join-Path $original 'CMakeLists.txt') -Encoding utf8

@'
string(FIND "$ENV{PATH}" "workbench-build-sdk" sdk)
if(sdk LESS 0)
    message(FATAL_ERROR "Build PATH lost the project SDK")
endif()
'@ | Set-Content -LiteralPath (Join-Path $original 'check-build-path.cmake') -Encoding utf8

@'
#include <iostream>
int main(int argc, char* argv[]) {
    std::cout << "WORKBENCH_OK " << (argc > 1 ? argv[1] : "no-arg") << '\n';
}
'@ | Set-Content -LiteralPath (Join-Path $original 'main.cpp') -Encoding utf8

@'
{
  "version": 6,
  "configurePresets": [
    {
      "name": "gnu",
      "generator": "MinGW Makefiles",
      "environment": { "PATH": "Z:/old/toolchain/bin;C:/workbench-configure-sdk;$penv{PATH}" },
      "cacheVariables": {
        "CMAKE_CXX_COMPILER": "Z:/old/toolchain/bin/x86_64-w64-mingw32-g++.exe",
        "WORKBENCH_TEST_PATH": true
      }
    },
    {
      "name": "gnu-release",
      "inherits": "gnu",
      "cacheVariables": { "CMAKE_BUILD_TYPE": "Release" }
    },
    {
      "name": "mingw32-external",
      "inherits": "gnu",
      "toolchainFile": "external-toolchain.cmake"
    },
    { "name": "disabled-gnu", "inherits": "gnu", "condition": false },
    { "name": "visual", "generator": "Visual Studio 18 2026", "architecture": "x64" }
  ],
  "buildPresets": [
    {
      "name": "gnu",
      "configurePreset": "gnu",
      "environment": { "PATH": "Z:/old/toolchain/bin;C:/workbench-build-sdk;$penv{PATH}" },
      "nativeToolOptions": ["--output-sync=target"],
      "targets": ["migration"]
    },
    { "name": "visual", "configurePreset": "visual", "configuration": "Debug" }
  ]
}
'@ | Set-Content -LiteralPath (Join-Path $original 'CMakePresets.json') -Encoding utf8

@'
{
  "version": 3,
  "configurePresets": [{"name":"existing","hidden":true,"cacheVariables":{"KEEP_ME":"kept"}}]
}
'@ | Set-Content -LiteralPath (Join-Path $original 'CMakeUserPresets.json') -Encoding utf8

function Test-Run([string] $Project, [string] $Preset, [string] $Message) {
    $lines = Invoke-Workbench (@('run', $Project, '--name', $Preset) + $scanArguments + @('--', $Message))
    if ($lines -notcontains "WORKBENCH_OK $Message") {
        throw "The executable did not receive its expected argument: $Message"
    }
    $lines | Write-Output
}

$sharedHash = (Get-FileHash -LiteralPath (Join-Path $original 'CMakePresets.json')).Hash
Invoke-Workbench (@('configure', $original, '--base', 'gnu', '--name', 'gnu-local') + $scanArguments)
Invoke-Workbench (@('build', $original, '--name', 'gnu-local') + $scanArguments)
Test-Run $original 'gnu-local' 'original argument'

$originalPresetsFile = Join-Path $original 'CMakeUserPresets.json'
$originalPresets = Get-Content -LiteralPath $originalPresetsFile -Raw | ConvertFrom-Json
$originalLocal = $originalPresets.configurePresets | Where-Object name -eq 'gnu-local'
$binary = $originalLocal.binaryDir.Replace('${sourceDir}', $original)
$cacheFile = Join-Path $binary 'CMakeCache.txt'
$originalCache = [IO.File]::ReadAllText($cacheFile)
try {
    $tampered = $originalCache -replace '(?m)^CMAKE_CACHEFILE_DIR:[^=]+=[^\r\n]*', 'CMAKE_CACHEFILE_DIR:INTERNAL=Z:/copied-build'
    [IO.File]::WriteAllText($cacheFile, $tampered)
    $failure = & dotnet $cli build $original --name gnu-local @scanArguments 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $failure -notmatch '构建缓存来自其他项目路径或构建目录') {
        throw "Workbench accepted a cache recorded under another build directory: $failure"
    }
    $tampered = $originalCache -replace '(?m)^CMAKE_CXX_COMPILER:[^=]+=[^\r\n]*', 'CMAKE_CXX_COMPILER:FILEPATH=Z:/different-compiler/g++.exe'
    [IO.File]::WriteAllText($cacheFile, $tampered)
    $failure = & dotnet $cli build $original --name gnu-local @scanArguments 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $failure -notmatch '工具链或配置与当前预设不一致') {
        throw "Workbench accepted a cache whose compiler was replaced: $failure"
    }
}
finally { [IO.File]::WriteAllText($cacheFile, $originalCache) }

$originalLocal.displayName = 'Local Debug Display Label'
$originalPresets | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $originalPresetsFile -Encoding utf8
Test-Run $original 'gnu-local' 'display label change'
$shell = (Get-Process -Id $PID).Path
$coreArgs = @(
    'run', '--configuration', 'Release', '--file', (Join-Path $PSScriptRoot 'verify-core.cs'),
    '--', $original, $shell, ($CMake ? $CMake : '-'), ($ImportDirectory ? $ImportDirectory : '-')
)
dotnet @coreArgs
if ($LASTEXITCODE -ne 0) { throw 'Workbench core regression tests failed.' }

Copy-Item -Path (Join-Path $original '*') -Destination $moved -Recurse
& dotnet $cli run $moved --name gnu-local @scanArguments
if ($LASTEXITCODE -eq 0) { throw 'A cache copied from the old location was accepted.' }
Invoke-Workbench (@('repair', $moved) + $scanArguments)
$repairedFile = Join-Path $moved 'CMakeUserPresets.json'
$written = (Get-Item -LiteralPath $repairedFile).LastWriteTimeUtc
$hash = (Get-FileHash -LiteralPath $repairedFile).Hash
Invoke-Workbench (@('repair', $moved, '--visual-studio') + $scanArguments)
if ((Get-FileHash -LiteralPath $repairedFile).Hash -ne $hash -or
    (Get-Item -LiteralPath $repairedFile).LastWriteTimeUtc -ne $written) {
    throw 'Visual Studio and VS Code repairs did not reuse the same preset file.'
}
$saved = Get-Content -LiteralPath (Join-Path $original 'CMakeUserPresets.json') -Raw | ConvertFrom-Json
$rebound = Get-Content -LiteralPath (Join-Path $moved 'CMakeUserPresets.json') -Raw | ConvertFrom-Json
if (($saved.configurePresets | Where-Object name -eq 'gnu-local').binaryDir -eq
    ($rebound.configurePresets | Where-Object name -eq 'gnu-local').binaryDir) {
    throw 'Batch repair left a previously saved preset bound to its old cache directory.'
}
Invoke-Workbench (@('configure', $moved, '--base', 'gnu', '--name', 'gnu-local') + $scanArguments)
Invoke-Workbench (@('build', $moved, '--name', 'gnu-local') + $scanArguments)
Test-Run $moved 'gnu-local' 'migrated argument'

$local = Get-Content -LiteralPath (Join-Path $moved 'CMakeUserPresets.json') -Raw | ConvertFrom-Json
$existing = $local.configurePresets | Where-Object name -eq 'existing'
if ($existing.cacheVariables.KEEP_ME -ne 'kept') { throw 'Unrelated user preset was lost.' }
$generated = $local.configurePresets | Where-Object name -eq 'gnu-local'
if ($generated.generator -ne 'Ninja') { throw 'The Unicode path did not select Ninja.' }
if ((Get-FileHash -LiteralPath (Join-Path $moved 'CMakePresets.json')).Hash -ne $sharedHash) {
    throw 'The shared presets changed.'
}

$repaired = Get-Content -LiteralPath (Join-Path $moved 'CMakeUserPresets.json') -Raw | ConvertFrom-Json
$release = $repaired.configurePresets | Where-Object name -eq 'workbench-gnu-release'
if ($release.cacheVariables.CMAKE_BUILD_TYPE -ne 'Release' -or
    $release.cacheVariables.CMAKE_CXX_COMPILER -like 'Z:*' -or
    $repaired.configurePresets.name -contains 'workbench-mingw32-external' -or
    $repaired.configurePresets.name -contains 'workbench-disabled-gnu') {
    throw 'Batch repair did not preserve the native configuration or exclude unavailable presets.'
}
$cmakeCommand = if ($CMake) { $CMake } else { 'cmake' }
& $cmakeCommand -S $moved --preset workbench-gnu
if ($LASTEXITCODE -ne 0) { throw 'CMake could not configure using the repaired preset.' }
Push-Location -LiteralPath $moved
try { & $cmakeCommand --build --preset workbench-gnu }
finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw 'CMake could not build using the repaired preset.' }

$ninjaOnly = Join-Path $folder 'ninja-only'
$ninjaBin = Join-Path $ninjaOnly 'bin'
New-Item -ItemType Directory -Path $ninjaBin | Out-Null
foreach ($variable in @('CMAKE_C_COMPILER', 'CMAKE_CXX_COMPILER', 'CMAKE_RC_COMPILER', 'CMAKE_MAKE_PROGRAM')) {
    Copy-Item -LiteralPath $generated.cacheVariables.$variable -Destination $ninjaBin
}
$ninjaScanArguments = @('scan', '--import', $ninjaOnly)
if ($CMake) { $ninjaScanArguments += @('--cmake', $CMake) }
$scanForNinja = & dotnet $cli @ninjaScanArguments
if ($LASTEXITCODE -ne 0 -or !($scanForNinja | Where-Object { $_ -like "*MinGW*· Ninja · $ninjaOnly" })) {
    throw 'The MinGW installation without mingw32-make was not discovered as a Ninja candidate.'
}

if (!$SkipMsvc) {
    Invoke-Workbench (@('configure', $original, '--base', 'visual', '--name', 'visual-local') + $scanArguments)
    Invoke-Workbench (@('build', $original, '--name', 'visual-local') + $scanArguments)
    Test-Run $original 'visual-local' 'msvc argument'
}

Write-Host 'Migration smoke test passed.'
