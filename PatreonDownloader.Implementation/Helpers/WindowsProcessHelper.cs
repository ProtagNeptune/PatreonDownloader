using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PatreonDownloader.Implementation.Helpers
{
    internal static class WindowsProcessHelper
    {
        private const int ErrorInsufficientBuffer = 122;
        private const int TcpTableOwnerPidConnections = 4;
        private const uint SnapshotProcesses = 2;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct TcpRow
        {
            public uint State;
            public uint LocalAddress;
            public uint LocalPort;
            public uint RemoteAddress;
            public uint RemotePort;
            public uint ProcessId;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public UIntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int BasePriority;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExecutableName;
        }

        [DllImport("iphlpapi.dll")]
        private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int addressFamily, int tableClass, int reserved);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// Check if the other side of a local IPv4 connection belongs to this process or to a process started by it
        /// </summary>
        public static bool IsConnectedToOwnProcess(Socket socket)
        {
            uint? processId = GetClientProcessId((IPEndPoint)socket.RemoteEndPoint, (IPEndPoint)socket.LocalEndPoint);
            return processId != null && IsOwnProcess(processId.Value);
        }

        /// <summary>
        /// Check if the process is this process, its child, a child of its child and so on
        /// </summary>
        internal static bool IsOwnProcess(uint processId)
        {
            Dictionary<uint, uint> parents = GetParentProcesses();

            //Parent ids are not updated when the parent exits and ids are reused, so protect against loops
            HashSet<uint> visited = new HashSet<uint>();
            while (visited.Add(processId))
            {
                if (processId == Environment.ProcessId)
                    return true;

                if (!parents.TryGetValue(processId, out processId))
                    return false;
            }

            return false;
        }

        private static uint? GetClientProcessId(IPEndPoint client, IPEndPoint server)
        {
            int size = 0;
            IntPtr table = IntPtr.Zero;
            try
            {
                int result;
                //Table might grow between the calls
                while ((result = GetExtendedTcpTable(table, ref size, false, (int)AddressFamily.InterNetwork, TcpTableOwnerPidConnections, 0)) == ErrorInsufficientBuffer)
                {
                    Marshal.FreeHGlobal(table);
                    table = IntPtr.Zero;
                    table = Marshal.AllocHGlobal(size);
                }

                if (result != 0)
                    throw new Win32Exception(result);

                int count = Marshal.ReadInt32(table);
                int rowSize = Marshal.SizeOf<TcpRow>();
                for (int i = 0; i < count; i++)
                {
                    TcpRow row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(table, sizeof(int) + i * rowSize));
                    if (IsEndPoint(client, row.LocalAddress, row.LocalPort) && IsEndPoint(server, row.RemoteAddress, row.RemotePort))
                        return row.ProcessId;
                }

                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        private static bool IsEndPoint(IPEndPoint endPoint, uint address, uint port)
        {
            //Values are stored in the network byte order, only the lower 16 bits of the port are used
            return endPoint.Port == (ushort)IPAddress.NetworkToHostOrder((short)port) && endPoint.Address.Equals(new IPAddress(address));
        }

        private static Dictionary<uint, uint> GetParentProcesses()
        {
            IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            if (snapshot == InvalidHandle)
                throw new Win32Exception();

            try
            {
                Dictionary<uint, uint> parents = new Dictionary<uint, uint>();
                ProcessEntry entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                for (bool found = Process32First(snapshot, ref entry); found; found = Process32Next(snapshot, ref entry))
                    parents[entry.ProcessId] = entry.ParentProcessId;

                return parents;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }
    }
}
