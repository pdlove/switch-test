using System.Net;
using System.Net.Sockets;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Parses lines of: host[:port], [type], [name], [firmware], [subnet], [template]
/// The type is a type's key, name or alias; empty or "auto" means detect it on connection.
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

            if (Col(0).Length == 0)
            {
                errors.Add($"Line {i + 1}: expected 'host, type, ...'");
                continue;
            }

            // Empty type or "auto": detected on connection by trying each type's identify command.
            TypeProfile? type = null;
            var typeText = Col(1);
            if (typeText.Length > 0 && !TypeProfile.NormalizeName(typeText).Equals(TypeProfile.AutoKey))
            {
                type = settings.FindType(typeText);
                if (type is null)
                {
                    errors.Add($"Line {i + 1}: unknown type '{typeText}' (use {string.Join(", ", settings.Types.Select(t => t.Key).Append(TypeProfile.AutoKey))})");
                    continue;
                }
            }

            var (host, port, portFromList) = SplitHostPort(Col(0), type?.Port ?? 22);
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
                PortFromList = portFromList,
                ListedType = type?.Key ?? "",
                Type = type?.Key ?? "",
                Name = Col(2).Length > 0 ? Col(2) : host,
                NameFromList = Col(2).Length > 0,
                Firmware = Col(3).Length > 0 ? Col(3) : null,
                Subnet = subnet,
                Template = Col(5),
            });
        }
        return (entries, errors);
    }

    public static (string Host, int Port, bool FromList) SplitHostPort(string s, int defaultPort)
    {
        // Only treat ':' as a port separator when there is exactly one (not IPv6).
        int idx = s.LastIndexOf(':');
        if (idx > 0 && s.IndexOf(':') == idx && int.TryParse(s[(idx + 1)..], out var p) && p is > 0 and < 65536)
            return (s[..idx], p, true);
        return (s, defaultPort, false);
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
