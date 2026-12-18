# Runs the built ToolBlock on every image of the database and prints one JSON line per image.
# Loads all Cognex assemblies first, because the model may have added any tool type.
param([Parameter(Mandatory)][string]$Vpp, [Parameter(Mandatory)][string]$Idb, [Parameter(Mandatory)][string]$Outputs)
$ErrorActionPreference = 'Stop'
$root = $env:VPRO_ROOT
if (-not $root) { $root = 'C:\Program Files\Cognex\VisionPro' }
foreach ($dir in (Join-Path $root 'ReferencedAssemblies'), (Join-Path $root 'bin')) {
    foreach ($f in Get-ChildItem $dir -Filter 'Cognex.VisionPro*.dll') { try { [void][Reflection.Assembly]::Load([Reflection.AssemblyName]::GetAssemblyName($f.FullName)) } catch { } }
}
$block = [Cognex.VisionPro.CogSerializer]::LoadObjectFromFile($Vpp)
$tools = @(for ($k = 0; $k -lt $block.Tools.Count; $k++) { $block.Tools.Item($k).GetType().Name })
$script = $null -ne $block.Script -and -not [string]::IsNullOrWhiteSpace($block.Script.Source)
Write-Output ('TOOLS ' + (@{ tools = $tools; script = $script } | ConvertTo-Json -Compress))
$file = New-Object Cognex.VisionPro.ImageFile.CogImageFile
$file.Open($Idb, [Cognex.VisionPro.ImageFile.CogImageFileModeConstants]::Read)
for ($i = 0; $i -lt $file.Count; $i++) {
    $block.Inputs.Item('InputImage').Value = $file.Item($i)
    $block.Run()
    $values = @{}
    foreach ($name in $Outputs.Split(',')) {
        try { $values[$name] = $block.Outputs.Item($name).Value } catch { $values[$name] = $null }
    }
    Write-Output ('RESULT ' + (@{ image = $i; result = $block.RunStatus.Result.ToString(); message = $block.RunStatus.Message; values = $values } | ConvertTo-Json -Compress))
}
$file.Close()
$block.Dispose()
