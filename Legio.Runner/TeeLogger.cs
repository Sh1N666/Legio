using System.Text;

namespace Legio.Runner;

/// <summary>
/// Dual-sink logger writing simultaneously to Console and an auto-flushed UTF-8 .log file.
/// </summary>
internal sealed class TeeLogger : IDisposable
{
    private readonly StreamWriter _fileWriter;

    public string LogFilePath { get; }

    public TeeLogger(string logFilePath)
    {
        LogFilePath = Path.GetFullPath(logFilePath);
        string? dir = Path.GetDirectoryName(LogFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var stream = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        _fileWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
    }

    public void WriteLine(string line = "")
    {
        Console.WriteLine(line);
        _fileWriter.WriteLine(line);
    }

    public void WriteSection(string title)
    {
        string bar = new('=', 116);
        WriteLine(bar);
        WriteLine($"  {title}");
        WriteLine(bar);
    }

    public void Dispose()
    {
        _fileWriter.Flush();
        _fileWriter.Dispose();
    }
}
