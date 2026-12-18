using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;

namespace DualPaneFinder
{
    public class WifiNetworkEntry
    {
        public string ssid { get; set; }
        public string profileName { get; set; }
        public int signalQuality { get; set; }
        public bool securityEnabled { get; set; }
        public int authAlgorithm { get; set; }
        public int cipherAlgorithm { get; set; }
        public string securityLabel { get; set; }
        public bool isConnected { get; set; }
        public bool hasProfile { get; set; }
        public bool connectable { get; set; }
        public bool supportsPersonalKey { get; set; }
    }

    public class WifiStatusResult
    {
        public bool available { get; set; }
        public string adapterName { get; set; }
        public string interfaceState { get; set; }
        public bool isConnected { get; set; }
        public string connectedSsid { get; set; }
        public string profileName { get; set; }
        public int signalQuality { get; set; }
        public string securityLabel { get; set; }
        public string wifiIp { get; set; }
        public string wifiSubnetMask { get; set; }
        public string wifiSubnetCidr { get; set; }
        public string wifiGateway { get; set; }
        public bool ethernetConnected { get; set; }
        public string ethernetName { get; set; }
        public string ethernetIp { get; set; }
        public string ethernetSubnetCidr { get; set; }
        public bool subnetConflict { get; set; }
        public string subnetConflictMessage { get; set; }
        public bool locationPermissionDenied { get; set; }
        public string errorMessage { get; set; }
        public List<WifiNetworkEntry> networks { get; set; }

        public WifiStatusResult()
        {
            adapterName = "";
            interfaceState = "unavailable";
            connectedSsid = "";
            profileName = "";
            securityLabel = "";
            wifiIp = "";
            wifiSubnetMask = "";
            wifiSubnetCidr = "";
            wifiGateway = "";
            ethernetName = "";
            ethernetIp = "";
            ethernetSubnetCidr = "";
            subnetConflictMessage = "";
            errorMessage = "";
            networks = new List<WifiNetworkEntry>();
        }
    }

    public class WifiService
    {
        private const uint ERROR_SUCCESS = 0;
        private const uint ERROR_ACCESS_DENIED = 5;
        private const uint WLAN_CLIENT_VERSION_VISTA = 2;

        private const int WLAN_INTF_OPCODE_CURRENT_CONNECTION = 7;

        private const int WLAN_INTERFACE_STATE_NOT_READY = 0;
        private const int WLAN_INTERFACE_STATE_CONNECTED = 1;
        private const int WLAN_INTERFACE_STATE_AD_HOC = 2;
        private const int WLAN_INTERFACE_STATE_DISCONNECTING = 3;
        private const int WLAN_INTERFACE_STATE_DISCONNECTED = 4;
        private const int WLAN_INTERFACE_STATE_ASSOCIATING = 5;
        private const int WLAN_INTERFACE_STATE_DISCOVERING = 6;
        private const int WLAN_INTERFACE_STATE_AUTHENTICATING = 7;

        private const uint WLAN_AVAILABLE_NETWORK_CONNECTED = 0x00000001;
        private const uint WLAN_AVAILABLE_NETWORK_HAS_PROFILE = 0x00000002;

        private const int DOT11_BSS_TYPE_INFRASTRUCTURE = 1;
        private const int WLAN_CONNECTION_MODE_PROFILE = 0;

        private const int DOT11_AUTH_ALGO_80211_OPEN = 1;
        private const int DOT11_AUTH_ALGO_80211_SHARED_KEY = 2;
        private const int DOT11_AUTH_ALGO_WPA = 3;
        private const int DOT11_AUTH_ALGO_WPA_PSK = 4;
        private const int DOT11_AUTH_ALGO_WPA_NONE = 5;
        private const int DOT11_AUTH_ALGO_RSNA = 6;
        private const int DOT11_AUTH_ALGO_RSNA_PSK = 7;
        private const int DOT11_AUTH_ALGO_WPA3 = 8;
        private const int DOT11_AUTH_ALGO_WPA3_SAE = 9;
        private const int DOT11_AUTH_ALGO_OWE = 10;
        private const int DOT11_AUTH_ALGO_WPA3_ENT = 11;

        private const int DOT11_CIPHER_ALGO_NONE = 0x00;
        private const int DOT11_CIPHER_ALGO_WEP40 = 0x01;
        private const int DOT11_CIPHER_ALGO_TKIP = 0x02;
        private const int DOT11_CIPHER_ALGO_CCMP = 0x04;
        private const int DOT11_CIPHER_ALGO_WEP104 = 0x05;
        private const int DOT11_CIPHER_ALGO_WEP = 0x101;

        private readonly object _wifiOpLock = new object();

