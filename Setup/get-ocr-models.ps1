# Downloads the Bangla and English text recognition models (73 MB, Apache-2.0) from their
# publishers, checks their SHA-256 and puts them in Models\ocr next to MicroApp.exe.
#   ./Setup/get-ocr-models.ps1 -Destination bin\Release\Models\ocr
param([Parameter(Mandatory = $true)][string[]]$Destination)

$ErrorActionPreference = 'Stop'
# curl comes with Windows 10 and later; Invoke-WebRequest stalls on the second file from this host
$curl = (Get-Command curl -CommandType Application | Select-Object -First 1).Source

$models = @(
  @('lines.onnx', 'loay/pg-ocr-shared-v1/resolve/73fbda4b3c1dbed732af55eefdbe8b17690ab9a7/det_dbnet_v2.onnx', 'feb49d29e5fd92412ea4c5d2515f3a9e6f088320bdc16df1a3df6366b34a9200'),
  @('bangla.onnx', 'loay/pg-ocr-bengali-v1/resolve/6bfef92b364edd1a82ab68764c528a9230e5afbb/model_int8.onnx', 'd4c6593d637ad147ca270cb277d382275ef51490fdd3b292f0685d6a0d5e4f89'),
  @('latin.onnx', 'loay/pg-ocr-latin-v1/resolve/db8da4ee08142f093fc789b7a2516f82c62db06b/model_int8.onnx', '7ffcbf3d6f85fb561bc8d7fa84289fd9e2e1920903ef6f49dc38767298e3dcdd'),
  @('ppocrv6.onnx', 'PaddlePaddle/PP-OCRv6_small_rec_onnx/resolve/b8f84f0b80c529de40b4fbb3544b84fa7233a513/inference.onnx', '5435fd747c9e0efe15a96d0b378d5bd157e9492ed8fd80edf08f30d02fa24634')
)

foreach ($m in $models) {
  $temp = [IO.Path]::GetTempFileName()
  try {
    & $curl --fail --silent --show-error --location --retry 3 --max-time 300 --output $temp "https://huggingface.co/$($m[1])"
    if ($LASTEXITCODE -ne 0) { throw "$($m[0]) could not be downloaded (curl exit code $LASTEXITCODE)" }
    $got = (Get-FileHash $temp -Algorithm SHA256).Hash.ToLower()
    if ($got -ne $m[2]) { throw "$($m[0]) hash mismatch: $got" }
    foreach ($d in $Destination) {
      New-Item -ItemType Directory -Force $d | Out-Null
      Copy-Item $temp (Join-Path $d $m[0]) -Force
    }
  }
  finally {
    Remove-Item $temp -Force
  }
}
