namespace AgriTech.Api.Messaging;

/// <summary>
/// Shared bounded exponential backoff + jitter calculator for MQTT client reconnect supervision (BACK-304 / BACK-305).
/// </summary>
public static class MqttReconnectBackoff
{
    public static TimeSpan ComputeDelay(
        int attemptNumber,
        int initialDelaySeconds,
        int maxDelaySeconds,
        double? fixedJitterRatio = null)
    {
        int clampedInitial = Math.Max(1, initialDelaySeconds);
        int clampedMax = Math.Max(clampedInitial, maxDelaySeconds);
        int exponent = Math.Clamp(attemptNumber - 1, 0, 10);

        double baseSeconds = Math.Min(clampedMax, clampedInitial * Math.Pow(2, exponent));
        double jitterRatio = fixedJitterRatio ?? Random.Shared.NextDouble();
        double jitteredSeconds = Math.Min(clampedMax, baseSeconds + (baseSeconds * 0.25 * Math.Clamp(jitterRatio, 0.0, 1.0)));

        return TimeSpan.FromSeconds(jitteredSeconds);
    }
}
