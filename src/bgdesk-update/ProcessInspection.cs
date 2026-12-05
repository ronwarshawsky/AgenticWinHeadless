using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BgDeskUpdate
{
    public static class ProcessInspection
    {
        public static bool IsMcpCommandLine(string command)
        {
            return HasRole(command, "mcp");
        }

        public static bool HasRole(string command, string role)
        {
            int count;
            var block = CommandLineToArgvW(command, out count);
            if (block == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (count < 2) return false;
                var argument = Marshal.PtrToStringUni(Marshal.ReadIntPtr(block, IntPtr.Size));
                return string.Equals(argument, role, StringComparison.OrdinalIgnoreCase);
            }
            finally { LocalFree(block); }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string command, out int count);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    }
}
