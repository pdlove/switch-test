using System.Net;
using System.Net.Sockets;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Parses lines of: host[:port], type, [name], [firmware], [subnet]
/// Separators: comma, semicolon or tab. Blank lines and lines starting with '#' are ignored.
/// </summary>
public static class SwitchListParser
{
    public static (List<SwitchEntry> Entries, List<string> Errors) Parse(string text, int defaultPrefixLength, AppSettings settings)
    {
        var entries = new List<SwitchEntry>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Replace("\r", "").Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var parts = line.Split([',', ';', '\t'], StringSplitOptions.TrimEntries);
            string Col(int n) => parts.Length > n ? parts[n] : "";

            if (parts.Length < 2 || Col(0).Length == 0)
            {
                errors.Add($"Line {i + 1}: expected at least 'host, type'");
                continue;
            }

            if (!TryParseType(Col(1), out var type))
            {
                errors.Add($"Line {i + 1}: unknown type '{Col(1)}' (use fortiswitch or cbs)");
                continue;
            }

            var (host, port) = SplitHostPort(Col(0), settings.Profile(type).Port);
            if (!seen.Add($"{host}:{port}"))
            {
                errors.Add($"Line {i + 1}: {host} is listed more than once");
                continue;
            }

            string subnet = Col(4).Length > 0 ? Col(4) : SubnetOf(host, defaultPrefixLength);

            entries.Add(new SwitchEntry
            {
                Id = entries.Count + 1,
                Host = host,
                Port = port,
                Type = type,
                Name = Col(2).Length > 0 ? Col(2) : host,
                NameFromList = Col(2).Length > 0,
                Firmware = Col(3).Length > 0 ? Col(3) : null,
                Subnet = subnet,
            });
        }
        return (entries, errors);
    }

    public static bool TryParseType(string s, out SwitchType type)
    {
        switch (s.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", ""))
        {
            case "fortiswitch": case "forti": case "fsw": case "fortinet":
                type = SwitchType.FortiSwitch; return true;
            case "cbs": case "cisco": case "ciscocbs": case "cbs250": case "cbs350":
                type = SwitchType.CiscoCbs; return true;
            default:
                type = default; return false;
        }
    }

    private static (string Host, int Port) SplitHostPort(string s, int defaultPort)
    {
        // Only treat ':' as a port separator when there is exactly one (not IPv6).
        int idx = s.LastIndexOf(':');
        if (idx > 0 && s.IndexOf(':') == idx && int.TryParse(s[(idx + 1)..], out var p) && p is > 0 and < 65536)
            return (s[..idx], p);
        return (s, defaultPort);
    }

    /// <summary>Network address in CIDR form for IPv4 hosts (DNS names are resolved); otherwise the host itself.</summary>
    public static string SubnetOf(string host, int prefixLength)
    {
        IPAddress? ip = null;
        if (!IPAddress.TryParse(host, out ip))
        {
            try
            {
                ip = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch
            {
                ip = null;
            }
        }
        if (ip is null || ip.AddressFamily != AddressFamily.InterNetwork) return host;

        prefixLength = Math.Clamp(prefixLength, 0, 32);
        uint addr = (uint)IPAddress.NetworkToHostOrder(BitConverter.ToInt32(ip.GetAddressBytes(), 0));
        uint mask = prefixLength == 0 ? 0 : uint.MaxValue << (32 - prefixLength);
        var net = new IPAddress(BitConverter.GetBytes(IPAddress.HostToNetworkOrder((int)(addr & mask))));
        return $"{net}/{prefixLength}";
    }
}
