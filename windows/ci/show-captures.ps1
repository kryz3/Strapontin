# Recopie les captures d'écran dans le journal de la CI (JPEG en base64 entre deux marqueurs) : on peut les relire
# sans télécharger l'artefact. Ne contient que des images de l'app de test, jamais de données personnelles.
param([string]$Dir = "captures", [int]$MaxWidth = 1280)
Add-Type -AssemblyName System.Drawing
$codec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
$params = New-Object System.Drawing.Imaging.EncoderParameters 1
$params.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality), 70L
Get-ChildItem $Dir -Filter *.png -ErrorAction SilentlyContinue | ForEach-Object {
  $img = [System.Drawing.Image]::FromFile($_.FullName)
  $w = [Math]::Min($MaxWidth, $img.Width); $h = [int]($img.Height * $w / $img.Width)
  $small = New-Object System.Drawing.Bitmap $img, $w, $h
  $ms = New-Object System.IO.MemoryStream
  $small.Save($ms, $codec, $params)
  $b64 = [Convert]::ToBase64String($ms.ToArray())
  Write-Host "CAPTURE-BEGIN $($_.BaseName)"
  for ($i = 0; $i -lt $b64.Length; $i += 4000) { Write-Host $b64.Substring($i, [Math]::Min(4000, $b64.Length - $i)) }
  Write-Host "CAPTURE-END $($_.BaseName)"
  $small.Dispose(); $img.Dispose()
}
