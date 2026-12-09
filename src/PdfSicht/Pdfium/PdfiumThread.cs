using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace PdfSicht.Pdfium;

/// <summary>
/// PDFium is not thread-safe. All PDFium calls of the process are serialized onto this
/// single background thread, which also keeps the UI thread free while pages render.
/// </summary>
internal static class PdfiumThread
{
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread Worker;

    static PdfiumThread()
    {
        Worker = new Thread(Run)
        {
            IsBackground = true,
            Name = "PDFium",
        };
        Worker.Start();
    }

    public static bool IsCurrent => Thread.CurrentThread == Worker;

    /// <summary>Queues fire-and-forget work. Exceptions are swallowed (and traced).</summary>
    public static void Post(Action action) => Queue.Add(action);

    /// <summary>Queues work and returns its result asynchronously.</summary>
    public static Task<T> InvokeAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private static void Run()
    {
        try
        {
            PdfiumNative.FPDF_InitLibrary();
        }
        catch (Exception ex)
        {
            // pdfium.dll missing or not loadable: fail every request with that error.
            InitError = new InvalidOperationException("Die PDF-Engine (pdfium.dll) konnte nicht geladen werden: " + ex.Message, ex);
            foreach (var item in Queue.GetConsumingEnumerable())
            {
                try { item(); } catch { /* ignored */ }
            }
            return;
        }

        foreach (var item in Queue.GetConsumingEnumerable())
        {
            try { item(); }
            catch (Exception ex) { Debug.WriteLine("PDFium work item failed: " + ex); }
        }
    }

    /// <summary>Set when PDFium could not be initialized.</summary>
    public static Exception? InitError { get; private set; }
}
