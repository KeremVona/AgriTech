using AgriTech.Api.Models;
using AgriTech.Api.Models.DTOs;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;

namespace AgriTech.Api.Data;

public class AgriTechDbContext : DbContext
{
    public AgriTechDbContext(DbContextOptions<AgriTechDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<Crop> Crops => Set<Crop>();
    public DbSet<SoilProfile> SoilProfiles => Set<SoilProfile>();
    public DbSet<Field> Fields => Set<Field>();
    public DbSet<Parcel> Parcels => Set<Parcel>();
    public DbSet<SensorNode> SensorNodes => Set<SensorNode>();
    public DbSet<ModelInference> ModelInferences => Set<ModelInference>();
    public DbSet<CropScan> CropScans => Set<CropScan>();
    public DbSet<DiseaseAdvisory> DiseaseAdvisories => Set<DiseaseAdvisory>();
    public DbSet<WeatherCache> WeatherCaches => Set<WeatherCache>();
    public DbSet<IrrigationEvent> IrrigationEvents => Set<IrrigationEvent>();
    public DbSet<SensorTelemetry> SensorTelemetries => Set<SensorTelemetry>();

    // Keyless Query Results (BACK-203 Stored Procedures & Functions)
    public DbSet<ParcelCoordinateLookupResult> ParcelCoordinateLookups => Set<ParcelCoordinateLookupResult>();
    public DbSet<ParcelOverlapResult> ParcelOverlapResults => Set<ParcelOverlapResult>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // 1. PostGIS & UUID Extensions
        modelBuilder.HasPostgresExtension("postgis");
        modelBuilder.HasPostgresExtension("uuid-ossp");

        // 2. User Configuration
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("users");
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(u => u.Email).HasColumnName("email").HasMaxLength(255).IsRequired();
            entity.HasIndex(u => u.Email).IsUnique();
            entity.Property(u => u.FullName).HasColumnName("full_name").HasMaxLength(120).IsRequired();
            entity.Property(u => u.Role).HasColumnName("role").HasMaxLength(30).IsRequired();
            entity.Property(u => u.PhoneNumber).HasColumnName("phone_number").HasMaxLength(30);
            entity.Property(u => u.IsActive).HasColumnName("is_active").HasDefaultValue(true);
            entity.Property(u => u.MadeAt).HasColumnName("made_at").HasDefaultValueSql("now()");
            entity.Property(u => u.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
        });

        // 3. Crop Configuration
        modelBuilder.Entity<Crop>(entity =>
        {
            entity.ToTable("crops");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(c => c.CommonName).HasColumnName("common_name").HasMaxLength(80).IsRequired();
            entity.HasIndex(c => c.CommonName).IsUnique();
            entity.Property(c => c.ScientificName).HasColumnName("scientific_name").HasMaxLength(120);
            entity.Property(c => c.Family).HasColumnName("family").HasMaxLength(80);
            entity.Property(c => c.DefaultRootDepthMaxM).HasColumnName("default_root_depth_max_m").HasPrecision(3, 2).HasDefaultValue(0.60m);
            entity.Property(c => c.MadeAt).HasColumnName("made_at").HasDefaultValueSql("now()");
        });

        // 4. SoilProfile Configuration
        modelBuilder.Entity<SoilProfile>(entity =>
        {
            entity.ToTable("soil_profiles");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).HasColumnName("id").HasMaxLength(40);
            entity.Property(s => s.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
            entity.Property(s => s.FieldCapacityPct).HasColumnName("field_capacity_pct").HasPrecision(4, 3).IsRequired();
            entity.Property(s => s.WiltingPointPct).HasColumnName("wilting_point_pct").HasPrecision(4, 3).IsRequired();
            entity.Property(s => s.SaturationPct).HasColumnName("saturation_pct").HasPrecision(4, 3).IsRequired();
            entity.Property(s => s.HydraulicConductivity).HasColumnName("hydraulic_conductivity").HasPrecision(6, 2).IsRequired();
            entity.Property(s => s.MadThresholdPct).HasColumnName("mad_threshold_pct").HasPrecision(3, 2).HasDefaultValue(0.50m);
        });

