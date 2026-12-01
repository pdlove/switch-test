namespace SwitchUpdater.Models.NetLoom;

// The neighbor/address tables, in the same shapes as net-loom's collection contracts, so what SwitchUpdater
// collects can be handed to net-loom as is. Property names, types and value vocabulary are copied from:
//   NetLoom.Common/ScanContracts.cs                      NetSeenArp, NetSeenConnection, ConnectionDetectionType
//   NetLoom.SwitchModules/Modules/InventoryModuleContracts.cs  MacTableEntry
// Keep them in step with those files. Extra properties (marked) are additions net-loom ignores when reading.

/// <summary>
/// SwitchUpdater has no locations or networks: in net-loom terms every switch is in the Default location and the
/// Default network, 0.0.0.0/0 (net-loom's Location.Name/IsDefault and Network.Name/CidrV4).
/// </summary>
public static class NetLoomDefaults
{
    public const string LocationName = "Default";
    public const string NetworkName = "Default";
    public const string NetworkCidrV4 = "0.0.0.0/0";
}

/// <summary>An ARP (IP-to-MAC) entry. MAC addresses are lower-case, colon-separated.</summary>
public sealed record NetSeenArp(
    string IpAddress,
    string MacAddress,
    int? IfIndex,
    DateTimeOffset ObservedUtc)
{
    /// <summary>Extra: the interface as the switch named it (net-loom only has the ifIndex).</summary>
    public string? PortName { get; init; }
    /// <summary>Extra: the VLAN when the switch reports one.</summary>
    public int? VlanId { get; init; }
}

public enum ConnectionDetectionType { Lldp, Mac, Cdp }

/// <summary>
/// One sighting that can contribute to an interface-to-interface connection: an LLDP neighbor, or a learned
/// MAC-table entry (DetectionType Mac; EntryStatus "learned" or "static"), as net-loom's switch modules report them.
/// </summary>
public sealed record NetSeenConnection(
    ConnectionDetectionType DetectionType,
    int LocalIfIndex,
    DateTimeOffset ObservedUtc,
    string? RemoteChassisId = null,
    string? RemoteSystemName = null,
    string? RemotePortId = null,
    string? RemoteMgmtIp = null,
    string? RemoteMacAddress = null,
    int? VlanId = null,
    string? EntryStatus = null)
{
    /// <summary>Extra: the local port as the switch named it (LocalIfIndex is 0 when its ifIndex is unknown).</summary>
    public string? LocalPortName { get; init; }
    /// <summary>Extra: the neighbor's port description (net-loom's RemotePortDescription column).</summary>
    public string? RemotePortDescription { get; init; }
}

/// <summary>A MAC forwarding-table entry. Flags is the switch's own type/flags text (e.g. "dynamic").</summary>
public sealed record MacTableEntry(
    string Mac,
    int VlanId,
    string PortName,
    string Flags,
    int? LocalIfIndex = null);
