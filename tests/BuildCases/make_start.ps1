# Writes the start project: an empty CogToolBlock "Task" whose ICogImage input holds image 0 of the
# database, and PNG copies of all images for viewing. Run with: powershell -ExecutionPolicy Bypass -File
param([Parameter(Mandatory)][string]$Idb, [Parameter(Mandatory)][string]$Out, [Parameter(Mandatory)][string]$Png)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = $env:VPRO_ROOT
if (-not $root) { $root = 'C:\Program Files\Cognex\VisionPro' }
$ref = Join-Path $root 'ReferencedAssemblies'
foreach ($n in 'Cognex.VisionPro.Core', 'Cognex.VisionPro', 'Cognex.VisionPro.ImageFile', 'Cognex.VisionPro.ToolGroup') { [void][Reflection.Assembly]::LoadFrom("$ref\$n.dll") }
$file = New-Object Cognex.VisionPro.ImageFile.CogImageFile
$file.Open($Idb, [Cognex.VisionPro.ImageFile.CogImageFileModeConstants]::Read)
New-Item -ItemType Directory $Png -Force | Out-Null
$base = [IO.Path]::GetFileNameWithoutExtension($Idb)
for ($i = 0; $i -lt $file.Count; $i++) {
    $file.Item($i).ToBitmap().Save((Join-Path $Png ('{0}_{1:D2}.png' -f $base, $i)), [Drawing.Imaging.ImageFormat]::Png)
}
$block = New-Object Cognex.VisionPro.ToolBlock.CogToolBlock
$block.Name = 'Task'
$block.Inputs.Add((New-Object Cognex.VisionPro.ToolBlock.CogToolBlockTerminal('InputImage', [Cognex.VisionPro.ICogImage])))
$block.Inputs.Item('InputImage').Value = $file.Item(0)
$count = $file.Count
$file.Close()
[Cognex.VisionPro.CogSerializer]::SaveObjectToFile($block, $Out)
Write-Output "start project $Out, $count images"
