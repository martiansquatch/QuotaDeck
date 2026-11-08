namespace QuotaDeck.Readers.Muse;

using System.Text;

/// <summary>
/// The running read of Muse's session logs.
///
/// Port of Codenotch <c>Sources/Providers/MuseUsage.swift</c> (<c>struct MuseUsageLog</c>, lines
/// 265-379). Logs only ever grow — a session's file is appended to until the session ends — so each
/// scan re-reads only the bytes past the last complete line seen. Files untouched for longer than
/// the window are never reopened, and samples older than the window are dropped. Only
/// <c>session.jsonl</c> files count; hidden entries (the <c>.msp-view-v1</c> binary projections
/// among them) and symbolic links are skipped, as <c>FileManager</c>'s
/// <c>.skipsHiddenFiles</c> enumerator and its <c>isRegularFile</c> check do.
///
/// Like the rest of the log half, the reader does not call this yet; see <see cref="MuseUsage"/>.
/// </summary>
public sealed class MuseUsageLog
{
    /// <summary>How far back a scan reaches, in days. Past this the logs are not opened and their samples are dropped.</summary>
    public const int WindowDays = 32;

    private const string SessionFileName = "session.jsonl";

    private static readonly byte[] Marker = Encoding.UTF8.GetBytes("model_completed");

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly object _gate = new();

    private Dictionary<string, FileState> _files = new(StringComparer.Ordinal);

    private sealed class FileState
    {
        /// <summary>Bytes consumed through the last complete line.</summary>
        public long Offset { get; set; }

        public List<MuseSample> Samples { get; set; } = [];
    }

    /// <summary>Every sample inside the window from every session log under <paramref name="sessionsPath"/>.</summary>
    public IReadOnlyList<MuseSample> Scan(string sessionsPath, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sessionsPath);

        lock (this._gate)
        {
            var cutoff = now.AddDays(-WindowDays);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in SessionFiles(sessionsPath))
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(path);
                    if (!info.Exists || info.LinkTarget is not null)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                seen.Add(path);

                // Untouched past the window: not reopened, whatever it holds.
                if (new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) < cutoff)
                {
                    this._files.Remove(path);
                    continue;
                }

                if (!this._files.TryGetValue(path, out var state))
                {
                    state = new FileState();
                }

                if (info.Length < state.Offset)
                {
                    // Truncated or replaced: the old samples describe bytes that are no longer there.
                    state = new FileState();
                }

                if (info.Length > state.Offset && ReadBytes(path, state.Offset) is { } data)
                {
                    var consumed = CompleteLength(data);

                    // Only the lines carrying a completed call are decoded — a few thousand among
                    // millions — so the bytes are searched before anything becomes text.
                    state.Samples.AddRange(MuseUsage.Samples(CandidateLines(data, consumed)));
                    state.Offset += consumed;
                }

                state.Samples.RemoveAll(sample => sample.At < cutoff);
                this._files[path] = state;
            }

            // Sessions deleted from disk take their samples with them: the reading mirrors what is there.
            this._files = this._files
                .Where(entry => seen.Contains(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            return this._files.Values.SelectMany(state => state.Samples).ToList();
        }
    }

    private static IEnumerable<string> SessionFiles(string sessionsPath)
    {
        try
        {
            if (!Directory.Exists(sessionsPath))
            {
                return [];
            }

            return Directory.EnumerateFiles(
                sessionsPath,
                SessionFileName,
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchType = MatchType.Simple,
                    MatchCasing = MatchCasing.CaseSensitive,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
                }).ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// The number of bytes through the last newline — an unterminated tail is still being written,
    /// so it waits for the next scan rather than being parsed half. The offset always advances past
    /// what was consumed, even when the bytes refuse to decode: garbage must not wedge the reader.
    /// </summary>
    private static int CompleteLength(byte[] data)
    {
        var last = Array.LastIndexOf(data, (byte)'\n');
        return last < 0 ? 0 : last + 1;
    }

    /// <summary>
    /// The complete lines mentioning a completed call, expanded from the raw bytes so undecodable
    /// neighbours never wedge the reader — only these lines pay for UTF-8 and JSON. A line
    /// mentioning the event twice still yields one candidate; the parser verifies the shape.
    /// </summary>
    private static List<string> CandidateLines(byte[] data, int length)
    {
        var lines = new List<string>();
        var span = data.AsSpan(0, length);
        var cursor = 0;
        while (cursor < length)
        {
            var found = span[cursor..].IndexOf(Marker);
            if (found < 0)
            {
                break;
            }

            var hit = cursor + found;
            var start = hit;
            while (start > 0 && span[start - 1] != (byte)'\n')
            {
                start--;
            }

            var end = hit + Marker.Length;
            while (end < length && span[end] != (byte)'\n')
            {
                end++;
            }

            try
            {
                lines.Add(StrictUtf8.GetString(span[start..end]));
            }
            catch (DecoderFallbackException)
            {
                // Not UTF-8: not a line Swift's String(data:encoding:) would hand on either.
            }

            cursor = end < length ? end + 1 : length;
        }

        return lines;
    }

    private static byte[]? ReadBytes(string path, long offset)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