        #region Native Wi-Fi P/Invoke

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_INTERFACE_INFO
        {
            public Guid InterfaceGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strInterfaceDescription;
            public int isState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DOT11_SSID
        {
            public uint uSSIDLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] ucSSID;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_AVAILABLE_NETWORK
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;
            public DOT11_SSID dot11Ssid;
            public int dot11BssType;
            public uint uNumberOfBssids;
            public int bNetworkConnectable;
            public uint wlanNotConnectableReason;
            public uint uNumberOfPhyTypes;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public int[] dot11PhyTypes;
            public int bMorePhyTypes;
            public uint wlanSignalQuality;
            public int bSecurityEnabled;
            public int dot11DefaultAuthAlgorithm;
            public int dot11DefaultCipherAlgorithm;
            public uint dwFlags;
            public uint dwReserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_ASSOCIATION_ATTRIBUTES
        {
            public DOT11_SSID dot11Ssid;
            public int dot11BssType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] dot11Bssid;
            public int dot11PhyType;
            public uint uDot11PhyIndex;
            public uint wlanSignalQuality;
            public uint ulRxRate;
            public uint ulTxRate;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_SECURITY_ATTRIBUTES
        {
            public int bSecurityEnabled;
            public int bOneXEnabled;
            public int dot11AuthAlgorithm;
            public int dot11CipherAlgorithm;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_ATTRIBUTES
        {
            public int isState;
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;
            public WLAN_ASSOCIATION_ATTRIBUTES wlanAssociationAttributes;
            public WLAN_SECURITY_ATTRIBUTES wlanSecurityAttributes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_PROFILE_INFO
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_PARAMETERS
        {
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string strProfile;
            public IntPtr pDot11Ssid;
            public IntPtr pDesiredBssidList;
            public int dot11BssType;
            public uint dwFlags;
        }

        [DllImport("wlanapi.dll")]
        private static extern uint WlanOpenHandle(
            uint dwClientVersion,
            IntPtr pReserved,
            out uint pdwNegotiatedVersion,
            out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanCloseHandle(
            IntPtr hClientHandle,
            IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(
            IntPtr hClientHandle,
            IntPtr pReserved,
            out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanScan(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            IntPtr pDot11Ssid,
            IntPtr pIeData,
            IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetAvailableNetworkList(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            uint dwFlags,
            IntPtr pReserved,
            out IntPtr ppAvailableNetworkList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            int OpCode,
            IntPtr pReserved,
            out uint pdwDataSize,
            out IntPtr ppData,
            IntPtr pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetProfileList(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            IntPtr pReserved,
            out IntPtr ppProfileList);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        private static extern uint WlanSetProfile(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            uint dwFlags,
            string strProfileXml,
            string strAllUserProfileSecurity,
            [MarshalAs(UnmanagedType.Bool)] bool bOverwrite,
            IntPtr pReserved,
            out uint pdwReasonCode);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        private static extern uint WlanConnect(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            ref WLAN_CONNECTION_PARAMETERS pConnectionParameters,
            IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanDisconnect(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            IntPtr pReserved);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        private static extern uint WlanDeleteProfile(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            string strProfileName,
            IntPtr pReserved);

        #endregion

        public WifiStatusResult GetStatus(bool includeNetworks, bool triggerRescan)
        {
            lock (_wifiOpLock)
            {
                return GetStatusInternal(includeNetworks, triggerRescan);
            }
        }

        public WifiStatusResult Connect(string ssid, string password, bool useSavedProfile, bool autoConnect)
        {
            if (string.IsNullOrWhiteSpace(ssid))
                throw new InvalidOperationException("연결할 Wi-Fi 이름(SSID)을 선택하세요.");

            string targetSsid = ssid.Trim();

            lock (_wifiOpLock)
            {
                IntPtr client = IntPtr.Zero;
                try
                {
                    uint negotiated;
                    uint openRes = WlanOpenHandle(WLAN_CLIENT_VERSION_VISTA, IntPtr.Zero, out negotiated, out client);
                    if (openRes != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException("Windows WLAN 서비스(WlanSvc)에 연결할 수 없습니다. (오류 코드: " + openRes + ")");
                    }

                    WLAN_INTERFACE_INFO iface;
                    if (!TryGetPrimaryInterface(client, out iface))
                    {
                        throw new InvalidOperationException("사용 가능한 Wi-Fi 어댑터를 찾을 수 없습니다.");
                    }

                    Guid ifaceGuid = iface.InterfaceGuid;
                    HashSet<string> savedProfiles = GetSavedProfileNames(client, ifaceGuid);

                    // Lookup network metadata from current visible list
                    WifiNetworkEntry matchedNet = null;
                    bool denied;
                    List<WifiNetworkEntry> visible = GetAvailableNetworks(client, ifaceGuid, savedProfiles, out denied);
                    for (int i = 0; i < visible.Count; i++)
                    {
                        if (string.Equals(visible[i].ssid, targetSsid, StringComparison.Ordinal))
                        {
                            matchedNet = visible[i];
                            break;
                        }
                    }

                    string profileToUse = targetSsid;
                    bool hasExistingProfile = savedProfiles.Contains(targetSsid);
                    if (matchedNet != null && !string.IsNullOrEmpty(matchedNet.profileName))
                    {
                        profileToUse = matchedNet.profileName;
                        hasExistingProfile = true;
                    }

                    bool hasPasswordInput = !string.IsNullOrEmpty(password);
                    bool isOpenNetwork = matchedNet != null && !matchedNet.securityEnabled;
                    int authAlgo = matchedNet != null ? matchedNet.authAlgorithm : DOT11_AUTH_ALGO_RSNA_PSK;
                    int cipherAlgo = matchedNet != null ? matchedNet.cipherAlgorithm : DOT11_CIPHER_ALGO_CCMP;

                    if (matchedNet != null && !matchedNet.supportsPersonalKey && !hasExistingProfile)
                    {
                        throw new InvalidOperationException("기업용(802.1X/Enterprise) Wi-Fi는 Windows 네트워크 설정에서 직접 연결해 주세요.");
                    }

                    bool needCreateOrUpdateProfile = false;
                    if (hasPasswordInput)
                    {
                        needCreateOrUpdateProfile = true;
                    }
                    else if (!useSavedProfile || !hasExistingProfile)
                    {
                        if (isOpenNetwork)
                        {
                            needCreateOrUpdateProfile = true;
                        }
                        else if (!hasExistingProfile)
                        {
                            throw new InvalidOperationException("보안 Wi-Fi에 연결하려면 비밀번호를 입력하세요.");
                        }
                    }

                    if (needCreateOrUpdateProfile)
                    {
                        profileToUse = targetSsid;
                        string xml = BuildProfileXml(targetSsid, password, isOpenNetwork, authAlgo, cipherAlgo, autoConnect);
                        uint reasonCode;
                        uint setRes = WlanSetProfile(client, ref ifaceGuid, 0, xml, null, true, IntPtr.Zero, out reasonCode);
                        if (setRes != ERROR_SUCCESS && authAlgo == DOT11_AUTH_ALGO_WPA3_SAE)
                        {
                            // Fallback to WPA2-PSK/AES if router or driver rejects WPA3-SAE XML
                            string fallbackXml = BuildProfileXml(targetSsid, password, false, DOT11_AUTH_ALGO_RSNA_PSK, DOT11_CIPHER_ALGO_CCMP, autoConnect);
                            setRes = WlanSetProfile(client, ref ifaceGuid, 0, fallbackXml, null, true, IntPtr.Zero, out reasonCode);
                        }
                        if (setRes != ERROR_SUCCESS)
                        {
                            if (setRes == ERROR_ACCESS_DENIED)
                            {
                                throw new InvalidOperationException("Wi-Fi 프로필을 저장할 권한이 없습니다.");
                            }
                            throw new InvalidOperationException("Wi-Fi 프로필 생성 실패 (코드: " + setRes + ", 사유: " + reasonCode + "). 비밀번호 길이(8~63자)를 확인해 주세요.");
                        }
                    }

                    WLAN_CONNECTION_PARAMETERS connParams = new WLAN_CONNECTION_PARAMETERS();
                    connParams.wlanConnectionMode = WLAN_CONNECTION_MODE_PROFILE;
                    connParams.strProfile = profileToUse;
                    connParams.pDot11Ssid = IntPtr.Zero;
                    connParams.pDesiredBssidList = IntPtr.Zero;
                    connParams.dot11BssType = DOT11_BSS_TYPE_INFRASTRUCTURE;
                    connParams.dwFlags = 0;

                    uint connRes = WlanConnect(client, ref ifaceGuid, ref connParams, IntPtr.Zero);
                    if (connRes != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException("Wi-Fi 연결 요청에 실패했습니다. (오류 코드: " + connRes + ")");
                    }

                    // Wait for association & authentication (up to 14 seconds)
                    bool connected = false;
                    bool sawConnectingState = false;
                    DateTime startUtc = DateTime.UtcNow;
                    while ((DateTime.UtcNow - startUtc).TotalMilliseconds < 14000)
                    {
                        Thread.Sleep(350);
                        WLAN_CONNECTION_ATTRIBUTES attrs;
                        if (TryGetCurrentConnection(client, ifaceGuid, out attrs))
                        {
                            string curSsid = DecodeSsid(attrs.wlanAssociationAttributes.dot11Ssid);
                            if (attrs.isState == WLAN_INTERFACE_STATE_CONNECTED &&
                                string.Equals(curSsid, targetSsid, StringComparison.Ordinal))
                            {
                                connected = true;
                                break;
                            }
                            if (attrs.isState == WLAN_INTERFACE_STATE_ASSOCIATING ||
                                attrs.isState == WLAN_INTERFACE_STATE_AUTHENTICATING ||
                                attrs.isState == WLAN_INTERFACE_STATE_DISCOVERING)
                            {
                                sawConnectingState = true;
                            }
                        }
                        else
                        {
                            WLAN_INTERFACE_INFO curIface;
                            if (TryGetPrimaryInterface(client, out curIface))
                            {
                                if (curIface.isState == WLAN_INTERFACE_STATE_ASSOCIATING ||
                                    curIface.isState == WLAN_INTERFACE_STATE_AUTHENTICATING ||
                                    curIface.isState == WLAN_INTERFACE_STATE_DISCOVERING)
                                {
                                    sawConnectingState = true;
                                }
                                else if (sawConnectingState &&
                                         curIface.isState == WLAN_INTERFACE_STATE_DISCONNECTED &&
                                         (DateTime.UtcNow - startUtc).TotalMilliseconds > 2500)
                                {
                                    break;
                                }
                            }
                        }
                    }

                    if (!connected)
                    {
                        throw new InvalidOperationException("'" + targetSsid + "'에 연결하지 못했습니다. 비밀번호가 올바른지 또는 공유기 신호 상태를 확인해 주세요.");
                    }

                    // Wait briefly for DHCP IPv4 lease (up to 4.5 seconds)
                    DateTime ipStart = DateTime.UtcNow;
                    while ((DateTime.UtcNow - ipStart).TotalMilliseconds < 4500)
                    {
                        string ip, mask, gw;
                        if (TryGetInterfaceIpv4(ifaceGuid, out ip, out mask, out gw) &&
                            !string.IsNullOrEmpty(ip) &&
                            !ip.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            break;
                        }
                        Thread.Sleep(300);
                    }

                    return GetStatusInternal(true, false);
                }
                finally
                {
                    if (client != IntPtr.Zero)
                    {
                        try { WlanCloseHandle(client, IntPtr.Zero); } catch { }
                    }
                }
            }
        }

        public WifiStatusResult Disconnect()
        {
            lock (_wifiOpLock)
            {
                IntPtr client = IntPtr.Zero;
                try
                {
                    uint negotiated;
                    uint openRes = WlanOpenHandle(WLAN_CLIENT_VERSION_VISTA, IntPtr.Zero, out negotiated, out client);
                    if (openRes != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException("Windows WLAN 서비스에 연결할 수 없습니다. (오류 코드: " + openRes + ")");
                    }

                    WLAN_INTERFACE_INFO iface;
                    if (!TryGetPrimaryInterface(client, out iface))
                    {
                        throw new InvalidOperationException("Wi-Fi 어댑터를 찾을 수 없습니다.");
                    }

                    Guid ifaceGuid = iface.InterfaceGuid;
                    uint discRes = WlanDisconnect(client, ref ifaceGuid, IntPtr.Zero);
                    if (discRes != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException("Wi-Fi 연결 해제에 실패했습니다. (오류 코드: " + discRes + ")");
                    }

                    DateTime start = DateTime.UtcNow;
                    while ((DateTime.UtcNow - start).TotalMilliseconds < 4000)
                    {
                        Thread.Sleep(250);
                        WLAN_INTERFACE_INFO cur;
                        if (TryGetPrimaryInterface(client, out cur) && cur.isState == WLAN_INTERFACE_STATE_DISCONNECTED)
                        {
                            break;
                        }
                    }

                    return GetStatusInternal(true, false);
                }
                finally
                {
                    if (client != IntPtr.Zero)
                    {
                        try { WlanCloseHandle(client, IntPtr.Zero); } catch { }
                    }
                }
            }
        }

        public WifiStatusResult ForgetProfile(string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName))
                throw new InvalidOperationException("삭제할 Wi-Fi 프로필 이름이 없습니다.");

            lock (_wifiOpLock)
            {
                IntPtr client = IntPtr.Zero;
                try
                {
                    uint negotiated;
                    uint openRes = WlanOpenHandle(WLAN_CLIENT_VERSION_VISTA, IntPtr.Zero, out negotiated, out client);
                    if (openRes != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException("Windows WLAN 서비스에 연결할 수 없습니다. (오류 코드: " + openRes + ")");
                    }

                    WLAN_INTERFACE_INFO iface;
                    if (!TryGetPrimaryInterface(client, out iface))
                    {
                        throw new InvalidOperationException("Wi-Fi 어댑터를 찾을 수 없습니다.");
                    }

                    Guid ifaceGuid = iface.InterfaceGuid;
                    uint delRes = WlanDeleteProfile(client, ref ifaceGuid, profileName.Trim(), IntPtr.Zero);
                    if (delRes != ERROR_SUCCESS)
                    {
                        throw new InvalidOperationException("저장된 Wi-Fi 프로필 삭제 실패 (오류 코드: " + delRes + ")");
                    }

                    return GetStatusInternal(true, false);
                }
                finally
                {
                    if (client != IntPtr.Zero)
                    {
                        try { WlanCloseHandle(client, IntPtr.Zero); } catch { }
                    }
                }
            }
        }

        private WifiStatusResult GetStatusInternal(bool includeNetworks, bool triggerRescan)
        {
            WifiStatusResult result = new WifiStatusResult();
            PopulateEthernetInfo(result);

            IntPtr client = IntPtr.Zero;
            try
            {
                uint negotiated;
                uint openRes = WlanOpenHandle(WLAN_CLIENT_VERSION_VISTA, IntPtr.Zero, out negotiated, out client);
                if (openRes != ERROR_SUCCESS)
                {
                    result.available = false;
                    result.errorMessage = "Windows WLAN 자동 구성 서비스(WlanSvc)가 실행 중이 아니거나 접근할 수 없습니다.";
                    return result;
                }

                WLAN_INTERFACE_INFO iface;
                if (!TryGetPrimaryInterface(client, out iface))
                {
                    result.available = false;
                    result.errorMessage = "사용 가능한 Wi-Fi 어댑터를 찾을 수 없습니다.";
                    return result;
                }

                Guid ifaceGuid = iface.InterfaceGuid;
                result.available = true;
                result.adapterName = iface.strInterfaceDescription ?? "Wi-Fi";
                result.interfaceState = MapInterfaceState(iface.isState);

                if (triggerRescan)
                {
                    uint scanRes = WlanScan(client, ref ifaceGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (scanRes == ERROR_ACCESS_DENIED)
                    {
                        result.locationPermissionDenied = true;
                        result.errorMessage = "Windows 11 위치 권한이 꺼져 있어 Wi-Fi 스캔이 차단되었습니다. [Windows 설정 > 개인 정보 및 보안 > 위치]에서 '위치 서비스' 및 '데스크톱 앱의 위치 액세스'를 켜주세요.";
                    }
                    else if (scanRes == ERROR_SUCCESS)
                    {
                        Thread.Sleep(1400);
                    }
                }

                WLAN_CONNECTION_ATTRIBUTES connAttrs;
                if (TryGetCurrentConnection(client, ifaceGuid, out connAttrs) &&
                    connAttrs.isState == WLAN_INTERFACE_STATE_CONNECTED)
                {
                    result.isConnected = true;
                    result.interfaceState = "connected";
                    result.connectedSsid = DecodeSsid(connAttrs.wlanAssociationAttributes.dot11Ssid);
                    result.profileName = connAttrs.strProfileName ?? "";
                    result.signalQuality = (int)connAttrs.wlanAssociationAttributes.wlanSignalQuality;
                    result.securityLabel = FormatSecurityLabel(
                        connAttrs.wlanSecurityAttributes.bSecurityEnabled != 0,
                        connAttrs.wlanSecurityAttributes.dot11AuthAlgorithm);

                    string wifiIp, wifiMask, wifiGw;
                    if (TryGetInterfaceIpv4(ifaceGuid, out wifiIp, out wifiMask, out wifiGw))
                    {
                        result.wifiIp = wifiIp;
                        result.wifiSubnetMask = wifiMask;
                        result.wifiGateway = wifiGw;
                        result.wifiSubnetCidr = FormatSubnetCidr(wifiIp, wifiMask);
                        DetectEthernetConflict(result, wifiIp, wifiMask);
                    }
                }

                if (includeNetworks)
                {
                    HashSet<string> savedProfiles = GetSavedProfileNames(client, ifaceGuid);
                    bool denied;
                    List<WifiNetworkEntry> nets = GetAvailableNetworks(client, ifaceGuid, savedProfiles, out denied);
                    if (denied)
                    {
                        result.locationPermissionDenied = true;
                        if (string.IsNullOrEmpty(result.errorMessage))
                        {
                            result.errorMessage = "Windows 11 위치 권한이 꺼져 있어 주변 Wi-Fi 목록을 읽을 수 없습니다. [Windows 설정 > 개인 정보 및 보안 > 위치]에서 '위치 서비스' 및 '데스크톱 앱의 위치 액세스'를 켜주세요.";
                        }
                    }
                    result.networks = nets;
                }

                return result;
            }
            catch (DllNotFoundException)
            {
                result.available = false;
                result.errorMessage = "이 시스템에서는 Windows WLAN API(wlanapi.dll)를 사용할 수 없습니다.";
                return result;
            }
            finally
            {
                if (client != IntPtr.Zero)
                {
                    try { WlanCloseHandle(client, IntPtr.Zero); } catch { }
                }
            }
        }

        private bool TryGetPrimaryInterface(IntPtr client, out WLAN_INTERFACE_INFO selected)
        {
            selected = new WLAN_INTERFACE_INFO();
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                uint res = WlanEnumInterfaces(client, IntPtr.Zero, out listPtr);
                if (res != ERROR_SUCCESS || listPtr == IntPtr.Zero) return false;

                int count = Marshal.ReadInt32(listPtr, 0);
                if (count <= 0) return false;

                int itemSize = Marshal.SizeOf(typeof(WLAN_INTERFACE_INFO));
                long baseOffset = listPtr.ToInt64() + 8;

                bool found = false;
                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = new IntPtr(baseOffset + (long)i * itemSize);
                    WLAN_INTERFACE_INFO info = (WLAN_INTERFACE_INFO)Marshal.PtrToStructure(itemPtr, typeof(WLAN_INTERFACE_INFO));
                    if (!found)
                    {
                        selected = info;
                        found = true;
                    }
                    if (info.isState == WLAN_INTERFACE_STATE_CONNECTED)
                    {
                        selected = info;
                        return true;
                    }
                }
                return found;
            }
            finally
            {
                if (listPtr != IntPtr.Zero)
                {
                    WlanFreeMemory(listPtr);
                }
            }
        }

        private bool TryGetCurrentConnection(IntPtr client, Guid ifaceGuid, out WLAN_CONNECTION_ATTRIBUTES attrs)
        {
            attrs = new WLAN_CONNECTION_ATTRIBUTES();
            IntPtr dataPtr = IntPtr.Zero;
            try
            {
                uint dataSize;
                uint res = WlanQueryInterface(
                    client,
                    ref ifaceGuid,
                    WLAN_INTF_OPCODE_CURRENT_CONNECTION,
                    IntPtr.Zero,
                    out dataSize,
                    out dataPtr,
                    IntPtr.Zero);
                if (res != ERROR_SUCCESS || dataPtr == IntPtr.Zero) return false;
                attrs = (WLAN_CONNECTION_ATTRIBUTES)Marshal.PtrToStructure(dataPtr, typeof(WLAN_CONNECTION_ATTRIBUTES));
                return true;
            }
            finally
            {
                if (dataPtr != IntPtr.Zero)
                {
                    WlanFreeMemory(dataPtr);
                }
            }
        }

        private HashSet<string> GetSavedProfileNames(IntPtr client, Guid ifaceGuid)
        {
            HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                uint res = WlanGetProfileList(client, ref ifaceGuid, IntPtr.Zero, out listPtr);
                if (res != ERROR_SUCCESS || listPtr == IntPtr.Zero) return set;

                int count = Marshal.ReadInt32(listPtr, 0);
                int itemSize = Marshal.SizeOf(typeof(WLAN_PROFILE_INFO));
                long baseOffset = listPtr.ToInt64() + 8;

                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = new IntPtr(baseOffset + (long)i * itemSize);
                    WLAN_PROFILE_INFO info = (WLAN_PROFILE_INFO)Marshal.PtrToStructure(itemPtr, typeof(WLAN_PROFILE_INFO));
                    if (!string.IsNullOrEmpty(info.strProfileName))
                    {
                        set.Add(info.strProfileName);
                    }
                }
            }
            catch { }
            finally
            {
                if (listPtr != IntPtr.Zero)
                {
                    WlanFreeMemory(listPtr);
                }
            }
            return set;
        }

        private List<WifiNetworkEntry> GetAvailableNetworks(IntPtr client, Guid ifaceGuid, HashSet<string> savedProfiles, out bool permissionDenied)
        {
            permissionDenied = false;
            List<WifiNetworkEntry> list = new List<WifiNetworkEntry>();
            IntPtr listPtr = IntPtr.Zero;

            try
            {
                uint res = WlanGetAvailableNetworkList(client, ref ifaceGuid, 0, IntPtr.Zero, out listPtr);
                if (res == ERROR_ACCESS_DENIED)
                {
                    permissionDenied = true;
                    return list;
                }
                if (res != ERROR_SUCCESS || listPtr == IntPtr.Zero) return list;

                int count = Marshal.ReadInt32(listPtr, 0);
                int itemSize = Marshal.SizeOf(typeof(WLAN_AVAILABLE_NETWORK));
                long baseOffset = listPtr.ToInt64() + 8;

                Dictionary<string, WifiNetworkEntry> dedup = new Dictionary<string, WifiNetworkEntry>(StringComparer.Ordinal);

                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = new IntPtr(baseOffset + (long)i * itemSize);
                    WLAN_AVAILABLE_NETWORK net = (WLAN_AVAILABLE_NETWORK)Marshal.PtrToStructure(itemPtr, typeof(WLAN_AVAILABLE_NETWORK));

                    string ssid = DecodeSsid(net.dot11Ssid);
                    if (string.IsNullOrWhiteSpace(ssid)) continue;

                    bool isConnected = (net.dwFlags & WLAN_AVAILABLE_NETWORK_CONNECTED) != 0;
                    bool hasProfile = (net.dwFlags & WLAN_AVAILABLE_NETWORK_HAS_PROFILE) != 0 || savedProfiles.Contains(ssid);
                    string profileName = !string.IsNullOrEmpty(net.strProfileName)
                        ? net.strProfileName
                        : (savedProfiles.Contains(ssid) ? ssid : "");
                    bool secEnabled = net.bSecurityEnabled != 0;
                    int signal = (int)net.wlanSignalQuality;

                    WifiNetworkEntry existing;
                    if (dedup.TryGetValue(ssid, out existing))
                    {
                        if (isConnected) existing.isConnected = true;
                        if (hasProfile) existing.hasProfile = true;
                        if (string.IsNullOrEmpty(existing.profileName) && !string.IsNullOrEmpty(profileName))
                        {
                            existing.profileName = profileName;
                        }
                        if (signal > existing.signalQuality)
                        {
                            existing.signalQuality = signal;
                            existing.authAlgorithm = net.dot11DefaultAuthAlgorithm;
                            existing.cipherAlgorithm = net.dot11DefaultCipherAlgorithm;
                            existing.securityEnabled = secEnabled;
                            existing.securityLabel = FormatSecurityLabel(secEnabled, net.dot11DefaultAuthAlgorithm);
                            existing.supportsPersonalKey = SupportsPersonalKey(secEnabled, net.dot11DefaultAuthAlgorithm);
                        }
                        if (net.bNetworkConnectable != 0) existing.connectable = true;
                    }
                    else
                    {
                        WifiNetworkEntry entry = new WifiNetworkEntry();
                        entry.ssid = ssid;
                        entry.profileName = profileName;
                        entry.signalQuality = signal;
                        entry.securityEnabled = secEnabled;
                        entry.authAlgorithm = net.dot11DefaultAuthAlgorithm;
                        entry.cipherAlgorithm = net.dot11DefaultCipherAlgorithm;
                        entry.securityLabel = FormatSecurityLabel(secEnabled, net.dot11DefaultAuthAlgorithm);
                        entry.isConnected = isConnected;
                        entry.hasProfile = hasProfile;
                        entry.connectable = net.bNetworkConnectable != 0;
                        entry.supportsPersonalKey = SupportsPersonalKey(secEnabled, net.dot11DefaultAuthAlgorithm);
                        dedup[ssid] = entry;
                    }
                }

                list.AddRange(dedup.Values);
                list.Sort(delegate(WifiNetworkEntry a, WifiNetworkEntry b)
                {
                    if (a.isConnected != b.isConnected) return a.isConnected ? -1 : 1;
                    if (a.hasProfile != b.hasProfile) return a.hasProfile ? -1 : 1;
                    int sigCmp = b.signalQuality.CompareTo(a.signalQuality);
                    if (sigCmp != 0) return sigCmp;
                    return string.Compare(a.ssid, b.ssid, StringComparison.OrdinalIgnoreCase);
                });
            }
            finally
            {
                if (listPtr != IntPtr.Zero)
                {
                    WlanFreeMemory(listPtr);
                }
            }

            return list;
        }

        private static string DecodeSsid(DOT11_SSID ssid)
        {
            if (ssid.ucSSID == null || ssid.uSSIDLength == 0) return "";
            int len = (int)Math.Min(ssid.uSSIDLength, (uint)ssid.ucSSID.Length);
            return Encoding.UTF8.GetString(ssid.ucSSID, 0, len);
        }

        private static string MapInterfaceState(int state)
        {
            switch (state)
            {
                case WLAN_INTERFACE_STATE_CONNECTED: return "connected";
                case WLAN_INTERFACE_STATE_DISCONNECTED: return "disconnected";
                case WLAN_INTERFACE_STATE_ASSOCIATING: return "associating";
                case WLAN_INTERFACE_STATE_AUTHENTICATING: return "authenticating";
                case WLAN_INTERFACE_STATE_DISCOVERING: return "discovering";
                case WLAN_INTERFACE_STATE_DISCONNECTING: return "disconnecting";
                case WLAN_INTERFACE_STATE_AD_HOC: return "adhoc";
                default: return "not_ready";
            }
        }

        private static bool SupportsPersonalKey(bool securityEnabled, int authAlgo)
        {
            if (!securityEnabled) return true;
            if (authAlgo == DOT11_AUTH_ALGO_80211_OPEN ||
                authAlgo == DOT11_AUTH_ALGO_OWE ||
                authAlgo == DOT11_AUTH_ALGO_WPA_PSK ||
                authAlgo == DOT11_AUTH_ALGO_RSNA_PSK ||
                authAlgo == DOT11_AUTH_ALGO_WPA3_SAE)
            {
                return true;
            }
            return false;
        }

        private static string FormatSecurityLabel(bool securityEnabled, int authAlgo)
        {
            if (!securityEnabled || authAlgo == DOT11_AUTH_ALGO_80211_OPEN) return "개방형 (비밀번호 없음)";
            switch (authAlgo)
            {
                case DOT11_AUTH_ALGO_WPA3_SAE: return "WPA3-Personal";
                case DOT11_AUTH_ALGO_WPA3:
                case DOT11_AUTH_ALGO_WPA3_ENT: return "WPA3-Enterprise";
                case DOT11_AUTH_ALGO_RSNA_PSK: return "WPA2-Personal";
                case DOT11_AUTH_ALGO_RSNA: return "WPA2-Enterprise";
                case DOT11_AUTH_ALGO_WPA_PSK: return "WPA-Personal";
                case DOT11_AUTH_ALGO_WPA: return "WPA-Enterprise";
                case DOT11_AUTH_ALGO_OWE: return "OWE (개방형 암호화)";
                case DOT11_AUTH_ALGO_80211_SHARED_KEY: return "WEP";
                default: return "보안 연결";
            }
        }

        private static string BuildProfileXml(
            string ssid,
            string password,
            bool isOpen,
            int authAlgo,
            int cipherAlgo,
            bool autoConnect)
        {
            string escapedSsid = SecurityElement.Escape(ssid);
            byte[] ssidBytes = Encoding.UTF8.GetBytes(ssid);
            StringBuilder hex = new StringBuilder(ssidBytes.Length * 2);
            for (int i = 0; i < ssidBytes.Length; i++)
            {
                hex.Append(ssidBytes[i].ToString("X2"));
            }

            string connMode = autoConnect ? "auto" : "manual";
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\"?>");
            sb.Append("<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">");
            sb.Append("<name>").Append(escapedSsid).Append("</name>");
            sb.Append("<SSIDConfig><SSID>");
            sb.Append("<hex>").Append(hex.ToString()).Append("</hex>");
            sb.Append("<name>").Append(escapedSsid).Append("</name>");
            sb.Append("</SSID></SSIDConfig>");
            sb.Append("<connectionType>ESS</connectionType>");
            sb.Append("<connectionMode>").Append(connMode).Append("</connectionMode>");
            sb.Append("<MSM><security><authEncryption>");

            if (isOpen || authAlgo == DOT11_AUTH_ALGO_80211_OPEN)
            {
                sb.Append("<authentication>open</authentication>");
                sb.Append("<encryption>none</encryption>");
                sb.Append("<useOneX>false</useOneX>");
                sb.Append("</authEncryption></security></MSM></WLANProfile>");
                return sb.ToString();
            }

            string authXml = "WPA2PSK";
            string encXml = "AES";

            if (authAlgo == DOT11_AUTH_ALGO_WPA3_SAE)
            {
                authXml = "WPA3SAE";
                encXml = "AES";
            }
            else if (authAlgo == DOT11_AUTH_ALGO_WPA_PSK)
            {
                authXml = "WPAPSK";
                encXml = (cipherAlgo == DOT11_CIPHER_ALGO_TKIP) ? "TKIP" : "AES";
            }
            else if (authAlgo == DOT11_AUTH_ALGO_RSNA_PSK)
            {
                authXml = "WPA2PSK";
                encXml = (cipherAlgo == DOT11_CIPHER_ALGO_TKIP) ? "TKIP" : "AES";
            }

            string escapedKey = SecurityElement.Escape(password ?? "");
            sb.Append("<authentication>").Append(authXml).Append("</authentication>");
            sb.Append("<encryption>").Append(encXml).Append("</encryption>");
            sb.Append("<useOneX>false</useOneX>");
            sb.Append("</authEncryption>");
            sb.Append("<sharedKey>");
            sb.Append("<keyType>passPhrase</keyType>");
            sb.Append("<protected>false</protected>");
            sb.Append("<keyMaterial>").Append(escapedKey).Append("</keyMaterial>");
            sb.Append("</sharedKey>");
            sb.Append("</security></MSM></WLANProfile>");
            return sb.ToString();
        }

        private static bool TryGetInterfaceIpv4(Guid ifaceGuid, out string ip, out string mask, out string gateway)
        {
            ip = "";
            mask = "";
            gateway = "";
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    Guid nicGuid;
                    if (!Guid.TryParse(nic.Id, out nicGuid)) continue;
                    if (nicGuid != ifaceGuid) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address != null && ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            ip = ua.Address.ToString();
                            mask = ua.IPv4Mask != null ? ua.IPv4Mask.ToString() : "255.255.255.0";
                            break;
                        }
                    }

                    foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                    {
                        if (gw.Address != null && gw.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string gwStr = gw.Address.ToString();
                            if (gwStr != "0.0.0.0")
                            {
                                gateway = gwStr;
                                break;
                            }
                        }
                    }
                    return !string.IsNullOrEmpty(ip);
                }
            }
            catch { }
            return false;
        }

