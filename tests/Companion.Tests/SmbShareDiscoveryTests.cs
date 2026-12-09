using System.Net;
using Jellyfin.Plugin.Companion;

namespace Companion.Tests;

public sealed class SmbShareDiscoveryTests
{
    [Fact]
    public void ParseSmbConfExtractsActiveNonSystemShares()
    {
        const string conf = """
            # Samba configuration
            [global]
               workgroup = WORKGROUP
               server string = NAS

            [homes]
               path = /home/%S

            [printers]
               path = /var/spool/samba

            [ADMIN$]
               path = /root

            [Media]
               path = "/srv/media"
               browseable = yes

            [Shows]
               path = /srv/media/Shows

            [DisabledShare]
               path = /srv/disabled
               available = no
            """;

        var shares = SmbShareDiscovery.ParseSmbConf(conf);
        Assert.Equal(2, shares.Count);
        Assert.Equal(new SmbShareEntry("Media", "/srv/media"), shares[0]);
        Assert.Equal(new SmbShareEntry("Shows", "/srv/media/Shows"), shares[1]);
    }

    [Fact]
    public void ParseNetShareOutputSkipsHiddenSharesAndHandlesWrappedLongNames()
    {
        const string output = """
            Имя ресурса   Ресурс                         Замечание
            -------------------------------------------------------------------------------
            C$            C:\                            Стандартный общий ресурс
            IPC$                                         Удаленный IPC
            ADMIN$        C:\Windows                     Удаленный Admin
            Movies        P:\Movies                      Фильмы NAS
            VeryLongCowabungaShareName
                          P:\Animation                   Мультфильмы
            Shows         P:\Shows
            Команда выполнена успешно.
            """;

        var shares = SmbShareDiscovery.ParseNetShareOutput(output);
        Assert.Equal(3, shares.Count);
        Assert.Equal(new SmbShareEntry("Movies", @"P:\Movies"), shares[0]);
        Assert.Equal(new SmbShareEntry("VeryLongCowabungaShareName", @"P:\Animation"), shares[1]);
        Assert.Equal(new SmbShareEntry("Shows", @"P:\Shows"), shares[2]);
    }

    [Fact]
    public void MapLibrariesToSmbSharesMapsExactParentMostSpecificAndBlocksSiblingPrefix()
    {
        var winShares = new List<SmbShareEntry>
        {
            new("Media", @"P:\"),
            new("Movies", @"P:\Movies"),
        };

        var winMapped = SmbShareDiscovery.MapLibrariesToSmbShares(
            [@"P:\Movies", @"P:\Animation", @"P:\Shows"],
            winShares,
            "192.168.1.127");

        Assert.Equal(3, winMapped.Count);
        // Most specific share ("Movies") wins over root share ("Media") for P:\Movies.
        Assert.Equal(new SmbSuggestedMapping(@"P:\Movies", "smb://192.168.1.127/Movies", "Movies"), winMapped[0]);
        Assert.Equal(new SmbSuggestedMapping(@"P:\Animation", "smb://192.168.1.127/Media/Animation", "Media"), winMapped[1]);
        Assert.Equal(new SmbSuggestedMapping(@"P:\Shows", "smb://192.168.1.127/Media/Shows", "Media"), winMapped[2]);

        // Sibling prefix P:\MoviesExtra must NOT match P:\Movies share.
        var siblingMapped = SmbShareDiscovery.MapLibrariesToSmbShares(
            [@"P:\MoviesExtra"],
            [new SmbShareEntry("Movies", @"P:\Movies")],
            "192.168.1.127");
        Assert.Empty(siblingMapped);

        // Linux longest-prefix share matching.
        var linuxMapped = SmbShareDiscovery.MapLibrariesToSmbShares(
            ["/srv/media/Movies", "/srv/media/Shows"],
            [
                new SmbShareEntry("Media", "/srv/media"),
                new SmbShareEntry("Shows", "/srv/media/Shows"),
            ],
            "192.168.1.50");
        Assert.Equal(2, linuxMapped.Count);
        Assert.Equal(new SmbSuggestedMapping("/srv/media/Movies", "smb://192.168.1.50/Media/Movies", "Media"), linuxMapped[0]);
        Assert.Equal(new SmbSuggestedMapping("/srv/media/Shows", "smb://192.168.1.50/Shows", "Shows"), linuxMapped[1]);

        // Child share inside broader library root P:\.
        var childMapped = SmbShareDiscovery.MapLibrariesToSmbShares(
            [@"P:\"],
            [new SmbShareEntry("Movies", @"P:\Movies")],
            "192.168.1.127");
        Assert.Single(childMapped);
        Assert.Equal(new SmbSuggestedMapping(@"P:\Movies", "smb://192.168.1.127/Movies", "Movies"), childMapped[0]);
    }

    [Fact]
    public void SelectPreferredLanIpv4SkipsDockerBridgesAndContainerSubnets()
    {
        // Bare-metal Linux host with Docker bridges + real LAN NIC: ignores docker0/br-/veth and picks LAN IP.
        var hostCandidates = new[]
        {
            new SmbShareDiscovery.NetworkAddressCandidate("docker0", "docker0", IPAddress.Parse("172.17.0.1"), true),
            new SmbShareDiscovery.NetworkAddressCandidate("br-9f8e7d6c5b4a", "br-9f8e7d6c5b4a", IPAddress.Parse("172.18.0.1"), true),
            new SmbShareDiscovery.NetworkAddressCandidate("veth1234abc", "veth1234abc", IPAddress.Parse("172.19.0.5"), true),
            new SmbShareDiscovery.NetworkAddressCandidate("enp3s0", "Intel Ethernet", IPAddress.Parse("192.168.1.50"), true),
        };
        Assert.Equal("192.168.1.50", SmbShareDiscovery.SelectPreferredLanIpv4(hostCandidates, inContainer: false));

        // Docker bridge container with only container-private 172.17.0.2: returns empty so controller falls back to Request.Host.
        var bridgeContainerCandidates = new[]
        {
            new SmbShareDiscovery.NetworkAddressCandidate("lo", "lo", IPAddress.Loopback, false),
            new SmbShareDiscovery.NetworkAddressCandidate("eth0", "eth0", IPAddress.Parse("172.17.0.2"), true),
        };
        Assert.Equal(string.Empty, SmbShareDiscovery.SelectPreferredLanIpv4(bridgeContainerCandidates, inContainer: true));

        // Docker host-network container sees both docker0 and host LAN NIC: skips docker0 and returns host LAN IP.
        var hostNetContainerCandidates = new[]
        {
            new SmbShareDiscovery.NetworkAddressCandidate("docker0", "docker0", IPAddress.Parse("172.17.0.1"), true),
            new SmbShareDiscovery.NetworkAddressCandidate("enp3s0", "enp3s0", IPAddress.Parse("192.168.1.50"), true),
        };
        Assert.Equal("192.168.1.50", SmbShareDiscovery.SelectPreferredLanIpv4(hostNetContainerCandidates, inContainer: true));
    }
}
