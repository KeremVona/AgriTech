# ==============================================================================
# Precision AgriTech Platform - Valve Actuator & Telemetry Ingestion Verification
# Task: BACK-306 / TODO-306
# ==============================================================================

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$apiProj  = Join-Path $repoRoot "backend\AgriTech.Api.csproj"
$port     = 5200
$base     = "http://127.0.0.1:$port/api/v1"
$process  = $null
$createdFieldId = $null

function Send-Request {
    param(
        [string]$Method,
        [string]$Url,
        [string]$Body = $null
    )
    $req = [System.Net.HttpWebRequest]::Create($Url)
    $req.Method = $Method
    $req.Accept = "application/json"
    if ($Body) {
        $req.ContentType = "application/json"
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Body)
        $req.ContentLength = $bytes.Length
        $stream = $req.GetRequestStream()
        try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    } elseif ($Method -eq "POST") {
        $req.ContentLength = 0
    }
    try {
        $resp = $req.GetResponse()
        try {
            $reader = New-Object System.IO.StreamReader($resp.GetResponseStream())
            try {
                return @{ Code = [int]$resp.StatusCode; Body = $reader.ReadToEnd() }
            } finally { $reader.Dispose() }
        } finally { $resp.Close() }
    } catch [System.Net.WebException] {
        if ($_.Exception.Response) {
            $errResp = $_.Exception.Response
            try {
                $code = [int]$errResp.StatusCode
                $reader = New-Object System.IO.StreamReader($errResp.GetResponseStream())
                try {
                    return @{ Code = $code; Body = $reader.ReadToEnd() }
                } finally { $reader.Dispose() }
            } finally { $errResp.Close() }
        }
        throw
    }
}

Write-Host ""
Write-Host "=================================================================" -ForegroundColor Cyan
Write-Host " AgriTech BACK-306: Valve Actuator & Telemetry Ingestion Harness " -ForegroundColor Cyan
Write-Host "=================================================================" -ForegroundColor Cyan
Write-Host ""

