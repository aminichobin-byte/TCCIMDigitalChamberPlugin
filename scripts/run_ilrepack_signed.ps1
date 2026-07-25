$ilrepack = Join-Path $env:USERPROFILE ".nuget\packages\ilrepack\2.0.18\tools\ilrepack.exe"
$plugin = "D:\Projects\RaheRoshd\00_Projects\Customer\TCCIM\03_Technology\DigitalChamberIntegration\V2.0\TCCIMDigitalChamberPlugin\artifacts\release\CustomerServiceSync.dll"
$newt = "D:\Projects\RaheRoshd\00_Projects\Customer\TCCIM\03_Technology\DigitalChamberIntegration\V2.0\TCCIMDigitalChamberPlugin\TCCIMDigitalChamberPlugin\artifacts\release\Newtonsoft.Json.dll"
$out = "D:\Temp\CustomerServiceSync.Merged.Signed.dll"
$log = "D:\Temp\ilrepack_signed_output.txt"
$key = "D:\Projects\RaheRoshd\00_Projects\Customer\TCCIM\03_Technology\DigitalChamberIntegration\V2.0\TCCIMDigitalChamberPlugin\key.snk"

if(-not(Test-Path $ilrepack)){ Write-Host "ILRepack not found: $ilrepack"; exit 1 }
if(-not(Test-Path $plugin)){ Write-Host "Plugin not found: $plugin"; exit 1 }
if(-not(Test-Path $newt)){ Write-Host "Newtonsoft not found: $newt"; exit 1 }
if(-not(Test-Path $key)){ Write-Host "Key not found: $key"; exit 1 }

Remove-Item -Path $out -ErrorAction SilentlyContinue
Remove-Item -Path $log -ErrorAction SilentlyContinue

& $ilrepack /out:$out /ndebug /internalize /targetplatform:v4,"C:\Windows\Microsoft.NET\Framework\v4.0.30319" /keyfile:$key $plugin $newt 2>&1 | Out-File $log -Encoding utf8
$ecode = $LASTEXITCODE
Write-Host "ILRepack exit code: $ecode"
if(Test-Path $log){ Write-Host "--- ILRepack output ---"; Get-Content $log -Raw | Write-Host }
if(Test-Path $out){ Write-Host "Merged produced at $out"; [Reflection.AssemblyName]::GetAssemblyName($out)|Format-List } else { Write-Host "Merged not produced" }
