## Verify artifacts and assembly identities for CRM registration
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root '..\TCCIMDigitalChamberPlugin\artifacts\release' | Resolve-Path -ErrorAction SilentlyContinue
if (-not $artifacts) {
	Write-Host "Artifacts folder not found at expected location. Check the path." -ForegroundColor Red
	exit 1
}
$artifacts = $artifacts.Path
Write-Host "Artifacts folder: $artifacts" -ForegroundColor Cyan

$files = @(Get-ChildItem -Path $artifacts -Filter '*.dll' -File -ErrorAction SilentlyContinue)
if ($files.Count -eq 0) {
	Write-Host 'No DLLs found in artifacts folder.' -ForegroundColor Yellow
	exit 1
}

foreach ($f in $files) {
	Write-Host "\nFile: $($f.Name)" -ForegroundColor Green
	try {
		$an = [Reflection.AssemblyName]::GetAssemblyName($f.FullName)
		$props = @{
			Name = $an.Name
			Version = $an.Version
			PublicKeyToken = ([BitConverter]::ToString($an.GetPublicKeyToken()) -replace '-','').ToLower()
		}
		$props.GetEnumerator() | ForEach-Object { Write-Host ("{0}: {1}" -f $_.Key,$_.Value) }
	} catch {
		Write-Host "Failed to read assembly metadata: $($_.Exception.Message)" -ForegroundColor Red
	}
}

Write-Host "\nQuick checklist before registering assemblies in CRM:" -ForegroundColor Cyan
Write-Host "1) Ensure no conflicting Newtonsoft.Json is already registered in CRM (delete any existing dependent assemblies named Newtonsoft.Json)."
Write-Host "2) Register Newtonsoft.Json.dll first (select assembly node in Plugin Registration Tool, then Register Selected Plugins)."
Write-Host "3) Register CustomerServiceSync.dll (or update existing registration to replace assembly)."
Write-Host "4) Restart CRM AppPools / Async service if you hit stale binding issues."

Write-Host "\nIf you want to produce a text file with the same output, rerun with: .\verify_artifacts.ps1 | Out-File C:\temp\artifacts_report.txt" -ForegroundColor Yellow

exit 0