try {
    # -------------------------------------------------------------------------
    # Test 1: Prerequisites — PostgreSQL & Mosquitto Containers Healthy
    # -------------------------------------------------------------------------
    Write-Host "[Test 1] Verifying agritech_postgres and agritech_mqtt containers are healthy..." -ForegroundColor Yellow
    $pgHealth   = (docker inspect --format "{{.State.Health.Status}}" agritech_postgres 2>&1).Trim()
    $mqttHealth = (docker inspect --format "{{.State.Health.Status}}" agritech_mqtt 2>&1).Trim()
    if ($pgHealth -ne "healthy" -or $mqttHealth -ne "healthy") {
        throw "Required containers are not healthy (postgres=$pgHealth, mosquitto=$mqttHealth). Start Docker Compose first."
    }
    Write-Host "  postgres=$pgHealth, mosquitto=$mqttHealth" -ForegroundColor DarkGray
    Write-Host "  [PASS] Docker prerequisites healthy." -ForegroundColor Green

    # -------------------------------------------------------------------------
    # Test 2: Start ASP.NET Core Web API & Seed Temporary Verification Parcel
    # -------------------------------------------------------------------------
    Write-Host "`n[Test 2] Starting Web API on port $port with simulator + ingestion + valve actuator enabled..." -ForegroundColor Yellow
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName  = "dotnet"
    $psi.Arguments = "run --project `"$apiProj`" --no-launch-profile --urls http://127.0.0.1:$port"
    $psi.WorkingDirectory = $repoRoot
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $false
    $psi.RedirectStandardError  = $false
    $psi.CreateNoWindow = $true
    $psi.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development"
    $psi.EnvironmentVariables["WeatherIngestion__Enabled"] = "false"
    $psi.EnvironmentVariables["SoilSimulator__Enabled"] = "true"
    $psi.EnvironmentVariables["SoilSimulator__SimulatedTickMinutes"] = "30"
    $psi.EnvironmentVariables["SoilSimulator__RealTickIntervalMs"] = "700"
    $psi.EnvironmentVariables["SoilSimulator__InitialDelaySeconds"] = "1"
    $psi.EnvironmentVariables["SoilSimulator__ParcelRefreshIntervalTicks"] = "2"
    $psi.EnvironmentVariables["SoilSimulator__InitialAvailableWaterFraction"] = "0.45"
    $psi.EnvironmentVariables["TelemetryIngestion__Enabled"] = "true"
    $psi.EnvironmentVariables["TelemetryIngestion__ValveActuatorEnabled"] = "true"
    $psi.EnvironmentVariables["TelemetryIngestion__BatchFlushWindowMs"] = "5"

    $process = [System.Diagnostics.Process]::Start($psi)

    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try {
            $res = Send-Request -Method "GET" -Url "$base/mqtt/status"
            if ($res.Code -eq 200) {
                $mqttObj = $res.Body | ConvertFrom-Json
                if ($mqttObj.isConnected -eq $true -and $mqttObj.isSubscribedToTelemetry -eq $true) {
                    $ready = $true
                    break
                }
            }
        } catch { }
    }
    if (-not $ready) { throw "Web API did not connect to Mosquitto within 30s." }

    $devOwnerId = "a0000000-0000-0000-0000-000000000001"
    $fieldBody = "{`"owner_id`":`"$devOwnerId`",`"name`":`"Back306VerifyField`",`"location_name`":`"Test Valley`",`"boundary_geom`":{`"type`":`"Polygon`",`"coordinates`":[[[30.5,39.5],[30.52,39.5],[30.52,39.52],[30.5,39.52],[30.5,39.5]]]}}"
    $fieldRes = Send-Request -Method "POST" -Url "$base/fields" -Body $fieldBody
    if ($fieldRes.Code -ne 201) { throw "Failed to create field: $($fieldRes.Body)" }
    $createdFieldId = ($fieldRes.Body | ConvertFrom-Json).id

    $cropId = (docker exec agritech_postgres psql -U postgres -d agritech_db -t -A -c "SELECT id FROM crops WHERE common_name = 'Tomato' LIMIT 1;").Trim()
    $parcelBody = "{`"field_id`":`"$createdFieldId`",`"name`":`"Back306VerifyParcel`",`"crop_id`":`"$cropId`",`"soil_profile_id`":`"sandy_loam`",`"planting_date`":`"2026-04-20`",`"system_flow_rate_lpm`":500,`"boundary_geom`":{`"type`":`"Polygon`",`"coordinates`":[[[30.502,39.502],[30.510,39.502],[30.510,39.510],[30.502,39.510],[30.502,39.502]]]}}"
    $parcelRes = Send-Request -Method "POST" -Url "$base/parcels" -Body $parcelBody
    if ($parcelRes.Code -ne 201) { throw "Failed to create parcel: $($parcelRes.Body)" }
    $parcelId = ($parcelRes.Body | ConvertFrom-Json).id
    Write-Host "  Seeded parcel $parcelId" -ForegroundColor DarkGray
    Write-Host "  [PASS] Web API ready and parcel seeded." -ForegroundColor Green

    # -------------------------------------------------------------------------
    # Test 3: AC1 — Incoming MQTT Telemetry Persists to PostgreSQL < 50 ms
    # -------------------------------------------------------------------------
    Write-Host "`n[Test 3] AC1: Waiting for steady-state sensor_telemetry batch persistence (< 50 ms)..." -ForegroundColor Yellow
    $ingestObj = $null
    for ($i = 0; $i -lt 25; $i++) {
        Start-Sleep -Milliseconds 500
        $ingestObj = (Send-Request -Method "GET" -Url "$base/telemetry/ingestion/status").Body | ConvertFrom-Json
        if ([int]$ingestObj.totalRowsPersisted -ge 3) { break }
    }
    if ([int]$ingestObj.totalRowsPersisted -lt 3) {
        throw "Telemetry ingestion did not persist >= 3 rows! Status: $($ingestObj | ConvertTo-Json -Compress)"
    }
    if ([double]$ingestObj.lastPersistenceLatencyMs -ge 50.0) {
        throw "Persistence latency $($ingestObj.lastPersistenceLatencyMs) ms exceeded 50 ms SLA!"
    }
    Write-Host "  PersistedRows=$($ingestObj.totalRowsPersisted), LastLatency=$($ingestObj.lastPersistenceLatencyMs) ms, AvgLatency=$($ingestObj.averagePersistenceLatencyMs) ms" -ForegroundColor DarkGray
    Write-Host "  [PASS] AC1 (< 50 ms PostgreSQL telemetry persistence) verified." -ForegroundColor Green

    # -------------------------------------------------------------------------
    # Test 4: AC2 — Manual Valve Trigger -> MQTT -> Simulator Moisture Rebound -> Abort
    # -------------------------------------------------------------------------
    Write-Host "`n[Test 4] AC2: Triggering manual valve run & verifying live soil moisture rebound..." -ForegroundColor Yellow
    $simBefore = (Send-Request -Method "GET" -Url "$base/simulator/status").Body | ConvertFrom-Json
    $moistureBefore = [double]($simBefore.parcels | Where-Object { $_.parcelId -eq $parcelId }).soilMoisturePct

    $manualRes = Send-Request -Method "POST" -Url "$base/parcels/$parcelId/irrigate-manual" -Body '{"durationMinutes":30}'
    if ($manualRes.Code -ne 202) { throw "Expected 202 Accepted, got HTTP $($manualRes.Code): $($manualRes.Body)" }
    $evt = $manualRes.Body | ConvertFrom-Json
    Write-Host "  Manual event $($evt.id) status=$($evt.status), volume=$($evt.waterVolumeLiters)L" -ForegroundColor DarkGray

    $rebounded = $false
    $moistureAfter = $moistureBefore
    for ($i = 0; $i -lt 15; $i++) {
        Start-Sleep -Milliseconds 600
        $simAfter = (Send-Request -Method "GET" -Url "$base/simulator/status").Body | ConvertFrom-Json
        $pSnap = $simAfter.parcels | Where-Object { $_.parcelId -eq $parcelId }
        if ($pSnap -and [double]$pSnap.soilMoisturePct -gt $moistureBefore) {
            $moistureAfter = [double]$pSnap.soilMoisturePct
            $rebounded = $true
            break
        }
    }
    if (-not $rebounded) {
        throw "Virtual soil moisture did not increase after active watering command (stayed at $moistureBefore%)."
    }
    Write-Host "  Virtual soil moisture rebounded: $moistureBefore% -> $moistureAfter%" -ForegroundColor DarkGray

    # Verify irrigation status + telemetry chart endpoint + abort endpoint
    $irrStatus = (Send-Request -Method "GET" -Url "$base/parcels/$parcelId/irrigation/status").Body | ConvertFrom-Json
    $telSeries = (Send-Request -Method "GET" -Url "$base/parcels/$parcelId/telemetry?window=24h").Body | ConvertFrom-Json
    if ($telSeries.resolution -ne "hour") { throw "Expected hourly resolution for 24h window." }

    $abortRes = Send-Request -Method "POST" -Url "$base/parcels/$parcelId/irrigation/$($evt.id)/abort"
    if ($abortRes.Code -ne 200) { throw "Expected 200 OK on abort, got $($abortRes.Code): $($abortRes.Body)" }
    $abortedEvt = $abortRes.Body | ConvertFrom-Json
    if ($abortedEvt.status -ne "ABORTED") { throw "Expected ABORTED status, got $($abortedEvt.status)" }
    Write-Host "  Status=$($irrStatus.valveState), 24h Points=$($telSeries.points.Count), Aborted=$($abortedEvt.status)" -ForegroundColor DarkGray
    Write-Host "  [PASS] AC2 + irrigation-api-contract.md §§2-5 verified end-to-end." -ForegroundColor Green

    Write-Host "`n=================================================================" -ForegroundColor Green
    Write-Host " ALL 4 BACK-306 ACCEPTANCE VERIFICATION TESTS PASSED!           " -ForegroundColor Green
    Write-Host "=================================================================" -ForegroundColor Green
}
finally {
    if ($createdFieldId -and ([Guid]::TryParse($createdFieldId, [ref][Guid]::Empty))) {
        try {
            docker exec agritech_postgres psql -U postgres -d agritech_db -c "DELETE FROM fields WHERE id = '$createdFieldId';" | Out-Null
            Write-Host "`n[Cleanup] Deleted temporary verification field ($createdFieldId)." -ForegroundColor DarkGray
        } catch { }
    }
    if ($process -and -not $process.HasExited) {
        try {
            $prevPref = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            & taskkill /T /F /PID $process.Id 2>&1 | Out-Null
            $ErrorActionPreference = $prevPref
        } catch {
            try { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } catch { }
        }
        Write-Host "[Cleanup] Stopped Web API process tree (PID: $($process.Id))." -ForegroundColor DarkGray
    }
}
