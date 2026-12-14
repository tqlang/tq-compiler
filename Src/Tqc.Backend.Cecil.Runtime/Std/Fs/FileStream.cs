using System;
using System.IO;
using System.Text;
using Tq.Std.Types;
using Stream = Tq.Std.Io.Stream;
using CsFileStream = System.IO.FileStream;
using BinaryWriter = Tq.Std.Io.BinaryWriter;
using TextReader = Tq.Std.Io.TextReader;
using TextWriter = Tq.Std.Io.TextWriter;

namespace Tq.Std.Fs;

[TqStruct(typeof(Stream))]
public struct FileStream : TextWriter, TextReader, BinaryWriter, IDisposable
{
    private bool disposed = false;
    private readonly CsFileStream _stream;
    private readonly Encoding _encoding;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;

    public FileStream(CsFileStream fileStream, Encoding encoding)
    {
        _stream = fileStream;
        _encoding = encoding;
        
        _writer = new StreamWriter(_stream, _encoding) { AutoFlush =  true };
        _reader = new StreamReader(_stream, _encoding);
    }
    
    #region TextWriter

    [TqOverride] public TextWriter write(string value)
    {
        _writer.Write(value);
        return this;
    }
    [TqOverride] public TextWriter writeLine(string value)
    {
        _writer.WriteLine(value);
        return this;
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

    [TqFunction, TqOverride] public void flush()
    {
        _writer.Flush();
        _stream.Flush();
    }
    [TqFunction, TqOverride] public void close()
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
