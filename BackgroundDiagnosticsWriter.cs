using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace TwinSync;

internal sealed class BackgroundDiagnosticsWriter : IDisposable
{
    private readonly BlockingCollection<string> queue = new(new ConcurrentQueue<string>(), 64);
    private readonly Thread worker;
    private int completed;
    private long droppedRecords;

    public long DroppedRecords => Interlocked.Read(ref droppedRecords);

    public BackgroundDiagnosticsWriter(string path, string sessionStartRecord)
    {
        worker = new Thread(() => WriteLoop(path))
        {
            IsBackground = true,
            Name = "TwinSync diagnostics writer"
        };
        worker.Start();
        TryWrite(sessionStartRecord);
    }

    public bool TryWrite(string record)
    {
        if (Volatile.Read(ref completed) != 0) return false;
        try
        {
            if (queue.TryAdd(record)) return true;
        }
        catch (InvalidOperationException) { }

        Interlocked.Increment(ref droppedRecords);
        return false;
    }

    private void WriteLoop(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            int pendingFlush = 0;

            foreach (string record in queue.GetConsumingEnumerable())
            {
                writer.WriteLine(record);
                if (++pendingFlush >= 4)
                {
                    writer.Flush();
                    pendingFlush = 0;
                }
            }

            writer.Flush();
        }
        catch
        {
            // Diagnostics must never take down routing or the UI.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref completed, 1) != 0) return;
        queue.CompleteAdding();
        if (Thread.CurrentThread != worker)
            worker.Join(TimeSpan.FromMilliseconds(1500));
        queue.Dispose();
    }
}
