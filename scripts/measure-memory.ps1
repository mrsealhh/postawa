param(
    [Parameter(Mandatory = $true)]
    [string]$Executable,

    [string]$Name = "",

    [int]$Runs = 3,

    [int]$SettleSeconds = 8,

    [string]$DataDir = "",

    [switch]$Json
)

$ErrorActionPreference = "Stop"

$resolved = (Resolve-Path $Executable).Path
if ([string]::IsNullOrWhiteSpace($Name)) {
    $Name = [IO.Path]::GetFileNameWithoutExtension($resolved)
}

$dataRoot = $DataDir
if ([string]::IsNullOrWhiteSpace($dataRoot)) {
    $dataRoot = Join-Path ([IO.Path]::GetTempPath()) ("postawa-perf-" + [Guid]::NewGuid().ToString("N"))
}

New-Item -ItemType Directory -Force -Path $dataRoot | Out-Null

$dataVariable = "POSTSHARP_DATA_DIR"
if ($Name -like "PostAwa*") {
    $dataVariable = "POSTAWA_DATA_DIR"
}

$previousData = [Environment]::GetEnvironmentVariable($dataVariable)
[Environment]::SetEnvironmentVariable($dataVariable, $dataRoot)

function Invoke-Sample {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $resolved -PassThru
    $startMs = -1

    for ($i = 0; $i -lt 200; $i++) {
        Start-Sleep -Milliseconds 100
        $process.Refresh()
        if ($process.HasExited) {
            break
        }

        if ($process.MainWindowHandle -ne 0) {
            $watch.Stop()
            $startMs = [int]$watch.ElapsedMilliseconds
            break
        }
    }

    if ($watch.IsRunning) {
        $watch.Stop()
    }

    Start-Sleep -Seconds $SettleSeconds
    $process.Refresh()

    $exitCode = $null
    if ($process.HasExited) {
        $exitCode = $process.ExitCode
    }

    $sample = [pscustomobject]@{
        App       = $Name
        Run       = 0
        StartMs   = $startMs
        WSMB      = [math]::Round($process.WorkingSet64 / 1MB, 1)
        PrivateMB = [math]::Round($process.PrivateMemorySize64 / 1MB, 1)
        Threads   = $process.Threads.Count
        Handles   = $process.HandleCount
        Exited    = $process.HasExited
        ExitCode  = $exitCode
    }

    if (-not $process.HasExited) {
        Stop-Process -Id $process.Id -Force
        Start-Sleep -Milliseconds 600
    }

    return $sample
}

try {
    $samples = @()
    for ($run = 1; $run -le $Runs; $run++) {
        $sample = Invoke-Sample
        $sample.Run = $run
        $samples += $sample
        Write-Host ("[{0}] run {1}: start={2}ms ws={3}MB private={4}MB" -f $Name, $run, $sample.StartMs, $sample.WSMB, $sample.PrivateMB)
    }

    $valid = @($samples | Where-Object { -not $_.Exited -and $_.StartMs -ge 0 })

    if ($Json) {
        $median = $null
        if ($valid.Count -gt 0) {
            $mid = [int][math]::Floor($valid.Count / 2)
            $median = [pscustomobject]@{
                StartMs   = ($valid | Sort-Object StartMs | Select-Object -Skip $mid -First 1).StartMs
                WSMB      = ($valid | Sort-Object WSMB | Select-Object -Skip $mid -First 1).WSMB
                PrivateMB = ($valid | Sort-Object PrivateMB | Select-Object -Skip $mid -First 1).PrivateMB
            }
        }

        [pscustomobject]@{
            App    = $Name
            Runs   = $samples
            Median = $median
        } | ConvertTo-Json -Depth 5
    }
    else {
        $samples | Format-Table -AutoSize
        if ($valid.Count -gt 0) {
            $mid = [int][math]::Floor($valid.Count / 2)
            $medianStart = ($valid | Sort-Object StartMs | Select-Object -Skip $mid -First 1).StartMs
            $medianWs = ($valid | Sort-Object WSMB | Select-Object -Skip $mid -First 1).WSMB
            $medianPrivate = ($valid | Sort-Object PrivateMB | Select-Object -Skip $mid -First 1).PrivateMB
            Write-Host ("MEDIAN: start={0}ms ws={1}MB private={2}MB ({3}/{4} valid)" -f $medianStart, $medianWs, $medianPrivate, $valid.Count, $Runs)
        }
    }
}
finally {
    [Environment]::SetEnvironmentVariable($dataVariable, $previousData)
    if (-not $PSBoundParameters.ContainsKey("DataDir")) {
        Remove-Item -Recurse -Force -Path $dataRoot -ErrorAction SilentlyContinue
    }
}
