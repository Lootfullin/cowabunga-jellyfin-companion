using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.Companion;

public sealed record SmbShareEntry(string Name, string Path);

public sealed record SmbSuggestedMapping(string ServerPrefix, string ClientPrefix, string ShareName);

public static class SmbShareDiscovery
{
    private const uint StypeMask = 0x0FFFFFFFu;
    private const uint StypeDisktree = 0u;
    private const uint StypeSpecial = 0x80000000u;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShareInfo2
    {
        public string? NetName;
        public uint Type;
        public string? Remark;
        public uint Permissions;
        public uint MaxUses;
        public uint CurrentUses;
        public string? Path;
        public string? Password;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(
        string? serverName,
        int level,
        out IntPtr bufPtr,
        int prefMaxLen,
        out int entriesRead,
        out int totalEntries,
        ref int resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    public static IReadOnlyList<SmbShareEntry> DiscoverLocalShares()
    {
        if (OperatingSystem.IsWindows())
        {
            return DiscoverWindowsShares();
        }

        return DiscoverUnixSambaShares();
    }

    internal sealed record NetworkAddressCandidate(
        string InterfaceName,
        string InterfaceDescription,
        IPAddress Address,
        bool HasIpv4Gateway);

    internal static bool IsContainerBridgeInterface(string? name, string? description)
    {
        var cleanName = (name ?? string.Empty).Trim();
        if (cleanName.StartsWith("docker", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("veth", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("br-", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("cni", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("flannel", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("podman", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("virbr", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("kube-", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("cali", StringComparison.OrdinalIgnoreCase)
            || cleanName.Equals("lo", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var cleanDesc = (description ?? string.Empty).Trim();
        return cleanDesc.Contains("Docker", StringComparison.OrdinalIgnoreCase)
            || cleanDesc.Contains("veth", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsRunningInContainer()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (File.Exists("/.dockerenv") || File.Exists("/run/.containerenv"))
            {
                return true;
            }

            if (File.Exists("/proc/1/cgroup"))
            {
                var cgroup = File.ReadAllText("/proc/1/cgroup");
                if (cgroup.Contains("docker", StringComparison.OrdinalIgnoreCase)
                    || cgroup.Contains("containerd", StringComparison.OrdinalIgnoreCase)
                    || cgroup.Contains("kubepods", StringComparison.OrdinalIgnoreCase)
                    || cgroup.Contains("podman", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore container probe errors.
        }

        return false;
    }

    internal static string SelectPreferredLanIpv4(
        IEnumerable<NetworkAddressCandidate> candidates,
        bool inContainer)
    {
        string? bestIp = null;
        var bestScore = int.MinValue;

        foreach (var candidate in candidates)
        {
            var address = candidate.Address;
            if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
            {
                continue;
            }

            if (IsContainerBridgeInterface(candidate.InterfaceName, candidate.InterfaceDescription))
            {
                continue;
            }

            var bytes = address.GetAddressBytes();
            if (bytes.Length != 4 || (bytes[0] == 169 && bytes[1] == 254))
            {
                continue;
            }

            var isRfc1918BridgeRange = bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31;
            if (inContainer && isRfc1918BridgeRange)
            {
                continue;
            }

            var adapterLabel = $"{candidate.InterfaceName} {candidate.InterfaceDescription}";
            var isVirtual = adapterLabel.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
                || adapterLabel.Contains("WSL", StringComparison.OrdinalIgnoreCase)
                || adapterLabel.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                || adapterLabel.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
                || adapterLabel.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                || adapterLabel.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
                || adapterLabel.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase);

            var isPrivate = bytes[0] == 10
                || (bytes[0] == 192 && bytes[1] == 168)
                || isRfc1918BridgeRange;

            var score = (candidate.HasIpv4Gateway ? 100 : 0)
                + (isPrivate ? 50 : 0)
                + (bytes[0] == 192 && bytes[1] == 168 ? 10 : 0)
                - (isVirtual ? 40 : 0);

            if (score > bestScore)
            {
                bestScore = score;
                bestIp = address.ToString();
            }
        }

        return bestIp ?? string.Empty;
    }

    public static string GetPreferredLanHost()
    {
        var inContainer = IsRunningInContainer();
        try
        {
            var candidates = new List<NetworkAddressCandidate>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                var hasIpv4Gateway = props.GatewayAddresses.Any(g =>
                    g?.Address is { AddressFamily: AddressFamily.InterNetwork } addr
                    && !IPAddress.IsLoopback(addr)
                    && !addr.Equals(IPAddress.Any));

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni?.Address is { } address)
                    {
                        candidates.Add(new NetworkAddressCandidate(
                            nic.Name,
                            nic.Description,
                            address,
                            hasIpv4Gateway));
                    }
                }
            }

            var bestIp = SelectPreferredLanIpv4(candidates, inContainer);
            if (!string.IsNullOrWhiteSpace(bestIp))
            {
                return bestIp;
            }
        }
        catch
        {
            // Fall back to host name when not inside a container.
        }

        if (inContainer)
        {
            return string.Empty;
        }

        try
        {
            return Dns.GetHostName();
        }
        catch
        {
            return string.Empty;
        }
    }

    public static IReadOnlyList<SmbSuggestedMapping> MapLibrariesToSmbShares(
        IEnumerable<string?> libraryLocations,
        IReadOnlyList<SmbShareEntry> shares,
        string host)
    {
        var cleanHost = (host ?? string.Empty).Trim();
        if (cleanHost.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
        {
            cleanHost = cleanHost[6..];
        }

        cleanHost = cleanHost.Trim('/');
        if (cleanHost.Length == 0 || shares.Count == 0)
        {
            return [];
        }

        var normalizedShares = new List<(SmbShareEntry Share, string NormPath, bool IsWindows)>();
        foreach (var share in shares)
        {
            if (share is null || string.IsNullOrWhiteSpace(share.Name) || string.IsNullOrWhiteSpace(share.Path))
            {
                continue;
            }

            var shareName = share.Name.Trim().Trim('/');
            if (shareName.Length == 0 || shareName.EndsWith('$'))
            {
                continue;
            }

            var norm = NormalizePath(share.Path, out var isWin);
            if (norm.Length == 0)
            {
                continue;
            }

            normalizedShares.Add((new SmbShareEntry(shareName, share.Path.Trim()), norm, isWin));
        }

        if (normalizedShares.Count == 0)
        {
            return [];
        }

        var results = new List<SmbSuggestedMapping>();
        var seenServerPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLocation in libraryLocations ?? [])
        {
            if (string.IsNullOrWhiteSpace(rawLocation))
            {
                continue;
            }

            var trimmedLocation = rawLocation.Trim();
            var libNorm = NormalizePath(trimmedLocation, out var libIsWin);
            if (libNorm.Length == 0)
            {
                continue;
            }

            var comparison = libIsWin ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            (SmbShareEntry Share, string NormPath, bool IsWindows)? bestParent = null;
            foreach (var entry in normalizedShares)
            {
                if (IsSameOrParent(entry.NormPath, libNorm, comparison)
                    && (bestParent is null || entry.NormPath.Length > bestParent.Value.NormPath.Length))
                {
                    bestParent = entry;
                }
            }

            if (bestParent is not null)
            {
                var relative = ExtractRelativeSubpath(bestParent.Value.NormPath, libNorm);
                var clientPrefix = relative.Length > 0
                    ? $"smb://{cleanHost}/{bestParent.Value.Share.Name}/{relative}"
                    : $"smb://{cleanHost}/{bestParent.Value.Share.Name}";

                if (seenServerPrefixes.Add(libNorm))
                {
                    results.Add(new SmbSuggestedMapping(trimmedLocation, clientPrefix, bestParent.Value.Share.Name));
                }

                continue;
            }

            // Library folder is broader than individual shares (e.g. library P:\ with share P:\Movies).
            foreach (var entry in normalizedShares)
            {
                if (IsSameOrParent(libNorm, entry.NormPath, comparison) && seenServerPrefixes.Add(entry.NormPath))
                {
                    results.Add(new SmbSuggestedMapping(
                        entry.Share.Path,
                        $"smb://{cleanHost}/{entry.Share.Name}",
                        entry.Share.Name));
                }
            }
        }

        return results;
    }

    internal static IReadOnlyList<SmbShareEntry> ParseSmbConf(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var result = new List<SmbShareEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? currentSection = null;
        string? currentPath = null;
        var currentAvailable = true;

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(currentSection) || !currentAvailable || string.IsNullOrWhiteSpace(currentPath))
            {
                return;
            }

            var name = currentSection.Trim();
            if (IsIgnoredSection(name))
            {
                return;
            }

            if (seen.Add(name))
            {
                result.Add(new SmbShareEntry(name, currentPath.Trim()));
            }
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                Flush();
                currentSection = line[1..^1].Trim();
                currentPath = null;
                currentAvailable = true;
                continue;
            }

            if (currentSection is null)
            {
                continue;
            }

            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var key = line[..eqIdx].Trim();
            var value = line[(eqIdx + 1)..].Trim().Trim('"');

            if (key.Equals("path", StringComparison.OrdinalIgnoreCase))
            {
                currentPath = value;
            }
            else if (key.Equals("available", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Equals("no", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                    || value == "0")
                {
                    currentAvailable = false;
                }
            }
        }

        Flush();
        return result;
    }

    internal static IReadOnlyList<SmbShareEntry> ParseNetShareOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var result = new List<SmbShareEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inTable = false;
        string? pendingLongName = null;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                pendingLongName = null;
                continue;
            }

            if (trimmed.StartsWith("---", StringComparison.Ordinal))
            {
                inTable = true;
                pendingLongName = null;
                continue;
            }

            if (!inTable)
            {
                continue;
            }

            if (pendingLongName is not null && (line.StartsWith(' ') || line.StartsWith('\t')))
            {
                var path = ExtractWindowsResourcePath(trimmed);
                if (path is not null && !pendingLongName.EndsWith('$') && seen.Add(pendingLongName))
                {
                    result.Add(new SmbShareEntry(pendingLongName, path));
                }

                pendingLongName = null;
                continue;
            }

            pendingLongName = null;
            var pathIndex = FindWindowsPathStart(line);
            if (pathIndex > 0)
            {
                var name = line[..pathIndex].Trim();
                var path = ExtractWindowsResourcePath(line[pathIndex..]);
                if (name.Length > 0 && !name.EndsWith('$') && path is not null && seen.Add(name))
                {
                    result.Add(new SmbShareEntry(name, path));
                }
            }
            else if (!trimmed.Contains("  ", StringComparison.Ordinal) && !trimmed.EndsWith('$') && !trimmed.EndsWith('.'))
            {
                // Long share names wrap onto the next line in `net share` output.
                pendingLongName = trimmed;
            }
        }

        return result;
    }

    private static IReadOnlyList<SmbShareEntry> DiscoverWindowsShares()
    {
        var results = new List<SmbShareEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bufPtr = IntPtr.Zero;
        var resumeHandle = 0;

        try
        {
            var status = NetShareEnum(null, 2, out bufPtr, -1, out var entriesRead, out _, ref resumeHandle);
            if (status != 0 || bufPtr == IntPtr.Zero || entriesRead <= 0)
            {
                return results;
            }

            var stride = Marshal.SizeOf<ShareInfo2>();
            for (var i = 0; i < entriesRead; i++)
            {
                var entryPtr = IntPtr.Add(bufPtr, i * stride);
                var info = Marshal.PtrToStructure<ShareInfo2>(entryPtr);

                if ((info.Type & StypeSpecial) != 0 || (info.Type & StypeMask) != StypeDisktree)
                {
                    continue;
                }

                var name = (info.NetName ?? string.Empty).Trim();
                var path = (info.Path ?? string.Empty).Trim();
                if (name.Length == 0 || name.EndsWith('$') || path.Length == 0)
                {
                    continue;
                }

                if (seen.Add(name))
                {
                    results.Add(new SmbShareEntry(name, path));
                }
            }
        }
        catch
        {
            // Ignore platform or permission errors and return whatever was collected.
        }
        finally
        {
            if (bufPtr != IntPtr.Zero)
            {
                NetApiBufferFree(bufPtr);
            }
        }

        return results;
    }

    private static IReadOnlyList<SmbShareEntry> DiscoverUnixSambaShares()
    {
        var results = new List<SmbShareEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddEntries(IEnumerable<SmbShareEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (seen.Add(entry.Name))
                {
                    results.Add(entry);
                }
            }
        }

        var confFiles = new List<string> { "/etc/samba/smb.conf" };
        try
        {
            if (Directory.Exists("/etc/samba/smb.conf.d"))
            {
                confFiles.AddRange(Directory.GetFiles("/etc/samba/smb.conf.d", "*.conf"));
            }
        }
        catch
        {
            // Ignore unreadable directories.
        }

        foreach (var file in confFiles)
        {
            try
            {
                if (File.Exists(file))
                {
                    AddEntries(ParseSmbConf(File.ReadAllText(file)));
                }
            }
            catch
            {
                // Ignore unreadable config files.
            }
        }

        try
        {
            if (Directory.Exists("/var/lib/samba/usershares"))
            {
                foreach (var file in Directory.GetFiles("/var/lib/samba/usershares"))
                {
                    var name = Path.GetFileName(file);
                    if (string.IsNullOrWhiteSpace(name) || IsIgnoredSection(name))
                    {
                        continue;
                    }

                    foreach (var line in File.ReadLines(file))
                    {
                        if (line.StartsWith("path=", StringComparison.OrdinalIgnoreCase))
                        {
                            var path = line[5..].Trim();
                            if (path.Length > 0 && seen.Add(name))
                            {
                                results.Add(new SmbShareEntry(name, path));
                            }

                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable usershares directory.
        }

        return results;
    }

    private static bool IsIgnoredSection(string name) =>
        name.EndsWith('$')
        || name.Equals("global", StringComparison.OrdinalIgnoreCase)
        || name.Equals("homes", StringComparison.OrdinalIgnoreCase)
        || name.Equals("printers", StringComparison.OrdinalIgnoreCase);

    private static int FindWindowsPathStart(string line)
    {
        for (var i = 1; i < line.Length - 2; i++)
        {
            if (char.IsWhiteSpace(line[i - 1])
                && char.IsLetter(line[i])
                && line[i + 1] == ':'
                && line[i + 2] == '\\')
            {
                return i;
            }
        }

        return -1;
    }

    private static string? ExtractWindowsResourcePath(string slice)
    {
        var trimmed = slice.Trim();
        if (trimmed.Length < 3 || !char.IsLetter(trimmed[0]) || trimmed[1] != ':' || trimmed[2] != '\\')
        {
            return null;
        }

        // In `net share` output, the Remark column is separated by 2+ spaces after the Resource path.
        var remarkIdx = trimmed.IndexOf("  ", StringComparison.Ordinal);
        var path = (remarkIdx > 0 ? trimmed[..remarkIdx] : trimmed).Trim();
        return path.Length >= 3 ? path : null;
    }

    private static string NormalizePath(string path, out bool isWindows)
    {
        var trimmed = path.Trim();
        isWindows = (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            || trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.Contains('\\');

        var normalized = trimmed.Replace('\\', '/');
        if (normalized.Length > 1 && !(normalized.Length == 3 && normalized[1] == ':' && normalized[2] == '/'))
        {
            normalized = normalized.TrimEnd('/');
        }

        return normalized;
    }

    private static bool IsSameOrParent(string root, string candidate, StringComparison comparison)
    {
        if (!candidate.StartsWith(root, comparison))
        {
            return false;
        }

        if (candidate.Length == root.Length)
        {
            return true;
        }

        if (root.EndsWith('/'))
        {
            return true;
        }

        return candidate[root.Length] == '/';
    }

    private static string ExtractRelativeSubpath(string root, string candidate)
    {
        if (candidate.Length <= root.Length)
        {
            return string.Empty;
        }

        return candidate[root.Length..].TrimStart('/');
    }
}
