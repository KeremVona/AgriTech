using System.Collections.Concurrent;
using AgriTech.Api.Configuration;
using AgriTech.Api.Data;
using AgriTech.Api.Messaging;
using AgriTech.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using Npgsql;

namespace AgriTech.Api.Services;

/// <summary>
/// High-throughput, low-latency EF Core batch writer for sensor_telemetry (BACK-306).
/// Uses a bounded in-memory (ParcelId, HardwareUid) -> SensorNodeId cache so steady-state batches
/// execute ZERO pre-insert SELECT queries and commit in a single PostgreSQL round-trip (&lt; 50 ms SLA).
/// </summary>
public sealed class EfCoreTelemetryBatchWriter : ITelemetryBatchWriter
{
    private const string PostgresUniqueViolationSqlState = "23505";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TelemetryIngestionOptions _options;
    private readonly ILogger<EfCoreTelemetryBatchWriter> _logger;
    private readonly ConcurrentDictionary<(Guid ParcelId, string HardwareUid), Guid> _nodeIdCache = new();

    public EfCoreTelemetryBatchWriter(
        IServiceScopeFactory scopeFactory,
        IOptions<TelemetryIngestionOptions> options,
        ILogger<EfCoreTelemetryBatchWriter> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<TelemetryBatchWriteResult> PersistBatchAsync(
        IReadOnlyList<TelemetryMessageEnvelope> batch,
        CancellationToken cancellationToken = default)
    {
        if (batch is null || batch.Count == 0)
        {
            return new TelemetryBatchWriteResult(0, 0, Array.Empty<PersistedParcelTelemetrySample>());
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AgriTechDbContext>();

        // 1. Resolve all (ParcelId, HardwareUid) -> SensorNode.Id pairs (cache-first, zero DB queries on hot path)
        var missingPairs = new HashSet<(Guid ParcelId, string HardwareUid)>();
        foreach (var envelope in batch)
        {
            var key = (envelope.ParcelId, NormalizeHardwareUid(envelope.Payload.NodeId));
            if (!_nodeIdCache.ContainsKey(key))
            {
                missingPairs.Add(key);
            }
        }

        if (missingPairs.Count > 0)
        {
            await ResolveAndProvisionMissingNodesAsync(db, missingPairs, cancellationToken);
        }

        // 2. Build SensorTelemetry entities and track latest node heartbeat + per-parcel moisture sample
        var telemetryEntities = new List<SensorTelemetry>(batch.Count);
        var nodeHeartbeats = new Dictionary<Guid, (DateTime LastTelemetryUtc, decimal BatteryPct)>();
        var latestPerParcel = new Dictionary<Guid, PersistedParcelTelemetrySample>();
        int droppedCount = 0;

        foreach (var envelope in batch)
        {
            var normalizedUid = NormalizeHardwareUid(envelope.Payload.NodeId);
            if (!_nodeIdCache.TryGetValue((envelope.ParcelId, normalizedUid), out var nodeId))
            {
                droppedCount++;
                continue;
            }

            var timestampUtc = envelope.Payload.Timestamp.UtcDateTime;
            var moisturePct = ClampDecimal(envelope.Payload.SoilMoisturePct, 0m, 100m, 2);
            var soilTempC = ClampDecimal(envelope.Payload.SoilTemperatureC, -99.99m, 99.99m, 2);
            decimal? humidityPct = envelope.Payload.AmbientHumidityPct.HasValue
                ? ClampDecimal(envelope.Payload.AmbientHumidityPct.Value, 0m, 100m, 1)
                : null;
            var batteryV = ClampDecimal(envelope.Payload.BatteryVoltage, 0m, 9.99m, 2);

            telemetryEntities.Add(new SensorTelemetry
            {
                ParcelId = envelope.ParcelId,
                NodeId = nodeId,
                Timestamp = timestampUtc,
                SoilMoisturePct = moisturePct,
                SoilTempC = soilTempC,
                AmbientHumidityPct = humidityPct,
                BatteryVoltage = batteryV
            });

            var batteryPct = ConvertBatteryVoltageToPercent(batteryV);
            if (!nodeHeartbeats.TryGetValue(nodeId, out var existingHb) || timestampUtc >= existingHb.LastTelemetryUtc)
            {
                nodeHeartbeats[nodeId] = (timestampUtc, batteryPct);
            }

            if (!latestPerParcel.TryGetValue(envelope.ParcelId, out var existingSample) || timestampUtc >= existingSample.TimestampUtc)
            {
                latestPerParcel[envelope.ParcelId] = new PersistedParcelTelemetrySample(
                    envelope.ParcelId,
                    moisturePct,
                    timestampUtc);
            }
        }

        if (telemetryEntities.Count == 0)
        {
            return new TelemetryBatchWriteResult(0, droppedCount, Array.Empty<PersistedParcelTelemetrySample>());
        }

        // 3. Stage batch INSERTs and lightweight SensorNode heartbeat UPDATEs into one PostgreSQL round-trip
        db.SensorTelemetries.AddRange(telemetryEntities);

        foreach (var (nodeId, hb) in nodeHeartbeats)
        {
            var tracked = db.ChangeTracker.Entries<SensorNode>().FirstOrDefault(e => e.Entity.Id == nodeId);
            if (tracked is not null)
            {
                tracked.Entity.LastTelemetryAt = hb.LastTelemetryUtc;
                tracked.Entity.BatteryLevelPct = hb.BatteryPct;
            }
            else
            {
                var stub = new SensorNode
                {
                    Id = nodeId,
                    LastTelemetryAt = hb.LastTelemetryUtc,
                    BatteryLevelPct = hb.BatteryPct
                };
                var entry = db.SensorNodes.Attach(stub);
                entry.Property(n => n.LastTelemetryAt).IsModified = true;
                entry.Property(n => n.BatteryLevelPct).IsModified = true;
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            foreach (var envelope in batch)
            {
                _nodeIdCache.TryRemove((envelope.ParcelId, NormalizeHardwareUid(envelope.Payload.NodeId)), out _);
            }

            _logger.LogWarning(ex, "Batch insert of {Count} telemetry rows failed; evicted affected node cache entries.", telemetryEntities.Count);
            throw;
        }

        return new TelemetryBatchWriteResult(
            PersistedCount: telemetryEntities.Count,
            DroppedCount: droppedCount,
            LatestPerParcel: latestPerParcel.Values.ToArray());
    }

    private async Task ResolveAndProvisionMissingNodesAsync(
        AgriTechDbContext db,
        HashSet<(Guid ParcelId, string HardwareUid)> missingPairs,
        CancellationToken cancellationToken)
    {
        if (_nodeIdCache.Count >= Math.Max(64, _options.MaxNodeCacheEntries))
        {
            _nodeIdCache.Clear();
        }

        var uids = missingPairs.Select(p => p.HardwareUid).Distinct(StringComparer.Ordinal).ToList();
        var existingNodes = await db.SensorNodes
            .AsNoTracking()
            .Where(n => uids.Contains(n.HardwareUid))
            .Select(n => new { n.Id, n.ParcelId, n.HardwareUid })
            .ToListAsync(cancellationToken);

        var existingByUid = existingNodes.ToDictionary(n => n.HardwareUid, StringComparer.Ordinal);
        var toProvisionByUid = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var conflictingUids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pair in missingPairs)
        {
            if (existingByUid.TryGetValue(pair.HardwareUid, out var node))
            {
                if (node.ParcelId == pair.ParcelId)
                {
                    _nodeIdCache[pair] = node.Id;
                }
                else
                {
                    _logger.LogWarning(
                        "Rejecting telemetry for hardware UID '{HardwareUid}': registered to parcel {RegisteredParcelId}, received on parcel {ReceivedParcelId}.",
                        pair.HardwareUid, node.ParcelId, pair.ParcelId);
                }
            }
            else if (conflictingUids.Contains(pair.HardwareUid))
            {
                continue;
            }
            else if (toProvisionByUid.TryGetValue(pair.HardwareUid, out var existingTargetParcel) && existingTargetParcel != pair.ParcelId)
            {
                // Same unprovisioned HardwareUid arrived for two different parcels in one batch -> reject spoofed conflict
                toProvisionByUid.Remove(pair.HardwareUid);
                conflictingUids.Add(pair.HardwareUid);
                _logger.LogWarning(
                    "Rejecting conflicting unprovisioned hardware UID '{HardwareUid}' targeting multiple parcels ({ParcelA} vs {ParcelB}) in the same batch.",
                    pair.HardwareUid, existingTargetParcel, pair.ParcelId);
            }
            else
            {
                toProvisionByUid[pair.HardwareUid] = pair.ParcelId;
            }
        }

        if (toProvisionByUid.Count == 0)
        {
            return;
        }

        var targetParcelIds = toProvisionByUid.Values.Distinct().ToList();
        var parcelCentroids = await db.Parcels
            .AsNoTracking()
            .Where(p => targetParcelIds.Contains(p.Id))
            .Select(p => new { p.Id, Centroid = p.BoundaryGeom.Centroid })
            .ToListAsync(cancellationToken);

        var centroidByParcel = parcelCentroids.ToDictionary(p => p.Id, p =>
        {
            p.Centroid.SRID = 4326;
            return p.Centroid;
        });

        var newNodes = new List<SensorNode>(toProvisionByUid.Count);
        foreach (var (hardwareUid, parcelId) in toProvisionByUid)
        {
            if (!centroidByParcel.TryGetValue(parcelId, out var centroid))
            {
                _logger.LogWarning(
                    "Dropping telemetry for unknown parcel {ParcelId} (node '{HardwareUid}').",
                    parcelId, hardwareUid);
                continue;
            }

            newNodes.Add(new SensorNode
            {
                Id = Guid.NewGuid(),
                ParcelId = parcelId,
                HardwareUid = hardwareUid,
                Name = $"Virtual Probe ({hardwareUid})",
                GeomPoint = (Point)centroid.Copy(),
                IsVirtual = true,
                Status = "ACTIVE",
                InstalledAt = DateTime.UtcNow
            });
        }

        if (newNodes.Count == 0)
        {
            return;
        }

        db.SensorNodes.AddRange(newNodes);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            foreach (var created in newNodes)
            {
                _nodeIdCache[(created.ParcelId, created.HardwareUid)] = created.Id;
            }
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == PostgresUniqueViolationSqlState)
        {
            // Concurrent 23505 race rolled back the entire batch insert:
            // 1) Detach all failed Added nodes
            foreach (var entry in db.ChangeTracker.Entries<SensorNode>().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }

            // 2) Re-query nodes that were created by the concurrent writer
            var retryUids = newNodes.Select(n => n.HardwareUid).ToList();
            var concurrentNodes = await db.SensorNodes
                .AsNoTracking()
                .Where(n => retryUids.Contains(n.HardwareUid))
                .Select(n => new { n.Id, n.ParcelId, n.HardwareUid })
                .ToListAsync(cancellationToken);

            var resolvedUids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in concurrentNodes)
            {
                resolvedUids.Add(n.HardwareUid);
                if (toProvisionByUid.TryGetValue(n.HardwareUid, out var expectedParcel) && n.ParcelId == expectedParcel)
                {
                    _nodeIdCache[(n.ParcelId, n.HardwareUid)] = n.Id;
                }
            }

            // 3) Re-insert the OTHER valid nodes in this batch that were rolled back alongside the conflicting node
            var remainingNodes = newNodes.Where(n => !resolvedUids.Contains(n.HardwareUid)).ToList();
            foreach (var remaining in remainingNodes)
            {
                db.SensorNodes.Add(remaining);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    _nodeIdCache[(remaining.ParcelId, remaining.HardwareUid)] = remaining.Id;
                }
                catch (DbUpdateException innerEx) when (innerEx.InnerException is PostgresException innerPg && innerPg.SqlState == PostgresUniqueViolationSqlState)
                {
                    db.Entry(remaining).State = EntityState.Detached;
                    var existing = await db.SensorNodes
                        .AsNoTracking()
                        .Where(n => n.HardwareUid == remaining.HardwareUid)
                        .Select(n => new { n.Id, n.ParcelId, n.HardwareUid })
                        .FirstOrDefaultAsync(cancellationToken);
                    if (existing is not null && existing.ParcelId == remaining.ParcelId)
                    {
                        _nodeIdCache[(existing.ParcelId, existing.HardwareUid)] = existing.Id;
                    }
                }
            }
        }
    }

    internal static string NormalizeHardwareUid(string rawNodeId)
    {
        var trimmed = rawNodeId.Trim();
        return trimmed.Length <= 64 ? trimmed : trimmed[..64];
    }

    internal static decimal ConvertBatteryVoltageToPercent(decimal voltageV)
    {
        decimal pct = ((voltageV - 3.20m) / 1.00m) * 100m;
        return Math.Round(Math.Clamp(pct, 0m, 100m), 1, MidpointRounding.AwayFromZero);
    }

    private static decimal ClampDecimal(decimal value, decimal min, decimal max, int decimals)
        => Math.Round(Math.Clamp(value, min, max), decimals, MidpointRounding.AwayFromZero);
}
