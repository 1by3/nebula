<#
.SYNOPSIS
  Builds the Nebula frame analyzer (Release) and copies the DLL into the package's Runtime/Analyzers folder.

.DESCRIPTION
  The source is Packages/com.1by3.nebula/Analyzers~/Nebula.Analyzers (hidden from Unity by the tilde). Unity loads the
  built DLL from Runtime/Analyzers/ because its meta carries the RoslynAnalyzer label. Run this after changing the
  analyzer and commit the DLL. Unity-free: needs only the dotnet SDK.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$package = Join-Path $root 'Packages/com.1by3.nebula'
$project = Join-Path $package 'Analyzers~/Nebula.Analyzers/Nebula.Analyzers.csproj'
$target = Join-Path $package 'Runtime/Analyzers'

dotnet build $project -c Release -warnaserror
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

$dll = Join-Path (Split-Path $project) 'bin/Release/netstandard2.0/Nebula.Analyzers.dll'
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item $dll (Join-Path $target 'Nebula.Analyzers.dll') -Force
Write-Host "Copied $dll -> $target"
