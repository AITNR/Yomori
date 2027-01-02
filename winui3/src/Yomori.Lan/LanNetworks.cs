using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Yomori.Lan;

public sealed record LanNetwork(string AdapterId, Guid NetworkId, string Name, string AdapterName,
    string Address, int PrefixLength)
{
    public override string ToString() => $"{Name} · {AdapterName} · {Address}/{PrefixLength}";
}

public static class LanNetworks
{
    public static LanNetwork[] Discover()
    {
        var privateProfiles = Profiles();
        var networks = new List<LanNetwork>();
        var seen = new HashSet<string>();
        var duplicates = new HashSet<string>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var entry in adapter.GetIPProperties().UnicastAddresses)
            {
                if (entry.Address.AddressFamily != AddressFamily.InterNetwork ||
                    entry.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred ||
                    !LanEndpoint.Usable(entry.Address, entry.PrefixLength)) continue;
                var address = entry.Address.ToString();
                if (!seen.Add(address)) duplicates.Add(address);
                if (adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                        or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT) ||
                    !Guid.TryParse(adapter.Id, out var id) || !privateProfiles.TryGetValue(id, out var profile) || profile.Id == Guid.Empty) continue;
                networks.Add(new(adapter.Id, profile.Id, profile.Name, adapter.Name, address, entry.PrefixLength));
            }
        }
        // The same address on a public or excluded adapter is also ambiguous.
        return networks.Where(n => !duplicates.Contains(n.Address)).ToArray();
    }

    private static Dictionary<Guid, (Guid Id, string Name)> Profiles()
    {
        var profiles = new Dictionary<Guid, (Guid, string)>();
        var manager = (IManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true)!)!;
        var connections = manager.GetNetworkConnections();
        while (true)
        {
            connections.Next(1, out var connection, out var fetched);
            if (fetched == 0) break;
            if (!connection.IsConnected()) continue;
            var id = connection.GetAdapterId();
            var profile = connection.GetNetwork();
            // Never infer Private from RFC 1918, Internet connectivity or a gateway.
            if (profile.GetCategory() != 1 || profiles.ContainsKey(id)) profiles[id] = default;
            else profiles.Add(id, (profile.GetNetworkId(), profile.GetName()));
        }
        return profiles;
    }

    // Windows Network List Manager, netlistmgr.h. Keep the dual interface slots in SDK order.
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IManager
    {
        void GetNetworks();
        void GetNetwork();
        IConnections GetNetworkConnections();
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnections
    {
        void NewEnum();
        void Next(uint count, out IConnection connection, out uint fetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnection
    {
        IProfile GetNetwork();
        void IsConnectedToInternet();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnected();
        void GetConnectivity();
        void GetConnectionId();
        Guid GetAdapterId();
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IProfile
    {
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void SetName();
        void GetDescription();
        void SetDescription();
        Guid GetNetworkId();
        void GetDomainType();
        void GetNetworkConnections();
        void GetTimeCreatedAndConnected();
        void IsConnectedToInternet();
        void IsConnected();
        void GetConnectivity();
        int GetCategory();
    }
}
