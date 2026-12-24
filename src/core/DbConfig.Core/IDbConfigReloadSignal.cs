namespace DbConfig.Core;

/// <summary>
/// Allows the HTTP reload endpoint to trigger an immediate configuration reload
/// without waiting for the next polling interval.
/// </summary>
public interface IDbConfigReloadSignal
{
    /// <summary>
    /// Schedule an immediate reload of the configuration provider, whether or not any entry is newer,
    /// so a delete is picked up too. Idempotent.
    /// </summary>
    /// <remarks>
    /// Do not call this from a change callback such as <c>IOptionsMonitor.OnChange</c>: every requested
    /// reload runs those callbacks again.
    /// </remarks>
    void Trigger();
}
