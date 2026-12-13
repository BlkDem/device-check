namespace DeviceCheck.Agent.Core.Sources;

/// <summary>Read-only access to the AMD System Management Network (SMN) register space.</summary>
public interface ISmnReader
{
    uint Read(uint address);
}
