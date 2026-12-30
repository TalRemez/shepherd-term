using System.Text;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// State machine VT100/xterm parser. Processes a stream of UTF-8 bytes and
/// dispatches events for printable characters, C0 controls, CSI sequences,
/// ESC sequences, and OSC strings.
///
/// Based on Paul Flo Williams' VT parser state machine:
/// https://vt100.net/emu/dec_ansi_parser
///
/// Notes on deviations / choices:
/// <list type="bullet">
/// <item>The stream is always UTF-8, so raw C1 bytes (0x80-0x9F) are never treated as
/// controls (in particular 0x9C is NOT an 8-bit ST; it is a UTF-8 continuation byte).
/// Strings (OSC/DCS/SOS/PM/APC) are terminated by BEL (OSC only) or ESC \.</item>
/// <item>Invalid UTF-8 is replaced with U+FFFD; the byte that interrupted a truncated
/// sequence is processed normally.</item>
/// <item>Supplementary code points are emitted as a UTF-16 surrogate pair via two
/// <see cref="OnPrint"/> calls.</item>
/// <item>ITU T.416 colon sub-parameters in SGR are rewritten to the equivalent
/// semicolon form before dispatch (e.g. 38:2::r:g:b becomes 38;2;r;g;b).</item>
/// <item>All parser state persists between <see cref="Feed(ReadOnlySpan{byte})"/> calls,
/// so sequences may be split at any byte boundary.</item>
/// </list>
/// </summary>
public class VtParser
{
    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        CsiParam,
        CsiIntermediate,
        CsiIgnore,
        OscString,
        DcsString,
        SosPmApcString,
    }

    /// <summary>Largest value a numeric CSI parameter is clamped to.</summary>
    public const int MaxParamValue = 65535;

    private const char Replacement = (char)0xFFFD;

    private const int MaxParamChars = 4096;
    private const int MaxOscBytes = 1 << 20;

    private State _state = State.Ground;
    private readonly StringBuilder _params = new();
    private readonly StringBuilder _intermediates = new();
    private byte[] _oscBuffer = new byte[256];
    private int _oscLength;
    private readonly List<int> _csiParams = [];
    private byte _collectChar;

    // Set when a string (OSC/DCS/SOS/PM/APC) was terminated by ESC: a following '\'
    // completes the ST and must be swallowed.
    private bool _stringTerminatorPending;

    // UTF-8 decoder state
    private int _utf8Remaining;
    private int _utf8Codepoint;
    private byte _utf8Lower = 0x80;
    private byte _utf8Upper = 0xBF;

    // Callbacks
    public Action<char>? OnPrint { get; set; }
    public Action<byte>? OnExecute { get; set; }

    /// <summary>
    /// CSI dispatch: (parameters, final byte, qualifier). The qualifier is the private
    /// marker (one of <c>? &gt; = &lt;</c>, if any) followed by any intermediate bytes
    /// (0x20-0x2F, e.g. space, <c>!</c>, <c>$</c>, <c>"</c>, <c>'</c>).
    /// </summary>
    public Action<List<int>, char, string>? OnCsiDispatch { get; set; }

    /// <summary>
    /// ESC dispatch for plain two-byte escapes (no intermediates), e.g. ESC 7, ESC M.
    /// Escapes with intermediates (ESC ( 0, ESC # 8, ...) are NOT reported here, so
    /// they cannot be mistaken for the bare final; use <see cref="OnEscSequence"/>.
    /// </summary>
    public Action<byte>? OnEscDispatch { get; set; }

    /// <summary>
    /// ESC dispatch for every escape sequence: (intermediates, final byte).
    /// </summary>
    public Action<string, byte>? OnEscSequence { get; set; }

    public Action<string>? OnOscDispatch { get; set; }

    /// <summary>
    /// Feed raw bytes into the parser.
    /// </summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            ProcessByte(b);
    }

    /// <summary>
    /// Feed a string into the parser (convenience for UTF-16 text).
    /// </summary>
    public void Feed(string text)
    {
        Feed(Encoding.UTF8.GetBytes(text));
    }

    private void ProcessByte(byte b)
    {
        // Pending multi-byte UTF-8 sequence (only ever started in Ground).
        if (_utf8Remaining > 0)
        {
            if (b >= _utf8Lower && b <= _utf8Upper)
            {
                _utf8Codepoint = (_utf8Codepoint << 6) | (b & 0x3F);
                _utf8Remaining--;
                _utf8Lower = 0x80;
                _utf8Upper = 0xBF;
                if (_utf8Remaining == 0)
                    EmitCodepoint(_utf8Codepoint);
                return;
            }

            // Truncated / invalid sequence: replace it, then process this byte normally.
            ResetUtf8();
            Print(Replacement);
        }

        // String states consume raw bytes (they are not UTF-8 decoded byte-by-byte).
        if (_state is State.OscString or State.DcsString or State.SosPmApcString)
        {
            ProcessStringByte(b);
            return;
        }

        // Anywhere transitions
        switch (b)
        {
            case 0x1B: // ESC
                EnterEscape();
                return;
            case 0x18 or 0x1A: // CAN, SUB — cancel current sequence
                _stringTerminatorPending = false;
                _state = State.Ground;
                return;
        }

        switch (_state)
        {
            case State.Ground:
                ProcessGround(b);
                break;
            case State.Escape:
                ProcessEscape(b);
                break;
            case State.EscapeIntermediate:
                ProcessEscapeIntermediate(b);
                break;
            case State.CsiEntry:
                ProcessCsiEntry(b);
                break;
            case State.CsiParam:
                ProcessCsiParam(b);
                break;
            case State.CsiIntermediate:
                ProcessCsiIntermediate(b);
                break;
            case State.CsiIgnore:
                ProcessCsiIgnore(b);
                break;
        }
    }

    private void EnterEscape()
    {
        _state = State.Escape;
        _intermediates.Clear();
        _params.Clear();
        _collectChar = 0;
        _stringTerminatorPending = false;
    }

    // ---------------------------------------------------------------------------------
    // Ground / UTF-8
    // ---------------------------------------------------------------------------------

    private void ProcessGround(byte b)
    {
        if (b < 0x20)
        {
            OnExecute?.Invoke(b);
            return;
        }

        if (b == 0x7F)
            return; // DEL — ignore in ground

        if (b < 0x80)
        {
            Print((char)b);
            return;
        }

        // UTF-8 lead byte (well-formed ranges per Unicode Table 3-7).
        switch (b)
        {
            case >= 0xC2 and <= 0xDF:
                StartUtf8(1, b & 0x1F, 0x80, 0xBF);
                return;
            case 0xE0:
                StartUtf8(2, b & 0x0F, 0xA0, 0xBF); // reject overlong
                return;
            case 0xED:
                StartUtf8(2, b & 0x0F, 0x80, 0x9F); // reject surrogates
                return;
            case >= 0xE1 and <= 0xEF:
                StartUtf8(2, b & 0x0F, 0x80, 0xBF);
                return;
            case 0xF0:
                StartUtf8(3, b & 0x07, 0x90, 0xBF); // reject overlong
                return;
            case >= 0xF1 and <= 0xF3:
                StartUtf8(3, b & 0x07, 0x80, 0xBF);
                return;
            case 0xF4:
                StartUtf8(3, b & 0x07, 0x80, 0x8F); // reject > U+10FFFF
                return;
            default:
                // Stray continuation byte (0x80-0xBF), C0/C1 overlong leads, 0xF5-0xFF.
                Print(Replacement);
                return;
        }
    }

    private void StartUtf8(int remaining, int initial, byte lower, byte upper)
    {
        _utf8Remaining = remaining;
        _utf8Codepoint = initial;
        _utf8Lower = lower;
        _utf8Upper = upper;
    }

    private void ResetUtf8()
    {
        _utf8Remaining = 0;
        _utf8Codepoint = 0;
        _utf8Lower = 0x80;
        _utf8Upper = 0xBF;
    }

    private void EmitCodepoint(int cp)
    {
        if (cp > 0xFFFF)
        {
            // Supplementary plane (emoji, Nerd Font icons): emit as a surrogate pair.
            int v = cp - 0x10000;
            Print((char)(0xD800 + (v >> 10)));
            Print((char)(0xDC00 + (v & 0x3FF)));
        }
        else
        {
            Print((char)cp);
        }
    }

    private void Print(char c) => OnPrint?.Invoke(c);

    // ---------------------------------------------------------------------------------
    // Escape
    // ---------------------------------------------------------------------------------

    private void ProcessEscape(byte b)
    {
        if (_stringTerminatorPending)
        {
            _stringTerminatorPending = false;
            if (b == (byte)'\\')
            {
                // Second half of ST after a string; already dispatched.
                _state = State.Ground;
                return;
            }
        }

        if (b < 0x20)
        {
            OnExecute?.Invoke(b); // C0 controls execute without leaving Escape
            return;
        }

        if (b == 0x7F)
            return;

        if (b >= 0x80)
        {
            // Not a valid escape; drop the ESC and treat the byte as ground text.
            _state = State.Ground;
            ProcessGround(b);
            return;
        }

        switch (b)
        {
            case (byte)'[':
                _state = State.CsiEntry;
                _params.Clear();
                _intermediates.Clear();
                _csiParams.Clear();
                _collectChar = 0;
                return;
            case (byte)']':
                _state = State.OscString;
                _oscLength = 0;
                return;
            case (byte)'P':
                _state = State.DcsString;
                return;
            case (byte)'X' or (byte)'^' or (byte)'_':
                _state = State.SosPmApcString;
                return;
        }

        if (b is >= 0x20 and <= 0x2F) // Intermediate
        {
            _intermediates.Append((char)b);
            _state = State.EscapeIntermediate;
            return;
        }

        // Final (0x30-0x7E)
        DispatchEsc(b);
    }

    private void ProcessEscapeIntermediate(byte b)
    {
        if (b < 0x20)
        {
            OnExecute?.Invoke(b);
            return;
        }

        if (b is >= 0x20 and <= 0x2F)
        {
            _intermediates.Append((char)b);
            return;
        }

        if (b is >= 0x30 and <= 0x7E)
        {
            DispatchEsc(b);
            return;
        }

        if (b == 0x7F)
            return;

        _state = State.Ground;
        ProcessGround(b);
    }

    private void DispatchEsc(byte final)
    {
        _state = State.Ground;
        string intermediates = _intermediates.ToString();
        if (intermediates.Length == 0)
            OnEscDispatch?.Invoke(final);
        OnEscSequence?.Invoke(intermediates, final);
    }

    // ---------------------------------------------------------------------------------
    // CSI
    // ---------------------------------------------------------------------------------

    private void ProcessCsiEntry(byte b)
    {
        if (b is >= 0x30 and <= 0x3B) // Digits, ':' and ';'
        {
            _params.Append((char)b);
            _state = State.CsiParam;
            return;
        }

        if (b is >= 0x3C and <= 0x3F) // Private marker: < = > ?
        {
            _collectChar = b;
            _state = State.CsiParam;
            return;
        }

        ProcessCsiCommon(b);
    }

    private void ProcessCsiParam(byte b)
    {
        if (b is >= 0x30 and <= 0x3B)
        {
            if (_params.Length >= MaxParamChars)
            {
                _state = State.CsiIgnore;
                return;
            }
            _params.Append((char)b);
            return;
        }

        if (b is >= 0x3C and <= 0x3F) // Private marker after params: malformed
        {
            _state = State.CsiIgnore;
            return;
        }

        ProcessCsiCommon(b);
    }

    private void ProcessCsiIntermediate(byte b)
    {
        if (b is >= 0x30 and <= 0x3F) // Param after intermediate: malformed
        {
            _state = State.CsiIgnore;
            return;
        }

        ProcessCsiCommon(b);
    }

    private void ProcessCsiCommon(byte b)
    {
        if (b < 0x20)
        {
            OnExecute?.Invoke(b); // C0 controls execute in the middle of a CSI
            return;
        }

        if (b is >= 0x20 and <= 0x2F)
        {
            _intermediates.Append((char)b);
            _state = State.CsiIntermediate;
            return;
        }

        if (b is >= 0x40 and <= 0x7E)
        {
            DispatchCsi(b);
            return;
        }

        if (b == 0x7F)
            return;

        _state = State.CsiIgnore; // >= 0x80
    }

    private void ProcessCsiIgnore(byte b)
    {
        if (b < 0x20)
            OnExecute?.Invoke(b);
        else if (b is >= 0x40 and <= 0x7E)
            _state = State.Ground;
    }

    private void DispatchCsi(byte finalByte)
    {
        _state = State.Ground;

        bool keep = ParseCsiParams((char)finalByte);
        if (!keep)
            return;

        string qualifier = _collectChar != 0
            ? (char)_collectChar + _intermediates.ToString()
            : _intermediates.ToString();

        OnCsiDispatch?.Invoke(_csiParams, (char)finalByte, qualifier);
    }

    /// <summary>
    /// Parses <see cref="_params"/> into <see cref="_csiParams"/>. Returns false if the
    /// sequence should not be dispatched (all SGR groups were unrecognized colon forms).
    /// </summary>
    private bool ParseCsiParams(char final)
    {
        _csiParams.Clear();
        if (_params.Length == 0) return true;

        bool isSgr = final == 'm' && _collectChar == 0 && _intermediates.Length == 0;
        bool droppedAny = false;
        var subs = new List<int>(8);
        var subPresent = new List<bool>(8);

        int i = 0;
        int len = _params.Length;
        while (i <= len)
        {
            // Parse one ';'-separated group, possibly containing ':' sub-parameters.
            subs.Clear();
            subPresent.Clear();
            while (true)
            {
                int value = 0;
                bool present = false;
                while (i < len && _params[i] is >= '0' and <= '9')
                {
                    present = true;
                    if (value < MaxParamValue)
                        value = Math.Min(MaxParamValue, value * 10 + (_params[i] - '0'));
                    i++;
                }
                subs.Add(value);
                subPresent.Add(present);
                if (i < len && _params[i] == ':')
                {
                    i++;
                    continue;
                }
                break;
            }

            if (subs.Count == 1)
                _csiParams.Add(subs[0]);
            else if (isSgr)
            {
                if (!AppendSgrColonGroup(subs, subPresent))
                    droppedAny = true;
            }
            else
                _csiParams.Add(subs[0]);

            // i is at ';' or end
            i++;
        }

        // A list emptied by dropping unknown colon groups must not become "SGR 0".
        return !(droppedAny && _csiParams.Count == 0);
    }

    private bool AppendSgrColonGroup(List<int> subs, List<bool> present)
    {
        switch (subs[0])
        {
            case 38 or 48 or 58 when subs.Count >= 2:
                if (subs[1] == 2)
                {
                    // 38:2:<colorspace>:r:g:b (T.416) or 38:2:r:g:b (common variant)
                    int start = subs.Count >= 6 ? 3 : subs.Count == 5 ? 2 : -1;
                    if (start < 0) return false;
                    _csiParams.Add(subs[0]);
                    _csiParams.Add(2);
                    _csiParams.Add(Math.Min(255, subs[start]));
                    _csiParams.Add(Math.Min(255, subs[start + 1]));
                    _csiParams.Add(Math.Min(255, subs[start + 2]));
                    return true;
                }
                if (subs[1] == 5 && subs.Count >= 3 && present[2])
                {
                    _csiParams.Add(subs[0]);
                    _csiParams.Add(5);
                    _csiParams.Add(Math.Min(255, subs[2]));
                    return true;
                }
                return false;

            case 4:
                // 4:0 = no underline, 4:1..4:5 = single/double/curly/dotted/dashed.
                _csiParams.Add(subs[1] > 0 ? 4 : 24);
                return true;

            default:
                return false;
        }
    }

    // ---------------------------------------------------------------------------------
    // OSC / DCS / SOS / PM / APC strings
    // ---------------------------------------------------------------------------------

    private void ProcessStringByte(byte b)
    {
        switch (b)
        {
            case 0x1B:
                // First half of ST (ESC \). Terminate the string now; ProcessEscape will
                // swallow a following '\' or otherwise treat the byte as a new escape.
                if (_state == State.OscString) DispatchOsc();
                EnterEscape();
                _stringTerminatorPending = true;
                return;
            case 0x18 or 0x1A: // CAN / SUB abort the string without dispatch
                _oscLength = 0;
                _state = State.Ground;
                return;
            case 0x07 when _state == State.OscString:
                DispatchOsc();
                _state = State.Ground;
                return;
        }

        if (_state != State.OscString)
            return; // DCS / SOS / PM / APC payloads are consumed and ignored

        if (b < 0x20 && b != 0x09)
            return; // other C0 controls are ignored inside OSC
        if (b == 0x7F)
            return;

        if (_oscLength >= MaxOscBytes)
            return;
        if (_oscLength == _oscBuffer.Length)
            Array.Resize(ref _oscBuffer, Math.Min(MaxOscBytes, _oscBuffer.Length * 2));
        _oscBuffer[_oscLength++] = b;
    }

    private void DispatchOsc()
    {
        string payload = Encoding.UTF8.GetString(_oscBuffer, 0, _oscLength);
        _oscLength = 0;
        OnOscDispatch?.Invoke(payload);
    }

    /// <summary>
    /// Resets the parser to its initial state.
    /// </summary>
    public void Reset()
    {
        _state = State.Ground;
        _params.Clear();
        _intermediates.Clear();
        _oscLength = 0;
        _csiParams.Clear();
        _collectChar = 0;
        _stringTerminatorPending = false;
        ResetUtf8();
    }
}
