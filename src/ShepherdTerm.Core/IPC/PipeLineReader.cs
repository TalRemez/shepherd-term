using System.Text;

namespace ShepherdTerm.Core.IPC;

/// <summary>
/// Reads newline-delimited UTF-8 lines from a stream.
///
/// Lines are split at the byte level ('\n' = 0x0A never occurs inside a multi-byte UTF-8 sequence),
/// so a character split across two reads is decoded correctly. Lines longer than
/// <see cref="MaxLineBytes"/> are discarded up to the next newline instead of growing without bound.
/// </summary>
public sealed class PipeLineReader
{
    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private int _start;   // first unconsumed byte in _buffer
    private int _end;     // one past last valid byte in _buffer
    private readonly MemoryStream _partial = new();
    private bool _discarding;

    public int MaxLineBytes { get; }

    /// <summary>Number of over-long lines that were dropped.</summary>
    public int OversizedLinesDropped { get; private set; }

    public PipeLineReader(Stream stream, int maxLineBytes = DaemonProtocol.MaxLineBytes, int bufferSize = 64 * 1024)
    {
        _stream = stream;
        MaxLineBytes = maxLineBytes;
        _buffer = new byte[bufferSize];
    }

    /// <summary>Returns the next line (without the trailing "\n" / "\r\n"), or null at end of stream.</summary>
    public string? ReadLine()
    {
        while (true)
        {
            if (TryTakeLine(out var line))
                return line;

            _start = _end = 0;
            int n = _stream.Read(_buffer, 0, _buffer.Length);
            if (n <= 0)
                return null; // EOF: an unterminated trailing fragment is dropped (incomplete message)
            _end = n;
        }
    }

    public async ValueTask<string?> ReadLineAsync(CancellationToken ct = default)
    {
        while (true)
        {
            if (TryTakeLine(out var line))
                return line;

            _start = _end = 0;
            int n = await _stream.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0)
                return null;
            _end = n;
        }
    }

    private bool TryTakeLine(out string? line)
    {
        line = null;
        while (_start < _end)
        {
            int idx = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (idx < 0)
            {
                int count = _end - _start;
                if (!_discarding)
                {
                    if (_partial.Length + count > MaxLineBytes)
                    {
                        _discarding = true;
                        _partial.SetLength(0);
                        OversizedLinesDropped++;
                    }
                    else
                    {
                        _partial.Write(_buffer, _start, count);
                    }
                }
                _start = _end;
                return false;
            }

            int segLen = idx - _start;
            if (_discarding)
            {
                _discarding = false;
                _start = idx + 1;
                continue; // tail of an over-long line
            }

            if (_partial.Length + segLen > MaxLineBytes)
            {
                _partial.SetLength(0);
                OversizedLinesDropped++;
                _start = idx + 1;
                continue;
            }

            string text;
            if (_partial.Length == 0)
            {
                text = Encoding.UTF8.GetString(_buffer, _start, segLen);
            }
            else
            {
                _partial.Write(_buffer, _start, segLen);
                text = Encoding.UTF8.GetString(_partial.GetBuffer(), 0, (int)_partial.Length);
                _partial.SetLength(0);
            }
            _start = idx + 1;

            if (text.Length > 0 && text[^1] == '\r')
                text = text[..^1];
            line = text;
            return true;
        }
        return false;
    }
}
