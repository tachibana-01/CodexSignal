using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using ZstdSharp;

namespace CodexSignal.Telemetry;

internal static class CompressedRollout
{
    private const ulong FreeSpaceReserve = 64 * 1024 * 1024;
    private const int BlockBytes = 64 * 1024;

    internal static bool IsCompressedPath(string path) => path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);

    internal static bool IsCompressed(FileStream source) => IsCompressedPath(source.Name);

    // The caller owns the original file and disposes this seekable snapshot after parsing it.
    internal static FileStream Unpack(FileStream source, CancellationToken cancellationToken = default)
    {
        source.Position = 0;
        string directory = Path.GetTempPath();
        if (!GetDiskFreeSpaceEx(directory, out ulong available, out _, out _) || available <= FreeSpaceReserve)
            throw new IOException("The temporary location has insufficient space for a rollout snapshot.");

        string path = Path.Combine(directory, $"CodexSignal-rollout-{Guid.NewGuid():N}.tmp");
        var data = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BlockBytes,
            FileOptions.DeleteOnClose);
        byte[]? buffer = null;
        bool succeeded = false;
        try
        {
            buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
            using (var decoder = new DecompressionStream(source, bufferSize: BlockBytes, checkEndOfStream: true,
                leaveOpen: true))
            {
                int count;
                while ((count = decoder.Read(buffer, 0, BlockBytes)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((ulong)data.Position + (uint)count > available - FreeSpaceReserve)
                        throw new IOException("The expanded rollout does not fit in the temporary location.");
                    data.Write(buffer, 0, count);
                }
            }
            if (data.Position == 0) throw new InvalidDataException("The compressed rollout contains no data.");
            data.Position = 0;
            succeeded = true;
            return data;
        }
        catch (Exception error) when (error is ZstdException or EndOfStreamException)
        {
            throw new InvalidDataException("The compressed rollout is incomplete or invalid.", error);
        }
        finally
        {
            if (!succeeded) data.Dispose();
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
