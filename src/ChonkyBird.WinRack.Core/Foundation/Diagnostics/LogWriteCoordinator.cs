using System.Collections.Concurrent;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

internal static class LogWriteCoordinator
{
    private static readonly ConcurrentDictionary<string, Lock> s_roleLocks = new(StringComparer.OrdinalIgnoreCase);

    internal static Lock GetRoleLock(string logsDirectory, ProcessRole role)
    {
        var key = $"{Path.GetFullPath(logsDirectory)}|{role.ToFileToken()}";
        return s_roleLocks.GetOrAdd(key, static _ => new Lock());
    }

    internal static FileStream CreateExclusiveAppendStream(string filePath)
        => new(
            filePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete);

    internal static FileStream OpenExclusiveAppend(string filePath)
    {
        const int maxAttempts = 25;
        for (var attempt = 1; attempt < maxAttempts; attempt++)
        {
            try
            {
                return CreateExclusiveAppendStream(filePath);
            }
            catch (IOException)
            {
                Thread.Sleep(10);
            }
        }

        return CreateExclusiveAppendStream(filePath);
    }

    internal static void AppendLine(FileStream stream, byte[] payloadBytes, bool flushToDisk)
    {
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            var lastByte = stream.ReadByte();
            stream.Seek(0, SeekOrigin.End);
            if (lastByte != '\n')
            {
                stream.WriteByte((byte)'\n');
            }
        }
        else
        {
            stream.Seek(0, SeekOrigin.End);
        }

        stream.Write(payloadBytes, 0, payloadBytes.Length);
        stream.Flush(flushToDisk);
    }
}