        private static void PopulateEthernetInfo(WifiStatusResult result)
        {
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (!IsEthernetType(nic.NetworkInterfaceType)) continue;
                    if (IsVirtualOrBluetoothDescription(nic.Description, nic.Name)) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address != null && ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = ua.Address.ToString();
                            if (ip.StartsWith("127.", StringComparison.Ordinal)) continue;
                            string mask = ua.IPv4Mask != null ? ua.IPv4Mask.ToString() : "255.255.255.0";
                            result.ethernetConnected = true;
                            result.ethernetName = nic.Name;
                            result.ethernetIp = ip;
                            result.ethernetSubnetCidr = FormatSubnetCidr(ip, mask);
                            return;
                        }
                    }
                }
            }
            catch { }
        }

        private static void DetectEthernetConflict(WifiStatusResult result, string wifiIpStr, string wifiMaskStr)
        {
            if (string.IsNullOrEmpty(wifiIpStr) || string.IsNullOrEmpty(wifiMaskStr)) return;
            uint wifiIp, wifiMask;
            if (!TryParseIpv4Uint(wifiIpStr, out wifiIp) || !TryParseIpv4Uint(wifiMaskStr, out wifiMask)) return;

            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (!IsEthernetType(nic.NetworkInterfaceType)) continue;
                    if (IsVirtualOrBluetoothDescription(nic.Description, nic.Name)) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address == null || ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ethIpStr = ua.Address.ToString();
                        string ethMaskStr = ua.IPv4Mask != null ? ua.IPv4Mask.ToString() : "255.255.255.0";
                        uint ethIp, ethMask;
                        if (!TryParseIpv4Uint(ethIpStr, out ethIp) || !TryParseIpv4Uint(ethMaskStr, out ethMask)) continue;

                        uint commonMask = wifiMask & ethMask;
                        if (commonMask != 0 && (wifiIp & commonMask) == (ethIp & commonMask))
                        {
                            result.subnetConflict = true;
                            result.subnetConflictMessage =
                                "주의: 유선 이더넷(" + ethIpStr + ")과 Wi-Fi(" + wifiIpStr + ")의 IP 대역(" +
                                FormatSubnetCidr(wifiIpStr, wifiMaskStr) + ")이 겹칩니다. " +
                                "Windows 유선 우선순위 때문에 Wi-Fi 장비 접속이 유선으로 빠져 실패할 수 있습니다.";
                            return;
                        }
                    }
                }
            }
            catch { }
        }

        private static bool IsEthernetType(NetworkInterfaceType type)
        {
            return type == NetworkInterfaceType.Ethernet ||
                   type == NetworkInterfaceType.GigabitEthernet ||
                   type == NetworkInterfaceType.FastEthernetT ||
                   type == NetworkInterfaceType.FastEthernetFx ||
                   type == NetworkInterfaceType.Ethernet3Megabit;
        }

        private static bool IsVirtualOrBluetoothDescription(string desc, string name)
        {
            string combined = ((desc ?? "") + " " + (name ?? "")).ToLowerInvariant();
            return combined.Contains("bluetooth") ||
                   combined.Contains("loopback") ||
                   combined.Contains("vethernet") ||
                   combined.Contains("hyper-v") ||
                   combined.Contains("vmware") ||
                   combined.Contains("virtualbox") ||
                   combined.Contains("wsl") ||
                   combined.Contains("tailscale") ||
                   combined.Contains("wireguard");
        }

        private static bool TryParseIpv4Uint(string ipStr, out uint val)
        {
            val = 0;
            IPAddress addr;
            if (!IPAddress.TryParse(ipStr, out addr)) return false;
            byte[] b = addr.GetAddressBytes();
            if (b.Length != 4) return false;
            val = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            return true;
        }

        private static string FormatSubnetCidr(string ipStr, string maskStr)
        {
            uint ip, mask;
            if (!TryParseIpv4Uint(ipStr, out ip) || !TryParseIpv4Uint(maskStr, out mask))
                return "";

            uint net = ip & mask;
            int prefix = 0;
            uint m = mask;
            while (m != 0)
            {
                if ((m & 0x80000000u) != 0) prefix++;
                m <<= 1;
            }

            return string.Format("{0}.{1}.{2}.{3}/{4}",
                (net >> 24) & 0xFF,
                (net >> 16) & 0xFF,
                (net >> 8) & 0xFF,
                net & 0xFF,
                prefix);
        }
    }
}
