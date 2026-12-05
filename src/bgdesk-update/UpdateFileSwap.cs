using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace BgDeskUpdate
{
    // The staged image and backup are kept alongside the installed image so that
    // Windows performs each replacement on the same volume.
    public static class UpdateFileSwap
    {
        public static void Replace(string installed, string staged, string backup)
        {
            var target = Path.GetFullPath(installed);
            var candidate = Path.GetFullPath(staged);
            var saved = Path.GetFullPath(backup);
            var directory = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(directory) ||
                !string.Equals(directory, Path.GetDirectoryName(candidate), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(directory, Path.GetDirectoryName(saved), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(target, candidate, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(target, saved, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, saved, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The installed image, staged image, and backup must be distinct files in the same directory.");
            if (!File.Exists(target) || !File.Exists(candidate)) throw new FileNotFoundException("The installed or staged image is missing.");
            if (File.Exists(saved)) throw new IOException("The update backup already exists.");
            if (!ReplaceFile(target, candidate, saved, 0, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not replace the installed image; retain the update files for recovery.");
        }

        // A backup may still be mapped by the old process; use a fresh copy as
        // the replacement source and retain both versions for recovery.
        public static void Rollback(string installed, string backup, string stagedCopy, string displaced)
        {
            File.Copy(backup, stagedCopy, false);
            Replace(installed, stagedCopy, displaced);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ReplaceFile(string target, string replacement, string backup, uint flags, IntPtr exclude, IntPtr reserved);
    }
}