        // 5. Field Configuration (Spatial Polygon + GiST Index + ST_IsValid Check)
        modelBuilder.Entity<Field>(entity =>
        {
            entity.ToTable("fields", t =>
            {
                t.HasCheckConstraint("chk_fields_boundary_valid", "ST_IsValid(boundary_geom)");
            });

            // TODO (Finding 8): When field update endpoints (PUT/PATCH /api/v1/fields/{id}) are introduced,
            // attach a BEFORE UPDATE OF boundary_geom ON fields trigger that validates spatial containment:
            // reject boundary modifications if any existing child parcel is not completely covered (ST_Covers(NEW.boundary_geom, p.boundary_geom)).

            entity.HasKey(f => f.Id);
            entity.Property(f => f.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(f => f.OwnerId).HasColumnName("owner_id").IsRequired();
            entity.Property(f => f.Name).HasColumnName("name").HasMaxLength(120).IsRequired();
            entity.Property(f => f.BoundaryGeom).HasColumnName("boundary_geom").HasColumnType("geometry(Polygon, 4326)").IsRequired();
            entity.Property(f => f.TotalAreaHectares).HasColumnName("total_area_hectares").HasPrecision(8, 2).HasDefaultValue(0.00m);
            entity.Property(f => f.LocationName).HasColumnName("location_name").HasMaxLength(150);
            entity.Property(f => f.MadeAt).HasColumnName("made_at").HasDefaultValueSql("now()");
            entity.Property(f => f.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");

            // GiST Spatial Index
            entity.HasIndex(f => f.BoundaryGeom).HasMethod("gist").HasDatabaseName("idx_fields_boundary");

            // Foreign Key: User -> Fields (CASCADE)
            entity.HasOne(f => f.Owner)
                  .WithMany(u => u.Fields)
                  .HasForeignKey(f => f.OwnerId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 6. Parcel Configuration (Spatial Polygon + GiST Index + Area Trigger + ST_IsValid Check)
        modelBuilder.Entity<Parcel>(entity =>
        {
            entity.ToTable("parcels", t =>
            {
                t.HasCheckConstraint("chk_parcels_boundary_valid", "ST_IsValid(boundary_geom)");
            });

            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(p => p.FieldId).HasColumnName("field_id").IsRequired();
            entity.Property(p => p.CropId).HasColumnName("crop_id").IsRequired();
            entity.Property(p => p.SoilProfileId).HasColumnName("soil_profile_id").HasMaxLength(40).IsRequired();
            entity.Property(p => p.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
            entity.Property(p => p.BoundaryGeom).HasColumnName("boundary_geom").HasColumnType("geometry(Polygon, 4326)").IsRequired();
            entity.Property(p => p.AreaHectares).HasColumnName("area_hectares").HasPrecision(8, 2).HasDefaultValue(0.00m);
            entity.Property(p => p.PlantingDate).HasColumnName("planting_date").IsRequired();
            entity.Property(p => p.KcCurrent).HasColumnName("kc_current").HasPrecision(3, 2).HasDefaultValue(0.40m);
            entity.Property(p => p.IrrigationMethod).HasColumnName("irrigation_method").HasMaxLength(30).HasDefaultValue("DRIP");
            entity.Property(p => p.SystemFlowRateLpm).HasColumnName("system_flow_rate_lpm").HasPrecision(8, 2).HasDefaultValue(100.00m);
            entity.Property(p => p.IrrigationEfficiency).HasColumnName("irrigation_efficiency").HasPrecision(3, 2).HasDefaultValue(0.88m);
            entity.Property(p => p.MadeAt).HasColumnName("made_at").HasDefaultValueSql("now()");
            entity.Property(p => p.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");

            // GiST Spatial Index
            entity.HasIndex(p => p.BoundaryGeom).HasMethod("gist").HasDatabaseName("idx_parcels_boundary");

            // Foreign Key: Field -> Parcels (CASCADE)
            entity.HasOne(p => p.Field)
                  .WithMany(f => f.Parcels)
                  .HasForeignKey(p => p.FieldId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(p => p.Crop)
                  .WithMany(c => c.Parcels)
                  .HasForeignKey(p => p.CropId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(p => p.SoilProfile)
                  .WithMany(s => s.Parcels)
                  .HasForeignKey(p => p.SoilProfileId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // 7. SensorNode Configuration (Spatial Point + GiST Index)
        modelBuilder.Entity<SensorNode>(entity =>
        {
            entity.ToTable("sensor_nodes");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(s => s.ParcelId).HasColumnName("parcel_id").IsRequired();
            entity.Property(s => s.HardwareUid).HasColumnName("hardware_uid").HasMaxLength(64).IsRequired();
            entity.HasIndex(s => s.HardwareUid).IsUnique();
            entity.Property(s => s.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
            entity.Property(s => s.GeomPoint).HasColumnName("geom_point").HasColumnType("geometry(Point, 4326)").IsRequired();
            entity.Property(s => s.IsVirtual).HasColumnName("is_virtual").HasDefaultValue(true);
            entity.Property(s => s.Status).HasColumnName("status").HasMaxLength(20).HasDefaultValue("ACTIVE");
            entity.Property(s => s.BatteryLevelPct).HasColumnName("battery_level_pct").HasPrecision(4, 1);
            entity.Property(s => s.InstalledAt).HasColumnName("installed_at").HasDefaultValueSql("now()");
            entity.Property(s => s.LastTelemetryAt).HasColumnName("last_telemetry_at");

            // GiST Spatial Index
            entity.HasIndex(s => s.GeomPoint).HasMethod("gist").HasDatabaseName("idx_sensor_nodes_point");

            // Foreign Key: Parcel -> SensorNodes (CASCADE)
            entity.HasOne(s => s.Parcel)
                  .WithMany(p => p.SensorNodes)
                  .HasForeignKey(s => s.ParcelId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 8. ModelInference Configuration
        modelBuilder.Entity<ModelInference>(entity =>
        {
            entity.ToTable("model_inferences");
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(m => m.PredictedDiseaseId).HasColumnName("predicted_disease_id").IsRequired();
            entity.Property(m => m.ModelVersion).HasColumnName("model_version").HasMaxLength(50).IsRequired();
            entity.Property(m => m.ConfidenceScore).HasColumnName("confidence_score").HasPrecision(5, 4).IsRequired();
            entity.Property(m => m.ClassProbabilities).HasColumnName("class_probabilities").HasColumnType("jsonb").IsRequired();
            entity.Property(m => m.InferenceTimeMs).HasColumnName("inference_time_ms").IsRequired();
            entity.Property(m => m.MadeAt).HasColumnName("made_at").HasDefaultValueSql("now()");
        });

        // 9. CropScan Configuration (Spatial Point + GiST Index + SET NULL cascade)
        modelBuilder.Entity<CropScan>(entity =>
        {
            entity.ToTable("crop_scans");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(c => c.ParcelId).HasColumnName("parcel_id");
            entity.Property(c => c.InferenceId).HasColumnName("inference_id").IsRequired();
            entity.Property(c => c.UploadedByUserId).HasColumnName("uploaded_by_user_id");
            entity.Property(c => c.ImageUrl).HasColumnName("image_url").IsRequired();
            entity.Property(c => c.GeomPoint).HasColumnName("geom_point").HasColumnType("geometry(Point, 4326)").IsRequired();
            entity.Property(c => c.GpsAccuracyMeters).HasColumnName("gps_accuracy_meters").HasPrecision(5, 2);
            entity.Property(c => c.DetectionSource).HasColumnName("detection_source").HasMaxLength(30).HasDefaultValue("EXIF_GPS");
            entity.Property(c => c.FieldNotes).HasColumnName("field_notes");
            entity.Property(c => c.ScannedAt).HasColumnName("scanned_at").HasDefaultValueSql("now()");

            // GiST Spatial Index
            entity.HasIndex(c => c.GeomPoint).HasMethod("gist").HasDatabaseName("idx_crop_scans_point");

            // Foreign Key: Parcel -> CropScans (SET NULL)
            entity.HasOne(c => c.Parcel)
                  .WithMany(p => p.CropScans)
                  .HasForeignKey(c => c.ParcelId)
                  .OnDelete(DeleteBehavior.SetNull);

            // Foreign Key: ModelInference -> CropScans (CASCADE)
            entity.HasOne(c => c.Inference)
                  .WithMany(m => m.CropScans)
                  .HasForeignKey(c => c.InferenceId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Foreign Key: User -> CropScans (SET NULL)
            entity.HasOne(c => c.UploadedByUser)
                  .WithMany(u => u.UploadedCropScans)
                  .HasForeignKey(c => c.UploadedByUserId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        // 9b. DiseaseAdvisory Cache Configuration
        modelBuilder.Entity<DiseaseAdvisory>(entity =>
        {
            entity.ToTable("disease_advisories");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(d => d.ClassKey).HasColumnName("class_key").HasMaxLength(120).IsRequired();
            entity.HasIndex(d => d.ClassKey).IsUnique().HasDatabaseName("ix_disease_advisories_class_key");
            entity.Property(d => d.Crop).HasColumnName("crop").HasMaxLength(80).IsRequired();
            entity.Property(d => d.Condition).HasColumnName("condition").HasMaxLength(120).IsRequired();
            entity.Property(d => d.ScientificName).HasColumnName("scientific_name").HasMaxLength(120);
            entity.Property(d => d.Severity).HasColumnName("severity").HasMaxLength(40).IsRequired();
            entity.Property(d => d.ImmediateAction).HasColumnName("immediate_action").IsRequired();
            entity.Property(d => d.RecommendedTreatmentsJson)
                  .HasColumnName("recommended_treatments")
                  .HasColumnType("jsonb")
                  .IsRequired();
            entity.Property(d => d.MicroclimateRisk).HasColumnName("microclimate_risk").IsRequired();
            entity.Property(d => d.LlmModel).HasColumnName("llm_model").HasMaxLength(80).IsRequired();
            entity.Property(d => d.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            entity.Property(d => d.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
        });

        // 10. WeatherCache Configuration (Module 6: Open-Meteo Weather Cache & FAO-56 Engine)
        modelBuilder.Entity<WeatherCache>(entity =>
        {
            entity.ToTable("weather_cache");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(w => w.ParcelId).HasColumnName("parcel_id").IsRequired();
            entity.Property(w => w.ForecastDate).HasColumnName("forecast_date").IsRequired();
            entity.Property(w => w.IsForecast).HasColumnName("is_forecast").HasDefaultValue(false);
            entity.Property(w => w.Et0Mm).HasColumnName("et0_mm").HasPrecision(5, 2).IsRequired();
            entity.Property(w => w.PrecipitationMm).HasColumnName("precipitation_mm").HasPrecision(5, 2).IsRequired();
            entity.Property(w => w.EffectivePrecipitationMm).HasColumnName("effective_precipitation_mm").HasPrecision(5, 2).IsRequired();
            entity.Property(w => w.TempMinC).HasColumnName("temp_min_c").HasPrecision(4, 1).IsRequired();
            entity.Property(w => w.TempMaxC).HasColumnName("temp_max_c").HasPrecision(4, 1).IsRequired();
            entity.Property(w => w.RelativeHumidityAvgPct).HasColumnName("relative_humidity_avg_pct").HasPrecision(4, 1);
            entity.Property(w => w.SolarRadiationMj).HasColumnName("solar_radiation_mj").HasPrecision(6, 2);
            entity.Property(w => w.WindSpeedMs).HasColumnName("wind_speed_ms").HasPrecision(4, 1);
            entity.Property(w => w.IngestedAt).HasColumnName("ingested_at").HasDefaultValueSql("now()");

            // Composite Unique Constraint: uq_weather_parcel_date
            entity.HasIndex(w => new { w.ParcelId, w.ForecastDate })
                  .IsUnique()
                  .HasDatabaseName("uq_weather_parcel_date");

            // Spatial lookup index
            entity.HasIndex(w => w.ParcelId)
                  .HasDatabaseName("idx_weather_cache_parcel_id");

            // Foreign Key: Parcel -> WeatherCaches (CASCADE)
            entity.HasOne(w => w.Parcel)
                  .WithMany(p => p.WeatherCaches)
                  .HasForeignKey(w => w.ParcelId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 11. IrrigationEvent Configuration (Module 6 / BACK-303: Actuation Events)
        modelBuilder.Entity<IrrigationEvent>(entity =>
        {
            entity.ToTable("irrigation_events");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(e => e.ParcelId).HasColumnName("parcel_id").IsRequired();
            entity.Property(e => e.TriggerType).HasColumnName("trigger_type").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
            entity.Property(e => e.DeficitDepthMm).HasColumnName("deficit_depth_mm").HasPrecision(5, 2).IsRequired();
            entity.Property(e => e.ScheduledStart).HasColumnName("scheduled_start").IsRequired();
            entity.Property(e => e.ActualStart).HasColumnName("actual_start");
            entity.Property(e => e.CompletedAt).HasColumnName("completed_at");
            entity.Property(e => e.DurationMinutes).HasColumnName("duration_minutes").IsRequired();
            entity.Property(e => e.WaterVolumeLiters).HasColumnName("water_volume_liters").HasPrecision(10, 2).IsRequired();
            entity.Property(e => e.FlowRateLpm).HasColumnName("flow_rate_lpm").HasPrecision(8, 2).IsRequired();
            entity.Property(e => e.Reason).HasColumnName("reason").HasMaxLength(150);
            entity.Property(e => e.TriggeredByUserId).HasColumnName("triggered_by_user_id");
            entity.Property(e => e.MadeAt).HasColumnName("made_at").HasDefaultValueSql("now()");

            entity.HasIndex(e => e.ParcelId)
                  .HasDatabaseName("idx_irrigation_events_parcel_id");

            // Partial unique index guaranteeing at most one IN_PROGRESS valve actuation per parcel (BACK-306)
            entity.HasIndex(e => e.ParcelId)
                  .IsUnique()
                  .HasFilter("status = 'IN_PROGRESS'")
                  .HasDatabaseName("uq_irrigation_events_one_active_per_parcel");

            entity.HasOne(e => e.Parcel)
                  .WithMany(p => p.IrrigationEvents)
                  .HasForeignKey(e => e.ParcelId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.TriggeredByUser)
                  .WithMany(u => u.TriggeredIrrigationEvents)
                  .HasForeignKey(e => e.TriggeredByUserId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        // 12. SensorTelemetry Configuration (Module 5: IoT Time-Series Readings)
        modelBuilder.Entity<SensorTelemetry>(entity =>
        {
            entity.ToTable("sensor_telemetry");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(t => t.ParcelId).HasColumnName("parcel_id").IsRequired();
            entity.Property(t => t.NodeId).HasColumnName("node_id").IsRequired();
            entity.Property(t => t.Timestamp).HasColumnName("timestamp").IsRequired();
            entity.Property(t => t.SoilMoisturePct).HasColumnName("soil_moisture_pct").HasPrecision(5, 2).IsRequired();
            entity.Property(t => t.SoilTempC).HasColumnName("soil_temp_c").HasPrecision(4, 2).IsRequired();
            entity.Property(t => t.AmbientHumidityPct).HasColumnName("ambient_humidity_pct").HasPrecision(4, 1);
            entity.Property(t => t.BatteryVoltage).HasColumnName("battery_voltage").HasPrecision(3, 2).IsRequired();

            entity.HasIndex(t => new { t.ParcelId, t.Timestamp })
                  .IsDescending(false, true)
                  .HasDatabaseName("idx_sensor_telemetry_parcel_time");

            entity.HasOne(t => t.Parcel)
                  .WithMany(p => p.SensorTelemetries)
                  .HasForeignKey(t => t.ParcelId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(t => t.Node)
                  .WithMany(n => n.TelemetryReadings)
                  .HasForeignKey(t => t.NodeId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 13. Keyless Entity Types for Spatial Functions & Stored Procedures (BACK-203)
        modelBuilder.Entity<ParcelCoordinateLookupResult>(entity =>
        {
            entity.HasNoKey();
            entity.ToView(null);
            entity.Property(e => e.ParcelId).HasColumnName("parcel_id");
            entity.Property(e => e.ParcelName).HasColumnName("parcel_name");
            entity.Property(e => e.FieldId).HasColumnName("field_id");
            entity.Property(e => e.FieldName).HasColumnName("field_name");
            entity.Property(e => e.CropId).HasColumnName("crop_id");
            entity.Property(e => e.CropName).HasColumnName("crop_name");
            entity.Property(e => e.SoilProfileId).HasColumnName("soil_profile_id");
            entity.Property(e => e.SoilProfileName).HasColumnName("soil_profile_name");
            entity.Property(e => e.PlantingDate).HasColumnName("planting_date");
            entity.Property(e => e.AreaHectares).HasColumnName("area_hectares").HasPrecision(8, 2);
            entity.Property(e => e.KcCurrent).HasColumnName("kc_current").HasPrecision(3, 2);
        });

        modelBuilder.Entity<ParcelOverlapResult>(entity =>
        {
            entity.HasNoKey();
            entity.ToView(null);
            entity.Property(e => e.ConflictingParcelId).HasColumnName("conflicting_parcel_id");
            entity.Property(e => e.ConflictingParcelName).HasColumnName("conflicting_parcel_name");
            entity.Property(e => e.OverlapAreaSqm).HasColumnName("overlap_area_sqm").HasPrecision(10, 2);
        });
    }

    /// <summary>
    /// Executes the optimized PostGIS Point-in-Polygon stored procedure (BACK-203).
    /// Target latency: &lt; 10 ms across 1,000+ parcels using GiST index.
    /// </summary>
    public async Task<ParcelCoordinateLookupResult?> LocateParcelByCoordinateAsync(
        double longitude,
        double latitude,
        CancellationToken cancellationToken = default)
    {
        return await ParcelCoordinateLookups
            .FromSqlInterpolated($"SELECT * FROM fn_locate_parcel_by_coordinate({longitude}, {latitude})")
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Executes the candidate parcel boundary collision detection procedure (BACK-203).
    /// </summary>
    public async Task<List<ParcelOverlapResult>> CheckParcelOverlapAsync(
        Guid fieldId,
        Geometry candidateGeom,
        Guid? excludeParcelId = null,
        CancellationToken cancellationToken = default)
    {
        return await ParcelOverlapResults
            .FromSqlInterpolated($"SELECT * FROM fn_check_parcel_overlap({fieldId}, {candidateGeom}, {excludeParcelId})")
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }
}