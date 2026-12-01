<div align="center">

# AgriTech

**Know what your field needs, before it shows.**

A precision agriculture platform that maps your parcels, diagnoses leaf disease from one photo,
and waters only when the soil asks.

![React](https://img.shields.io/badge/React_19-20232A?logo=react&logoColor=61DAFB)
![TypeScript](https://img.shields.io/badge/TypeScript-3178C6?logo=typescript&logoColor=white)
![.NET](https://img.shields.io/badge/.NET_10-512BD4?logo=dotnet&logoColor=white)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL_+_PostGIS-4169E1?logo=postgresql&logoColor=white)
![PyTorch](https://img.shields.io/badge/PyTorch-EE4C2C?logo=pytorch&logoColor=white)
![FastAPI](https://img.shields.io/badge/FastAPI-009688?logo=fastapi&logoColor=white)
![MQTT](https://img.shields.io/badge/MQTT-660066?logo=mqtt&logoColor=white)

<img src="docs/media/readme/hero.jpg" alt="AgriTech landing page" width="860" />

</div>

---

## What it does

### Leaf diagnostics: from one photo to a treatment plan

Upload a photo of one leaf. A vision model checks it against **33 crop and disease classes across 7 crops** and returns the likely disease, how sure it is, and what to do today.

<p align="center">
  <img src="docs/media/readme/diagnosis.gif" alt="A tomato leaf is scanned and diagnosed as Late Blight with 96% confidence" width="760" />
</p>

<details>
<summary>The full result page</summary>
<br />
<img src="docs/media/readme/diagnostics.png" alt="Leaf diagnostics result: Late Blight, 96% confidence, treatments and risk factors" />
</details>

### Smart irrigation: water only when the soil asks

Soil sensors report moisture over MQTT. A daily **FAO-56** water balance, fed by Open-Meteo weather, decides when the root zone reaches its refill point. The valve then opens on its own and the run is logged.

<p align="center">
  <img src="docs/media/readme/irrigation.gif" alt="Two days of soil moisture: it dries in the sun, stays flat at night, and the valve opens at the refill point" width="760" />
</p>

<details>
<summary>The parcel water dashboard</summary>
<br />
<img src="docs/media/readme/water.png" alt="Parcel water dashboard with soil moisture chart, forecast, water budget gauge and valve control" />
</details>

### Disease progression studio: watch a disease grow

Pick a crop and drag the timeline to see how a leaf changes day by day. Weather sliders speed up or slow down the disease, and a treatment tab shows how the outcome changes.

<p align="center">
  <img src="docs/media/readme/progression.gif" alt="A tomato leaf goes from healthy to severe early blight over 19 days" width="440" />
</p>

### Field map: every parcel, on real satellite imagery

Draw fields and parcels on the map. Geometry is stored in PostGIS, areas are calculated by the database, and each parcel links to its own water dashboard.

<p align="center">
  <img src="docs/media/readme/map.jpg" alt="Field map with two demo parcels on satellite imagery" width="860" />
</p>

---

## How it fits together

```mermaid
flowchart LR
    web["Web app<br/>React · TypeScript · Vite"]
    api["API<br/>ASP.NET Core · .NET 10"]
    ml["ML service<br/>FastAPI · PyTorch"]
    db[("PostgreSQL + PostGIS")]
    mqtt{{"MQTT broker<br/>Mosquitto"}}
    sim["Soil sensor simulator<br/>and valve"]
    ext["Open-Meteo · Gemini"]

    web --> api
    web --> ml
    api --> db
    api <--> mqtt
    mqtt <--> sim
    api --> ext
    ml --> ext
```

| Part | What it does |
| --- | --- |
| **Web app** | Field map (Leaflet), leaf diagnostics, disease progression studio (WebGL), parcel water dashboard, blog |
| **API** | Fields and parcels, weather ingestion, FAO-56 water balance, irrigation scheduling, valve commands, telemetry ingestion |
| **ML service** | Leaf disease classifier and treatment advice for each class |
| **Database** | PostgreSQL 16 with PostGIS 3.4 for spatial data; schema managed with EF Core migrations |
| **MQTT broker** | Carries soil telemetry in and valve commands out |

---

## Tech stack

| Area | Tools |
| --- | --- |
| Frontend | React 19, TypeScript, Vite, Tailwind CSS 4, React Router, Leaflet, Recharts, WebGL |
| Backend | .NET 10, ASP.NET Core, EF Core, Npgsql, MQTTnet |
| Data | PostgreSQL 16, PostGIS 3.4, Eclipse Mosquitto |
| Machine learning | PyTorch, DINOv2, ConvNeXt, FastAPI, Gemini (advice text) |
| Science | FAO-56 Penman-Monteith evapotranspiration, Open-Meteo forecasts |
| Tooling | Docker Compose, oxlint, xUnit, pytest |

---

## Run it locally

### Prerequisites

- [Docker Desktop](https://www.docker.com/products/docker-desktop/)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Node.js](https://nodejs.org/) 20 or newer
- [Python](https://www.python.org/) 3.12 (only for the ML service)

### 1. Start the database and the MQTT broker

```powershell
git clone https://github.com/KeremVona/AgriTech.git
cd AgriTech
Copy-Item .env.example .env
docker compose up -d
```

This starts PostgreSQL + PostGIS on port `5432` and Mosquitto on `1883` (MQTT) and `9001` (WebSockets).

### 2. Start the API

```powershell
cd backend
dotnet run --project AgriTech.Api.csproj
```

The API runs at `http://localhost:5051` and applies database migrations on startup in development. See [backend/README.md](backend/README.md) for configuration.

### 3. Start the web app

```powershell
cd frontend
Copy-Item .env.example .env.local
npm install
npm run dev
```

Open `http://localhost:5173`.

> **No backend?** The web app still works. Set `VITE_GIS_DATA_MODE=sample` and `VITE_IRRIGATION_DATA_MODE=sample` in `frontend/.env.local` to use built-in demo parcels and a simulated valve. The leaf diagnostics page includes sample leaves with real model results.

### 4. Start the ML service (optional)

The production classifier needs model weights that are not in this repository. Setup steps are in [ml-service/README.md](ml-service/README.md). Its tests run without the weights:

```powershell
cd ml-service
python -m pytest
```

---

## Tests

| Part | Command |
| --- | --- |
| Web app | `cd frontend; npm test; npm run lint; npm run build` |
| API | `dotnet test tests/AgriTech.Api.Tests` |
| ML service | `cd ml-service; python -m pytest` |

---

## Roadmap

| Phase | Scope | Status |
| --- | --- | --- |
| 1 | Plant disease model and disease progression studio | ✅ Done |
| 2 | Field map, PostGIS data layer and parcel editor | ✅ Done |
| 3 | Weather ingestion, FAO-56 irrigation engine and IoT telemetry | 🔍 In review |
| 4 | Interactive 3D plant anatomy explorer | 🗓️ Planned |
| 5 | Türkiye regional risk map | 🗓️ Planned |
| 6 | Full integration and in-field mobile inspection | 🗓️ Planned |

Detailed plans for each phase are in [PROJECT_DETAILS/Phase Plans](PROJECT_DETAILS/Phase%20Plans/).

---

## Repository layout

```
AgriTech/
├── frontend/          React + TypeScript web app
├── backend/           ASP.NET Core API, EF Core migrations, MQTT services
├── ml-service/        FastAPI leaf classifier and advisory engine
├── tests/             API unit and integration tests
├── docker/            PostgreSQL and Mosquitto configuration
├── docs/              Design specs and README media
└── PROJECT_DETAILS/   System specification, database design, phase plans, reports
```

## Documentation

- [System specification](PROJECT_DETAILS/PROJECT_DETAILS.md): vision, architecture, models and the flagship features
- [Database design](PROJECT_DETAILS/Database%20Design/COMPLETE_DATABASE_SCHEMA.md): entities, spatial types and the ER diagram
- [Git workflow](PROJECT_DETAILS/GIT_CHANGES.md): branch naming and pull request rules
- [Task completion protocol](PROJECT_DETAILS/Phase%20Plans/Task%20Completion.md): definition of done for every task

---

<div align="center">

Built by a team of three software engineering students as a university graduation project.

</div>
