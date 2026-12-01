using System.Text.RegularExpressions;
using SwitchUpdater.Models;
using SwitchUpdater.Models.NetLoom;

namespace SwitchUpdater.Services;

/// <summary>
/// Turns the output of a switch type's table commands into net-loom's records (LLDP neighbors, ARP entries,
/// MAC table entries), using the type's regexes. Normalization follows net-loom's switch modules:
/// MAC addresses lower-case and colon-separated, MAC entry status "learned"/"static", learned MACs also as
/// connection observations (DetectionType Mac) for ports with a known ifIndex.
/// </summary>
public static partial class TableParser
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.Multiline, RegexTimeout);

    private static string? Group(Match m, string name) =>
        m.Groups[name] is { Success: true } g && g.Value.Trim() is { Length: > 0 } v ? v : null;

    /// <summary>Ports to ifIndex. Without an "index" group, ports are numbered in order of appearance (FortiSwitch's port summary).</summary>
    public static Dictionary<string, int> ParseIfIndexes(string output, string pattern)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (Match m in Rx(pattern).Matches(output))
        {
            if (Group(m, "port") is not { } port) continue;
            n++;
            var idx = Group(m, "index") is { } i && int.TryParse(i, out var v) ? v : n;
            map.TryAdd(NormalizePort(port), idx);
        }
        return map;
    }

    public static List<NetSeenConnection> ParseLldp(string output, string pattern, string separator,
        IReadOnlyDictionary<string, int> ifIndexes, DateTimeOffset observedUtc)
    {
        var rx = Rx(pattern);
        var matches = string.IsNullOrWhiteSpace(separator)
            ? rx.Matches(output).Cast<Match>()
            : Regex.Split(output, separator, RegexOptions.Multiline, RegexTimeout).Select(b => rx.Match(b)).Where(m => m.Success);
        var list = new List<NetSeenConnection>();
        foreach (var m in matches)
        {
            if (Group(m, "port") is not { } port) continue;
            var local = NormalizePort(port);
            var chassis = Group(m, "chassis");
            var sysName = Group(m, "sysname");
            if (chassis is null && sysName is null) continue; // nothing identifies the neighbor (as net-loom)
            list.Add(new NetSeenConnection(ConnectionDetectionType.Lldp, IfIndex(local, ifIndexes) ?? 0, observedUtc,
                RemoteChassisId: chassis, RemoteSystemName: sysName, RemotePortId: Group(m, "portid"), RemoteMgmtIp: Group(m, "mgmtip"))
            {
                LocalPortName = local,
                RemotePortDescription = Group(m, "portdesc"),
            });
        }
        return list;
    }

    public static List<NetSeenArp> ParseArp(string output, string pattern, IReadOnlyDictionary<string, int> ifIndexes, DateTimeOffset observedUtc)
    {
        var list = new List<NetSeenArp>();
        foreach (Match m in Rx(pattern).Matches(output))
        {
            if (Group(m, "ip") is not { } ip || NormalizeMac(Group(m, "mac")) is not { } mac) continue;
            var port = Group(m, "port") is { } p ? NormalizePort(p) : null;
            list.Add(new NetSeenArp(ip, mac, port is null ? null : IfIndex(port, ifIndexes), observedUtc)
            {
                PortName = port,
                VlanId = Group(m, "vlan") is { } v && int.TryParse(v, out var vid) ? vid : null,
            });
        }
        return list;
    }

    public static List<MacTableEntry> ParseMacTable(string output, string pattern, IReadOnlyDictionary<string, int> ifIndexes)
    {
        var list = new List<MacTableEntry>();
        foreach (Match m in Rx(pattern).Matches(output))
        {
            if (NormalizeMac(Group(m, "mac")) is not { } mac) continue;
            var port = Group(m, "port") is { } p ? NormalizePort(p) : "";
            list.Add(new MacTableEntry(mac, Group(m, "vlan") is { } v && int.TryParse(v, out var vid) ? vid : 0, port,
                Group(m, "flags") ?? "", port.Length > 0 ? IfIndex(port, ifIndexes) : null));
        }
        return list;
    }

    /// <summary>Learned MACs as connection observations, as net-loom's modules do (only ports with an ifIndex).</summary>
    public static IEnumerable<NetSeenConnection> MacConnections(IEnumerable<MacTableEntry> entries, DateTimeOffset observedUtc) =>
        entries.Where(e => e.LocalIfIndex.HasValue)
            .Select(e => new NetSeenConnection(ConnectionDetectionType.Mac, e.LocalIfIndex!.Value, observedUtc,
                RemoteMacAddress: e.Mac, VlanId: e.VlanId, EntryStatus: NormalizeMacEntryStatus(e.Flags))
            { LocalPortName = e.PortName });

    /// <summary>net-loom's NormalizeMacEntryStatus: "learned" (dynamic) or "static", else the flags lower-cased.</summary>
    public static string NormalizeMacEntryStatus(string flags) =>
        flags.Contains("dynamic", StringComparison.OrdinalIgnoreCase) ? "learned"
        : flags.Contains("static", StringComparison.OrdinalIgnoreCase) ? "static"
        : flags.ToLowerInvariant();

    private static int? IfIndex(string port, IReadOnlyDictionary<string, int> ifIndexes) =>
        ifIndexes.TryGetValue(port, out var i) ? i : null;

    [GeneratedRegex("[^0-9a-fA-F]")]
    private static partial Regex NonHex();

    /// <summary>aa:bb:cc:dd:ee:ff, AA-BB-…, aabb.ccdd.eeff or aabbccddeeff → aa:bb:cc:dd:ee:ff; null if not a MAC.</summary>
    public static string? NormalizeMac(string? text)
    {
        if (text is null) return null;
        var hex = NonHex().Replace(text, "");
        if (hex.Length != 12 || text.Trim().Length > 17) return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))).ToLowerInvariant();
    }

    /// <summary>
    /// Port names as net-loom's Cisco modules key them: full Cisco names shortened (GigabitEthernet1/0/1 → gi1/0/1),
    /// otherwise as the switch printed them.
    /// </summary>
    public static string NormalizePort(string name)
    {
        name = name.Trim();
        foreach (var (full, shortName) in new[] { ("TenGigabitEthernet", "te"), ("GigabitEthernet", "gi"), ("FastEthernet", "fa"), ("Port-channel", "po") })
            if (name.StartsWith(full, StringComparison.OrdinalIgnoreCase) && name.Length > full.Length)
                return shortName + name[full.Length..].ToLowerInvariant();
        return name;
    }
}
