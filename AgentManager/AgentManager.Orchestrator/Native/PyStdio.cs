using System.Globalization;
using System.Text;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Native;

/// <summary>
/// sys.stdout and sys.stderr as Python 3.13 sets them up on Windows, so the bytes match orch.py's: a console gets UTF-16
/// through WriteConsoleW; a pipe or file gets PYTHONIOENCODING, else UTF-8 under PYTHONUTF8=1, else the ANSI code page.
/// Both use backslashreplace, as orch.py's main sets for stdout: `inbox` marks a message read before printing it, so a print must not raise.
/// stdout is buffered until exit; stderr is written at once. "\n" is written as "\r\n".
/// </summary>
public sealed class PyStdio : OrchOutput
{
    private const int BUFFER_LIMIT = 8192;

    private readonly nint _handle;
    private readonly bool _console;
    private readonly Encoding _encoding;
    private readonly bool _buffered;
    private readonly Stream? _stream;
    private readonly MemoryStream _pending = new();

    private PyStdio(int which, OrchEnvironment env, bool isStderr)
    {
        _handle = Win32.GetStdHandle(which);
        _console = Win32.IsConsole(_handle);
        _encoding = ChooseEncoding(env);
        _buffered = !isStderr && !_console;
        if (!_console)
        {
            _stream = isStderr ? Console.OpenStandardError() : Console.OpenStandardOutput();
        }
        if (!isStderr)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        }
    }

    public static PyStdio Stdout(OrchEnvironment env)
    {
        return new PyStdio(Win32.STD_OUTPUT_HANDLE, env, false);
    }

    public static PyStdio Stderr(OrchEnvironment env)
    {
        return new PyStdio(Win32.STD_ERROR_HANDLE, env, true);
    }

    private static Encoding ChooseEncoding(OrchEnvironment env)
    {
        var io = env.GetEnv("PYTHONIOENCODING");
        if (!string.IsNullOrEmpty(io))
        {
            return EncodingNamed(io.Split(':', 2)[0]);
        }
        if (env.GetEnv("PYTHONUTF8") == "1")
        {
            return new UTF8Encoding(false);
        }
        return CodePage((int)Win32.GetACP());
    }

    private static Encoding EncodingNamed(string name)
    {
        var lower = name.Trim().ToLowerInvariant().Replace('_', '-');
        if (lower is "" or "utf-8" or "utf8" or "u8" or "utf")
        {
            return new UTF8Encoding(false);
        }
        if (lower.StartsWith("cp", StringComparison.Ordinal) && int.TryParse(lower[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var page))
        {
            return CodePage(page);
        }
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (ArgumentException)
        {
            return new UTF8Encoding(false);
        }
    }

    private static Encoding CodePage(int page)
    {
        if (page == 65001)
        {
            return new UTF8Encoding(false);
        }
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return new UTF8Encoding(false);
        }
    }

    public override void Write(string text)
    {
        text = text.Replace("\n", "\r\n");
        if (_console)
        {
            Win32.WriteConsole(_handle, text);
            return;
        }
        var bytes = Encode(text);
        if (_buffered)
        {
            _pending.Write(bytes, 0, bytes.Length);
            if (_pending.Length > BUFFER_LIMIT)
            {
                Flush();
            }
            return;
        }
        _stream?.Write(bytes, 0, bytes.Length);
        _stream?.Flush();
    }

    public override void Flush()
    {
        if (_pending.Length == 0 || _stream is null)
        {
            return;
        }
        try
        {
            _stream.Write(_pending.GetBuffer(), 0, (int)_pending.Length);
            _stream.Flush();
        }
        catch (IOException)
        {
        }
        _pending.SetLength(0);
    }

    private byte[] Encode(string text)
    {
        try
        {
            return _encoding.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
        }
        var output = new MemoryStream();
        for (var i = 0; i < text.Length; i++)
        {
            var width = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var piece = text.Substring(i, width);
            byte[] bytes;
            try
            {
                bytes = _encoding.GetBytes(piece);
            }
            catch (EncoderFallbackException)
            {
                var codePoint = width == 2 ? char.ConvertToUtf32(piece[0], piece[1]) : piece[0];
                bytes = Encoding.ASCII.GetBytes(BackslashEscape(codePoint));
            }
            output.Write(bytes, 0, bytes.Length);
            i += width - 1;
        }
        return output.ToArray();
    }

    private static string BackslashEscape(int codePoint)
    {
        return codePoint switch
        {
            < 0x100 => "\\x" + codePoint.ToString("x2", CultureInfo.InvariantCulture),
            < 0x10000 => "\\u" + codePoint.ToString("x4", CultureInfo.InvariantCulture),
            _ => "\\U" + codePoint.ToString("x8", CultureInfo.InvariantCulture),
        };
    }
}
