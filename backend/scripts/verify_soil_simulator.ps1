# ==============================================================================
# Precision AgriTech Platform - Virtual Soil Sensor Telemetry Simulator Verification
# Task: BACK-305 / TODO-305
# ==============================================================================

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$apiProj  = Join-Path $repoRoot "backend\AgriTech.Api.csproj"
$port     = 5199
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
Write-Host " AgriTech BACK-305: Virtual Soil Telemetry Simulator Verification" -ForegroundColor Cyan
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
        throw "Required containers are not healthy (postgres=$pgHealth, mosquitto=$mqttHealth)."
    }
    Write-Host "  postgres=$pgHealth, mosquitto=$mqttHealth" -ForegroundColor DarkGray
    Write-Host "  [PASS] Docker prerequisites healthy." -ForegroundColor Green

    # -------------------------------------------------------------------------
    # Test 2: Start ASP.NET Core Web API with Fast-Ticking Simulator (60 sim-min / 500ms)
    # -------------------------------------------------------------------------
    Write-Host "`n[Test 2] Starting Web API on port $port with SoilTelemetrySimulatorWorker enabled..." -ForegroundColor Yellow
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName  = "dotnet"
    $psi.Arguments = "run --project `"$apiProj`" --no-build --no-launch-profile --urls http://127.0.0.1:$port"
    $psi.WorkingDirectory = $repoRoot
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $false
    $psi.RedirectStandardError  = $false
    $psi.CreateNoWindow = $true
    $psi.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development"
    $psi.EnvironmentVariables["WeatherIngestion__Enabled"] = "false"
    $psi.EnvironmentVariables["SoilSimulator__Enabled"] = "true"
    $psi.EnvironmentVariables["SoilSimulator__SimulatedTickMinutes"] = "60"
    $psi.EnvironmentVariables["SoilSimulator__RealTickIntervalMs"] = "500"
    $psi.EnvironmentVariables["SoilSimulator__InitialDelaySeconds"] = "1"
    $psi.EnvironmentVariables["SoilSimulator__ParcelRefreshIntervalTicks"] = "2"

    $process = [System.Diagnostics.Process]::Start($psi)

    $simStatus = $null
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try {
            $res = Send-Request -Method "GET" -Url "$base/simulator/status"
            if ($res.Code -eq 200) {
                $simStatus = $res.Body | ConvertFrom-Json
                if ($simStatus.isRunning -eq $true -and [int]$simStatus.totalTicksExecuted -ge 2) {
                    $ready = $true
                    break
                }
            }
        } catch { }
    }

    if (-not $ready) {
        throw "SoilTelemetrySimulatorWorker did not execute ticks within 30s. Last status: $($simStatus | ConvertTo-Json -Compress)"
    }

    Write-Host "  SimulatedClock=$($simStatus.simulatedClockUtc), Ticks=$($simStatus.totalTicksExecuted)" -ForegroundColor DarkGray
    Write-Host "  [PASS] Simulator worker running and advancing internal virtual clock." -ForegroundColor Green

    # -------------------------------------------------------------------------
    # Test 3: Seed Temporary Parcel & Confirm Live End-to-End DB -> Simulator -> Mosquitto -> Backend Delivery
    # -------------------------------------------------------------------------
    Write-Host "`n[Test 3] Ensuring at least one active parcel exists and verifying live MQTT telemetry flow..." -ForegroundColor Yellow
    if ([int]$simStatus.activeParcelCount -eq 0) {
        $devOwnerId = "a0000000-0000-0000-0000-000000000001"
        $fieldBody = "{`"owner_id`":`"$devOwnerId`",`"name`":`"SimVerifyField`",`"location_name`":`"Test Valley`",`"boundary_geom`":{`"type`":`"Polygon`",`"coordinates`":[[[30.0,39.0],[30.02,39.0],[30.02,39.02],[30.0,39.02],[30.0,39.0]]]}}"
        $fieldRes = Send-Request -Method "POST" -Url "$base/fields" -Body $fieldBody
        if ($fieldRes.Code -ne 201) {
            throw "Failed to create temporary verification field (HTTP $($fieldRes.Code)): $($fieldRes.Body)"
        }
        $createdFieldId = ($fieldRes.Body | ConvertFrom-Json).id

        $cropId = (docker exec agritech_postgres psql -U postgres -d agritech_db -t -A -c "SELECT id FROM crops WHERE common_name = 'Tomato' LIMIT 1;").Trim()
        $parcelBody = "{`"field_id`":`"$createdFieldId`",`"name`":`"SimVerifyParcel`",`"crop_id`":`"$cropId`",`"soil_profile_id`":`"sandy_loam`",`"planting_date`":`"2026-04-20`",`"boundary_geom`":{`"type`":`"Polygon`",`"coordinates`":[[[30.002,39.002],[30.010,39.002],[30.010,39.010],[30.002,39.010],[30.002,39.002]]]}}"
        $parcelRes = Send-Request -Method "POST" -Url "$base/parcels" -Body $parcelBody
        if ($parcelRes.Code -ne 201) {
            throw "Failed to create temporary verification parcel (HTTP $($parcelRes.Code)): $($parcelRes.Body)"
        }
        Write-Host "  Seeded temporary verification field/parcel ($createdFieldId)." -ForegroundColor DarkGray
    }

    $published = $false
    $afterSim = $null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        $afterSim = (Send-Request -Method "GET" -Url "$base/simulator/status").Body | ConvertFrom-Json
        if ([int]$afterSim.activeParcelCount -ge 1 -and [int]$afterSim.totalPacketsPublished -ge 3) {
            $published = $true
            break
        }
    }

    if (-not $published) {
        throw "Simulator did not discover parcel and publish >= 3 packets within 10s. Status: $($afterSim | ConvertTo-Json -Compress)"
    }
    if ([int]$afterSim.totalPublishFailures -gt 0) {
        throw "Detected $($afterSim.totalPublishFailures) MQTT publish failures!"
    }
    $firstParcel = $afterSim.parcels[0]
    Write-Host "  ActiveParcels=$($afterSim.activeParcelCount), Published=$($afterSim.totalPacketsPublished), Node=$($firstParcel.nodeId), VWC=$($firstParcel.soilMoisturePct)%, Temp=$($firstParcel.soilTemperatureC)C, Batt=$($firstParcel.batteryVoltage)V" -ForegroundColor DarkGray
    Write-Host "  [PASS] Live DB discovery + Mosquitto telemetry publishing verified." -ForegroundColor Green

    # -------------------------------------------------------------------------
    # Test 4: Verify Backend MQTT Subscriber Received Simulator Packets on agri/telemetry/#
    # -------------------------------------------------------------------------
    Write-Host "`n[Test 4] Verifying backend MqttClientService received live simulator packets on agri/telemetry/#..." -ForegroundColor Yellow
    $mqttObj = (Send-Request -Method "GET" -Url "$base/mqtt/status").Body | ConvertFrom-Json
    if ($mqttObj.isConnected -ne $true -or $mqttObj.isSubscribedToTelemetry -ne $true) {
        throw "Backend MQTT client not subscribed!"
    }
    if ([int]$mqttObj.messagesReceivedCount -lt 1) {
        throw "Simulator published $($afterSim.totalPacketsPublished) packets, but backend received 0!"
    }
    Write-Host "  Backend MQTT Connected=$($mqttObj.isConnected), Subscribed=$($mqttObj.subscribedTopic), Received=$($mqttObj.messagesReceivedCount)" -ForegroundColor DarkGray
    Write-Host "  [PASS] Full round-trip simulator -> Mosquitto -> backend subscriber verified." -ForegroundColor Green

    Write-Host "`n=================================================================" -ForegroundColor Green
    Write-Host " ALL 4 BACK-305 ACCEPTANCE VERIFICATION TESTS PASSED!           " -ForegroundColor Green
    Write-Host "=================================================================" -ForegroundColor Green
}
finally {
    if ($createdFieldId) {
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
