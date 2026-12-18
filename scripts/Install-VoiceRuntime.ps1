<#
.SYNOPSIS
Installs the sherpa-onnx Pocket TTS native runtime and INT8 model files for SuitAI voice readback.

.DESCRIPTION
Downloads and extracts:
  1. sherpa-onnx v2.0.4 Windows x64 shared DLLs (onnxruntime.dll, sherpa-onnx-c-api.dll) into %LOCALAPPDATA%\SuitAI\Voice\lib\
  2. sherpa-onnx-pocket-tts-int8-2026-01-26 ONNX model files into %LOCALAPPDATA%\SuitAI\Voice\sherpa-onnx-pocket-tts-int8-2026-01-26\

Native DLLs are kept outside the Stationeers mod folder so LaunchPad does not try to load them as game plugins.
#>
[CmdletBinding()]
param(
    [string]$RuntimeDir = (Join-Path $env:LOCALAPPDATA "SuitAI\Voice")
)

$ErrorActionPreference = "Stop"

$LibVersion = "v2.0.4"
$LibArchiveName = "sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-lib.tar.bz2"
$LibUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/$LibVersion/$LibArchiveName"

$ModelDirName = "sherpa-onnx-pocket-tts-int8-2026-01-26"
$ModelArchiveName = "$ModelDirName.tar.bz2"
$ModelUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/$ModelArchiveName"

$LibDir = Join-Path $RuntimeDir "lib"
$ModelDir = Join-Path $RuntimeDir $ModelDirName
$TempDir = Join-Path $RuntimeDir "_tmp_install"

New-Item -ItemType Directory -Force -Path $RuntimeDir | Out-Null
New-Item -ItemType Directory -Force -Path $LibDir | Out-Null

if (Test-Path $TempDir) {
    Remove-Item -Recurse -Force $TempDir
}
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null

try {
    if (-not (Test-Path (Join-Path $LibDir "sherpa-onnx-c-api.dll")) -or -not (Test-Path (Join-Path $LibDir "onnxruntime.dll"))) {
        $libArchive = Join-Path $TempDir $LibArchiveName
        Write-Host "Downloading $LibUrl..."
        Invoke-WebRequest -Uri $LibUrl -OutFile $libArchive
        $libExtract = Join-Path $TempDir "lib_extract"
        New-Item -ItemType Directory -Force -Path $libExtract | Out-Null
        tar -xjf $libArchive -C $libExtract
        if ($LASTEXITCODE -ne 0) { throw "Failed to extract $LibArchiveName" }

        $dlls = Get-ChildItem -Path $libExtract -Recurse -Filter "*.dll" | Where-Object {
            $_.Name -in @("sherpa-onnx-c-api.dll", "onnxruntime.dll")
        }
        if ($dlls.Count -lt 2) { throw "Expected sherpa-onnx-c-api.dll and onnxruntime.dll in archive." }
        foreach ($dll in $dlls) {
            Copy-Item -Path $dll.FullName -Destination (Join-Path $LibDir $dll.Name) -Force
        }
        Write-Host "Installed native DLLs to $LibDir"
    }
    else {
        Write-Host "Native DLLs already installed in $LibDir"
    }

    if (-not (Test-Path (Join-Path $ModelDir "lm_main.int8.onnx"))) {
        $modelArchive = Join-Path $TempDir $ModelArchiveName
        Write-Host "Downloading $ModelUrl..."
        Invoke-WebRequest -Uri $ModelUrl -OutFile $modelArchive
        $modelExtract = Join-Path $TempDir "model_extract"
        New-Item -ItemType Directory -Force -Path $modelExtract | Out-Null
        tar -xjf $modelArchive -C $modelExtract
        if ($LASTEXITCODE -ne 0) { throw "Failed to extract $ModelArchiveName" }

        $extractedDir = Join-Path $modelExtract $ModelDirName
        if (-not (Test-Path (Join-Path $extractedDir "lm_main.int8.onnx"))) {
            throw "Extracted model directory missing lm_main.int8.onnx."
        }
        if (Test-Path $ModelDir) { Remove-Item -Recurse -Force $ModelDir }
        Move-Item -Path $extractedDir -Destination $ModelDir
        Write-Host "Installed Pocket TTS model to $ModelDir"
    }
    else {
        Write-Host "Pocket TTS model already installed in $ModelDir"
    }
}
finally {
    if (Test-Path $TempDir) {
        Remove-Item -Recurse -Force $TempDir
    }
}

Write-Host "SuitAI Voice runtime installation complete."
