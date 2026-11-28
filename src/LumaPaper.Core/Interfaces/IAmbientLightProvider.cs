namespace LumaPaper.Core.Interfaces;

public class AmbientLightReading : EventArgs
{
    public float Lux { get; }
    public DateTime Timestamp { get; }

    public AmbientLightReading(float lux)
    {
        Lux = lux;
        Timestamp = DateTime.UtcNow;
    }
}

public interface IAmbientLightProvider
{
    event EventHandler<AmbientLightReading>? LightChanged;

    bool IsSupported { get; }
    bool IsEnabled { get; }

    Task<bool> InitializeAsync();
    void Stop();
}

public sealed class SensorFreeAmbientLightProvider : IAmbientLightProvider
{
    public event EventHandler<AmbientLightReading>? LightChanged
    {
        add { }
        remove { }
    }

    public bool IsSupported => false;
    public bool IsEnabled => false;

    public Task<bool> InitializeAsync() => Task.FromResult(false);

    public void Stop()
    {
    }
}
