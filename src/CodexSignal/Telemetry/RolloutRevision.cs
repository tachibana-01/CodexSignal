using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodexSignal.Telemetry;

internal readonly record struct RolloutRevision((uint Volume, uint High, uint Low) File, long Length, long Written)
{
    public static RolloutRevision Read(FileStream source)
    {
        if (!GetFileInformationByHandle(source.SafeFileHandle, out var info)) throw new IOException();
        return new((info.Volume, info.IndexHigh, info.IndexLow), ((long)info.SizeHigh << 32) | info.SizeLow,
            ((long)info.WriteHigh << 32) | info.WriteLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes, CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
}
