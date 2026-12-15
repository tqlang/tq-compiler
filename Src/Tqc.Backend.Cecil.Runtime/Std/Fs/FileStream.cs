using System;
using System.IO;
using System.Text;
using Tq.Builtin;
using Tq.Std.Fmt;
using Stream = Tq.Std.Io.Stream;
using CsFileStream = System.IO.FileStream;
using BinaryWriter = Tq.Std.Io.BinaryWriter;
using TextReader = Tq.Std.Io.TextReader;
using TextWriter = Tq.Std.Io.TextWriter;

namespace Tq.Std.Fs;

/// <summary>A class: `close` sets `disposed`, and on a copy of a struct that would be lost (see the check of the structs that have a state).</summary>
[TqStruct(typeof(Stream))]
public sealed class FileStream : TextWriter, TextReader, BinaryWriter, IDisposable
{
    private bool disposed = false;
    private readonly CsFileStream _stream;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;

    public FileStream(CsFileStream fileStream, Encoding encoding)
    {
        _stream = fileStream;
        _writer = new StreamWriter(_stream, encoding) { AutoFlush =  true };
        _reader = new StreamReader(_stream, encoding);
    }
    
    #region TextWriter

    [TqOverride] public void write(string value) => _writer.Write(value);
    [TqOverride] public void write(Rune c) 
    {
        Span<char> buffer = stackalloc char[2];
        var len = c.EncodeToUtf16(buffer);
        _writer.Write(buffer[..len]);
    }
    [TqOverride] public void write(char c) => _writer.Write(c);
    
    [TqOverride] public void writeLine(string value) => _writer.WriteLine(value);
    [TqOverride] public void writeLine(Rune c)
    {
        Span<char> buffer = stackalloc char[2];
        var len = c.EncodeToUtf16(buffer);
        _writer.WriteLine(buffer[..len]);
    }
    [TqOverride] public void writeLine(char c) => _writer.WriteLine(c);
    [TqOverride] public void writeLine() => _writer.WriteLine();
    
    [TqOverride] public void format<T>(T value) => format(value, default);
    [TqOverride] public void format<T>(T value, FormatSpec spec)
    {
        switch (value)
        {
            case Formattable f: f.format(((TextWriter)this).AsRef(), spec); break;
            case IFormattable f: _writer.Write(f.ToString(spec.presentation!, null)); break;
            default: _writer.Write(value?.ToString() ?? ""); break;
        }
    }
    
    #endregion

    #region TextReader

    [TqOverride] public string readLine() => _reader.ReadLine() ?? string.Empty;
    [TqOverride] public string readAll() => _reader.ReadToEnd();

    #endregion

    #region BinaryWriter

    

    #endregion

    #region BinaryReader

    

    #endregion

    [TqFunction] public void seek(int position) => _stream.Seek(position, System.IO.SeekOrigin.Begin);
    [TqField] public nuint length
    {
        get => unchecked((nuint)_stream.Length);
        set => _stream.SetLength(unchecked((long)value));
    }
    
    [TqOverride] public void flush()
    {
        _writer.Flush();
        _stream.Flush();
    }
    [TqOverride] public void close()
    {
        _writer.Close();
        _reader.Close();
        _stream.Close();
        disposed = true;
    }
    
    public void Dispose()
    {
        if (disposed) return;
        _stream.Dispose();
        _writer.Dispose();
        _reader.Dispose();
    }
}
