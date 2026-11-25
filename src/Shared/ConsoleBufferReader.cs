using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BgDesk;

/// <summary>Reads the visible console buffer from a dedicated helper process.</summary>
internal interface IConsoleReader : IDisposable
{
    ConsoleSnapshot Read();
}

internal sealed class ConsoleAttachmentException(int error) : Win32Exception(error, "Could not attach to target console");

internal sealed class ConsoleBufferReader : IConsoleReader
{
    const uint GenericRead = 0x80000000;
    const uint FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3;
    const int MaximumVisibleCells = 1_048_576;
    readonly int _pid;
    readonly long _startTime;
    readonly Process _target;
    readonly SafeFileHandle _output;

    ConsoleBufferReader(int pid, long startTime, Process target, SafeFileHandle output)
        => (_pid, _startTime, _target, _output) = (pid, startTime, target, output);

    // FreeConsole affects the caller, so this method must only run in a disposable helper.
    internal static ConsoleBufferReader Attach(int pid, long startTime)
    {
        if (pid <= 0) throw new ArgumentOutOfRangeException(nameof(pid));
        var target = Process.GetProcessById(pid);
        try
        {
            ValidateTarget(target, startTime);
            if (!FreeConsole()) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not detach helper console");
            if (!AttachConsole((uint)pid)) throw new ConsoleAttachmentException(Marshal.GetLastWin32Error());
            try
            {
                ValidateTarget(target, startTime);
                EnsureMember(pid);
                var output = CreateFile("CONOUT$", GenericRead, FileShareRead | FileShareWrite,
                    IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (output.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    output.Dispose();
                    throw new Win32Exception(error, "Could not open target console output");
                }
                return new ConsoleBufferReader(pid, startTime, target, output);
            }
            catch { FreeConsole(); throw; }
        }
        catch { target.Dispose(); throw; }
    }

    public ConsoleSnapshot Read()
    {
        ValidateTarget(_target, _startTime);
        EnsureMember(_pid);
        if (!GetConsoleScreenBufferInfo(_output, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read target console dimensions");
        var width = info.Window.Right - info.Window.Left + 1;
        var height = info.Window.Bottom - info.Window.Top + 1;
        if (width <= 0 || height <= 0 || (long)width * height > MaximumVisibleCells)
            throw new InvalidOperationException("Console viewport dimensions are invalid or too large");
        var text = new StringBuilder(width * height + height - 1);
        var row = new char[width];
        for (var y = 0; y < height; y++)
        {
            if (!ReadConsoleOutputCharacter(_output, row, (uint)width,
                    new Coord(info.Window.Left, checked((short)(info.Window.Top + y))), out var count))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read target console output");
            if (count != width) throw new IOException("Console viewport changed while it was being read");
            if (y != 0) text.Append('\n');
            text.Append(row);
        }
        ValidateTarget(_target, _startTime);
        EnsureMember(_pid);
        return new ConsoleSnapshot(_pid, _startTime, width, height, text.ToString());
    }

    static void ValidateTarget(Process target, long startTime)
    {
        target.Refresh();
        if (target.HasExited || target.StartTime.ToUniversalTime().Ticks != startTime)
            throw new InvalidOperationException("The selected process exited or its identity changed");
    }

    static void EnsureMember(int pid)
    {
        var pids = new uint[32];
        var count = GetConsoleProcessList(pids, (uint)pids.Length);
        if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect console membership");
        if (count > pids.Length)
        {
            if (count > 65536) throw new InvalidOperationException("Console membership is too large");
            pids = new uint[count];
            count = GetConsoleProcessList(pids, (uint)pids.Length);
            if (count == 0 || count > pids.Length) throw new InvalidOperationException("Console membership changed while being read");
        }
        if (!pids.Take((int)count).Contains((uint)pid))
            throw new InvalidOperationException("The selected process is no longer attached to this console");
    }

    public void Dispose()
    {
        _output.Dispose();
        FreeConsole();
        _target.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly struct Coord(short x, short y) { public readonly short X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)]
    struct SmallRect { public short Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct BufferInfo { public Coord Size, Cursor; public ushort Attributes; public SmallRect Window; public Coord MaximumSize; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint GetConsoleProcessList([Out] uint[] pids, uint count);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr attributes, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetConsoleScreenBufferInfo(SafeFileHandle handle, out BufferInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ReadConsoleOutputCharacterW")]
    static extern bool ReadConsoleOutputCharacter(SafeFileHandle handle, [Out] char[] buffer, uint length, Coord position, out uint read);
}

internal sealed record ConsoleSnapshot(int Pid, long StartTime, int Width, int Height, string Text);
