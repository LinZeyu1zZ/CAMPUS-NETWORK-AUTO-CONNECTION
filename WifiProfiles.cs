using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CampusNetwork
{
    internal static class WifiProfiles
    {
        private const uint WlanClientVersion = 2;
        private const int ServiceNotActive = 1062;
        private const int Disconnected = 4;
        private const int Infrastructure = 1;
        private const int SavedProfile = 0;
        private const int MaxProfileName = 256;
        // WLAN list structures start with two DWORDs before their variable-length array.
        private const int ListHeaderSize = 8;

        internal static string[] List()
        {
            uint version;
            IntPtr handle;
            int status = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out version, out handle);
            if (status == ServiceNotActive) return new string[0];
            Check(status, "无法读取 Windows 无线网络配置");
            try
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (InterfaceInfo adapter in ReadInterfaces(handle))
                    names.UnionWith(ReadProfiles(handle, adapter.Id));

                var result = new string[names.Count];
                names.CopyTo(result);
                Array.Sort(result, StringComparer.CurrentCulture);
                return result;
            }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }

        internal static string Connect(string profileName)
        {
            if (String.IsNullOrEmpty(profileName) || profileName.Length >= MaxProfileName || profileName.IndexOf('\0') >= 0)
                return "请选择有效的 Windows Wi-Fi 配置。";

            uint version;
            IntPtr handle;
            int status = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out version, out handle);
            if (status != 0) return Error(status, "无法使用 Windows 无线网络服务");
            try
            {
                bool hasProfile = false;
                string connectError = null;
                foreach (InterfaceInfo adapter in ReadInterfaces(handle))
                {
                    Guid id = adapter.Id;
                    string[] profiles = ReadProfiles(handle, id);
                    if (Array.IndexOf(profiles, profileName) < 0) continue;
                    hasProfile = true;

                    // Let Windows retain a connected network and finish a connection already under way.
                    if (adapter.State != Disconnected) continue;

                    var parameters = new ConnectionParameters
                    {
                        Mode = SavedProfile,
                        Profile = profileName,
                        BssType = Infrastructure
                    };
                    status = WlanConnect(handle, ref id, ref parameters, IntPtr.Zero);
                    if (status == 0) return null;
                    connectError = Error(status, "Windows 未能发起 Wi-Fi 连接");
                }

                if (connectError != null) return connectError;
                return hasProfile
                    ? "无线网卡已有连接或正在连接，保留当前 Wi-Fi 状态。"
                    : "当前无线网卡找不到此配置，请先在 Windows 中连接该 Wi-Fi。";
            }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }

        private static InterfaceInfo[] ReadInterfaces(IntPtr handle)
        {
            IntPtr data;
            Check(WlanEnumInterfaces(handle, IntPtr.Zero, out data), "无法读取无线网卡");
            try { return ReadList<InterfaceInfo>(data); }
            finally { WlanFreeMemory(data); }
        }

        private static string[] ReadProfiles(IntPtr handle, Guid id)
        {
            IntPtr data;
            Check(WlanGetProfileList(handle, ref id, IntPtr.Zero, out data), "无法读取已保存的 Wi-Fi 配置");
            try { return Array.ConvertAll(ReadList<ProfileInfo>(data), profile => profile.Name); }
            finally { WlanFreeMemory(data); }
        }

        private static T[] ReadList<T>(IntPtr data) where T : struct
        {
            var items = new T[Marshal.ReadInt32(data)];
            int size = Marshal.SizeOf(typeof(T));
            for (int index = 0; index < items.Length; index++)
            {
                IntPtr entry = IntPtr.Add(data, ListHeaderSize + index * size);
                items[index] = (T)Marshal.PtrToStructure(entry, typeof(T));
            }
            return items;
        }

        private static void Check(int code, string operation)
        {
            if (code != 0) throw new Win32Exception(code, Error(code, operation));
        }

        private static string Error(int code, string operation)
        {
            return operation + "（错误 " + unchecked((uint)code) + "，" + new Win32Exception(code).Message + "）";
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct InterfaceInfo
        {
            internal Guid Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxProfileName)]
            internal string Description;
            internal int State;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProfileInfo
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxProfileName)]
            internal string Name;
            internal uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ConnectionParameters
        {
            internal int Mode;
            [MarshalAs(UnmanagedType.LPWStr)]
            internal string Profile;
            internal IntPtr Ssid;
            internal IntPtr DesiredBssidList;
            internal int BssType;
            internal uint Flags;
        }

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern int WlanOpenHandle(uint version, IntPtr reserved, out uint negotiatedVersion, out IntPtr handle);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern int WlanGetProfileList(IntPtr handle, ref Guid id, IntPtr reserved, out IntPtr list);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern int WlanConnect(IntPtr handle, ref Guid id, ref ConnectionParameters parameters, IntPtr reserved);

        [DllImport("wlanapi.dll", ExactSpelling = true)]
        private static extern void WlanFreeMemory(IntPtr memory);
    }
}
