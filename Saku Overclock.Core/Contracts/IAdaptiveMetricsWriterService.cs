namespace Saku_Overclock.Core.Contracts;

/// <summary>
///     Publishes adaptive features state into shared memory for UI and overlays
/// </summary>
public interface IAdaptiveMetricsWriterService
{
    /// <summary>
    ///     Write a snapshot of adaptive features. Call on the sensors thread right after the adaptive tick
    /// </summary>
    void Update();
}
