using System.Security.Cryptography;
using System.Text;

namespace LogShip.Agent;

/// <summary>Where a file was read up to. Saved between runs by <see cref="StateStore"/>.</summary>
internal sealed class FileState
{
    public string FileId { get; set; } = "";
    public long Offset { get; set; }
}

internal sealed record TailBatch(IReadOnlyList<ParsedEvent> Events, string FileId, long NextOffset);

/// <summary>
/// Restartable tailing of one log file, a port of collector/tailer.py.
///
/// Delivery is at-least-once: the offset only moves (<see cref="Commit"/>) after the ingest
/// service accepted the batch. If the agent dies in between, the same lines are read again on
/// restart and overwrite their own documents, because the document id comes from the position.
///
/// Rotation is detected with a fingerprint of the file's first line instead of the inode,
/// which .NET does not expose and which does not exist on every platform.
/// </summary>
internal sealed class FileTailer(string path, string node, FileState state, IReadOnlySet<string>? keepLevels = null)
{
    public const int MaxRead = 1 << 20; // read at most 1 MiB per poll
    public const int FingerprintBytes = 1024;

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private long? lastSize; // file size seen at the previous poll

    public string Path { get; } = path;
    public string Node { get; } = node;
    public string LogFile { get; } = System.IO.Path.GetFileName(path);
    public FileState State { get; } = state;

    /// <summary>
    /// Reads new complete events since the committed offset. The last event is held back until the
    /// file stops growing for one poll, because the rest of its stack trace may still be on its way.
    /// </summary>
    public TailBatch Read()
    {
        FileStream file;
        try
        {
            file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new TailBatch([], State.FileId, State.Offset);
        }

        using (file)
        {
            var size = file.Length;
            var fileId = Fingerprint(file, size);
            var start = State.Offset;
            if (fileId != State.FileId || size < start)
            {
                start = 0; // new file, rotation or truncation: start over
            }

            var idle = lastSize == size;
            lastSize = size;

            var data = ReadChunk(file, start, (int)Math.Min(MaxRead, Math.Max(0, size - start)));
            var cut = Array.LastIndexOf(data, (byte)'\n');
            if (cut < 0)
            {
                return data.Length < MaxRead
                    ? new TailBatch([], fileId, start) // no complete line yet
                    : ReadOversizedLine(file, data, fileId, start);
            }

            var length = cut + 1;
            var hitReadLimit = start + length < size;
            var events = new List<ParsedEvent>();
            var pos = start;

            // Same line breaks as Python's bytes.splitlines(): \n, \r\n and a lone \r.
            var i = 0;
            while (i < length)
            {
                var j = i;
                while (data[j] != '\n' && data[j] != '\r')
                {
                    j++;
                }

                var lineEnd = data[j] == '\r' && j + 1 < length && data[j + 1] == '\n' ? j + 2 : j + 1;
                var line = Utf8.GetString(data, i, j - i);
                var ev = LogParser.ParseHeader(line);
                if (ev is not null)
                {
                    ev.Offset = pos;
                    events.Add(ev);
                }
                else if (events.Count > 0 && !string.IsNullOrWhiteSpace(line))
                {
                    events[^1].Stack.Add(line);
                }

                pos += lineEnd - i;
                i = lineEnd;
            }

            var end = start + length;
            // Hold the last event back while the file is still growing or this chunk stopped before
            // the end of the file. A single event bigger than MaxRead is sent as is, or we would
            // never move forward.
            var hold = events.Count > 0 && (!idle || hitReadLimit);
            if (hold && hitReadLimit && events[^1].Offset == start)
            {
                hold = false;
            }

            if (hold)
            {
                end = events[^1].Offset;
                events.RemoveAt(events.Count - 1);
            }

            IReadOnlyList<ParsedEvent> kept = keepLevels is null ? events : events.FindAll(e => keepLevels.Contains(e.Level));
            return new TailBatch(kept, fileId, end);
        }
    }

    /// <summary>
    /// One line longer than <see cref="MaxRead"/>. The Python collector waits for a newline inside
    /// the chunk and stalls on such a line forever; here the line is kept, cut to its first
    /// <see cref="MaxRead"/> bytes, and reading moves on past its end.
    /// </summary>
    private TailBatch ReadOversizedLine(FileStream file, byte[] head, string fileId, long start)
    {
        var newline = FindNewline(file, start + head.Length);
        if (newline < 0)
        {
            return new TailBatch([], fileId, start); // the line is still being written
        }

        var events = new List<ParsedEvent>();
        var ev = LogParser.ParseHeader(Utf8.GetString(head));
        if (ev is not null && (keepLevels is null || keepLevels.Contains(ev.Level)))
        {
            ev.Offset = start;
            events.Add(ev);
        }

        return new TailBatch(events, fileId, newline + 1);
    }

    private static long FindNewline(FileStream file, long from)
    {
        var buffer = new byte[64 * 1024];
        file.Seek(from, SeekOrigin.Begin);
        var pos = from;
        int n;
        while ((n = file.Read(buffer, 0, buffer.Length)) > 0)
        {
            var i = Array.IndexOf(buffer, (byte)'\n', 0, n);
            if (i >= 0)
            {
                return pos + i;
            }

            pos += n;
        }

        return -1;
    }

    public void Commit(TailBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        State.FileId = batch.FileId;
        State.Offset = batch.NextOffset;
    }

    /// <summary>
    /// Hash of the first line (at most <see cref="FingerprintBytes"/>). Empty until that line is
    /// complete, so a file that is still being created is not mistaken for a new one later.
    /// </summary>
    internal static string Fingerprint(FileStream file, long size)
    {
        var head = ReadChunk(file, 0, (int)Math.Min(FingerprintBytes, size));
        var newline = Array.IndexOf(head, (byte)'\n');
        if (newline < 0 && head.Length < FingerprintBytes)
        {
            return "";
        }

        var length = newline < 0 ? head.Length : newline + 1;
        return Convert.ToHexString(SHA256.HashData(head.AsSpan(0, length)))[..32].ToLowerInvariant();
    }

    private static byte[] ReadChunk(FileStream file, long start, int count)
    {
        var buffer = new byte[count];
        file.Seek(start, SeekOrigin.Begin);
        var read = 0;
        while (read < count)
        {
            var n = file.Read(buffer, read, count - read);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return read == count ? buffer : buffer[..read];
    }
}
