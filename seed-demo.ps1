
$ErrorActionPreference = "Stop"

# ============================================================
# CONFIGURATION
# ============================================================

$base = "http://localhost:5051/api/v1"

$devOwnerId = "a0000000-0000-0000-0000-000000000001"

$plantDate = (Get-Date).AddDays(-65).ToString("yyyy-MM-dd")

# ============================================================
# API HELPER
# ============================================================

function Invoke-Api {
    param(
        [Parameter(Mandatory)]
        [string]$Method,

        [Parameter(Mandatory)]
        [string]$Uri,

        [string]$Body
    )

    try {
        $params = @{
            Method      = $Method
            Uri         = $Uri
            ErrorAction = "Stop"
        }

        if ($PSBoundParameters.ContainsKey("Body")) {
            $params.ContentType = "application/json"
            $params.Body = $Body
        }

        return Invoke-RestMethod @params
    }
    catch {
        Write-Host "`nAPI REQUEST FAILED" -ForegroundColor Red
        Write-Host "Method: $Method" -ForegroundColor Yellow
        Write-Host "URL: $Uri" -ForegroundColor Yellow

        $response = $_.Exception.Response

        if ($null -ne $response) {
            $stream = $response.GetResponseStream()

            if ($null -ne $stream) {
                $reader = [System.IO.StreamReader]::new($stream)
                $responseBody = $reader.ReadToEnd()
                $reader.Dispose()

                Write-Host "`nHTTP $([int]$response.StatusCode)" -ForegroundColor Red
                Write-Host "Response:" -ForegroundColor Yellow
                Write-Host $responseBody
            }
        }
        elseif ($_.ErrorDetails.Message) {
            Write-Host $_.ErrorDetails.Message -ForegroundColor Red
        }
        else {
            Write-Host $_.Exception.Message -ForegroundColor Red
        }

        throw
    }
}

# ============================================================
# GEOJSON POLYGON HELPER
# ============================================================

function New-PolygonGeometry {
    param(
        [Parameter(Mandatory)]
        [string[]]$Points
    )

    if ($Points.Count -lt 4) {
        throw "A Polygon ring must contain at least 4 positions."
    }

    $ring = [System.Collections.Generic.List[object]]::new()

    foreach ($point in $Points) {

        $parts = $point.Split([char]',')

        if ($parts.Length -ne 2) {
            throw "Invalid coordinate: $point"
        }

        $longitude = [double]::Parse(
            $parts[0],
            [System.Globalization.CultureInfo]::InvariantCulture
        )

        $latitude = [double]::Parse(
            $parts[1],
            [System.Globalization.CultureInfo]::InvariantCulture
        )

        $position = [object[]]@(
            $longitude,
            $latitude
        )

        [void]$ring.Add($position)
    }

    # GeoJSON Polygon coordinates:
    # [ [ [longitude, latitude], ... ] ]

    $coordinates = [System.Collections.Generic.List[object]]::new()

    [void]$coordinates.Add($ring)

    return @{
        type        = "Polygon"
        coordinates = $coordinates
    }
}

# ============================================================
# 1. CREATE DEMO FIELD
# ============================================================

Write-Host "`n[1/4] Creating demo field..." -ForegroundColor Magenta

$fieldBody = @{
    owner_id = $devOwnerId
    name = "Konya Precision Demo Farm"
    location_name = "Konya, Turkiye"

    boundary_geom = (
        New-PolygonGeometry -Points @(
            "32.596,37.996"
            "32.610,37.996"
            "32.610,38.006"
            "32.596,38.006"
            "32.596,37.996"
        )
    )

} | ConvertTo-Json -Depth 10

$field = Invoke-Api `
    -Method POST `
    -Uri "$base/fields" `
    -Body $fieldBody

if ($null -eq $field.id) {
    throw "Field creation failed: API did not return a field ID."
}

Write-Host "Field created: $($field.id) ($($field.total_area_hectares) ha)" -ForegroundColor Green

# ============================================================
# 2. CREATE THREE PARCELS
# ============================================================

Write-Host "`n[2/4] Creating parcels..." -ForegroundColor Magenta

$parcelsSpec = @(

    @{
        name = "North Block - Tomato"
        crop_id = "c0000000-0000-0000-0000-000000000001"
        soil = "sandy_loam"
        flow = 500

        coords = @(
            "32.597,38.002"
            "32.601,38.002"
            "32.601,38.005"
            "32.597,38.005"
            "32.597,38.002"
        )
    },

    @{
        name = "Central Block - Corn"
        crop_id = "c0000000-0000-0000-0000-000000000002"
        soil = "silt"
        flow = 450

        coords = @(
            "32.6015,38.002"
            "32.6055,38.002"
            "32.6055,38.005"
            "32.6015,38.005"
            "32.6015,38.002"
        )
    },

    @{
        name = "East Block - Potato"
        crop_id = "c0000000-0000-0000-0000-000000000003"
        soil = "clay"
        flow = 400

        coords = @(
            "32.606,38.002"
            "32.6095,38.002"
            "32.6095,38.005"
            "32.606,38.005"
            "32.606,38.002"
        )
    }
)

$createdParcels = [System.Collections.Generic.List[object]]::new()

foreach ($p in $parcelsSpec) {

    Write-Host "`nCreating: $($p.name)" -ForegroundColor Cyan

    $body = @{
        field_id = $field.id
        crop_id = $p.crop_id
        soil_profile_id = $p.soil
        name = $p.name
        planting_date = $plantDate
        system_flow_rate_lpm = $p.flow

        boundary_geom = (
            New-PolygonGeometry -Points $p.coords
        )

    } | ConvertTo-Json -Depth 10

    $res = Invoke-Api `
        -Method POST `
        -Uri "$base/parcels" `
        -Body $body

    if ($null -eq $res.id) {
        throw "Parcel creation failed: $($p.name). API did not return an ID."
    }

    [void]$createdParcels.Add($res)

    Write-Host "Parcel created: $($res.name) -> $($res.id) ($($res.area_hectares) ha)" -ForegroundColor Green
}

# ============================================================
# 3. INGEST WEATHER DATA
# ============================================================

Write-Host "`n[3/4] Ingesting weather data..." -ForegroundColor Magenta

$weatherSummary = Invoke-Api `
    -Method POST `
    -Uri "$base/weather/ingest"

Write-Host "Weather ingestion completed:" -ForegroundColor Yellow

$weatherSummary | ConvertTo-Json -Depth 10

# ============================================================
# 4. PRINT DEMO URLS
# ============================================================

Write-Host "`n[4/4] Demo setup completed!" -ForegroundColor Magenta

Write-Host "`n================ DEMO URLS ================" -ForegroundColor Magenta

Write-Host "Field Edit Mode :" -ForegroundColor Yellow
Write-Host "http://localhost:5173/fields/$($field.id)/parcels"

Write-Host "`nTomato Water UI :" -ForegroundColor Yellow
Write-Host "http://localhost:5173/parcels/$($createdParcels[0].id)/irrigation"

Write-Host "`nCorn Parcel UI :" -ForegroundColor Yellow
Write-Host "http://localhost:5173/parcels/$($createdParcels[1].id)/irrigation"

Write-Host "`nPotato Parcel UI :" -ForegroundColor Yellow
Write-Host "http://localhost:5173/parcels/$($createdParcels[2].id)/irrigation"

Write-Host "`n============================================" -ForegroundColor Magenta

Write-Host "`nField ID: $($field.id)" -ForegroundColor Green
Write-Host "Total parcels created: $($createdParcels.Count)" -ForegroundColor Green
Write-Host "Demo data successfully created!" -ForegroundColor Green
