using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BgDesk.Tests;

/// <summary>Real Windows ConPTY hosting an owned, disposable console process.</summary>
internal sealed class PseudoConsoleFixture : IDisposable
{
    readonly IntPtr _pseudo;
    readonly SafeFileHandle _inputWrite;
    readonly SafeFileHandle _outputRead;
    readonly Task _drain;
    readonly StringBuilder _observed = new();
    internal Process Process { get; }

    internal PseudoConsoleFixture(string script)
    {
        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0)) throw new Win32Exception();
        _inputWrite = new SafeFileHandle(inputWrite, true);
        if (!CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0)) throw new Win32Exception();
        _outputRead = new SafeFileHandle(outputRead, true);
        var result = CreatePseudoConsole(new Coord(120, 30), inputRead, outputWrite, 0, out _pseudo);
        if (result != 0) Marshal.ThrowExceptionForHR(result);
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x00020016, _pseudo, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                var info = new StartupInfoEx { StartupInfo = new StartupInfo {
                    cb = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100,
                    StdInput = new IntPtr(-1), StdOutput = new IntPtr(-1), StdError = new IntPtr(-1)
                }, AttributeList = list };
                var exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                var command = new StringBuilder($"\"{exe}\" -NoProfile -File \"{script}\"");
                if (!CreateProcess(null, command, IntPtr.Zero, IntPtr.Zero, false, 0x00080000, IntPtr.Zero, null, ref info, out var created))
                    throw new Win32Exception();
                CloseHandle(created.Thread);
                CloseHandle(created.Process);
                Process = Process.GetProcessById((int)created.ProcessId);
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally
        {
            Marshal.FreeHGlobal(list);
            CloseHandle(inputRead);
            CloseHandle(outputWrite);
        }
        _drain = Task.Run(() =>
        {
            try
            {
                using var stream = new FileStream(_outputRead, FileAccess.Read, 4096, false);
                var bytes = new byte[4096];
                int count;
                while ((count = stream.Read(bytes, 0, bytes.Length)) > 0)
                    lock (_observed) _observed.Append(Encoding.UTF8.GetString(bytes, 0, count));
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        });
    }

    internal bool Saw(string marker) { lock (_observed) return _observed.ToString().Contains(marker); }
    internal string Observed { get { lock (_observed) return _observed.ToString(); } }

    public void Dispose()
    {
        Process.Refresh();
        if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(); }
        Process.Dispose();
        ClosePseudoConsole(_pseudo);
        _inputWrite.Dispose();
        _outputRead.Dispose();
        try { _drain.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
    }

    [StructLayout(LayoutKind.Sequential)] readonly struct Coord(short x, short y) { readonly short X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public string? Reserved, Desktop, Title; public int X,Y,XSize,YSize,XCount,YCount,Fill,Flags;
        public short ShowWindow, Reserved2; public IntPtr ReservedPointer, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr AttributeList; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr attributes, uint size);
    [DllImport("kernel32.dll", SetLastError=true)] static extern int CreatePseudoConsole(Coord size, IntPtr input, IntPtr output, uint flags, out IntPtr pseudo);
    [DllImport("kernel32.dll")] static extern void ClosePseudoConsole(IntPtr pseudo);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode, EntryPoint="CreateProcessW")]
    static extern bool CreateProcess(string? app, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string? directory, [In] ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}
