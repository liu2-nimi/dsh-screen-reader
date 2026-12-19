# Rebuild screen.exe (native OCR helper) from screen.cs.
# Requirements: Windows 10/11 x64, in-box .NET Framework 4.x csc.exe, Windows SDK
# reference metadata (UnionMetadata\Windows.winmd) and .NET Framework reference
# assemblies with Facades (Visual Studio / .NET Framework targeting pack).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$fx = Split-Path $csc
$sdk = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\UnionMetadata' -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^\d' } | Sort-Object Name -Descending | Select-Object -First 1
if (-not $sdk) { throw 'Windows SDK metadata not found: C:\Program Files (x86)\Windows Kits\10\UnionMetadata' }
$winmd = Join-Path $sdk.FullName 'Windows.winmd'
$fac = Get-ChildItem 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework' -Directory -ErrorAction SilentlyContinue |
    Where-Object { Test-Path (Join-Path $_.FullName 'Facades\System.Runtime.dll') } | Sort-Object Name -Descending | Select-Object -First 1
if (-not $fac) { throw 'Reference Assemblies (with Facades) for .NET Framework not found' }
$out = Join-Path $root 'screen.exe'
& $csc /nologo /optimize+ /platform:x64 /out:"$out" /r:"$winmd" /r:System.Drawing.dll /r:"$fx\System.Runtime.WindowsRuntime.dll" /r:"$fx\System.Runtime.InteropServices.WindowsRuntime.dll" /r:"$($fac.FullName)\Facades\System.Runtime.dll" /r:"$($fac.FullName)\Facades\System.Threading.Tasks.dll" /r:"$($fac.FullName)\Facades\System.ObjectModel.dll" (Join-Path $root 'screen.cs')
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
"Built $out ($((Get-Item $out).Length) bytes)"
